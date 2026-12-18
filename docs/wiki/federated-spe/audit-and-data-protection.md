---
title: Audit and Data Protection
description: What the Federated SPE records and for how long, how to audit a study, and how data moves between the parties, for auditors and data protection officers.
published: true
date: 2026-12-16T00:00:00.000Z
tags: federated-spe
editor: markdown
dateCreated: 2026-12-16T00:00:00.000Z
---

# Audit and Data Protection

This page is for two groups of readers:

- **Auditors**, who check how a study was run and who did each step (Part 1).
- **SPMS's data protection officer (DPO)** and **the hospitals' data protection officers** (Part 2).

This page describes what the system does, what it records and what data moves where. It does not decide the legal roles of the parties or the lawful basis of any processing. Those decisions belong to the DPO of each party and to SPMS's legal team. The section [Questions for the DPO](#questions-for-the-dpo) lists them.

The page describes the system as built in the current delivery (a proof of concept, validated on synthetic data only). Where a deployment must decide something, the page says so.

---

# Part 1: Audit

## What is recorded, and where

The audit evidence of a study is in several places. No single party holds all of it. The orchestrator holds the study's trail. Each hospital holds its own review and clean-up records. Keycloak and Vault hold the login and signing records.

| Record | What it holds | Where | Kept by |
|---|---|---|---|
| Study audit trail | Every step of each study version, with its author and time | Orchestrator: PostgreSQL (`AuditLogs` table and the phase changes), read through `GetStudyAudit` | Orchestrator's operator |
| Key registry history | Each node key: fingerprint, who registered it and when, expiry, who removed it, when and why | Orchestrator: PostgreSQL, read through `GET /api/FederatedKeys/List` | Orchestrator's operator |
| Keycloak events | Logins, refused logins with the reason, tokens issued, and changes to roles, users and clients | Orchestrator's Keycloak, realm `Orchestrator` | Orchestrator's operator |
| Vault audit log | Every request to Vault, including each task signature | Orchestrator's Vault (audit device) | Orchestrator's operator |
| Review record | The reviewer's decision on one result: reviewer, times, decision, reason, SHA-256 of the result reviewed | Each hospital: `federated-outputs/<taskId>.review.json` in the TRE bucket | The hospital |
| Review history in the Egress app | The review request, decision, reason and SHA-256 | Each hospital: the Egress app's database | The hospital |
| Clean-up record | Each deletion or kept item, with its SHA-256 and time | Each hospital: `federated-outputs/<taskId>.cleanup.json`; a copy is reported to the orchestrator | The hospital (and the orchestrator for the reported copy) |
| Released result | The result that left the hospital, as approved | Each hospital: `federated-outputs/<taskId>.json`, tagged with `released-key` and `released-sha256` | The hospital |
| HDAB review of the pooled result | The HDAB reviewer's decision | Lake Admin (DAAMS) | SPMS (outside the Federated SPE) |

### The study audit trail

The orchestrator writes an audit entry in the same database save as each change. So a change is never saved without its entry.

Each entry has:

- the type of event;
- the actor (see the table below);
- the user from the login token, and the caller's IP address;
- the study, the version number and the version ID;
- for a stop: the reason, the name of who stopped it and their reason.

Audit entry types:

| Entry | When it is written |
|---|---|
| `study_submitted` | DAAMS submits a study version. Holds the data permit (`permit_id`) and the researcher (`requested_by`). |
| `study_canceled` | The version is cancelled (by the researcher through Lake Admin, or by an orchestrator admin). |
| `study_halted` | DAAMS's administrator halts the version (with their name and reason), or Lake Admin halts it because its permit was revoked. |
| `outcome_decided` | The orchestrator decides the version's outcome (ready, incomplete, cancelled at the permit's end, and so on). |
| `aggregation_started` | The aggregator starts to pool the results. |
| `pooled_result_stored` | The aggregator's pooled result is stored, with its SHA-256. |
| `aggregation_retried` | An orchestrator admin retries a failed aggregation. Holds the failure it followed. |
| `cleanup_reported` | A hospital reports its clean-up, with the items. |
| `result_read` | The pooled result is served (`GetStudyResult`), with its SHA-256. |
| `hospital_result_read` | One hospital's encrypted result file is served (`GetTaskResult`), with its SHA-256. |
| `release_refused` | A hospital's release is refused because its signature does not verify. |
| `key_registered` | An operator registers a node key. |
| `key_removed` | An operator removes a key (`rotated` or `compromised`), or the orchestrator removes it on its expiry date (`expired`). |

