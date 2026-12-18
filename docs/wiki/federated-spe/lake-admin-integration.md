---
title: Lake Admin Integration
description: How Lake Admin (DAAMS) submits federated studies to the orchestrator, follows and stops them, reads the pooled result for the HDAB review, and answers the orchestrator's permit check.
published: true
date: 2026-12-16T00:00:00.000Z
tags: federated-spe
editor: markdown
dateCreated: 2026-12-16T00:00:00.000Z
---

# Lake Admin Integration

This page describes the contract between Lake Admin (DAAMS) and the orchestrator. It is written from the orchestrator's side: what Lake Admin sends, what it reads, and what the orchestrator asks of Lake Admin. Lake Admin's own code is in its own repository. For the orchestrator's routes in general, see the [API Reference](/en/federated-spe/api-reference).

Lake Admin and the orchestrator talk in two directions:

- **Lake Admin to the orchestrator.** Lake Admin submits each approved study, follows its status, cancels it for the researcher or halts it for DAAMS's administrator, and reads the pooled result for the HDAB review. It uses the GA4GH TES API and two routes of the orchestrator's own.
- **The orchestrator to Lake Admin.** At each submission, the orchestrator confirms the data permit with Lake Admin's permit validity API (`getPermitValidity`).

Lake Admin is the only client that submits studies. A researcher never calls the orchestrator.

## Flow

```mermaid
sequenceDiagram
    autonumber
    actor RES as Researcher
    participant SPE as Researcher's SPE
    participant LA as Lake Admin (DAAMS)
    participant KC as Keycloak (realm Orchestrator)
    participant SUB as Orchestrator (Submission)
    actor HDAB as HDAB reviewer

    RES->>LA: ask to submit the study
    LA->>SPE: check-analysis (dry run on synthetic data)
    SPE-->>LA: exit 0, code_sha256
    LA->>KC: client-credentials token (client daams)
    KC-->>LA: access token (role federated-submitter)
    LA->>SUB: POST /v1/tasks (TES task, fed.* tags, fed.request_id)
    SUB->>LA: GET /api/permits/{fed.permit_id}/ (X-API-Key)
    LA-->>SUB: PermitValidity: state, valid, endDate, hospitals and datasets
    SUB-->>LA: { id: versionId }
    loop while the study runs
        LA->>SUB: GET /v1/tasks/{versionId}?view=BASIC
        SUB-->>LA: state, outcome, each hospital phase
    end
    opt researcher cancels
        LA->>SUB: POST /v1/tasks/{versionId}:cancel
    end
    opt administrator halts, or permit revoked
        LA->>SUB: POST /api/FederatedTask/Halt?id={versionId}
    end
    LA->>SUB: GET /api/FederatedTask/GetStudyResult?id={versionId}
    SUB-->>LA: pooled document (checked against result_sha256)
    HDAB->>LA: review the pooled result, the notes and each hospital's n (masked)
    alt released
        LA->>SPE: put the result in the researcher's SPE
    else rejected
        LA->>RES: notification only
    end
```

## Lake Admin's client

Lake Admin logs in to the orchestrator's Keycloak realm `Orchestrator` with a client of its own (`daams` in the reference realm).

| Setting | Value |
|---|---|
| Client type | Confidential, service account only (no standard flow, no direct access grants) |
| Service account role | Realm role `federated-submitter`, and nothing else |
| Audience | An audience mapper (type "Audience", included client audience `Orchestrator-API`, added to the access token). Without it, Submission refuses the token. |
| `sub` claim | The token must carry `sub`. Keycloak adds it through the default client scope `basic` (Keycloak 25 and later). Do not remove that scope and do not turn on lightweight access tokens. Without `sub`, Lake Admin gets 403 on submit and sees no studies. |
| Grant | Client credentials, at `<keycloak>/realms/Orchestrator/protocol/openid-connect/token` |
| Secret | Lake Admin keeps the client secret. SPMS sends it by a secure channel. |

What the role allows:

- Submit studies (`POST /v1/tasks`), read and list them (`GET /v1/tasks`, `GET /v1/tasks/{id}`), and cancel them (`POST /v1/tasks/{id}:cancel`).
- Read their study result (`GET /api/FederatedTask/GetStudyResult`) and halt them (`POST /api/FederatedTask/Halt`).
- Nothing else. Lake Admin never reads a hospital's own result, the audit trail or the node keys.

**Lake Admin sees only its own studies.** The orchestrator records the owner of each study at intake as the token's `sub`. A study of another submitter answers 404, never 403.

