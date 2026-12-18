---
title: API Reference
description: The orchestrator's API, with the TES routes, the federated routes, aggregation, the node key registry, who can call each route and the error codes.
published: true
date: 2026-12-16T00:00:00.000Z
tags: federated-spe
editor: markdown
dateCreated: 2026-12-16T00:00:00.000Z
---

# API Reference

This page summarises the orchestrator's API (Submission). For each route it gives the roles that can call it, what it does and its main errors. The full detail of each route, body and field is in the repository document `docs/federated-tasks.md`. The section names below point to it.

## Conventions

- **Authentication.** Every route except `GET /v1/service-info`, the health check and the internal JWKS route needs a bearer token from the Keycloak realm `Orchestrator`. The token must have the audience `Orchestrator-API`. A call without a token gets 401. A call with the wrong role gets 403. Both have no body.
- **Roles.** The roles are realm roles in the `Orchestrator` realm:

| Role | Held by |
|---|---|
| `orchestrator-admin` | Named SPMS operators |
| `orchestrator-auditor` | Named auditors. Read only, never a result file. |
| `federated-submitter` | DAAMS's client (a service account). Only its own studies. |
| `federated-aggregator` | The aggregator (a service account) |
| `tre-admin` | Each hospital's node (one service account per hospital). Only its own parts. |

- **A token with both admin and another role** acts as the admin.
- **Another submitter's study is "not found".** A submitter that asks for a study of another submitter gets 404, never 403. It cannot tell that the study exists.
- **Errors** have one JSON body: `{ "error_code": "...", "error_message": "..." }`. A request that ASP.NET cannot read at all gets ASP.NET's own 400 problem details.
- **Swagger.** Submission serves Swagger UI at `/swagger` in every environment, with two documents: `GA4GH TES API` (`/swagger/ga4gh-tes/swagger.json`) and the Submission API (`/swagger/v1/swagger.json`). Expose `/swagger` on the internal network only and block it at the ingress (`docs/deployment-guide.md`, section 4.6).

## TES routes

DAAMS (or any GA4GH TES 1.1 client) submits, follows, lists and cancels studies with these routes. A TES task here is a **study version**. The routes serve federated studies only. Full detail: `docs/federated-tasks.md`, "The TES API" and "What DAAMS reads".

| Route | Roles | What it does | Main errors |
|---|---|---|---|
| `GET /v1/service-info` | Anonymous | Names the service and describes the profile (TES 1.1, federated studies only, the required and optional `fed.*` tags). | none |
| `POST /v1/tasks` | `orchestrator-admin`, `federated-submitter` | Submits a study version. Checks the task against the federated profile, confirms the data permit with DAAMS, signs one task per hospital. Returns `{ "id": "<versionId>" }`. With the same `fed.request_id` and the same task, returns the same version ID and stores nothing. | 400 `invalid_task` and the intake codes, 400 or 503 permit codes, 404 `study_not_found`, 409 `study_version_open`, 409 `request_id_conflict`, 503 `signing_unavailable` |
| `GET /v1/tasks/{id}` | `orchestrator-admin`, `orchestrator-auditor`, `federated-submitter`, `tre-admin` | A study version by its version ID, with its state, outcome and each hospital's phase in `logs[0].metadata`. Or one hospital's part by its task ID. A hospital's node sees only its own parts. | 404 `task_not_found` |
| `GET /v1/tasks` | `orchestrator-admin`, `orchestrator-auditor`, `federated-submitter`, `tre-admin` | For a hospital's node: its unfinished parts, most urgent first, at most 50. This is how a node fetches its work. For the others: study versions, newest first (a submitter sees only its own). Filters: `name_prefix`, `state`, `tag_key`, `tag_value` (for example `fed.study_id` or `fed.permit_id`). Paging: `page_size` (1 to 2047, default 256) and `page_token`. | 400 for a wrong `view` |
| `POST /v1/tasks/{id}:cancel` | `orchestrator-admin`, `federated-submitter` | Cancels a study version. By DAAMS's client the reason is `canceled_by_researcher`. By an admin it is `canceled_by_orchestrator`. Answers `{}`. | 400 `invalid_task` for a hospital's task ID, 404 `task_not_found`, 409 `task_already_finished` |

`view` is `MINIMAL` (default: `id` and `state` only), `BASIC` (no code) or `FULL`. No TES route returns result content, a hospital's result hash or its storage location.

With `tre-admin`, only a hospital's own node account can read. Any other `tre-admin` caller, for example a hospital's human admin, gets 403 on the TES read routes.

## FederatedTask routes