A read of a result is recorded before the file is served. If the entry cannot be saved, the file is not served.

Each hospital's phase changes (`queued`, `running`, `waiting_for_output_approval`, `released`, `rejected_*`, `failed`, `canceling`, `canceled`) are also kept, each with its time and its actor.

Actors:

| Actor kind | Name | For |
|---|---|---|
| `user` | The token's username | A call by a person or by DAAMS's client: submit, cancel, halt, retry, each read of a result |
| `hospital` | The hospital's TRE name | The phases a hospital reports, and its clean-up report |
| `orchestrator` | `orchestrator` | Decisions the orchestrator makes on its own: the outcome, the deadline, the aggregation timeout, the permit's end, a key's expiry |
| `aggregator` | The aggregator's username | The aggregation starting, failing, and the pooled result stored |

What the trail does **not** record:

- Reads of the trail itself and of the study views (`GetStudyAudit`, `GetStudy`, `GetStudyVersion`, `GetTask`, TES `GET`). Only Keycloak's login events show who logged in.
- TRE and user management. Keycloak's admin events record changes to users, roles and clients.
- The names of hospital reviewers. They stay at the hospital, in the review record. The orchestrator records the decision and its time.
- The SHA-256 of a hospital's plaintext result, or of its ACRO evidence. A small result could be guessed from its hash. The trail shows only the hash of the encrypted file (`result_ciphertext_sha256`).

### The per-study view: GetStudyAudit

`GET /api/FederatedTask/GetStudyAudit?id=<versionId>` returns one study version's full trail. It shows:

- who submitted the version and when, the permit, the researcher, the code's SHA-256 and the deadline;
- the outcome, its reason, and the pooled result's SHA-256;
- for each hospital: its phases with times and actors, whether it **contributed** to the result and, if not, why (`not_contributed_reason`), the SHA-256 of its encrypted result, its release signature, the key that signed it and that key's fingerprint, and its clean-up list;
- `trail`: every audit entry and every phase change of the version, in time order.

The full field list is in `docs/federated-tasks.md`, section "Audit trail".

### Keycloak events

Keycloak records, in realm `Orchestrator`:

- each node's login with its key: event `CLIENT_LOGIN`, with the client and `client_auth_method` `client-jwt`;
- each refused login: event `CLIENT_LOGIN_ERROR`, with the client, the assertion's id and the reason (Keycloak does not record the key's `kid`) (for example `invalid_client_credentials` for a key that does not verify);
- logins of people (operators, auditors) and DAAMS's client;
- admin events: every change to roles, users and clients.

Keycloak does not record each API call a token is used for.

Read the events in the admin console (realm `Orchestrator`, **Events**) or with `GET /admin/realms/Orchestrator/events`.

### Vault's audit log

Vault signs each hospital's task with the key `task-signing`. The key never leaves Vault. Vault's audit device records every request, including each signature. Compare the number of signatures with the number of tasks the orchestrator sent: a large difference, or signatures at unusual hours, can show a misuse of the signing key.

The development stack turns on Vault's audit log (`dev/federated/vault/setup.py`). The single-server installation (`deploy/single-server`) does not turn on an audit device. On that installation, and on any production Vault, turn one on and ship its output to the log store.

### Hospital records

Each hospital keeps, in its TRE bucket, next to each result:

- `federated-outputs/<taskId>.review.json`: the review record. It holds the reviewer (`agent`), the registration time (`startTime`), the decision time (`endTime`), the decision (`actionStatus`), the reason (`description`) and the SHA-256 of the result the reviewer saw (`object.sha256`). Only a result with this hash can be released.
- `federated-outputs/<taskId>.cleanup.json`: the clean-up record. Each item is `dataset_copy` or `result`, with the action (`deleted`, `kept` or `failed`), its SHA-256 and its time.
- `federated-outputs/<taskId>.json`: a released result, kept as the hospital's record of what left. Its metadata `released-key` ends in the hash of the encrypted file the orchestrator stored.
- `federated-outputs/<taskId>.withdrawn`: a marker, when a review was withdrawn (for example after a cancel).

Data custodians read these files with the policy `federated-outputs-read`. Dataset uploaders cannot.

