---
title: Help and Troubleshooting
description: What to do when a federated study does not move, is refused, fails or cannot be read, organised by what you see.
published: true
date: 2026-12-16T00:00:00.000Z
tags: federated-spe
editor: markdown
dateCreated: 2026-12-16T00:00:00.000Z
---

# Help and Troubleshooting

This page is for the operators of the orchestrator, of the aggregator and of each hospital's node. It is organised by what you see. For each problem it gives the likely cause, what to look at, and how to correct it. The error codes and messages are the ones in the code. The full list is in `docs/federated-tasks.md`, "Error codes".

The tasks that the fixes refer to (register a key, retry, cancel) are in the [Operations Guide](/en/federated-spe/operations).

## Where to look

| Source | What it tells you | Who can read it |
|---|---|---|
| `GET /api/FederatedTask/GetStudyVersion?id=<versionId>` | The version's state and outcome, and each hospital's phase and `error_code` | Operators, auditors |
| `GET /api/FederatedTask/GetStudyAudit?id=<versionId>` | Every step in time order, with its actor, and each phase's `error_code` and `error_message` | Operators, auditors |
| `GET /v1/tasks/{taskId}` | One hospital's part: `phase`, `<phase>_at` times, `error_code`, `error_message` in `logs[0].metadata` | Operators, auditors, DAAMS |
| Submission's log | Intake refusals with the hospital or dataset named, Vault and DAAMS errors, refused releases, the key expiry warning | Orchestrator operators |
| The Agent's log, at the hospital | Why a task was refused or held, the runner's own message, the code-scan findings, login errors | That hospital's operators |
| The aggregator's log | Why a pooling failed, the code-scan findings, decryption and signature problems | The aggregator's operators |
| Keycloak events, realm `Orchestrator` | Each node login (`CLIENT_LOGIN`) and each refused login (`CLIENT_LOGIN_ERROR`) with its reason | Keycloak administrators |
| The hospital's bucket `federated-outputs` | `<taskId>.review.json` (the decision), `.registered`, `.withdrawn`, `.scan.json`, `.cleanup.json` | The hospital's custodians |

A message sent to the researcher never holds text from the researcher's code: it can hold data values. The detail is in the log of the hospital or of the aggregator.

To read Keycloak's refused logins for one node: in the admin console, realm `Orchestrator`, Events, filter on the client. Or call `GET /admin/realms/Orchestrator/events?client=<client>&type=CLIENT_LOGIN_ERROR`.

## A study is refused when DAAMS submits it

**What you see.** DAAMS gets a 400, 404, 409 or 503 from `POST /v1/tasks`. Nothing is stored, and no hospital gets anything.

| Code | Status | Likely cause | Fix |
|---|---|---|---|
| `invalid_task` | 400 | DAAMS built the task wrong: `fed.permit_id` or `fed.requested_by` missing or malformed, a wrong command, output or resource. The message names the rule. | Correct the task in DAAMS, or the code |
| `invalid_dataset_name` | 400 | A dataset name does not match `^[a-z0-9][a-z0-9_-]{0,62}$` | Use the dataset's UUID, in lower case |
| `image_not_approved` | 400 | The image is not in `FederatedTaskSettings:ApprovedRunnerImages` | Make DAAMS send the approved runner, with its digest, or add the new digest at the orchestrator |
| `unknown_hospital` | 400 | A hospital in `fed.sites` is not registered. Submission's log names it. | Register the hospital, or correct the NIF in DAAMS |
| `code_hash_mismatch` | 400 | The code does not match `fed.code_sha256` | Submit again from DAAMS |
| `code_too_large` | 400 | The code is over 256 KiB | Make the code smaller |
| `aggregate_missing` | 400 | A study with more than one hospital has no `aggregate(results)` | Add `aggregate()` to the code |
| `permit_…` | 400 or 503 | See "Data permit problems" below | |
| `signing_unavailable` | 503 | Vault is sealed, unreachable, or refuses Submission's login | See "Signing is unavailable" below |
| `study_not_found` | 404 | The study belongs to another submitter | Use a new `fed.study_id` |
| `study_version_open` | 409 | The study's latest version is still open. The body has its `version_id`. | Wait for it to end, or cancel it |
| `request_id_conflict` | 409 | `fed.request_id` was used before for different content | Use a new `fed.request_id` for new content |