All routes are under `/api/FederatedTask/`. Full detail: `docs/federated-tasks.md`, "Flow" and the sections it names.

### For the hospitals' nodes

| Route | Roles | What it does | Main errors |
|---|---|---|---|
| `GET GetPendingTasksForTre` | `tre-admin` | The same list as `GET /v1/tasks` for a node, as a plain array. Nodes use the TES route. | 403 for any caller that is not a node |
| `POST ReportProgress` | `tre-admin` | Body `{ "task_id", "phase" }`. Phase `running`, `waiting_for_output_approval` or `canceled`. Repeating the same phase is safe. | 400 `invalid_task`, 404 `task_not_found`, 409 `invalid_transition`, `task_already_reported`, `task_canceling`, `task_busy` |
| `POST ReportResult` | `tre-admin` | The final report of a part (multipart). `COMPLETE` with the encrypted result file, `ResultSha256` and the hospital's `Signature`. Or `CANCELED` (`RejectedAt` `input_checks` or `output_approval`), `EXECUTOR_ERROR` or `SYSTEM_ERROR`, with an `ErrorCode`. | 400 `invalid_task`, `invalid_result`, `result_too_large`, `invalid_signature`; 404 `task_not_found`; 409 `task_already_reported`, `task_canceling`, `task_busy`; 503 `storage_unavailable` |
| `POST ReportCleanup` | `tre-admin` | The node's clean-up record for an ended part: each item deleted, kept or failed, with its SHA-256 and time. | 400 `invalid_task`, 404 `task_not_found`, 409 `invalid_transition` |

Sections: "Reporting progress", "Reporting a result", "Reporting the clean-up". What a node must do with these routes is in `docs/node-contract.md`.

### For DAAMS (Lake Admin)

| Route | Roles | What it does | Main errors |
|---|---|---|---|
| `GET GetStudyResult?id=<versionId>` | `orchestrator-admin`, `federated-submitter` (own studies) | Returns the study's result as the attachment `<versionId>.json`, after a check of its SHA-256 against `result_sha256`. Each read is an audit entry (`result_read`). | 404 `study_not_found`, 404 `result_not_found`, 500 `internal_error`, 503 `storage_unavailable` |
| `POST Halt?id=<versionId>` | `orchestrator-admin`, `federated-submitter` (own studies) | Stops a version as a cancel does. Body `{"type": "administrator", "administrator": "<name>", "reason": "<reason>"}` gives reason `halted_by_administrator`. Body `{"type": "permit_revoked"}` gives reason `permit_revoked`. An already cancelled version answers 200 unchanged. | 400 `invalid_task`, 404 `study_not_found`, 409 `task_already_finished` |

Sections: "Reading a pooled result", "Halting a study version".

### For operators and auditors

| Route | Roles | What it does | Main errors |
|---|---|---|---|
| `POST Enqueue` | `orchestrator-admin` | Submits a study version, with the same rules as `POST /v1/tasks`. | as `POST /v1/tasks` |
| `POST Cancel?id=<versionId>` | `orchestrator-admin` | Cancels a version (reason `canceled_by_orchestrator`). Returns the version. | 404 `study_not_found`, 409 `task_already_finished`, 409 `task_busy` |
| `GET GetStudy?studyId=<id>[&version=<n>]` | `orchestrator-admin`, `orchestrator-auditor` | The study's latest version, or version `n`, as plain JSON, with each hospital's phase and times. | 404 `study_not_found` |
| `GET GetStudyVersion?id=<versionId>` | `orchestrator-admin`, `orchestrator-auditor` | A version by its ID, as plain JSON. | 404 `study_not_found` |
| `GET GetStudyAudit?id=<versionId>` | `orchestrator-admin`, `orchestrator-auditor` | The version's audit trail: each hospital's phases, signature and key, clean-up, and every event with its actor, in time order. | 404 `study_not_found` |
| `GET GetTask?id=<taskId>` | `orchestrator-admin`, `orchestrator-auditor` | One hospital's part, as a TES task, with its storage location, ciphertext hash and signature. | 404 `task_not_found` |
| `GET GetTaskResult?id=<taskId>` | `orchestrator-admin` | One hospital's released result file, as stored: encrypted for the aggregator. Each read is an audit entry (`hospital_result_read`). | 404 `task_not_found`, `result_not_found`; 500 `internal_error`; 503 `storage_unavailable` |

Sections: "Reading a study", "Cancelling a study version", "Audit trail", "Reading the result".

## FederatedAggregation routes

All routes are under `/api/FederatedAggregation/`. Full detail: `docs/federated-tasks.md`, "Pooling the results".

