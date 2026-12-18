---
title: Operations Guide
description: Day-to-day tasks for the operators of the Federated SPE, and how to back up and recover each part.
published: true
date: 2026-12-16T00:00:00.000Z
tags: federated-spe
editor: markdown
dateCreated: 2026-12-16T00:00:00.000Z
---

# Operations Guide

This page is for the operators of the orchestrator (SPMS), of the aggregator, and of each hospital's node. It gives the day-to-day tasks as numbered steps, then what to back up and how to recover.

Each task names who does it. Where the single-server deployment (`deploy/single-server/`) does a step differently, the task says so. In its commands, `fed.sh` is `/opt/federated/src/federated-spe-tre-agent/deploy/single-server/fed.sh`, the `docker compose` command of that deployment.

## Before you start: call the orchestrator as an operator

The operator routes need a token of a named user with the role `orchestrator-admin` (or `orchestrator-auditor` for read-only routes). These routes are on the internal network only.

1. Get a token from the `Orchestrator` realm with your own user. The client is `Orchestrator-API`, which has direct access grants on:

   ```sh
   TOKEN=$(curl -s https://<keycloak>/realms/Orchestrator/protocol/openid-connect/token \
     -d grant_type=password -d client_id=Orchestrator-API \
     --data-urlencode client_secret=<Orchestrator-API secret> \
     --data-urlencode username=<your user> --data-urlencode password=<your password> \
     | sed -n 's/.*"access_token":"\([^"]*\)".*/\1/p')
   ```

2. Send it as a bearer token: `curl -H "Authorization: Bearer $TOKEN" https://<submission>/api/...`.

The token is valid for 5 minutes by default. On the single server, the `Orchestrator-API` secret is `ORCHESTRATOR_API_SECRET` in `/opt/federated/secrets/secrets.env`, and Submission's full API is on the private network at port 8450.

Every error has the body `{ "error_code": "...", "error_message": "..." }`. The codes are on [Help and Troubleshooting](/en/federated-spe/help).

## Register a hospital

Who: the orchestrator's operator, with the hospital's IT team.

1. Get from the hospital: its NIF, the UUIDs of its datasets in the Data Holder Portal, its node's public key (JWK) and the key's fingerprint.
2. Make sure that the fingerprint is the one in the hospital's participation agreement.
3. Add the hospital to Submission's `Tres` table, with the client `tre-<NIF>`:

   ```sql
   INSERT INTO "Tres" ("Name", "AdminUsername", "About", "FormData", "LastHeartBeatReceived", "KeycloakClientId")
   SELECT '<NIF>', 'tre-admin-<NIF>', '<display name>', '{}', now(), 'tre-<NIF>'
   WHERE NOT EXISTS (SELECT 1 FROM "Tres" WHERE lower("Name") = '<NIF>');
   ```

   Submission's TRE form is the other way. It creates the Keycloak client itself, named `tre-agent-<name>`, and records it in Vault through `VaultSettings`.
4. In Keycloak, realm `Orchestrator`, create the client `tre-<NIF>`. Copy the settings of an existing `tre-<NIF>` client:
   - Client authentication on, authenticator "Signed JWT", no secret.
   - Service account on. Standard flow and direct access grants off.
   - `jwks.url` = `<Submission, as Keycloak reaches it>/api/FederatedKeys/<NIF>/jwks`.
   - An audience mapper: type "Audience", included client audience `Orchestrator-API`, added to the access token.
5. Give the client's service account the realm role `tre-admin`, and no other role.
6. Register the hospital's key (next task). It must become `<NIF>:1`.
7. Send the hospital: the address of Submission and of the `Orchestrator` realm, the task-signing public key with its ID, the aggregator's Crypt4GH public key, and the runner's name with its digest.
8. Tell DAAMS the NIF. A study for this hospital needs a data permit that lists the hospital and its dataset.
9. When the hospital's node runs, make sure that Keycloak's events show `CLIENT_LOGIN` for `tre-<NIF>`.

**Single server.** Add a line `<name> <dataset_id> <seed_folder>` to the hospital list (`hospitals.txt`, or the file in `HOSPITALS_FILE`). Run `install.sh` and keep the new secrets it prints. Keycloak does not import a client into a realm that exists already, so import `tre-<name>` by hand: in the admin console (private network, port 8440), realm `Orchestrator`, Clients > Import client, from `/opt/federated/run/realms/Orchestrator-realm.json`. Give its service account the realm role `tre-admin`. Then run `fed.sh up -d node-keys` and `fed.sh restart agent-<name>`.