### Signing is unavailable

**What you see.** Every study gets 503 `signing_unavailable`.

**What to look at.** Submission's log:

- `TaskSigning:VaultAddress is not set: the study's tasks could not be signed`
- `Vault could not be reached or logged in to, to sign a task: …`
- `Vault refused the orchestrator's AppRole login for task signing` (or `Kubernetes`)
- `Vault's Transit signature is not an ES256 (r‖s) signature; check the key type is ecdsa-p256`

**Fix.**

1. If Vault is sealed (after a restart), unseal it. On the single server, run `deploy/single-server/unseal.sh`.
2. If the login is refused, make sure that the AppRole secret is valid and bound to Submission's address. On the single server, run `deploy/single-server/setup-signing.sh` with the root token: it writes a new secret ID.
3. If the key type is wrong, the key must be `ecdsa-p256`.

## A study does not move

**What you see.** A version stays `open` (TES `RUNNING`) for a long time. Read `GetStudyVersion` and look at each hospital's `phase`. The table says where to look for each phase.

| Where it stops | Likely cause | What to look at | Fix |
|---|---|---|---|
| A part stays `queued` | The hospital's Agent does not poll, or does not take the task | The Agent's log (below) | Correct the Agent's settings |
| A part stays `running` | The code still runs (at most `MaxRunMinutes`, 30 by default), or the Agent holds the task | The Agent's log | Wait, or correct the cause |
| A part stays `waiting_for_output_approval` | The reviewer has not decided, or the approved result cannot be released | See "The reviewer does not see a result" and "An approved result does not leave" | |
| Every part is final, but the version has no outcome | The sweep has not run yet. It runs every `StudySweepSeconds` (300 by default). | Wait up to 5 minutes | |
| The outcome is `ready_for_aggregation` | The aggregator does not poll, or holds the version | The aggregator's log | See "Aggregation failed" and "A node cannot log in" |
| The version is `canceling` | A hospital has not confirmed its clean-up | See "Tasks stuck in canceling" | |