| Route | Roles | What it does | Main errors |
|---|---|---|---|
| `GET GetPendingAggregations` | `federated-aggregator` | The versions that are `ready_for_aggregation`, oldest first. Each has the task, the code hash and each released result as stored (encrypted), with its approved hash, its signature and the signing key. | none specific |
| `POST ReportAggregation` | `federated-aggregator` | The aggregator's report (multipart, `Phase`): `running` when the run starts, `aggregated` with the pooled document, or `failed` with an error code. Submission stores only fixed messages, never the aggregator's text. | 400 `invalid_task`, `invalid_result`, `result_too_large`; 409 `task_already_finished`, `task_busy`; 503 `storage_unavailable` |
| `POST RetryAggregation?id=<versionId>` | `orchestrator-admin` | Puts a version that failed for an infrastructure reason back to `ready_for_aggregation`. | 404 `study_not_found`; 409 `task_already_finished` for any other failure, or when the permit has ended; 409 `task_busy` |

The retryable failures in the code are `aggregation_timeout`, `run_failed`, `internal_error` and `result_unreadable`.

## FederatedKeys routes

All routes are under `/api/FederatedKeys/`. Full detail: `docs/federated-tasks.md`, "Node keys" and "Key expiry".

| Route | Roles | What it does | Main errors |
|---|---|---|---|
| `POST Register` | `orchestrator-admin` | Body `{ "owner", "jwk", "fingerprint", "expires_at" }`. Registers a node's EC P-256 public key for a registered TRE or for `aggregator`, numbers it `<owner>:<n>`, and clears Keycloak's key cache. | 400 `invalid_key` |
| `POST Remove` | `orchestrator-admin` | Body `{ "kid", "reason" }`, reason `rotated` or `compromised`. The key stops logging in. | 400 `invalid_key` |
| `GET List[?owner=]` | `orchestrator-admin`, `orchestrator-auditor` | Every key, current and removed, with who added or removed it, when, why, and `expiring`. | none specific |
| `GET {owner}/jwks` | Anonymous, internal only | The owner's current keys as a JWKS, for Keycloak. Not on the public allow-list. | none |

If the cache clear fails, `Register` and `Remove` keep the change and answer `keycloak_cache_cleared: false`. Clear the cache again in Keycloak.

## Other routes

- `GET /health` answers without a token.
- Submission still has inherited 5S-TES routes (TREs, users, projects, submissions). They need a role and are not part of the federated API. TRE registration is described in `docs/deployment-guide.md`, section 4.7. What is left of 5S-TES is listed in `docs/5s-tes-fork.md`.

## Error codes

The full list, with each message, is in `docs/federated-tasks.md`, "Error codes" and "API errors".

### Intake (submission refused, nothing stored)

| Status | Code | Meaning |
|---|---|---|
| 400 | `invalid_task` | The task does not follow the federated profile. The message names the rule. |
| 400 | `invalid_dataset_name` | A dataset name or ID is not valid. |
| 400 | `image_not_approved` | The image is not an approved runner image. |
| 400 | `unknown_hospital` | A hospital in `fed.sites` is not registered. |
| 400 | `code_hash_mismatch` | The code does not match `fed.code_sha256`. |
| 400 | `code_too_large` | The code is over 262,144 bytes. |
| 400 | `aggregate_missing` | A multi-hospital study has no top-level `aggregate(results)`. |
| 404 | `study_not_found` | The study belongs to another submitter. |
| 409 | `study_version_open` | The study's latest version is still open. The body has its `version_id`. |
| 409 | `request_id_conflict` | `fed.request_id` was already used for a different submission. |
| 503 | `signing_unavailable` | Vault could not sign the tasks. Try again later. |

### Data permit (intake)

| Status | Code | Meaning |
|---|---|---|
| 400 | `permit_missing` | DAAMS does not know the permit. |
| 400 | `permit_expired` | DAAMS reports the permit as expired, or its last day is over. |
| 400 | `permit_revoked` | DAAMS reports the permit as revoked. |
| 400 | `permit_not_started` | The permit is active but not valid yet. |
| 400 | `permit_mismatch` | The permit does not cover a hospital or its dataset, or it is not a federated study's permit. |
| 503 | `permit_unavailable` | The permit could not be checked with DAAMS. Try again later. |

### Reported by a hospital's node (in a part's `error_code`)