## Before submission: the dry run

The researcher never builds a task. The code is always `analysis.py` in the study's task folder in the researcher's SPE. When the researcher asks to submit, Lake Admin:

1. Runs `check-analysis --dataset <synthetic copy of a dataset the study names> <path>/analysis.py` in the researcher's SPE. Without synthetic data, it runs `check-analysis` without `--dataset`.
2. If the command exits 1, shows its one line of output to the researcher and submits nothing.
3. If the command exits 0, reads `analysis.py` and builds the task. The second output line is `code_sha256 <hex>`. If Lake Admin's own hash of the file is different, the file changed after the check, and Lake Admin stops.

Each run has a time limit: 5 minutes by default, set with `check-analysis --timeout`. Full detail: `docs/federated-tasks.md`, "Before submission: what DAAMS runs in the researcher's SPE", and `runner/README.md`, "In the researcher's SPE".

## Building and submitting the task

Lake Admin builds one TES task per study version and sends it to `POST /v1/tasks` with its token.

### The task

| Part | Value |
|---|---|
| `executors` | Exactly one. `image` is the approved runner image, by its full name with its digest. `command` is `["run-analysis", "/code/analysis.py", "/data", "/outputs/result.json"]` for a dataset per hospital, or `["run-analysis", "/code/analysis.py", "/data/<dataset>", "/outputs/result.json"]` for one dataset name for every hospital. |
| Code input | `path` `/code/analysis.py`, `type` `FILE`, the file's bytes in `content` (UTF-8, at most 262,144 bytes). |
| Dataset inputs | One per hospital: `name` the hospital's NIF (as in `fed.sites`), `url` `dataset://<dataset id>`, `path` `/data/<dataset id>`, `type` `DIRECTORY`. The dataset ID is the Data Holder Portal's UUID. |
| `outputs` | Exactly one: `path` `/outputs/result.json`, `type` `FILE`, `url` `result://`. |
| `resources` | Optional: `cpu_cores`, `ram_gb`, `disk_gb`, each within the orchestrator's maxima. |

### The `fed.*` tags

| Tag | Required | Value |
|---|---|---|
| `fed.sites` | Yes | The hospitals, by NIF, separated by `\|`. For example `500123456\|500654321`. At most 20. |
| `fed.study_id` | Yes | The study, as DAAMS keeps it. DAAMS sets it when it creates the data permit. |
| `fed.code_sha256` | Yes | The lowercase hex SHA-256 of the file's bytes, byte-order mark included. |
| `fed.permit_id` | Yes | The data permit's number (generated, for example `PT-HDAB-YYYY-NNNNN`, or typed by hand). 1 to 50 characters. |
| `fed.requested_by` | Yes | The researcher who asked to submit. 1 to 256 characters. |
| `fed.request_id` | Recommended | Lake Admin's key for this submission, 1 to 128 letters, digits or `. _ : -`. |
| `fed.round` | No | `1` if present. |

The orchestrator sets `fed.hospitals` and `fed.signature` on each hospital's task. Values that Lake Admin sends for them are replaced. Tags without the `fed.` prefix are kept and ignored.

The study's datasets are not a tag. They are the dataset inputs above, one per hospital, with the hospital's NIF in the input's `name`. Each hospital receives only its own dataset input.

**Idempotency.** With the same `fed.request_id` and the same task, the orchestrator returns the same version ID and stores nothing. If a call times out, send it again with the same `fed.request_id`. The same key with different content gets 409 `request_id_conflict`.

### What the orchestrator checks at intake

The orchestrator refuses the whole submission if one check fails. Nothing is stored, and no hospital receives anything.

| Status | Code | When | What Lake Admin shows |
|---|---|---|---|
| 400 | `invalid_task` | Lake Admin built the task wrong | The orchestrator's message. This is Lake Admin's own fault. |
| 400 | `image_not_approved` | The image is not an approved runner image | "Approved image required" |
| 400 | `unknown_hospital` | A hospital is not registered | "A hospital in this study is not part of the federation" |
| 400 | `code_hash_mismatch` | The file does not match `fed.code_sha256` | "The analysis file changed; submit it again" |
| 400 | `code_too_large` | The file is over 256 KiB | "The analysis file is too large" |
| 400 | `aggregate_missing` | Several hospitals, no `aggregate(results)` | "A study with more than one hospital needs aggregate()" |
| 400 | `permit_missing` | DAAMS does not know the permit | "This data permit was not found" |
| 400 | `permit_expired` | The permit expired | "This data permit has expired" |
| 400 | `permit_revoked` | The permit was revoked | "This data permit was revoked" |
| 400 | `permit_not_started` | The permit starts in the future | "This data permit has not started yet" |
| 400 | `permit_mismatch` | The permit does not cover a hospital or its dataset | "This data permit does not cover this study's hospitals or datasets" |
| 503 | `permit_unavailable` | The permit could not be checked | "Try again later". Nothing was submitted. |
| 503 | `signing_unavailable` | The orchestrator could not sign the tasks | "Try again later". Nothing was submitted. |
| 404 | `study_not_found` | The study belongs to another submitter | "This study was not found" |
| 409 | `study_version_open` | The study's latest version is still open. The body has its `version_id`. | "A version of this study is still running" |
| 409 | `request_id_conflict` | `fed.request_id` was already used for different content | "This submission was already used for different content" |