A version never waits for ever. At its deadline (7 days after submission by default, or the end of the permit's last day if earlier), the sweep decides it. Parts still working are cancelled. A version that waits for the aggregator fails with `aggregation_timeout` after 24 hours.

### What the Agent's log says when it holds a task

| Log line (start) | Cause | Fix |
|---|---|---|
| `Federated tasks: the TRE service account is not configured (…); not polling` | `SubmissionKeyCloakSettings` lacks `ConfigInputMethod` `Upload`, `ClientId`, or `PrivateKeyPath` and `KeyId` | Set them |
| `Federated tasks: TreName is not configured, not running any task` | `TreName` is empty | Set it to the NIF |
| `Federated tasks: task … is for TRE(s) '…' but this agent's TreName is '…'; not running it` | `TreName` is not the name registered at the orchestrator | Set `TreName` to the registered name. The task runs at the next poll. |
| `Federated tasks: FederatedTaskSettings:ApprovedImages is not configured or the code-scan rule file is not usable (…)` | The image list is empty, or the rule file is missing, unreadable, without its `# version:` line, or Semgrep cannot load it | Set `ApprovedImages`. Test the rule file with `ScanRules/test.sh`. |
| `GetTokenForUserGuts …` and `No token for the TRE service account` | The node cannot log in | See "A node cannot log in" |
| `Federated tasks: the dataset bucket could not be … for task …` | The hospital's S3 store does not answer | Correct the store or `MinioTRESettings`. After 60 minutes (`DatasetUnreachableGiveUpMinutes`) the part fails with `internal_error`. |
| `Federated tasks: Docker could not be reached for task …` | The Docker daemon is down, or `DockerEndpoint` is wrong | Start Docker. After `DatasetUnreachableGiveUpMinutes` (60 by default) the part fails with `internal_error`. |

A part also stays `queued` while the hospital already holds `MaxConcurrentRuns` runs (2 by default).

### An approved result does not leave

**What you see.** The reviewer approved, but the part stays `waiting_for_output_approval`.

| Log line (start) | Cause | Fix |
|---|---|---|
| `Federated tasks: the result of task … is approved but not released: the Agent has no key to sign it` | `SubmissionKeyCloakSettings__PrivateKeyPath` or `__KeyId` is not set | Set them |
| `Federated tasks: Submission refused the signature on the release of task …: <reason>` | The release's signature does not hold. The reason is one of: `the release has no signature`, `the signature's key is not a current key of this hospital`, `the signature does not verify`, `the signature's algorithm is not ES256`. | Make sure that `KeyId` names a current key of this hospital in `GET /api/FederatedKeys/List`, that `PrivateKeyPath` is that key, and that `TreName` is the registered name. The Agent tries again at each poll. |
| `FederatedTaskSettings:AggregatorPublicKeyPath is not set or the file does not exist` | The hospital has no aggregator public key | Set the path to the aggregator's public key. The release is tried again at the next poll. |
| `Federated tasks: Submission did not accept the result for task … (status 503, storage_unavailable…)` | The orchestrator's bucket does not answer | The orchestrator's operator corrects the bucket. The Agent tries again at the next poll. |

Each refused release is also an audit entry `release_refused`, with the hospital, the task and the reason.

## A hospital part is refused at input checks

**What you see.** The hospital's phase is `rejected_by_input_checks` (TES `CANCELED`), with an `error_code` and an `error_message`. The hospital refused the task before it read any data.

| Code | What it means | What to look at | Fix |
|---|---|---|---|
| `invalid_task` | The task does not follow the federated profile. The message names the rule. | The message, and the Agent's log | Usually a fault at the orchestrator or DAAMS. Submit a new version after the fault is corrected. |
| `invalid_signature` | The orchestrator's signature on the task is missing, by a key the hospital does not trust, expired, or does not match the task. Message: `the task's signature is missing or does not match; it did not run`. | The Agent's log: `Federated tasks: task … refused: <problem>`. The problem is, for example, `the signature's key 'task-signing:2' is not trusted`, `the signature expired at …`, `the signature does not verify`, or `the task's <claim> does not match its signature`. | Key not trusted: add the orchestrator's new public key to `TaskSigning__TrustedKeysPath` and restart the Agent. Expired: the study's deadline or permit end has passed. Submit a new version. Does not verify or does not match: the task changed after signing. Tell the orchestrator's operator. |
| `code_hash_mismatch` | The code changed after its hash was taken. Message: `the analysis file changed after its hash was taken; submit it again`. | | Submit again |
| `code_too_large` | The code is over 256 KiB | | Make the code smaller |
| `image_not_approved` | The task's image is not in this hospital's `ApprovedImages`. The message names the image. | The Agent's `FederatedTaskSettings__ApprovedImages` | Add the runner's digest at the hospital, if the hospital approves it |
| `unsafe_code` | The hospital's code scan refused the code. The message lists each finding as `<rule-id> line <n>: <message>`, for example `import-not-allowed line 1: 'socket' is not on this hospital's list of allowed imports`. | The message. The Agent's log. `scan_rules_version` on the part. | The researcher changes the code and submits a new version. Each hospital can use its own rules, so code can pass at one hospital and fail at another. |
| `invalid_dataset_name` | The dataset name does not match `^[a-z0-9][a-z0-9_-]{0,62}$` | | Correct the name in DAAMS |
| `dataset_not_found` | No `.csv` file under `dataset/<name>/` in `federated-datasets` | The bucket: the folder must be the dataset's UUID in lower case | Upload the extract to the right folder |
| `ambiguous_dataset` | More than one `.csv` file under `dataset/<name>/` | The bucket | Keep one `.csv` in the folder (ask a store admin to remove the other: uploaders cannot delete) |
| `schema_not_found` | No `schema.json` in `dataset/<name>/`. The message names the dataset. | The bucket | Upload `schema.json` next to the `.csv` |

## A hospital part failed

**What you see.** The hospital's phase is `failed` (TES `EXECUTOR_ERROR` or `SYSTEM_ERROR`). The message is fixed. The detail, if any, is in the Agent's log only.

| Code | Message | Likely cause |
|---|---|---|
| `invalid_dataset` | `the runner could not read the dataset as CSV` | The file is empty, not UTF-8, or not valid CSV |
| `dataset_too_large` | `the dataset is larger than the runner's 256 MiB limit` | The extract is too large |
| `invalid_schema` | `the dataset's schema.json is not valid` | A wrong `schema.json` |
| `schema_mismatch` | `the dataset does not match its schema.json` | A column or a value does not match the schema |
| `code_error` | `the code could not be imported, has no site_analysis, or site_analysis raised an exception` | The researcher's code. Reproduce it in the SPE with `run-analysis --debug` on synthetic data. |
| `timeout` | `the code ran longer than the TRE's limit of N minutes` | `MaxRunMinutes` |
| `out_of_memory` | `the code ran out of memory` | The code or the memory limit |
| `run_failed` | `the run ended without a result` | The run stopped without `result.json` |
| `invalid_result` | `the run produced a result file the TRE cannot accept`, or `site_analysis did not return a valid result` | The code's return value |
| `result_too_large` | `the result returned by site_analysis is larger than 61,440 bytes`, or the same message as `invalid_result` | The result is too large |
| `internal_error` | Generic. For example `the code scan could not run`. | The hospital's own fault: Semgrep, the store, Docker, or the Egress app for one day. Read the Agent's log. |
| `result_changed_after_review` | | The saved result no longer has the hash the reviewer approved, or is gone. Nothing was released. |
| `tre_renamed` | | The hospital was renamed at the orchestrator before the part finished. Submit again under the new name. |

`rejected_at_output_approval` with `rejected_by_reviewer` is not a fault: the hospital's reviewer rejected the result. The message is the reviewer's reason.

## Aggregation failed

**What you see.** The version's outcome is `failed`, with `aggregation_error_code`. DAAMS sees TES `EXECUTOR_ERROR` (the researcher's code) or `SYSTEM_ERROR` (the infrastructure). The message is fixed by Submission. The detail is in the aggregator's log.