| Code | Phase | Meaning |
|---|---|---|
| `invalid_signature` | `rejected_by_input_checks` | The task's signature is missing, untrusted, expired or does not match. |
| `code_hash_mismatch`, `code_too_large`, `invalid_task` | `rejected_by_input_checks` | The task or its code failed the node's profile check. |
| `image_not_approved` | `rejected_by_input_checks` | The image is not on the hospital's allow-list. |
| `unsafe_code` | `rejected_by_input_checks` | The hospital's code scan refused the code. |
| `dataset_not_found`, `ambiguous_dataset`, `schema_not_found` | `rejected_by_input_checks` | The dataset folder has no `.csv`, more than one, or no `schema.json`. |
| `rejected_by_reviewer` | `rejected_at_output_approval` | The hospital's reviewer rejected the result. The message is the reason. |
| `code_error`, `invalid_dataset`, `invalid_schema`, `schema_mismatch`, `dataset_too_large` | `failed` | The researcher's code, or the data it reads, failed in the runner. |
| `timeout`, `out_of_memory`, `run_failed` | `failed` | The run hit a limit or ended without a result. |
| `invalid_result`, `result_too_large` | `failed` | The result document was not acceptable. |
| `internal_error`, `tre_renamed`, `result_changed_after_review` | `failed` (`SYSTEM_ERROR`) | The node failed, the TRE was renamed, or the saved result changed after the review. |

### Aggregation (a version's `error_code` when its outcome is `failed`)

| Code | Meaning |
|---|---|
| `small_numbers` | The pooled `n` is under the minimum. Not retryable. |
| `result_unreadable` | A hospital's result could not be decrypted, or does not match its approved hash. |
| `invalid_signature` | A hospital's release signature does not hold, or its key was removed as `compromised`. |
| `aggregation_timeout` | Not pooled within `AggregationTimeoutMinutes` (24 hours by default). |
| `unsafe_code`, `image_not_approved`, `invalid_task` | The aggregator's own checks refused the code, the image or the code hash. |
| `code_error`, `timeout`, `out_of_memory`, `run_failed`, `invalid_result`, `result_too_large`, `internal_error` | `aggregate()` failed, hit a limit, or produced a result that is not acceptable. |

### API errors (any route)

| Status | Code | Meaning |
|---|---|---|
| 400 | `invalid_result` | `ReportResult`: `ResultSha256` missing or not valid. |
| 400 | `result_too_large` | `ReportResult`: the encrypted file is over 66,560 bytes. |
| 400 | `invalid_signature` | `ReportResult`: the release signature is not valid. Nothing is stored. |
| 400 | `invalid_key` | `FederatedKeys`: the key, its fingerprint, its owner or the removal is not valid. |
| 404 | `task_not_found` | No such task, or a task of another hospital or submitter. |
| 404 | `study_not_found` | No such study or version, or one of another submitter. |
| 404 | `result_not_found` | No stored result for this task or version. |
| 409 | `task_already_reported` | The part is already final. |
| 409 | `invalid_transition` | A report asks for an earlier phase, or a clean-up for a part that has not ended. |
| 409 | `task_busy` | The request lost a race three times. Send it again. |
| 409 | `task_canceling` | The part is being cancelled, or a result came after the deadline. |
| 409 | `task_already_finished` | The version already ended as `incomplete`, `result_ready` or `failed`. |
| 500 | `internal_error` | A stored file does not match its SHA-256. It is not returned. |
| 503 | `storage_unavailable` | The result bucket is not reachable. |

## Key files

| Component | Repository path |
|---|---|
| TES routes | `Submission/Submission.Api/Controllers/TESController.cs` |
| FederatedTask routes | `Submission/Submission.Api/Controllers/FederatedTaskController.cs` |
| FederatedAggregation routes | `Submission/Submission.Api/Controllers/FederatedAggregationController.cs` |
| FederatedKeys routes | `Submission/Submission.Api/Controllers/FederatedKeysController.cs` |
| Role names and ownership | `Submission/Submission.Api/Services/FederatedCallers.cs` |
| Error codes | `Shared/FiveSafesTes.Core/Models/FederatedTasks/FederatedTaskErrorCodes.cs` |
| TES profile and `fed.*` tags | `Shared/FiveSafesTes.Core/Models/FederatedTasks/FederatedTesProfile.cs` |
| Swagger set-up | `Submission/Submission.Api/Program.cs` |
| Public allow-list (single server) | `deploy/single-server/fed/caddy.py` |

## Related Documentation

- **[Architecture](/en/federated-spe/architecture)**: the parts, the lifecycles and the security model.
- **[Lake Admin Integration](/en/federated-spe/lake-admin-integration)**: how Lake Admin uses these routes.
- **[Hospitals: Joining the Federated SPE](/en/federated-spe/hospitals)**: the node contract.
- **[Audit and Data Protection](/en/federated-spe/audit-and-data-protection)**: roles, logs and how to audit the orchestrator.