Every message is written for the researcher and repeats nothing submitted. For a code that Lake Admin does not know, show a generic reason and the `error_message`.

**Adding a hospital to a study.** A study's hospitals and datasets are the ones in its data permit. To add a hospital, the researcher makes a new data access request. Its new permit names the hospitals wanted, and it starts a new study.

## Following the status

Lake Admin keeps the version ID that `POST /v1/tasks` returns, and reads `GET /v1/tasks/{versionId}?view=BASIC`. The TES `state` is a standard state. Read the real status from `logs[0].metadata`.

| Field in `logs[0].metadata` | When |
|---|---|
| `study_id`, `version`, `version_state`, `deadline_at` | Always |
| `permit_ends_at` | When the permit has an end date |
| `hospital.<NIF>.task_id`, `hospital.<NIF>.phase` | Always, one pair per hospital |
| `hospital.<NIF>.n` | Once the version has an outcome, for each hospital whose result the aggregator decrypted. Masked as `"<10"` below the minimum. |
| `outcome`, `outcome_reason`, `outcome_message`, `outcome_at` | Once the version has an outcome |
| `stopped_by`, `stop_reason` | When a named person stopped the version |
| `error_code`, `error_line` | When pooling failed |
| `result_sha256` | Once the study's result is stored |
| `result_notes` | Once a result pooled from 2 or more hospitals is stored (today only `duplicates_possible`) |

How to show a version:

| Lake Admin shows | `outcome` | TES `state` once ended |
|---|---|---|
| Running | (none) | `RUNNING` |
| Running (being pooled) | `ready_for_aggregation` | `RUNNING` |
| Result ready | `result_ready` | `COMPLETE` |
| Incomplete, no result | `incomplete` (`minimum_unreachable` or `timeout_below_minimum`) | `CANCELED` |
| Failed | `failed`, with `error_code` | `EXECUTOR_ERROR` or `SYSTEM_ERROR` |
| Stopping, then stopped | `canceled`, with `outcome_reason` | `CANCELED` |

`version_state` `canceling` (and TES `CANCELING`) only means that hospitals are still stopping their parts. It does not mean that someone cancelled the version. Read `outcome` first.

Each hospital's phase is in `hospital.<NIF>.phase`: `queued`, `running`, `waiting_for_output_approval`, `released`, `rejected_by_input_checks`, `rejected_at_output_approval`, `canceling`, `canceled` or `failed`. For the times and the error code of one hospital, read `GET /v1/tasks/{hospital.<NIF>.task_id}`. Show a phase or code that Lake Admin does not know as a generic reason ("the study could not run at this hospital") with the `error_message`.

Lists:

- **By study**: `GET /v1/tasks?tag_key=fed.study_id&tag_value=<studyId>&view=BASIC`. Newest first. The first is the current version.
- **By permit**: `GET /v1/tasks?tag_key=fed.permit_id&tag_value=<permitId>&view=BASIC`. Every version of every study under the permit, newest first.

Full detail: `docs/federated-tasks.md`, "What DAAMS reads".

## Cancel and halt

| | Researcher cancels | DAAMS's administrator halts | Permit revoked |
|---|---|---|---|
| Who acts in Lake Admin | The researcher | DAAMS's administrator | Lake Admin, when the permit is revoked |
| Route | `POST /v1/tasks/{versionId}:cancel` (standard TES, no body) | `POST /api/FederatedTask/Halt?id={versionId}` | `POST /api/FederatedTask/Halt?id={versionId}` |
| Body | none | `{"type": "administrator", "administrator": "<name>", "reason": "<reason>"}` | `{"type": "permit_revoked"}` |
| `outcome_reason` | `canceled_by_researcher` | `halted_by_administrator`, with `stopped_by` and `stop_reason` | `permit_revoked` |