| Code | Message | Likely cause | Retry? |
|---|---|---|---|
| `invalid_task` | `the stored code does not match its hash, so it was not run` | The stored code changed. Aggregator log: `the stored code of study version … does not match its hash`. | No. Tell the orchestrator's operator, and submit a new version. |
| `image_not_approved` | `the task's image is not approved for pooling at the orchestrator` | The image is not in the aggregator's `ApprovedImages` | No. Add the digest at the aggregator, then submit a new version. |
| `unsafe_code` | `the orchestrator's code scan refused the code, so aggregate() was not run` | The aggregator's own code scan refused `aggregate()`. The findings are in the aggregator's log only. | No. The researcher changes the code. |
| `code_error` | `aggregate() could not be imported, is missing, or raised an exception` | The researcher's `aggregate()`. The message can add the line, `(analysis.py line N)`. | No. The researcher runs `run-analysis --debug --aggregate` in the SPE. |
| `invalid_result` | `aggregate() returned a value the orchestrator cannot accept` | The return value, or a hospital's result document is not valid, or the hospitals' ACRO evidence does not match | No |
| `result_too_large` | `aggregate() returned a result larger than the limit` | The pooled document is over 65,536 bytes | No |
| `small_numbers` | `the pooled result would be based on fewer people than the minimum` | The hospitals' `n` add up to less than `SmallNumberMinimum` (10) | No |
| `timeout` | `aggregate() ran longer than the orchestrator's limit` | `MaxRunMinutes` at the aggregator | No |
| `out_of_memory` | `aggregate() ran out of memory` | The code or the memory limit | No |
| `run_failed` | `the pooling run ended without a result; an admin can retry` | The run stopped without `result.json` | Yes |
| `internal_error` | `the orchestrator could not pool the results; an admin can retry` | The code scan could not run, a stored hospital result could not be read back, or another fault at the aggregator | Yes |
| `aggregation_timeout` | | The version waited more than `AggregationTimeoutMinutes` (24 hours). The aggregator was down, its login failed, or it had no key file to decrypt with. | Yes |
| `result_unreadable` | `a hospital's result could not be decrypted or does not match the hash its reviewer approved; …` | See "A result is unreadable" below | Yes, once the aggregator's key is correct |
| `invalid_signature` | `a hospital's signature on its result does not hold, or its key was removed as compromised; submit a new version` | Aggregator log: `the result of <hospital> (task …) in study version … is not trusted: <problem>` | No. Submit a new version. |