The node contract (obligation 15) requires each hospital to keep, for at least the orchestrator's audit retention, a record of each task: the task ID, the code's SHA-256, the dataset's SHA-256, the scan rules version, the phase times, the reviewer's decision, the result's SHA-256 and the deletion of staged data.

## Who can read the audit records

| Role | Held by | Can read | Cannot |
|---|---|---|---|
| `orchestrator-auditor` | Named auditors, not operators | Every study's trail (`GetStudyAudit`), the study views, the key registry with its history, the TES study list | Read any result file; submit, cancel, halt, retry; manage TREs or users. It changes nothing. |
| `orchestrator-admin` | Named operators | Everything the auditor reads, plus every pooled result and each hospital's result file (encrypted: only the aggregator can read it) | Change a hospital's phase; sign a release as a hospital |
| Hospital data custodian | Named staff at each hospital | That hospital's review, clean-up and released-result files | Anything at another hospital or the orchestrator |

Researchers and DAAMS never read the audit trail. DAAMS reads the study's status and the pooled result only.

The auditor has no access to any hospital. To check a hospital's records, the auditor asks that hospital's custodian.

To give someone the auditor role, see the [Operations Guide](/en/federated-spe/operations). Give auditors `orchestrator-auditor` only, never `orchestrator-admin`: the admin role can read every pooled result.

## Retention

### What the code enforces

| Item | Setting | Default | Rule |
|---|---|---|---|
| Audit entries and the hospitals' phase changes | `FederatedTaskSettings:AuditRetentionDays` (Submission) | 365 | A minimum. Submission refuses to start with a value below 365. Nothing in the code deletes these entries, before or after this time. |
| Result and code in the Egress app | `FederatedReviewSettings:KeepResultDays` (Egress API) | 30 | After the decision reached the node (or the node refused it for good), the Egress app clears the result's content and the researcher's code after this many days. A review the node withdrew is cleared at the next run. The request, the decision, the reason and the SHA-256 stay. The job runs at startup and every hour. |
| Node keys | `FederatedTaskSettings:KeyValidityDays` | 365 | A key expires after this time. It is removed as `expired`, never deleted. |

### What each deployment must set

These are requirements in `docs/orchestrator-access.md`. The code does not enforce them.

- Keep **Keycloak's events** at least as long as `AuditRetentionDays`. The shipped realm definition turns events on but sets no expiry. Set the expiration in the admin console (**Realm settings > Events**), for user events and admin events.
- Keep **Vault's audit log**, PostgreSQL logs, the result bucket's access log and the platform's access logs at least as long as `AuditRetentionDays`.
- Ship the logs to storage that the operators cannot change.
- Keep **backups** of PostgreSQL and the result bucket at least as long as the retention minimum, with the same access rules as the live data.

The specification sets one year as the minimum. A longer period (the specification mentions 10 years for evidence) is to be fixed in the participation agreements, with an append-only evidence store. That store is not part of this delivery.

### What is deleted, and when