In all three cases the outcome is `canceled`, nothing is pooled, and each hospital stops its run, withdraws its review and deletes the result. The audit trail records the call with Lake Admin's account.

- The administrator's name is 1 to 256 characters. The reason is 1 to 2000 characters. Both are required.
- A version that is already `canceled` answers 200, unchanged.
- A version that ended as `incomplete`, `result_ready` or `failed` answers 409 `task_already_finished`.
- A version that is `ready_for_aggregation` is stopped, and nothing is pooled.

A permit that **ends** (its end date passes) needs no call. The study's deadline is never later than the permit's end date. A version not pooled by then ends `canceled` with `permit_ended`.

## Reading the result for the HDAB review

When the version's `outcome` is `result_ready`, Lake Admin reads `GET /api/FederatedTask/GetStudyResult?id={versionId}`. The orchestrator checks the file against `result_sha256` before it sends it. Lake Admin can check it again against the `result_sha256` in the version's metadata. Each read is an audit entry.

The pooled document:

| Field | Meaning |
|---|---|
| `studyId`, `version`, `versionId`, `codeSha256` | Which study version and code produced the result |
| `sites` | How many hospital results went in, never which |
| `notes` | Fixed notes, each a `code` and an English `text`. From 2 hospitals: `duplicates_possible` ("a person treated at more than one of them can be counted more than once"). Lake Admin shows each note in its own words. |
| `result.n` | The pooled number of people |
| `result.value` | What `aggregate()` returned. Not checked for small numbers. |
| `result.tables` | The pooled ACRO tables. Cells under the minimum are `null`. |
| `result.checks` | `minimum`, `withheldCells`, and `valueChecked` (always `false`) |

What the HDAB reviewer sees in Lake Admin, and why:

- **The pooled result**, with the withheld cells and the notes.
- **The values marked "not checked"** (`result.value`). The automatic checks cover only the ACRO tables and the pooled `n`. The reviewer checks the other values.
- **Each hospital's `n`** (`hospital.<NIF>.n`), masked as `"<10"` below the minimum. When exactly one hospital is below the minimum, the next-smallest is also shown as `"masked"`. These figures are for the HDAB reviewer only. They must never reach the researcher or the SPE results folder.
- **For a study with one hospital**, the result is that hospital's result, released on its own after the same checks. The review screen must say so.

The HDAB reviewer releases the result to the researcher's SPE, or rejects it with a reason. A rejection is final: the researcher gets only a notification, and a new version of the study needs a new submission. After a release, export out of the SPE follows the existing circuit ([SPE: Importing and Exporting Files](/en/lake-admin/spe/airlock)).

## The permit API that the orchestrator calls

At each new submission, before it signs any task, the orchestrator calls Lake Admin's permit validity API (`getPermitValidity`):

```
GET {DaamsSettings:BaseUrl}/permits/{fed.permit_id}/
X-API-Key: {DaamsSettings:ApiKey}
```

- `BaseUrl` is Lake Admin's API root, including `/api`. The trailing slash is part of the path. The permit number is escaped into one path segment.
- The orchestrator uses **its own API key** for this endpoint, not the Portal Inovar Saúde key.
- A repeated submission (same `fed.request_id`, same task) is not checked again.

The answer is a `PermitValidity`. The orchestrator reads these fields:

| Field | Use |
|---|---|
| `state` | `active`, `revoked` or `expired` |
| `valid` | True only when the permit is active and inside its dates. Lake Admin's answer is the only judge of validity. The orchestrator compares no dates for this. |
| `endDate` | For an active permit, `YYYY-MM-DD`, inclusive. The study's deadline becomes midnight after that day in Lisbon time, if that is before the usual deadline. |
| `hospitals` | For a federated study's permit: `[{"taxNumber": "<NIF>", "datasets": ["<uuid>", ...]}]`. Every hospital in `fed.sites` and its dataset must be listed (case is ignored). Lake Admin leaves the field out for any other permit. |

How the orchestrator reads the answer:

| Lake Admin answers | Intake result |
|---|---|
| 200, `active`, `valid: true`, `hospitals` covers the study | Accepted |
| 200, active and valid, but no `hospitals`, or a hospital or dataset not listed | `permit_mismatch` |
| 200, `active`, `valid: false` | `permit_not_started` |
| 200, `expired` or `revoked` | `permit_expired` or `permit_revoked` |
| 404 | `permit_missing` |
| 401 or 403 (wrong key) | `permit_unavailable` at once. Submission logs a configuration error. |
| A redirect (never followed), another 4xx, an unknown `state`, a malformed body | `permit_unavailable` at once |
| A timeout, a connection error or a 5xx | Two more attempts, after 200 ms and 1 s. Then `permit_unavailable`. |