**When a hospital leaves.** Disable its client in Keycloak, and remove its key as `rotated` (below). Do not delete the hospital: a hospital with federated tasks cannot be deleted, because its tasks are the record of what left it.

## Register a node key

Who: the orchestrator's operator.

1. Get the owner (the hospital's NIF, or `aggregator`), the public JWK and the fingerprint from the node's operator.
2. Make sure that the fingerprint is the one the owner published.
3. Register the key:

   ```sh
   curl -s -X POST https://<submission>/api/FederatedKeys/Register \
     -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' \
     -d '{"owner":"<NIF or aggregator>","jwk":"<the JWK, as a JSON string>","fingerprint":"SHA256:..."}'
   ```

   You can add `"expires_at"` to set an earlier expiry than the default (365 days), for example when the hospital's agreement ends earlier.
4. Read the answer. `kid` is the key's name, `<owner>:<n>`. Give it to the node's operator: it is the node's `KeyId`.
5. If the answer has `"keycloak_cache_cleared": false`, clear Keycloak's key cache: in the admin console, realm `Orchestrator`, Realm settings > Keys, "Clear keys cache". Or call `POST /admin/realms/Orchestrator/clear-keys-cache`.

A refused request gets 400 `invalid_key`. The message says why: the owner is not a registered hospital or `aggregator`, the JWK is not an EC P-256 public key, the fingerprint does not match, the key was registered before (a key is never registered twice, even after removal), or `expires_at` is not in the future.

## Rotate a node key

Who: the node's operator and the orchestrator's operator. The node keeps logging in during the rotation.

1. The node's operator makes a new EC P-256 key pair, and sends the new public JWK and fingerprint.
2. The orchestrator's operator registers it ("Register a node key"). The answer gives the new `kid`, for example `<NIF>:2`.
3. The node's operator points the node at the new key: `SubmissionKeyCloakSettings__PrivateKeyPath` and `SubmissionKeyCloakSettings__KeyId`. Then restart the Agent.
4. The node's operator makes sure that the node logs in and polls.
5. The orchestrator's operator removes the old key as `rotated`:

   ```sh
   curl -s -X POST https://<submission>/api/FederatedKeys/Remove \
     -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' \
     -d '{"kid":"<NIF>:1","reason":"rotated"}'
   ```

6. If the answer has `"keycloak_cache_cleared": false`, clear Keycloak's key cache.

Results that the old key signed while it was current stay valid.

> **Limit: the single-server deployment cannot rotate a node key.** It names every node's key `<owner>:1` (`deploy/single-server/fed/compose.py`). Its `node-keys` service stops when the registry has a different key for an owner. So a node on the single server keeps its first key until the key expires, 365 days after registration.

## Revoke a node key

Who: the orchestrator's operator, the same day that the node's operator reports that the private key can be in the hands of someone else.

1. Remove the key as `compromised`:

   ```sh
   curl -s -X POST https://<submission>/api/FederatedKeys/Remove \
     -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' \
     -d '{"kid":"<owner>:<n>","reason":"compromised"}'
   ```

2. If the answer has `"keycloak_cache_cleared": false`, clear Keycloak's key cache until it succeeds. Until then, Keycloak can still accept the key.
3. Register the node's new key, and give the node its new `KeyId`.
4. Read `GetStudyAudit` for the studies that the key signed. Each release shows `key_removal_reason` `compromised`.

What happens:

- The key stops logging in. Tokens issued before the removal stay valid until they expire (5 minutes by default).
- Submission refuses new releases signed with the key.
- Results that the key signed and that are not pooled yet are never pooled: their version fails with `invalid_signature`.
- Results that were already pooled stay as they are. The audit shows the removal, so a reader can judge them.

## React to the expiry warning

Each key expires `KeyValidityDays` (365) after registration. From `KeyWarnDays` (30) before, two things show it:

- `GET /api/FederatedKeys/List` shows the key with `"expiring": true`.
- Submission's log has a warning once a day: `Federated keys: <kid> expires at <time>; register <owner>'s new key and move its node to it before then`.

Who: the orchestrator's operator.

1. Tell the node's operator which key expires, and when.
2. Do "Rotate a node key" before the expiry date.

If you do nothing, at the expiry date Keycloak stops accepting the key, and Submission refuses releases signed with it (`invalid_signature`). Then the sweep removes the key as `expired`. The node cannot log in until a new key is registered. Results that the key signed before the expiry stay valid.

On the single server, rotation is not possible (see the limit above). Plan a new installation before the first keys expire.

## Rotate the task-signing key

Who: the orchestrator's operator, with every hospital.

Submission signs each new task with the latest version of the key. A hospital trusts only the versions in its own settings. Between the rotation and the moment a hospital trusts the new version, that hospital refuses new tasks with `invalid_signature`. So agree a time with the hospitals, and ask DAAMS not to submit studies during the change.

1. Rotate the key in Vault (as a Vault administrator):

   ```sh
   vault write -f <mount>/keys/task-signing/rotate
   ```

2. Read the public key of the new version: `vault read <mount>/keys/task-signing`. The new version has the next number.
3. Send each hospital the new PEM and its ID, `task-signing:<version>`.
4. Each hospital adds the new key and keeps the old one, then restarts its Agent. The Agent reads the trusted keys only when it starts.
5. Make sure that each Agent's log lists both key IDs: `Federated tasks: trusted signing keys task-signing:1, task-signing:2`.
6. When every task that the old version signed has ended, each hospital removes the old key and restarts its Agent. A task's signature expires at its study's deadline (7 days after submission by default).

**Single server, `local` mode.** Vault and the hospitals are on one server, so the gap is short.

1. Get Vault's root token from your secret store.
2. Rotate the key. Give the token on standard input, then press Ctrl-D:

   ```sh
   fed.sh exec vault sh -c 'VAULT_TOKEN=$(cat) vault write -address=http://127.0.0.1:8200 -f federated-transit/keys/task-signing/rotate'
   ```

3. Run `deploy/single-server/setup-signing.sh` and give the root token. It writes the public key of every version for the Agents, and restarts Submission and the Agents.

**Single server, `external` mode.** The orchestrator's operator sends the new version's PEM and ID.

1. List both versions in `/opt/federated/site.env`, in the same order, separated by commas. For example `TASK_SIGNING_KEY_ID=task-signing:1,task-signing:2` and `TASK_SIGNING_KEY_FILE=/opt/federated/task-signing-1.pem,/opt/federated/task-signing-2.pem`.
2. Run `install.sh`.
3. Restart the Agents: `fed.sh restart $(fed.sh config --services | grep '^agent-')`.
4. Remove the old version the same way when its tasks have ended.

## Give or remove the auditor role

Who: a Keycloak administrator of the `Orchestrator` realm, on request, for a named person. The person who grants the role must not be the person who gets it.

The role `orchestrator-auditor` reads every study's audit trail, the key registry and the study views. It never reads a result file, and it changes nothing.

Once per realm, set the events:

1. In Keycloak's admin console, realm `Orchestrator`, open Realm settings > Events.
2. Under User events settings, make sure that Save events is on.
3. Under Admin events settings, make sure that Save events and Include representation are on.
4. Set the expiration of both to at least one year (`AuditRetentionDays`). The shipped realm sets no expiry.

To give the role:

1. Open Users > Add user. Create a user for the named person. Never share a user.
2. Set a password.
3. Open Role mapping > Assign role, and assign `orchestrator-auditor`. Give no other role.

To remove the role, delete the user or remove the role on the same day the person leaves the role. The admin events record the change.

## Cancel or halt a study

A study version stops in one of these ways. Each gives the outcome `canceled` with its own reason.

| Who | How | Outcome reason |
|---|---|---|
| The researcher | Lake Admin sends a TES cancel, `POST /v1/tasks/{id}:cancel`, with DAAMS's client | `canceled_by_researcher` |
| DAAMS's administrator | Lake Admin sends `POST /api/FederatedTask/Halt` with the administrator's name and reason | `halted_by_administrator` |
| Lake Admin, when the permit is revoked | `POST /api/FederatedTask/Halt` with `{"type": "permit_revoked"}` | `permit_revoked` |
| The orchestrator's operator | `POST /api/FederatedTask/Cancel?id=<versionId>` | `canceled_by_orchestrator` |

Who: the orchestrator's operator, when a study must stop and DAAMS cannot stop it.

1. Find the version ID. List the study's versions: `GET /v1/tasks?tag_key=fed.study_id&tag_value=<studyId>&view=BASIC`. The first is the current one.
2. Cancel the version:

   ```sh
   curl -s -X POST "https://<submission>/api/FederatedTask/Cancel?id=<versionId>" -H "Authorization: Bearer $TOKEN"
   ```

   To record a name and a reason, halt it instead:

   ```sh
   curl -s -X POST "https://<submission>/api/FederatedTask/Halt?id=<versionId>" \
     -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' \
     -d '{"type":"administrator","administrator":"<name>","reason":"<reason>"}'
   ```

3. Read the answer. The version has the outcome `canceled`. Its `state` is `canceling` until every hospital confirms its clean-up, then `ended`.

What happens:

- A hospital part that no hospital picked up becomes `canceled` at once.
- A part that runs or waits for review becomes `canceling`. The hospital's Agent stops the run, withdraws the review, deletes the result and confirms.
- A version that is `ready_for_aggregation` stops too. Nothing is pooled.
- A version already `canceled` answers 200, unchanged.
- A version that is `incomplete`, `result_ready` or `failed` answers 409 `task_already_finished`.
- A `canceling` version does not block a new version of the study.

## Retry a failed aggregation

Who: the orchestrator's operator.

A retry is possible only for a failure that is not in the researcher's code: `aggregation_timeout`, `run_failed`, `internal_error` and `result_unreadable`. The stored code and results are the same, so a retry can only give what the first run would give.

1. Read the version: `GET /api/FederatedTask/GetStudyVersion?id=<versionId>`. Note `aggregation_error_code`.
2. Find the cause in the aggregator's log. See [Help and Troubleshooting](/en/federated-spe/help#aggregation-failed).
3. Correct the cause. For example, start the aggregator, or correct the path or passphrase of its Crypt4GH key.
4. Retry:

   ```sh
   curl -s -X POST "https://<submission>/api/FederatedAggregation/RetryAggregation?id=<versionId>" -H "Authorization: Bearer $TOKEN"
   ```

5. Make sure that the version is `ready_for_aggregation` again, then `result_ready` after the aggregator's next poll.

A retry answers 409 `task_already_finished` for any other failure code, and for a version whose data permit has ended. For those, the researcher submits a new version. The audit records each retry (`aggregation_retried`), with who retried and after which failure.

## Read a study's audit

Who: an auditor (`orchestrator-auditor`) or an operator.

1. List the versions: `GET /v1/tasks?view=BASIC`. Filter with `tag_key=fed.study_id&tag_value=<studyId>` or `tag_key=fed.permit_id&tag_value=<permitId>`. Follow `next_page_token` for more pages.
2. Read each version's trail: `GET /api/FederatedTask/GetStudyAudit?id=<versionId>`. The `trail` list has every step in time order, with its actor: the submission, each hospital's phases (with a rejection's reason), the orchestrator's decisions, the pooling, each hospital's clean-up and every read of a result.
3. Read the key registry: `GET /api/FederatedKeys/List`. Make sure that each key's fingerprint is the one its hospital published.
4. Read the other logs for the same period:
   - Keycloak's events, realm `Orchestrator`: who logged in, refused logins with their reason, and changes to roles, users and clients.
   - Vault's audit device: every signature.
   - The access logs of PostgreSQL and of the results bucket, for anyone but Submission.
5. If you need a hospital's records, ask that hospital's custodian. The review record is `federated-outputs/<taskId>.review.json` and the clean-up record is `federated-outputs/<taskId>.cleanup.json` in the hospital's bucket.

The full audit procedure is in `docs/orchestrator-access.md`, section 5, and on [Audit and Data Protection](/en/federated-spe/audit-and-data-protection).

## Update to a new version

Who: each party, for its own part. Read the release notes first: some migrations change data.

1. Back up the databases and the buckets ("Backup and recovery", below).
2. Build the images from the release commit.
3. Deploy Submission before the Agents, or together with them.
4. Start each service. Submission, the Agent and the Egress API each run their database migrations when they start.
5. Do the checks on [Installation](/en/federated-spe/installation) for each part.

If the release changes the runner image, the new digest must be approved everywhere:

1. Each hospital and the aggregator add the new digest to `FederatedTaskSettings__ApprovedImages`, and keep the old one.
2. The orchestrator adds the new digest to `FederatedTaskSettings__ApprovedRunnerImages`.
3. DAAMS sends the new image in new studies.
4. When no open study uses the old image, remove it from every list.

A task whose image a hospital does not approve is refused there with `image_not_approved`.

**Single server.**

1. Copy the code to the server at the new commit (`RUNBOOK.md`, "Copy the code to the server").
2. On the server, run `install.sh`. It builds what changed, and keeps the volumes, the secrets and Vault.
3. Make sure that `/opt/federated/DEPLOYED_COMMIT` shows the new commit.

## Restart after a reboot

Who: the operator of each server.

Vault starts sealed after every restart. Until it is unsealed, Submission refuses every study with 503 `signing_unavailable`.

1. If your Vault does not unseal itself, unseal it with the number of unseal keys it needs.
2. Make sure that every service runs.
3. Make sure that each Agent's log shows its trusted keys and its polls.

**Single server.**

1. Run `deploy/single-server/unseal.sh` and give two of the three unseal keys. The output must show `Sealed false`.
2. Run `fed.sh ps`. Every service except the one-shot seeds must be `Up`, Caddy included.
3. If Caddy is not up, Tailscale was not up when Docker started it. Run `fed.sh up -d caddy`.

## Backup and recovery

This section lists every piece of state, where it is, what is lost without it, and how to back it up and restore it. Some state cannot be made again: a lost private key is lost for good, and so is what only that key can read.

> **The single-server deployment has no backup.** PostgreSQL, RustFS, Vault and every key are Docker volumes on the server's disk. Nothing copies them elsewhere (`deploy/single-server/RUNBOOK.md`, "Limits"). The repository has no backup script. Each deployment must add its own.

### What exists and where

The volume names are those of the single server. Docker Compose adds the prefix `federated_`, for example `federated_pg-orchestrator`.

| State | Where (single server) | What it holds |
|---|---|---|
| Orchestrator PostgreSQL | Volume `pg-orchestrator`, databases `Orchestrator`, `keycloak`, `Aggregator`, `Aggregator_Credentials` | `Orchestrator`: every study version, each hospital's part and phase history, the audit log, the registered hospitals and the key registry. `keycloak`: the Keycloak realms, users and events. `Aggregator*`: the aggregator's job database. |
| Results bucket | Volume `rustfs-orchestrator`, bucket `federated-results` | Each hospital's released result, encrypted to the aggregator (`<treId>/<taskId>/<sha256>.c4gh`). Each pooled result in clear JSON (`studies/<versionId>/<sha256>.json`). |
| Vault | Volume `vault-data` | The Transit key `task-signing` (every version) and the AppRole. Vault encrypts it: it is useless without the unseal keys. |
| Vault unseal keys and root token | Not on the server. Shown once by `init-vault.sh`. | Two of the three unseal keys open Vault. The root token administers it. |
| Submission's Vault login | Volume `signing-orchestrator` | The AppRole role ID and secret ID |
| Trusted task-signing keys | Volume `signing-public` (`local`), or `/opt/federated/run/trusted-keys.json` from `TASK_SIGNING_KEY_FILE` (`external`) | The public keys that the Agents trust. Public. |
| Aggregator's Crypt4GH private key | Volume `aggregator-key` (`aggregator.sec`) | Decrypts every hospital's released result |
| Aggregator's Crypt4GH passphrase | `AGGREGATOR_C4GH_PASSPHRASE` in `secrets.env` | Opens the private key |
| Aggregator's public key | Volume `aggregator-public` (`aggregator.pub`) | What each hospital encrypts to. Public. |
| Each node's private key | Volumes `node-key-<hospital>` and `node-key-aggregator` (`node.pem`, not encrypted) | The node's login, and the hospital's signature on each release |
| Each hospital's PostgreSQL | Volume `pg-<hospital>`, databases `TRE`, `TRE_Credentials`, `DataEgress` | `DataEgress`: each review request, the decision, the reviewer, the reason, the result's SHA-256, and the result and code until `KeepResultDays` (30 by default, configurable) after the decision. The stored `egress-app` login, encrypted. `TRE`: the Agent's job database. |
| Each hospital's bucket | Volume `rustfs-<hospital>` | `federated-datasets`: the extracts. `federated-outputs`: each result, its review record (`.review.json`), the markers `.registered` and `.withdrawn`, the scan record (`.scan.json`) and the clean-up record (`.cleanup.json`). |
| Secrets file | `/opt/federated/secrets/secrets.env` (mode 600) | Every generated secret: database and bucket passwords, client secrets, user passwords, the encryption keys of the Agents and the Egress APIs, the aggregator's passphrase, DAAMS's API key, the registry robot account |
| Site file | `/opt/federated/site.env` | Hostnames, mode, runner image. No secrets. |
| Rendered files | `/opt/federated/run/` | Compose file, Caddyfile, realms. `install.sh` writes them again from the site file and the secrets. |
| Certificates | `/opt/federated/caddy/` | Caddy's Let's Encrypt certificates. Caddy gets new ones if they are lost. |
| Vault's audit log | The `vault` container's output | Every signature. It is lost when the container is removed, unless you send it elsewhere. |

In a production deployment, each item is wherever that party put it. The list of items is the same.

### What is lost if each part is lost

| Lost | Effect | Can you recover without a backup? |
|---|---|---|
| Orchestrator `Orchestrator` database | Every study, the audit trail and the key registry are gone. Results in the bucket have no row that points to them. Hospitals cannot log in, because Keycloak reads their keys from the registry. | No. Register the hospitals and their keys again. Studies and the audit trail are lost. |
| Keycloak database | The realm, its users and its login events are gone. | Partly. A realm import makes the clients and roles again (on the single server, from `/opt/federated/run/realms/` with the secrets in `secrets.env`). Users added by hand (operators, auditors, extra reviewers), password changes, event settings and the login history are lost. |
| Results bucket | Released results that are not pooled yet are gone: their versions fail. Pooled results are gone: `GetStudyResult` answers 404 `result_not_found`. | No. Studies must be submitted again. |
| Vault data, or the unseal keys | Submission cannot sign: every study is refused with `signing_unavailable`. Tasks already signed keep their signatures. | Only with a new key. A new Vault numbers its key `task-signing:1` again. Each hospital must replace the old public key with the new one. Unfinished tasks signed by the old key are then refused with `invalid_signature`. |
| Aggregator's Crypt4GH private key, or its passphrase | Every hospital result encrypted to it is unreadable for good. Versions not pooled yet cannot be pooled: with a wrong key or passphrase they fail with `result_unreadable`; with no key file they wait, then fail with `aggregation_timeout`. Pooled results are not affected. | No. Make a new key pair, send the new public key to every hospital, and submit the studies again. |
| A node's private key | The node cannot log in, and the hospital cannot sign releases. Results it released before stay valid. | Yes: register a new key and remove the old one as `rotated`. Not on the single server (see "Rotate a node key"). |
| A hospital's `DataEgress` database | Pending reviews and their history in the app are gone. The Agent does not register a review again while its marker `<taskId>.registered` exists. Those parts wait until the study's deadline. | Partly. The decisions already made are also in the hospital's review records. Open studies end at their deadline. |
| A hospital's bucket | The datasets are gone, so new tasks fail `dataset_not_found`. The review and clean-up records, the hospital's evidence of what left, are gone. | Partly. The hospital uploads the extracts again. The evidence is lost. |
| `secrets.env` | Every service loses its passwords and keys. The aggregator's passphrase is in this file: without it, the aggregator key is unusable. | No for the passphrase. Other secrets can be reset one by one, with much work. |
| The `EncryptionSettings` key of an Egress API | The stored `egress-app` login cannot be read, so decisions do not reach the Agent. | Yes: store the login again with `TreCredentials/UpdateCredentials`. On the single server, `fed.sh up -d seed-egress-creds-<hospital>` does it. |

### What to back up, and how often

| Item | When | Notes |
|---|---|---|
| Orchestrator PostgreSQL (all databases) | Every day, and before each update | It holds the audit trail. Keep the backups at least as long as `AuditRetentionDays` (one year), with the same access rules as the live data. |
| Results bucket | Every day, right after the database | Back up the database first, then the bucket. A bucket copy that is newer than the database only adds files that nothing points to. A bucket copy that is older loses results that the database names. |
| Vault data | After initialisation and after each key rotation | Useless without the unseal keys. |
| Vault unseal keys and root token | Once, at initialisation | Keep them offline, apart from the Vault data. Never on the server. |
| Aggregator's Crypt4GH private key | Once, when it is made | Keep it apart from the passphrase. Whoever holds both can read every hospital's result. |
| Aggregator's passphrase | Once, when it is made | In a secure secret store, apart from the key. |
| Each node's private key | Once, when it is made, and after each rotation | It is not encrypted. Only the node's own operator keeps a copy. A copy anywhere else is a reason to revoke the key. |
| Each hospital's PostgreSQL | Every day | Pending reviews and the review history |
| Each hospital's `federated-outputs` bucket | Every day | The hospital's evidence. Keep it at least as long as the audit retention (one year by default; node contract, obligation 15). |
| Each hospital's `federated-datasets` bucket | When an extract changes, or keep the hospital's own source | The hospital can upload the extracts again from its source. |
| `secrets.env` and `site.env` | After each `install.sh` that adds a secret, for example a new hospital | In a secure secret store. |
| Keycloak realm export | After each change to users, roles or clients | The database backup already has it. An export is easier to read and to import. |
| Vault's audit log, Keycloak events | Send them continuously to a log store that the operators cannot change | `docs/orchestrator-access.md`, section 4 |

Example commands for the single server. They are not scripts of the repository. Store the output on encrypted storage that only the operators reach.

```sh
# PostgreSQL: a logical dump of every database (run for postgres-orchestrator and each postgres-<hospital>)
fed.sh exec -T postgres-orchestrator pg_dumpall -U postgres > orchestrator-$(date +%F).sql

# A Docker volume (stop the service that writes it first, for example fed.sh stop vault)
docker run --rm -v federated_vault-data:/v:ro -v "$PWD":/backup alpine:3.20 \
  tar -czf /backup/vault-data-$(date +%F).tar.gz -C /v .
```

### How to restore

Restore in this order. On the single server, stop the services first (`fed.sh down`). Keep the volumes.

1. Put back `/opt/federated/site.env` and `/opt/federated/secrets/secrets.env`.
2. Restore the orchestrator's PostgreSQL. With an empty volume, start only `postgres-orchestrator`, then load the dump: `fed.sh exec -T postgres-orchestrator psql -U postgres < orchestrator-<date>.sql`.
3. Restore the results bucket, from a copy taken after the database copy.
4. Restore the Vault data volume. Start Vault and unseal it with the unseal keys (`unseal.sh`).
5. Restore the key volumes: `aggregator-key`, `aggregator-public`, each `node-key-<owner>`, `signing-orchestrator` and `signing-public`.
6. Restore each hospital's PostgreSQL and bucket.
7. Start everything: run `install.sh` on the single server. It keeps what exists.
8. Do the checks on [Installation](/en/federated-spe/installation).

After a restore from an older copy:

- Studies that changed after the copy show an older state. Read `GetStudyAudit` for each open version, and cancel a version that does not move.
- A hospital refuses a task whose signature expired (its study's deadline plus 5 minutes), so an old task in a restored database cannot run again after its deadline.
- If the `node-keys` service stops with "the registry's keys don't match the key in its volume", a key volume and the registry do not agree. Restore the matching copy of both.
- If only a hospital's `DataEgress` database was lost, the hospital can delete the marker `federated-outputs/<taskId>.registered` of a part that waits for review. The Agent then registers that review again at its next poll.

## Key files

| Component | Repository path |
|---|---|
| Key registry routes | `Submission/Submission.Api/Controllers/FederatedKeysController.cs` |
| Cancel, Halt, audit routes | `Submission/Submission.Api/Controllers/FederatedTaskController.cs` |
| Retry and pooling routes | `Submission/Submission.Api/Controllers/FederatedAggregationController.cs` |
| Key expiry and the sweep | `Submission/Submission.Api/Services/FederatedKeyExpiry.cs`, `Submission/Submission.Api/Services/FederatedStudySweep.cs` |
| Vault signing | `Submission/Submission.Api/Services/TaskSigning/VaultTransitSigner.cs` |
| Single-server scripts | `deploy/single-server/install.sh`, `init-vault.sh`, `unseal.sh`, `setup-signing.sh`, `node_keys.py` |
| Single-server volumes and secrets | `deploy/single-server/fed/compose.py`, `deploy/single-server/fed/secret_names.py` |
| Access and logs | `docs/orchestrator-access.md` |

## Related Documentation

- [Federated SPE](/en/federated-spe)
- [Installation](/en/federated-spe/installation)
- [Help and Troubleshooting](/en/federated-spe/help)
- [API Reference](/en/federated-spe/api-reference)
- [Audit and Data Protection](/en/federated-spe/audit-and-data-protection)
- [Hospitals: Joining the Federated SPE](/en/federated-spe/hospitals)
- [Lake Admin Integration](/en/federated-spe/lake-admin-integration)