To retry, see [Retry a failed aggregation](/en/federated-spe/operations#retry-a-failed-aggregation). Correct the cause first.

If the aggregator's code-scan rule file is unusable, the version does not fail: it waits, and the aggregator logs `the code-scan rules are unavailable (…); study version … waits`.

## A result is unreadable

**What you see.** The version fails with `result_unreadable`. The aggregator's log has `Federated aggregation: the result of <hospital> (task …) in study version … could not be decrypted or does not match the hash its reviewer approved`, and before it `Federated tasks: crypt4gh could not decrypt a result (exit …): …`.

**Likely causes.**

- The aggregator's passphrase (`FederatedTaskSettings__AggregatorKeyPassphrase`) is wrong.
- The aggregator's private key is not the pair of the public key that the hospital uses. For example, the aggregator's key was made again, or the hospital has an old public key.
- The stored file is damaged, or does not match the hash the reviewer approved.

**What to look at.**

1. Make sure that the passphrase is the one the key was made with.
2. Make sure that every hospital's `FederatedTaskSettings__AggregatorPublicKeyPath` file is the public half of the aggregator's private key.

**Fix.**

1. If the passphrase or the key path was wrong, correct it, restart the aggregator and [retry the aggregation](/en/federated-spe/operations#retry-a-failed-aggregation).
2. If a hospital encrypted to the wrong key, give it the right public key. Then the researcher submits a new version: the stored result cannot be read.
3. If the aggregator's private key is lost, results encrypted to it can never be read. See [Backup and recovery](/en/federated-spe/operations#backup-and-recovery).

If the aggregator's key file is missing (not wrong), the version does not fail with `result_unreadable`. The aggregator logs `FederatedTaskSettings:AggregatorPrivateKeyPath is not set or the file does not exist` at each poll, and the version fails with `aggregation_timeout` after 24 hours.

## A node cannot log in

**What you see.** A hospital's parts stay `queued`, or the aggregator does not pool. The node's log has `GetTokenForUserGuts` with the token error, and the poll fails with `No token for the TRE service account`. Keycloak's events have `CLIENT_LOGIN_ERROR` for the node's client (`tre-<NIF>` or `federated-aggregator`).

| Likely cause | What to look at | Fix |
|---|---|---|
| The key expired | `GET /api/FederatedKeys/List?owner=<owner>`: the key is removed with `removal_reason` `expired`, or `expires_at` has passed. Submission logged `Federated keys: <kid> expires at …` daily for 30 days before. | Register a new key and give the node its `KeyId` ([Rotate a node key](/en/federated-spe/operations#rotate-a-node-key)) |
| The key was removed (`rotated` or `compromised`) | The same list: `removed_at`, `removed_by`, `removal_reason` | Give the node its current key, or register a new one |
| The node names a key the registry does not have (wrong `KeyId`) | The Keycloak event's reason is `client_credentials_setup_required` | Set `SubmissionKeyCloakSettings__KeyId` to the node's current `kid` in the list |
| The node's private key is not the registered one | The Keycloak event's reason is `invalid_client_credentials` | Set `PrivateKeyPath` to the registered key's file, or register this key |
| The node's clock is wrong | The node's time against an NTP source. The login assertion is valid for 60 seconds only. | Synchronise the clock |
| Keycloak still has an old list of keys | Submission's log: `Federated keys: Keycloak's key cache could not be cleared …` | Clear the key cache in the realm `Orchestrator` (Realm settings > Keys, "Clear keys cache") |
| Keycloak cannot read the node's keys | The client's `jwks.url` must point at `<Submission>/api/FederatedKeys/<owner>/jwks`, reachable from Keycloak | Correct the `jwks.url` or the network |
| The node cannot reach Keycloak | The node's log: the discovery error from `GetTokenForUserGuts` | Open outbound HTTPS to the realm's discovery, keys and token routes |

A node's clock also matters for tasks. A hospital refuses a task whose signature expired more than 5 minutes ago, by its own clock.

On the single server, a node cannot move to a new key (`deploy/single-server/fed/compose.py` fixes every `KeyId` at `<owner>:1`). See the limit in [Rotate a node key](/en/federated-spe/operations#rotate-a-node-key).

## Data permit problems

The orchestrator asks DAAMS about the permit before it accepts a study (`GET {DaamsSettings:BaseUrl}/permits/{fed.permit_id}/`). DAAMS's answer is the only judge. The message to DAAMS never names the hospital or the dataset. Submission's log does.

### `permit_unavailable` (503)

**What you see.** Every study, or some studies, are refused with `permit_unavailable`. Nothing was submitted.

| Submission's log | Cause | Fix |
|---|---|---|
| `DaamsSettings:BaseUrl is not set: data permit … could not be checked` | No DAAMS address | Set `DaamsSettings__BaseUrl` (with `/api`) |
| `DAAMS refused the orchestrator's key (401 or 403) when checking data permit …: check DaamsSettings:ApiKey` | A wrong or missing API key | Set `DaamsSettings__ApiKey` to the key DAAMS gave |
| `DAAMS could not be reached when checking data permit …` | Network, DNS, TLS trust, or a timeout | Make sure that Submission reaches DAAMS and trusts its certificate |
| `DAAMS answered <status> when checking data permit …` | A redirect, another 4xx, or a 5xx | Tell DAAMS. A redirect is never followed. |
| `Data permit … could not be checked with DAAMS: no usable answer after the retries` | Timeouts or 5xx three times | Try again later. Tell DAAMS if it continues. |
| `The time zone Europe/Lisbon is not available: …` (at startup) | The image has no time zone data | Use an image with `Europe/Lisbon` |

DAAMS's answer is also unusable, and gives `permit_unavailable`, when it is not JSON, has a `state` the orchestrator does not know, has no `valid`, has an `endDate` that is not `YYYY-MM-DD`, or has `hospitals` that is not a list of `{taxNumber, datasets}`.

### `permit_mismatch` (400)

**What you see.** The study is refused with "This data permit does not cover this study's hospitals or datasets".

**Likely cause.** One of these:

- A hospital in `fed.sites` is not one of the permit's `hospitals` (`taxNumber`).
- The dataset that the study names for that hospital is not in that hospital's `datasets`.
- DAAMS's answer has no `hospitals`: the permit is not a federated study's permit.

**What to look at.** Submission's log: `Study … refused: data permit … does not cover hospital …`, or `… does not cover dataset … at hospital …`.

**Fix.** Correct the permit in DAAMS, or correct the study's hospitals or datasets. The NIF and the dataset UUID must be the same in the permit, in `fed.sites`, and in the hospital's bucket.

### `permit_expired`, `permit_revoked`, `permit_missing`, `permit_not_started` (400)

| Code | Cause | Fix |
|---|---|---|
| `permit_expired` | DAAMS says the permit expired. Or DAAMS says it is valid, but its last day (`endDate`) is already over in Lisbon. | Extend or renew the permit in DAAMS |
| `permit_revoked` | DAAMS says the permit was revoked | None: the permit no longer allows studies |
| `permit_missing` | DAAMS does not know the permit (404) | Correct `fed.permit_id` |
| `permit_not_started` | The permit is active, but its start date is in the future | Wait for the start date |

### `permit_ended` (an outcome, not a refusal)

**What you see.** A version that was accepted ends with the outcome `canceled` and the reason `permit_ended`. Nothing is pooled, even if enough hospitals released.

**Likely cause.** The version's data permit ended before the version was pooled. The deadline of a version is never later than the end of the permit's last day. Submission's log: `Federated study version … was not pooled before its data permit ended: canceled, permit_ended`.

**What else happens.** Each hospital's task signature expires with the deadline. A hospital that picks up a part after the end refuses it with `invalid_signature` (`the signature expired at …`). A retry of a failed aggregation answers 409 after the permit's end.

**Fix.** Extend the permit in DAAMS, then submit a new version. An extension applies only to versions submitted after it.

Do not confuse these codes: the intake code `permit_expired` refuses a new study. The outcome reason `permit_ended` stops a running version. The outcome reason `permit_revoked` means that Lake Admin halted the version because its permit was revoked.

## The reviewer does not see a result

**What you see.** A reviewer at a hospital opens the Egress app, and the study's request is not there.

Read the hospital's phase in `GetStudyVersion`, then use this table.

| Phase or sign | Likely cause | Fix |
|---|---|---|
| `queued` or `running` | The result is not ready yet, or the Agent holds the task | See "A study does not move" |
| `rejected_by_input_checks` or `failed` | The task never reached review | See the sections on refused and failed parts |
| Every page says "access denied" | The reviewer lacks the realm role `data-egress-admin` in the `<name>-egress` realm, or the UI client has no realm-role mapper in the ID token | Give the role. Add the mapper with "Add to ID token" on. |
| The Agent's log: `FederatedEgressSettings BaseUrl/ClientId/ClientSecret are not configured; … result(s) are held for output approval and not released` | The Agent has no login to the Egress app | Set `FederatedEgressSettings__BaseUrl`, `__ClientId` and `__ClientSecret` |
| The Agent's log: `the result of task … could not be registered with the Egress app; it keeps its phase …` | The Egress API is down or unreachable, or refuses the Agent's token (401: the `tre-agent` client has no audience mapper for `Data-Egress-API`) | Correct the Egress API, `ApiEndpoints__EgressApiUrl` or the mapper. After one day (`EgressUnreachableGiveUpMinutes`), the part fails with `internal_error`. |
| The request shows "the result was removed" | The Egress app cleared the result and the code `KeepResultDays` (30) after the decision reached the Agent | Nothing: the decision and its hash stay |
| The request is closed with a reason | The Agent withdrew it: the study was cancelled, the result changed, or the task's signature failed | Nothing to approve |

If the reviewer decided, but the part does not move:

| Sign | Likely cause | Fix |
|---|---|---|
| The request stays in "Unprocessed" | The decision did not reach the Agent. The Egress API sends it again every minute. | Make sure that `TreAPISettings__Address` points at the Agent, and that the stored `egress-app` login works. The reviewer who decided can send it again with "Complete & Close". |
| "The TRE refused this decision" | The Agent refused the decision for good: a wrong SHA-256, a decision different from the stored one, or a withdrawn review | Read the Agent's log |
| 403 from the Agent's `EgressResults` | The decision came from an account other than `FederatedTaskSettings__EgressAccount` | Store the `egress-app` login in the Egress app (`TreCredentials/UpdateCredentials`) |
| The stored login cannot be read | The Egress API's `EncryptionSettings__Key` changed | Store the login again. On the single server, `fed.sh up -d seed-egress-creds-<hospital>`. |

## Tasks stuck in canceling

**What you see.** A version's `state` is `canceling` (TES `CANCELING`). One or more hospitals have the phase `canceling`.

**What it means.** The orchestrator cancelled a part that the hospital had picked up. The part stays `canceling` until the hospital's Agent confirms its clean-up. There is no time limit and no way to force it from the API, because the confirmation means that the hospital closed the review and removed the result.

A `canceling` version blocks nothing. A new version of the study can start. A `canceling` part can never release a result.

**Likely causes.** On each poll, the Agent does four steps in order. If a step fails, it stops there and tries again at the next poll.

| Step | Fails when | The Agent's log |
|---|---|---|
| 1. Stop and remove the run | Docker does not answer | A Docker error for the task |
| 2. Withdraw the review and close the Egress request | The Egress app does not answer | `the Egress request for task … could not be closed; a decision on it is refused` |
| 3. Delete the saved result | The hospital's store does not answer | `could not delete the result of task …` |
| 4. Report `canceled` | Submission's bucket does not answer (503 `storage_unavailable`) | `Submission did not accept the cancel confirmation for task … (status …); it is tried again at the next poll` |

**What to look at.**

1. Find the hospital: `GetStudyVersion` shows which part is `canceling`.
2. Ask that hospital's operator whether its Agent runs and polls.
3. Read the Agent's log for the lines above.

**Fix.** Correct the failing part (Docker, the Egress app, the store, or the orchestrator's bucket). The next poll finishes the clean-up. If the hospital's Agent never comes back, the part stays `canceling`. That has no effect on other studies.

## Key files

| Component | Repository path |
|---|---|
| Error codes | `Shared/FiveSafesTes.Core/Models/FederatedTasks/FederatedTaskErrorCodes.cs`, `docs/federated-tasks.md` ("Error codes") |
| Hospital task handling and its log lines | `Agent/Agent.Api/DoFederatedTaskWork.cs` |
| Aggregation and its log lines | `Agent/Agent.Api/DoFederatedAggregationWork.cs` |
| Aggregation failure messages | `Submission/Submission.Api/Controllers/FederatedAggregationController.cs` |
| Task signature check | `Shared/FiveSafesTes.Core/Models/FederatedTasks/TaskSignature.cs` |
| Release signature check | `Shared/FiveSafesTes.Core/Models/FederatedTasks/ReleaseStatement.cs` |
| Permit check | `Submission/Submission.Api/Services/DaamsPermits.cs`, `Submission/Submission.Api/Services/FederatedStudyIntake.cs` |
| Node login | `Shared/FiveSafesTes.Core/Services/KeycloakCommon.cs`, `Shared/FiveSafesTes.Core/Services/ClientAssertion.cs` |
| Decryption | `Agent/Agent.Api/FederatedTasks/Crypt4ghCipher.cs` |

## Related Documentation

- [Federated SPE](/en/federated-spe)
- [Installation](/en/federated-spe/installation)
- [Operations Guide](/en/federated-spe/operations)
- [API Reference](/en/federated-spe/api-reference)
- [Lake Admin Integration](/en/federated-spe/lake-admin-integration)
- [Reference Node](/en/federated-spe/reference-node)
- [Audit and Data Protection](/en/federated-spe/audit-and-data-protection)