The whole check, retries included, stays under 5 seconds, so that Lake Admin's own call to `POST /v1/tasks` does not time out first. Each attempt takes at most `DaamsSettings:TimeoutSeconds` (1 second by default).

## Quick Reference

### Routes Lake Admin calls

| Action | Route |
|---|---|
| Get a token | `POST <keycloak>/realms/Orchestrator/protocol/openid-connect/token` (client credentials) |
| Submit a study version | `POST /v1/tasks` |
| Read a version | `GET /v1/tasks/{versionId}?view=BASIC` |
| Read one hospital's part | `GET /v1/tasks/{taskId}` |
| List by study or by permit | `GET /v1/tasks?tag_key=fed.study_id&tag_value=...` or `tag_key=fed.permit_id` |
| Cancel (researcher) | `POST /v1/tasks/{versionId}:cancel` |
| Halt (administrator, permit revoked) | `POST /api/FederatedTask/Halt?id={versionId}` |
| Read the study result | `GET /api/FederatedTask/GetStudyResult?id={versionId}` |
| Read the service profile | `GET /v1/service-info` |

These are the only orchestrator routes that are open to Lake Admin's network (`docs/deployment-guide.md`, section 4.6).

### Route the orchestrator calls on Lake Admin

| Action | Route |
|---|---|
| Confirm a data permit | `GET {BaseUrl}/permits/{permitId}/` with `X-API-Key` |

### Configuration

| Side | Setting | Purpose |
|---|---|---|
| Orchestrator | `DaamsSettings__BaseUrl` | Lake Admin's API root, including `/api`. Without it every study is refused with `permit_unavailable`. |
| Orchestrator | `DaamsSettings__ApiKey` | The orchestrator's own key for the permit API. Never logged. |
| Orchestrator | `DaamsSettings__TimeoutSeconds` | The longest time for one attempt, in seconds (default `1`). |
| Lake Admin | Submission's address | Where to send TES calls |
| Lake Admin | Token URL, client ID and secret | The `daams` client in the realm `Orchestrator` |

### Checklist

- [ ] Lake Admin's client exists in the realm `Orchestrator`, with only `federated-submitter`, the `Orchestrator-API` audience mapper and the `basic` scope.
- [ ] Lake Admin has the client secret, Submission's address and the token URL.
- [ ] The orchestrator has `DaamsSettings__BaseUrl` and its own `DaamsSettings__ApiKey`.
- [ ] `GET /v1/service-info` answers 200 from Lake Admin's network.
- [ ] A `daams` token gets 200 on `GET /v1/tasks`.
- [ ] A permit lists its hospitals (by NIF) and their datasets (Data Holder Portal UUIDs).

## Key files

| Component | Repository path |
|---|---|
| TES routes | `Submission/Submission.Api/Controllers/TESController.cs` |
| Halt and study result | `Submission/Submission.Api/Controllers/FederatedTaskController.cs` |
| Permit check | `Submission/Submission.Api/Services/DaamsPermits.cs` |
| Permit end and deadline | `Submission/Submission.Api/Services/PermitEnd.cs` |
| Submitter ownership | `Submission/Submission.Api/Services/FederatedCallers.cs` |
| TES profile and `fed.*` tags | `Shared/FiveSafesTes.Core/Models/FederatedTasks/FederatedTesProfile.cs` |
| Fake permit API for the dev stack | `dev/federated/fake-daams/` |
| Reference Keycloak realm | `dev/federated/keycloak/Orchestrator-realm.json` |
| Full contract | `docs/federated-tasks.md`, "The TES API", "What DAAMS reads", "The task DAAMS submits", "The data permit check" |

## Related Documentation

- **[Application Management (DAAMS)](/en/lake-admin/daams)**: the federated data request and the data permit.
- **[SPE: Importing and Exporting Files](/en/lake-admin/spe/airlock)**: the export circuit after the result reaches the SPE.
- **[API Reference](/en/federated-spe/api-reference)**: every orchestrator route, role and error code.
- **[Architecture](/en/federated-spe/architecture)**: the study lifecycle and the security model.
- **[Researchers: Writing a Federated Study](/en/federated-spe/researchers)**: the code the researcher writes.