| Item | Where | Deleted when |
|---|---|---|
| Staged copy of the dataset (the run's container) | Hospital node | When the run ends: on success, right after the result is saved, often days before the review. Always deleted, whatever the outcome. Recorded with its SHA-256. |
| Run output streams (stdout, stderr) | Hospital node | Never kept. |
| Result that never left (rejected, failed, cancelled) | Hospital TRE bucket | When the hospital's part ends, after its final report is accepted. The review record keeps its SHA-256. |
| Released result | Hospital TRE bucket | Not deleted by the system. The hospital keeps it as its record of what left. |
| Result content and code in the Egress app | Hospital Egress database | After `KeepResultDays` (default 30), as above. |
| Encrypted result file of a cancelled task | Orchestrator result bucket | When the hospital confirms the cancel. |
| Decrypted results | Aggregator | Held in memory only. The run's files are removed once the aggregator's report is accepted. |

## How to audit one study

Use an account with the role `orchestrator-auditor`.

1. **Find the study's versions.** Call `GET /v1/tasks?tag_key=fed.study_id&tag_value=<studyId>&view=BASIC`. The list is newest first. To audit every study under a permit, use `tag_key=fed.permit_id&tag_value=<permitId>` instead.
2. **Read the trail of each version.** Call `GET /api/FederatedTask/GetStudyAudit?id=<versionId>`.
3. **Check the submission.** `submitted_by` must be DAAMS's client. `permit_id` and `requested_by` must match the data permit in Lake Admin. Note `code_sha256`.
4. **Check each hospital.** For each entry in `hospitals`:
   - The phases go forward in time, each with an actor.
   - `contributed` is `true` only for hospitals with phase `released`. If it is `false`, `not_contributed_reason` gives the reason.
   - A rejection at review has `error_code` `rejected_by_reviewer` and the reviewer's reason in `error_message`.
   - `cleanup` lists `dataset_copy` as `deleted`. A released result is `kept`; any other result is `deleted`. A `failed` item must later become `deleted`.
5. **Check the outcome and the pooling.** `outcome` and `outcome_reason` must agree with the hospitals' phases. A study with several hospitals needs at least 2 released results. A `pooled_result_stored` entry must have the same SHA-256 as `result_sha256`.
6. **Check who read results.** Each `result_read` and `hospital_result_read` entry names the reader and the time. DAAMS's client is the expected reader of the pooled result. Any other reader needs a reason.
7. **Check stops.** A `study_halted` entry must have the administrator's name and reason, or `permit_revoked`.
8. **Check the keys.** Call `GET /api/FederatedKeys/List`. For each release, the key in `signature_kid` must have the fingerprint that the hospital published in its participation agreement. Each registration and removal names an operator. A key removed as `compromised` marks the results it signed before that time for review.
9. **Check each hospital's own records.** Ask the hospital's custodian for `<taskId>.review.json` and `<taskId>.cleanup.json`. The review decision and time must match the trail's phase. The clean-up items must match the trail's `cleanup`. For a released result, the file's `released-key` must end in `<result_ciphertext_sha256>.c4gh` from the trail.
10. **Check the logs for the same period.** In Keycloak: the nodes' logins and refused logins, and any change to roles or clients. In Vault: the number of signatures against the number of tasks sent (one per hospital per version). In the database, bucket and platform logs: any access outside Submission's own account.
11. **Check the HDAB review in Lake Admin.** The pooled result reached the researcher only after the HDAB reviewer approved it. This record is in Lake Admin, not in the orchestrator.

Section 5 of `docs/orchestrator-access.md` describes a periodic audit of the whole orchestrator, including the access review.

## Verify a hospital's release signature independently

A hospital signs each result it releases, with its own key. You can check a release without trusting the orchestrator's database.

The signature is a compact JWS (`ES256`) over this statement:

```json
{ "task_id": "…", "tre": "…", "ciphertext_sha256": "…", "dataset_sha256": "…", "iat": 1765000000 }
```

It never covers the plaintext's hash.

1. **Get the hospital's public key from the hospital**, not from the orchestrator. The orchestrator's key list gives fingerprints, not keys.
2. **Check the key's fingerprint.** Compute the key's RFC 7638 thumbprint (SHA-256, base64url). It must equal the fingerprint the hospital published in its participation agreement, written `SHA256:<value>`.
3. **Get the signature.** It is the field `signature` for that hospital in `GetStudyAudit`.
4. **Verify the JWS** with the public key. Read the statement: `task_id` and `tre` name the release.
5. **Check the hashes.** The statement's `ciphertext_sha256` must equal the trail's `result_ciphertext_sha256`, and the end of the hospital's `released-key`. If you have the encrypted file (an orchestrator admin downloads it with `GetTaskResult`; that read is recorded), compute its SHA-256 and compare it too.
6. **Optionally, check the dataset.** The hospital can compute the SHA-256 of the dataset file the study used. It must equal `dataset_sha256`.

The file is Crypt4GH (authenticated encryption). So the signed ciphertext fixes the plaintext, which only the aggregator can read.

Example with the Python library `jwcrypto`:

```python
from jwcrypto import jwk, jws
import json

key = jwk.JWK.from_json(open("hospital-a-public.jwk").read())   # from the hospital
print("SHA256:" + key.thumbprint())                              # compare with the published fingerprint

token = jws.JWS()
token.deserialize(signature)        # the compact JWS from GetStudyAudit
token.verify(key, alg="ES256")      # raises an error if the signature is not valid
print(json.loads(token.payload))
```

### What this does and does not prove

- An operator with database access can replace a hospital's key in the registry and sign again. The in-system checks then pass, with no audit entry. Only the check against the hospital's **published** fingerprint catches this. Every audit must do step 2.
- An operator can change the audit entries with write access to the database. The hospitals' signatures and Vault's audit log cannot be changed this way. That is why the logs must go to storage the operators cannot write.

---

# Part 2: Data protection

## Data flow

Patient data stays at each hospital. The dataset is a CSV file that the hospital loads into its own TRE bucket. The researcher's code runs next to the data, at the hospital. Only code, tasks, signed and encrypted aggregate results, and metadata cross the network.

```mermaid
flowchart LR
    subgraph SPE["Researcher's SPE"]
        R["Researcher"]
    end
    subgraph DAAMS["Lake Admin (DAAMS)"]
        LA["Permit, submission,<br/>HDAB review"]
    end
    subgraph ORCH["Orchestrator (SPMS)"]
        O["Submission API,<br/>Keycloak, Vault,<br/>PostgreSQL, bucket"]
    end
    subgraph AGG["Aggregator (trusted entity)"]
        AG["Aggregator"]
    end
    subgraph H["Each hospital"]
        D[("Patient dataset<br/>(CSV)")]
        N["Node: Agent +<br/>isolated run"]
        E["Egress app:<br/>hospital reviewer"]
    end

    R -->|"1. code, tested on<br/>synthetic data"| LA
    LA -->|"2. study: code, permit ID,<br/>researcher, hospitals"| O
    O -->|"3. signed task: code,<br/>permit ID, researcher"| N
    D -->|"read-only copy"| N
    N -->|"4. result + code"| E
    E -->|"decision"| N
    N -->|"5. approved result: signed,<br/>encrypted for the aggregator;<br/>phases, hashes, clean-up"| O
    O -->|"6. encrypted results"| AG
    AG -->|"7. pooled result,<br/>each hospital's n"| O
    O -->|"8. pooled result,<br/>n per hospital (masked)"| LA
    LA -->|"9. after HDAB approval:<br/>pooled result"| R
```

The node only makes outbound HTTPS calls to the orchestrator. Nothing outside the hospital calls into the node. Nodes never talk to each other.

## What crosses each boundary

| From → to | What crosses | Patient-level data? |
|---|---|---|
| Researcher's SPE → DAAMS | The analysis code (one Python file), tested on synthetic data in the SPE | No |
| DAAMS → orchestrator | The study as a TES task: code and its SHA-256, the hospitals, the dataset IDs, the permit ID, the researcher's identity (`fed.requested_by`) | No |
| Orchestrator → DAAMS (permit check) | The permit ID. DAAMS answers with the permit's state, end date, hospitals (by NIF) and datasets | No |
| Orchestrator → hospital node | One signed task per hospital: code, image, command, dataset name, study ID, permit ID, researcher's identity, number of hospitals | No |
| Hospital dataset → isolated run | A read-only copy of the dataset, inside the hospital | Yes, inside the hospital only |
| Node → Egress app (inside the hospital) | The result, the code, the study, the researcher, the permit | The result is aggregate, but may be small (see residual risks) |
| Hospital node → orchestrator | The approved result, **encrypted** for the aggregator (Crypt4GH) and **signed** by the hospital; the SHA-256 of the approved plaintext and of the dataset; the phases and times; error codes with fixed messages; the reviewer's reason for a rejection; the clean-up record (hashes and times) | Not by design: the result is what the researcher's code returns, after the hospital's review. The orchestrator cannot read it. |
| Orchestrator → aggregator | The encrypted results, the code, the signatures and the hospitals' public keys | No |
| Aggregator → orchestrator | The pooled result (small ACRO cells withheld), each hospital's `n` and dataset SHA-256 | No |
| Orchestrator → DAAMS | The study's status, the pooled result, each hospital's `n` (shown as `<10` below the minimum, with the next-smallest also masked when needed) | No |
| DAAMS → researcher's SPE | The pooled result, after the HDAB reviewer approves it. Never a hospital's own result or its `n` | No |

No text the researcher's code writes leaves the hospital without review. An error report carries only a fixed error code and message. The run's output streams are never kept. The code's own error messages stay in the node's log at the hospital.

## What each party holds and can read

| Party | Holds | Can read |
|---|---|---|
| Hospital | The patient dataset; the released results; the review and clean-up records; the Egress app's review history; the node's log; its own private key | Everything it holds |
| Orchestrator | Every study's code and task; each hospital's released result, encrypted; every pooled result; the approved plaintext hashes; the audit trail; the key registry (public keys only); the task-signing key (in Vault) | The code, the pooled results, the metadata and the trail. **Not** a hospital's result: it is encrypted for the aggregator |
| Aggregator | Its Crypt4GH private key; the decrypted results, in memory, while it pools; its own log | **Every released hospital result** of every study it pools |
| DAAMS (Lake Admin) | The permit; the study's status; the pooled result; each hospital's `n` (masked below the minimum) | What it holds. Never a hospital's own result |
| Researcher | The pooled result, after the HDAB review | The pooled result only |

## Personal data of users

The system also processes personal data about the people who use and run it.

| Person | Data | Where |
|---|---|---|
| Researcher | Identity as DAAMS knows it (`fed.requested_by`) and the data permit | DAAMS; the orchestrator (study version, signed task, `study_submitted` entry); each hospital's node and Egress app (shown to the reviewer) |
| Hospital reviewer | Username, decision, reason, times | The hospital only: review record and Egress database. Not sent to the orchestrator. The rejection reason is sent to the orchestrator. |
| DAAMS administrator who halts a study | Name and reason | Orchestrator: study version and `study_halted` entry |
| Orchestrator operators and auditors | Username, logins (with IP), actions (with IP) | Orchestrator: Keycloak events and admin events; audit entries for actions such as cancel, retry, key registration, result reads |
| Dataset uploaders and custodians | Username, group | The hospital's identity provider and TRE bucket |
| Nodes and the aggregator (service accounts) | Client ID, key ID, logins with IP | Orchestrator's Keycloak and audit trail |

These records are kept as long as the audit retention (one year by default (`AuditRetentionDays`), configurable, never less than one year), or as long as the deployment decides.

## Responsibilities per party

The parties below take part in each study. The table says what each one does in the system. It does **not** state controller or processor roles under the GDPR (RGPD).

| Party | What it does |
|---|---|
| Each hospital (data holder) | Loads and keeps its own dataset. Runs its node, or the reference node. Approves the image and the scan rules. Reviews each result before it leaves. Keeps its review and clean-up records. Publishes its key fingerprint. |
| SPMS as HDAB (through DAAMS) | Assesses the data access request and issues the data permit. Submits the approved study. Reviews the pooled result before it reaches the researcher. Halts a study when its permit is revoked. |
| SPMS as operator of the orchestrator | Runs the orchestrator. Signs tasks. Stores encrypted results and pooled results. Keeps the audit trail. Registers and removes node keys. |
| Aggregator's operator | Holds the key that decrypts every released result. Pools the results and applies the small-number rules. Must be an entity the hospitals trust. Not yet chosen for production. |
| Researcher (data user) | Writes the code. Receives the pooled result in their SPE. Follows the existing export circuit to take it out. |

Recital 79 of the EHDS (Regulation (EU) 2025/327) addresses the allocation of controller roles in secondary use between health data holders, health data access bodies and health data users. It was written for a model in which data is made available to the health data access body and processed in its secure processing environment. In this model the data stays at each hospital and only reviewed aggregates leave. How the recital applies to this model is a question for the DPO. The specification leaves the legal text of the participation and federation agreements to SPMS's legal team.

### Questions for the DPO

The DPO and the hospitals must decide these points. This page gives no answer.

1. **Roles.** Who is controller, joint controller or processor for each processing step: the run at the hospital, the review, the orchestration, the pooling, the HDAB review?
2. **The aggregator's operator.** It can read every released result. Which entity runs it, and under what agreement with the hospitals and SPMS?
3. **Status of the released results.** Are the hospitals' aggregate results, and the pooled result, personal data? This depends on their content: small cells, values outside ACRO tables, and the residual risks below.
4. **Status of the encrypted results at the orchestrator.** The orchestrator stores them but cannot decrypt them. Does storing them count as processing of personal data by the orchestrator's operator?
5. **Lawful basis** for each party's processing, under the GDPR and the EHDS (data permit, Articles 67 and 68).
6. **Opt-out.** The EHDS allows people to opt out of secondary use. The opt-out filter at the node is not built. How is opt-out applied to each hospital's dataset before it is loaded?
7. **Synthetic data.** The researcher tests the code on synthetic data for each dataset in the SPE. Is that synthetic data derived from the real data, and does it need its own assessment?
8. **Retention periods.** How long to keep each item in the [retention table](#retention-per-data-item), where the code sets no limit: the code and results at the orchestrator, the released results at each hospital, the node and aggregator logs.
9. **Personal data of users.** Information to researchers, reviewers, operators and auditors on the processing of their identity and actions.
10. **Cross-version differencing** (see the residual risks). Is the residual risk acceptable without differential privacy, and under what conditions on the permit?
11. **Agreements.** What the participation agreements must state: published key fingerprints, retention, incident contacts, the obligations of the node contract.

## Safeguards

| Safeguard | What it does |
|---|---|
| Data stays at the hospital | The code runs where the data is. The dataset is never sent. A result is what the researcher's code returns, and the hospital's reviewer approves it. |
| Data permit check | Before it sends any task, the orchestrator confirms with DAAMS that the permit is active and covers each hospital and dataset. The study's deadline never passes the permit's end date. |
| Signed tasks | The orchestrator signs each hospital's task (ES256, key in Vault). The node refuses a task it cannot verify. |
| Input checks at the node | The node checks the signature, the code's hash, the approved image, the dataset and its schema, and scans the code before it runs. |
| Isolation | The code runs with no network, a read-only file system, no privileges and resource limits. Its output streams are never kept. |
| Review at the hospital | A reviewer at the hospital sees the code, the `aggregate()` function and the result, and approves or rejects it. A rejected result never leaves. |
| Minimum number of results | A study with several hospitals is pooled only from at least 2 released results. |
| Small-cell suppression after pooling | ACRO table cells with a pooled count below the minimum (10 by default, the SPE's ACRO threshold) are withheld, with a second cell when needed so the first cannot be computed from the totals. |
| Minimum pooled n | A study whose pooled `n` is below the minimum is not pooled at all. |
| "Not checked" marker | Values outside ACRO tables are marked `valueChecked: false`, so the HDAB reviewer knows to check them. |
| Masked n per hospital | DAAMS sees each hospital's `n` only above the minimum. It never reaches the researcher. |
| HDAB review | The HDAB reviewer reviews the pooled result in Lake Admin before it reaches the researcher's SPE. A rejection is final. |
| Encryption | Each released result is encrypted (Crypt4GH) for the aggregator. The orchestrator cannot read it. |
| Signatures | Each hospital signs its release with its own key. A changed result or hash no longer verifies. A compromised key's unpooled results are never pooled. |
| Node identity | Each node logs in with its own key and gets a short-lived token. Keys expire after one year by default and can be revoked. |
| Minimisation | The pooled result never names which hospitals contributed, only how many. ACRO table labels are sorted, so their order does not show a hospital. No person identifiers cross hospitals. |
| Clean-up | The staged dataset copy is deleted when each run ends. Results that never left are deleted. Each deletion is recorded with its hash. |
| Audit | Every step and every read of a result is recorded with its author, for the audit retention (one year by default (`AuditRetentionDays`), configurable, never less than one year). Auditors have a read-only role. |

## Residual risks

These risks remain in the current delivery.

- **Values outside ACRO tables are not checked automatically.** Only ACRO tables and the pooled `n` have automatic small-number controls. A value that `aggregate()` returns (a mean, a minimum, a maximum) could describe very few people, or one person. The hospital's reviewer and the HDAB reviewer must catch it.
- **`aggregate()` is researcher code.** It could pass one hospital's result through unchanged. The hospital's reviewer sees `aggregate()` before approving, and the HDAB reviewer checks the pooled result. Code that pads the data it gives ACRO can also defeat the automatic checks. Only the reviewers, who see the code, catch that.
- **Subtraction across study versions.** Each version is pooled and checked on its own. If version 1 pools hospitals A, B and C, and version 2 pools A and B, the difference between the two results is C's own result. The researcher receives every approved version. Only differential privacy (calibrated noise on every released result) fully solves this. The Federated SPE does not add noise.
- **The aggregator's operator can read every released result.** Whoever holds the aggregator's private key can decrypt every hospital's result. The aggregator must be run by an entity the hospitals trust. Its log can also hold the runner's error messages from `aggregate()`.
- **Single-server mode runs the aggregator next to the hospitals.** In single-server mode (`local`), one party runs the orchestrator, the aggregator and the hospital nodes on one server. That party can read everything. This mode is for tests and demonstrations on synthetic data. Before real data, the aggregator must run at the operator that SPMS and the hospitals choose.
- **The orchestrator's operator can sign any task.** Whoever controls the orchestrator's server can use its Vault login. The hospital's input checks, the isolation and the hospital's reviewer still stand between such a task and any data leaving.
- **Database access can change the audit trail.** An operator with write access to PostgreSQL can change audit entries. The hospitals' signatures and Vault's audit log cannot be changed this way. Ship logs to storage the operators cannot write.
- **Error reports are not reviewed.** They carry a fixed code and message only. Still, the code chooses which failure it ends with, whether it succeeds and how long it runs. These are visible without review.
- **Duplicates across hospitals.** No person identifiers cross hospitals. A person treated at several hospitals is counted at each. The pooled result carries a note that says so.

## Retention per data item

| Data item | Where | Kept | Set by |
|---|---|---|---|
| Patient dataset | Hospital TRE bucket | As the hospital decides | The hospital |
| Staged dataset copy | Hospital node | Until the run ends | Code (always deleted) |
| Run output streams | Hospital node | Never kept | Code |
| Result not released | Hospital TRE bucket | Until the part ends | Code (deleted; the hash stays in the review record) |
| Released result | Hospital TRE bucket | No limit in the code | The hospital |
| Review and clean-up records | Hospital TRE bucket | No limit in the code; at least `AuditRetentionDays` (node contract) | The hospital |
| Result and code in the Egress app | Hospital Egress database | `KeepResultDays` after the decision (default 30 days) | The hospital (setting) |
| Review request, decision, reason, hash | Hospital Egress database | No limit in the code | The hospital |
| Node log (may hold the code's error messages) | Hospital | As the hospital decides | The hospital |
| Study code and task | Orchestrator database | No limit in the code | The deployment |
| Encrypted hospital results | Orchestrator result bucket | No limit in the code (deleted only for a cancelled task) | The deployment |
| Pooled results | Orchestrator result bucket | No limit in the code | The deployment |
| Audit entries and phase changes | Orchestrator database | At least `AuditRetentionDays` (minimum 365 days); never deleted by the code | Code and the deployment |
| Key registry | Orchestrator database | Keys are never deleted | Code |
| Keycloak events | Orchestrator Keycloak | No expiry in the shipped realm; set to at least `AuditRetentionDays` | The deployment |
| Vault audit log | Orchestrator Vault | As the deployment's log store keeps it; at least `AuditRetentionDays` | The deployment |
| Decrypted results | Aggregator | In memory during pooling; run files removed after the report | Code |
| Aggregator log | Aggregator | As its operator decides | The aggregator's operator |
| Pooled result, status, masked n | DAAMS (Lake Admin) | As DAAMS's rules decide | SPMS (outside the Federated SPE) |

## Key files

| Component | Repository path |
|---|---|
| Audit entry types and actors | `Submission/Submission.Api/Services/FederatedAudit.cs` |
| Per-study audit view | `Shared/FiveSafesTes.Core/Models/FederatedTasks/FederatedStudyAuditView.cs` |
| Retention and key settings | `Submission/Submission.Api/Models/FederatedTaskSettings.cs` |
| Key registry | `Submission/Submission.Api/Controllers/FederatedKeysController.cs` |
| Key expiry | `Submission/Submission.Api/Services/FederatedKeyExpiry.cs` |
| Egress app clean-up of result and code | `Egress/Data-Egress-API/Services/FederatedReviewRetention.cs` |
| Node's result, review and clean-up files | `Agent/Agent.Api/FederatedTasks/MinioResultOutputStore.cs` |
| Orchestrator Keycloak realm (events on) | `dev/federated/keycloak/Orchestrator-realm.json` |
| Access, roles, logs and audit procedure | `docs/orchestrator-access.md` |
| Audit trail, retention, node keys, security | `docs/federated-tasks.md` |
| Node obligations (clean-up, evidence) | `docs/node-contract.md` |
| Small numbers proposal and trust model | `docs/proposals/small-numbers-at-aggregation.md` |

## Related Documentation

- [Architecture](/en/federated-spe/architecture): the parts and how they connect.
- [Operations Guide](/en/federated-spe/operations): give someone the audit role, manage node keys.
- [Hospitals: Joining the Federated SPE](/en/federated-spe/hospitals): the node contract and the hospital's obligations.
- [Lake Admin Integration](/en/federated-spe/lake-admin-integration): what DAAMS sends and reads.
- [API Reference](/en/federated-spe/api-reference): `GetStudyAudit` and the key registry routes.
- [Application Management (DAAMS)](/en/lake-admin/daams): the data access request and the data permit.
- [SPE: Importing and Exporting Files](/en/lake-admin/spe/airlock): the export circuit after the pooled result reaches the SPE.
