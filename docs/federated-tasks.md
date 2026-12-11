# Federated tasks

The orchestrator (Submission.Api) takes a GA4GH TES task for a study and sends it to each hospital (TRE) the task names. The TRE Agent (Agent.Api) at each hospital polls for its part, runs the researcher's Python code on a CSV dataset from the TRE bucket, in a locked-down container, holds the result until a hospital reviewer approves it in the Data Egress app, and then reports the result.

Before anything reaches a hospital, the orchestrator checks the study's data permit with DAAMS and signs each hospital's task (see "The data permit check" and "Task signing"). A released result travels encrypted to the aggregator and signed by the hospital; only the aggregator can read it, and it pools the results with small-number checks (see "Pooling the results").

To try the flow locally, see [dev/federated](../dev/federated/README.md). It is a Docker Compose stack with both APIs, the Data Egress app, Keycloak, RustFS and a sample dataset.

## Studies and versions

- A **study** is `fed.study_id`. It collects versions over time.
- A **study version** is one submission of code to the study's hospitals (`fed.sites`). Submission numbers versions 1, 2, 3… per study, and gives each a version ID. `Enqueue` returns the version ID.
- A **hospital's part** of a version is a federated task, with its own task ID. Everything under "Flow" below happens per part: input checks, run, output approval, release or refusal, cancel cleanup. Each hospital sees and reports on only its own part.

Fan-out. Every hospital gets a copy of the submitted task: the same code byte for byte, the same `fed.code_sha256` and `fed.study_id`. What differs per hospital: its `fed.sites` names that hospital alone, `fed.hospitals` is the number of hospitals in the study (whatever the submitter sent; see "Code tasks"), and `fed.signature` is over that hospital's own task. The dataset is either one name for every hospital, which each resolves to its own copy, or one dataset input per hospital, of which each hospital gets only its own, with the command naming it (see "The task DAAMS submits"). The version keeps the task as submitted. If any hospital in `fed.sites` is not registered, the whole submission is refused and nothing is stored, so no hospital starts.

How many hospitals must release. A study that names several hospitals is pooled only from at least 2 released results: a reviewer who approved a result to be combined never has it released alone. A study that names one hospital needs that hospital's release only: its result is released on its own, after the same checks as a pooled result (the `n` minimum, the ACRO small-cell checks, the "not checked" marker on `result.value`, and the DAAMS review). Any submitter may send a study with one hospital. Its reviewer is told that the result is released on its own (see "Output approval").

Outcome. Every version ends with one outcome:

| Outcome | Reason | When |
|---|---|---|
| `ready_for_aggregation` | `all_final` | Every part is final and enough are `released`: 1 in a study with one hospital, otherwise at least 2. |
| `ready_for_aggregation` | `timeout` | The deadline passed with enough `released`. The parts still working are cancelled. |
| `incomplete` | `minimum_unreachable` | Too few parts are `released` or can still be. This is decided at once, not at the deadline: for example, in a study for A, B and C where A and B are rejected, C is cancelled. |
| `incomplete` | `timeout_below_minimum` | The deadline passed with too few `released`. The parts still working are cancelled. |
| `canceled` | `canceled_by_researcher` | The researcher cancelled the version, through Lake Admin (a TES cancel by DAAMS's client). |
| `canceled` | `halted_by_administrator` | DAAMS's administrator halted the version, with their name (`stopped_by`) and reason (`stop_reason`) (see "Halting a study version"). |
| `canceled` | `permit_revoked` | Lake Admin halted the version because its data permit was revoked. |
| `canceled` | `canceled_by_orchestrator` | The orchestrator's own admin cancelled the version (`stopped_by` is `orchestrator`; the admin's username is in the audit only; see "Cancelling a study version"). |
| `canceled` | `permit_ended` | The version's data permit ended before it was pooled (its deadline is never later than the permit's end). Nothing is pooled, even if enough hospitals released, every part finished after the end and before the sweep ran, or the version was already `ready_for_aggregation`; the parts still working are cancelled. |
| `result_ready` | (the ready reason) | The study's result is stored: the aggregator ran the researcher's `aggregate()`, or released a single hospital's result as it is (see "Pooling the results"). Called `aggregated` before single-hospital studies; stored under that name. |
| `failed` | (the ready reason) | Pooling failed; `aggregation_error_code` says why. No pooled result. |

A version is `ready_for_aggregation` first, then `result_ready` or `failed`, or `canceled` with `permit_ended` when its data permit ends before it is pooled. The only change back is an admin's `RetryAggregation` (see "Pooling the results").

`aggregate` for several hospitals. For a study with more than one hospital, intake refuses code with no top-level `def aggregate(` line (extra spaces and a byte-order mark are fine; 400 `invalid_task`): the orchestrator pools the hospitals' results with it, so without it every hospital would run and review the study for nothing. Code that defines it some other way still fails `code_error` at the aggregator. A study with one hospital may leave `aggregate` out: the aggregator then releases that hospital's result as it is.

Only `released` counts. `rejected_by_input_checks`, `rejected_at_output_approval`, `failed` and `canceled` do not. An `incomplete` version releases nothing to researchers; researchers will only ever get pooled results, or, in a study with one hospital, that hospital's result after the same checks. Admins can still fetch a hospital's released result with `GetTaskResult`, but only as stored: encrypted to the aggregator's key. The outcome also has a sentence for people, `outcome_message`, for example "only 1 hospital(s) released or can still release a result; a study with 2 hospital(s) needs at least 2".

Deadline. Each version's deadline is its submission time plus `FederatedTaskSettings:StudyTimeoutMinutes` (default 7 days), or the end of its data permit's last day if that comes first (see "The data permit check"), fixed at intake: changing the setting does not move the deadline of versions already submitted. The deadline does not limit a run (the Agent's `MaxRunMinutes` does that). It limits how long one hospital, a reviewer who does not answer or an Agent that is gone, can hold up the others.

The sweep. A hospital that goes silent sends nothing, so Submission decides outcomes on a timer: at startup, then every `FederatedTaskSettings:StudySweepSeconds` (default 300). It decides each version that has no outcome yet, and saves each on its own. When it decides, it cancels every unfinished part as an admin cancel does (`queued` → `canceled`, picked up → `canceling` until the hospital confirms). If a hospital's report changes a part at the same moment, whichever saves first wins: if the report does, the sweep's save (outcome and cancels together) is rolled back and the next sweep decides again from the new phase; if the sweep does, the report gets 409 `task_canceling` and its result is never released. So an outcome can show up to one interval after the last hospital finished.

One open version per study. A version is `open` until it has an outcome. Then it is `canceling` while a part is still `canceling` at its hospital, and `ended` once every part is final. Only an open version blocks: a submission for a study whose latest version is open gets 409 `study_version_open`, with the open version's ID. A decided version whose hospitals are still cleaning up does not block, and their cleanup carries on in the background. Two submissions for one study at the same moment cannot both get a version: the version number is unique per study, so the loser reads the study again and gets 409.

A decided version stops blocking at once because a hospital whose Agent is gone for good would otherwise block the study forever. It is safe: a canceling part can never release a result. At the hospital, each poll hands out canceling parts before queued ones, and the cleanup stops the old run first, so the old and new versions' code do not run together unless that cleanup fails partway (then the hospital's `MaxConcurrentRuns` and `MaxRunMinutes` bound it).

## Flow

1. DAAMS's client (role `federated-submitter`) or a `orchestrator-admin` user calls `POST /v1/tasks` (the standard TES route; see "The TES API"), or an admin calls `POST /api/FederatedTask/Enqueue`, with a TES task. Both apply the same rules. Submission validates it against the federated profile and creates a study version with one task per hospital (see "Studies and versions"), each at the phase `queued`. The response is `{ "id": "<versionId>" }`; `GetStudyVersion` gives each hospital's task ID.
2. The Agent job `Run Federated Tasks` (`JobSettings:FederatedTaskJobName`) runs every `JobSettings:federatedTaskSchedule` minutes. It calls the standard TES `GET /v1/tasks?view=FULL` with its own login, which lists this hospital's unfinished parts (see "The TES API"). The TRE is taken from the token. The older `GET /api/FederatedTask/GetPendingTasksForTre` returns the same list as a plain array and will be removed.
3. The Agent checks the task against the profile, then runs the hospital's input checks in this order: the executor image is in `ApprovedImages` (see "Approved images"); the code passes the hospital's code scan (see "Code scan"); the one `.csv` under `dataset/<name>/` is in the dataset bucket; and a `schema.json` is in the same folder. The first failure wins. The scan comes before the dataset, so code the hospital refuses never touches the dataset bucket. It reads no data values yet. If a check fails, or there is no file or more than one, the task is rejected (`rejected_by_input_checks`). If `ApprovedImages` is not set, the task still gets the profile check, but the hospital's checks do not run. The task is not run or reported, and keeps its phase. A `queued` task rejected here never reaches `running`. A resumed `running` task is checked again, so if its dataset was removed in the meantime it is rejected with a `running_at` in its history. If the dataset bucket cannot be listed, the task keeps its phase and is tried again at the next poll, until `DatasetUnreachableGiveUpMinutes` (default 60) have passed since it was queued, or since the Agent started if that is later. A task that waited while the Agent was down, or while `ApprovedImages` was not set, so gets the full time. Each restart of the Agent gives pending tasks the full time again. After that it fails with `SYSTEM_ERROR` and `internal_error`, so a bucket that is wrongly configured or denied does not leave tasks queued for good.
4. For a `queued` task, the Agent calls `POST /api/FederatedTask/ReportProgress` with the phase `running`. Submission moves the task to `running`. Then the Agent reads the CSV and `schema.json` to stage them for the run. If the bucket fails during the read, or Docker has a fault that may pass by itself (the daemon is down or restarting, a server error, a broken socket or a timeout), the task stays `running` and is resumed at the next poll, with the same `DatasetUnreachableGiveUpMinutes` limit as a failed listing (for a Docker fault, counted from the first fault, so a task that waited long in the queue still gets the whole time). A finished run is kept meanwhile, so its result is collected once Docker is back. A Docker error that waiting can't fix (for example an image that doesn't exist) is reported at once (`internal_error`). The same holds for a Docker fault before the run starts, while the Agent checks whether the task has a run or whether it may start one, so a wrong `DockerEndpoint` ends in `internal_error` instead of leaving the task `queued`.
5. The code runs in a container (see "Running a code task"). The Agent starts it and checks it again at each poll, so a poll never waits for the code. The runner checks the CSV against `schema.json`; a file that is not valid CSV fails with `invalid_dataset`. The result is a JSON file (see "Task state and result").
6. The Agent saves the file in the TRE bucket `federated-outputs` as `<taskId>.json`. If the file is already there from an earlier poll, the Agent reuses it and does not compute again.
7. The Agent registers the result with the Data Egress app, then calls `ReportProgress` with the phase `waiting_for_output_approval`. The task stays `RUNNING`. Nothing has left the TRE. See "Output approval".
8. A hospital reviewer opens the request in the Egress app. The page shows the study, the researcher and the data permit; the result as tables, with each ACRO cell under 10 people highlighted, and the values the code returned; the code that ran; and how the result is combined. The reviewer clicks "Approve and release", or "Reject…" with a reason. The Egress app sends the decision to the Agent, which records it in `federated-outputs/<taskId>.review.json`.
9. Right after recording the decision, the Agent acts on it in a background job. The poll acts on a recorded decision too, in case the job could not. On approval it hashes the saved file again. If the hash equals the reviewed SHA-256, it releases the file: `POST /api/FederatedTask/ReportResult` with the file as an upload. Submission checks the caller and the file, and stores it in the orchestrator bucket `federated-results`. The task moves to `released`. On rejection the Agent reports `CANCELED` with `RejectedAt` `output_approval`, the code `rejected_by_reviewer` and the reviewer's reason as the message, and no file. If the saved file no longer matches the reviewed one, or is gone, the Agent reports `SYSTEM_ERROR` with `result_changed_after_review` and no file.
10. After a release, the Agent compares the SHA-256 that Submission stored with the SHA-256 of its own copy. If they match, it adds the metadata `released-key` and `released-sha256` to the TRE copy.
11. A `orchestrator-admin` user calls `GET /api/FederatedTask/GetStudyVersion?id=<versionId>` (or `GetStudy`) for the version and each hospital's phase, `GET /api/FederatedTask/GetTask?id=<taskId>` for one hospital's phase, state and where its result is stored, and `GET /api/FederatedTask/GetTaskResult?id=<taskId>` for that hospital's file, encrypted (only the aggregator can read it).

If the Agent cannot save the file, or the registration with the Egress app fails, or the release fails (network error, 5xx, or a 4xx that is not listed under "Reporting a result"), the task stays `running` and the Agent tries again at the next poll. A task that fails before there is a file (for example `dataset_not_found` or `timeout`) is reported as a rejection or a failure, with no file, and does not go through save and release.

The hospital's list (`GET /v1/tasks`, or `GetPendingTasksForTre`) holds the tasks that are not finished: `canceling` first, then `running`, then `queued`, then `waiting_for_output_approval`, oldest first inside each group. For a `waiting_for_output_approval` task the Agent reads the review record and acts on the decision, if there is one (see "Output approval"). A `running` task was marked by an earlier poll that did not finish. The Agent resumes it, and does not report `running` again. If the result file from the earlier poll is in the TRE bucket, the Agent reuses it. Otherwise it runs the task again from the start, so every step the Agent does before it reports must be safe to do twice. The Agent skips, and logs, a pending task in any state other than `QUEUED` or `RUNNING`. A `RUNNING` task is either `running` or `waiting_for_output_approval`; the Agent reads the phase to tell which.

`GetPendingTasksForTre`, `ReportProgress`, `ReportResult` and `ReportCleanup` accept only the TRE Agent's service account (role `tre-admin`); `GET /v1/tasks` and `GET /v1/tasks/{id}` accept it too, for its own parts only. What a hospital node must do is in `docs/node-contract.md`. See "Reporting a result". `Enqueue`, `Cancel` and `GetTaskResult` need `orchestrator-admin`; `GetStudy`, `GetStudyVersion`, `GetTask` and `GetStudyAudit` accept `orchestrator-auditor` too (see "Who can call").

```mermaid
sequenceDiagram
    autonumber
    actor Admin as Orchestrator admin
    participant Sub as Submission.Api
    participant OS as Orchestrator RustFS<br/>federated-results
    box TRE and hospital (only outbound calls leave)
        participant Agent as Agent.Api
        participant TS as TRE RustFS<br/>federated-datasets / federated-outputs
        participant Egress as Data Egress app
        actor Reviewer as Hospital reviewer
    end

    Admin->>Sub: POST Enqueue (TES task)
    Sub-->>Admin: version id (one task per hospital, phase queued)
    loop every federatedTaskSchedule minutes
        Agent->>Sub: GET /v1/tasks (TES ListTasks; TRE from token)
        Sub-->>Agent: running, queued and waiting tasks for this TRE
    end
    Agent->>Agent: check the task against the profile
    Agent->>TS: find the dataset CSV (no data read)
    alt check fails, or no file or more than one
        Agent->>Sub: POST ReportResult (CANCELED, RejectedAt input_checks, code + message)
        Note over Agent,Sub: rejected_by_input_checks; a queued task never reaches running
    end
    Agent->>Sub: POST ReportProgress (phase running), only for a queued task
    Sub-->>Agent: 200, task is running (409 if the task is past running)
    Agent->>TS: read dataset CSV and schema.json
    Agent->>Agent: run the code in a container, build result JSON
    alt success
        Agent->>TS: save federated-outputs/taskId.json (once, reused on retry)
        Agent->>TS: save taskId.review.json (pending, result sha256)
        Agent->>Egress: POST AddNewDataEgress (study, code, result bytes, sha256)
        Agent->>TS: save taskId.registered (empty marker)
        Agent->>Sub: POST ReportProgress (phase waiting_for_output_approval)
        Reviewer->>Egress: approve, or reject with a reason
        Egress->>Agent: POST EgressResults (decision, reviewer, time, reason, sha256)
        Agent->>TS: save decision in taskId.review.json
        Note over Agent: background job, at once
        alt rejected
            Agent->>Sub: POST ReportResult (CANCELED, RejectedAt output_approval, rejected_by_reviewer, reason, no file)
        else approved, saved file no longer matches the reviewed sha256
            Agent->>Sub: POST ReportResult (SYSTEM_ERROR, result_changed_after_review, no file)
        end
        Agent->>Sub: POST ReportResult (state + result file upload), only when approved and unchanged
        Sub->>Sub: check caller is this TRE's Agent service account
        Sub->>Sub: check owner + not final, validate file, hash
        alt file rejected (400 invalid_result / result_too_large)
            Sub-->>Agent: 400, nothing stored
            Agent->>Sub: POST ReportResult (EXECUTOR_ERROR, same code, no file)
        else already reported (409)
            Sub-->>Agent: 409 task_already_reported (+ result_sha256 and result_key if released)
            Agent->>Agent: check result_sha256 equals own sha256
            Agent->>TS: tag TRE copy with released-key / released-sha256
        else storage write fails
            Sub->>OS: put treId/taskId/sha256.c4gh (encrypted)
            Sub-->>Agent: 503 storage_unavailable, task keeps its phase, retried next poll
        else stored
            Sub->>OS: put treId/taskId/sha256.c4gh (encrypted)
            Sub->>Sub: save phase released + bucket/key/sha256
            Sub-->>Agent: 200 + result_key/result_sha256
            Agent->>Agent: check result_sha256 equals own sha256
            Agent->>TS: tag TRE copy with released-key / released-sha256
        end
    else input check fails (e.g. dataset_not_found)
        Agent->>Sub: POST ReportResult (CANCELED, RejectedAt input_checks, error_code, error_message, no file)
        Sub-->>Agent: 200, phase rejected_by_input_checks, no file written
    else task fails (e.g. code_error)
        Agent->>Sub: POST ReportResult (EXECUTOR_ERROR or SYSTEM_ERROR, error_code, no file)
        Sub-->>Agent: 200, phase failed, no file written
    end
    Admin->>Sub: GET GetTask
    Sub-->>Admin: state + phase + phase times + result_bucket/result_key/result_ciphertext_sha256
    Admin->>Sub: GET GetTaskResult
    Sub->>OS: get object
    Sub->>Sub: verify the ciphertext's sha256
    Sub-->>Admin: <taskId>.c4gh (encrypted to the aggregator)
```

### API errors

Every 4xx from these endpoints has the same JSON body. Its keys are the same as the error keys in a failed task's `logs[0].metadata`:

```json
{ "error_code": "invalid_task", "error_message": "TaskId must be a GUID" }
```

| Status | `error_code` | When |
|---|---|---|
| 400 | `invalid_task` or `invalid_dataset_name` | The request or the task is not valid. This includes a form with an unknown `State` value or a bad `ErrorCode`, and a request over the size limit of `ReportResult` (73728 bytes). |
| 400 | `invalid_result` | `ReportResult`: `ResultSha256` is missing or not 64 lowercase hex (the file is encrypted and not read). |
| 400 | `result_too_large` | `ReportResult`: the encrypted result file is over 66,560 bytes. |
| 400 | `invalid_signature` | `ReportResult` (`COMPLETE`): the release's `Signature` is missing, is not by a current key of the hospital that sends it, does not verify, or does not match what is sent. Nothing is stored. |
| 400 | `invalid_key` | `FederatedKeys` `Register` or `Remove`: see "Node keys". |
| 404 | `task_not_found` | No such task. `ReportProgress` and `ReportResult` also return this for a task that belongs to another TRE. |
| 404 | `study_not_found` | `GetStudy`, `GetStudyVersion`, `GetStudyResult`, `Cancel` or `Halt`: no such study, version or version ID, or one of another submitter. `Enqueue` and `POST /v1/tasks`: a new version of another submitter's study. |
| 404 | `result_not_found` | `GetTaskResult`: the task is not `released`. |
| 409 | `task_already_reported` | `ReportResult` or `ReportProgress` for a task that is already final. When the task is `released`, the body also has `result_sha256` and `result_key`. |
| 409 | `invalid_transition` | `ReportProgress` asks to go back to an earlier phase, or `ReportCleanup` is for a task that has not ended. |
| 409 | `study_version_open` | `Enqueue` for a study whose latest version is still open. The body also has `version_id`, the open version. Cancel it or wait for it to end. |
| 409 | `task_busy` | `ReportProgress`, `ReportResult` or `Cancel` lost a race with other reports for the same task or version three times in a row; or `Enqueue` lost the version number to other submissions of the same study three times. Nothing was recorded. Send it again. |
| 409 | `task_canceling` | `ReportResult` or `ReportProgress` for a task the orchestrator is cancelling. Only the cancel confirmation (`ReportProgress` with `canceled`) is accepted. Also a `COMPLETE` `ReportResult` after the version's deadline, before the sweep cancels the task: a late result never counts. See "Cancelling a study version". |
| 409 | `task_already_finished` | `Cancel`, `Halt` or `POST /v1/tasks/{id}:cancel` for a version that is `incomplete`, `result_ready` or `failed`; `ReportAggregation` for a version no longer `ready_for_aggregation`. |
| 500 | `internal_error` | `GetTaskResult`: the stored file does not match its SHA-256. The file is not returned. |
| 503 | `storage_unavailable` | The orchestrator bucket cannot be reached, or `ReportResult` lost a race and could not read the task again. For `ReportResult` the task keeps its phase and the Agent sends the report again at the next poll. |

`result_not_found` and `storage_unavailable` are returned by the API only. An Agent never reports them as a task result.

401 and 403 come from authentication and have no body. `ReportProgress`, `ReportResult` and `GetPendingTasksForTre` return 403 to any caller that is not a TRE Agent service account.

A `ReportResult` with state `EXECUTOR_ERROR`, `SYSTEM_ERROR` or `CANCELED` must have an `ErrorCode`, or it gets a 400. Any code that matches `^[a-z_]{1,64}$` is accepted, not only the ones listed below. `ErrorMessage` is at most 512 characters and has no control characters.

### Reporting progress

`POST /api/FederatedTask/ReportProgress` takes a JSON body:

```json
{ "task_id": "0b9a3c4e-6f1d-4c1e-9a52-3d7b8e2f1a10", "phase": "running" }
```

`phase` is `running`, `waiting_for_output_approval` or `canceled`. Any other value, or a `task_id` that is not a GUID, gets 400 `invalid_task`. A 200 response is `{ "phase": "<the phase the task is at now>" }`.

- The task is at an earlier phase: it moves to the new phase and the time is recorded.
- The task is already at that phase: 200, nothing changes. The Agent can send the same report again.
- The task is at a later phase: 409 `invalid_transition`.
- The task is final: 409 `task_already_reported`.
- The task is `canceling`: only `canceled` is accepted; `running` and `waiting_for_output_approval` get 409 `task_canceling`.
- `canceled` for a task that was not cancelled: 409 `invalid_transition`.
- Other reports for the same task won the race three times in a row: 409 `task_busy`. Nothing changed. Send the report again.
- The task belongs to another TRE, or does not exist: 404 `task_not_found`.

The Agent sends `running` when it picks a `queued` task up, `waiting_for_output_approval` after it has registered the result with the Egress app, and `canceled` once it has cleaned up a cancelled task.

### Reporting the clean-up

When a hospital's part ends, the Agent deletes what never left the hospital and keeps what did:

| End of the part | Dataset copy (the run's container) | Result file |
|---|---|---|
| `released` | deleted | kept, as the hospital's record of what left (next to its review record) |
| `rejected_at_output_approval` | deleted | deleted (the review record keeps its SHA-256) |
| `rejected_by_input_checks`, `failed` | deleted, if a run existed | deleted, if one was saved |
| `canceled` | deleted | deleted |

The final report comes first. A run, or a saved result, is removed only after the report about it is settled, so a lost report never runs the researcher's code again. The dataset copy is removed with the run's container, on success right after the result is saved, often days before the reviewer decides.

Clean-up record. Each deletion, kept result or failed deletion is written to `federated-outputs/<taskId>.cleanup.json` in the TRE bucket, next to the result and its review record. The record survives a restart, and the hospital keeps it after it is reported:

```json
{ "Items": [ { "item": "dataset_copy", "action": "deleted", "sha256": "<hex>", "at": "…" },
             { "item": "result", "action": "failed", "sha256": "<hex>", "at": "…", "reason": "the TRE storage did not answer" } ],
  "Ended": true, "Reported": false }
```

- `dataset_copy` has the staged dataset's SHA-256, computed when the run started. `result` has the result's SHA-256.
- `action` is `deleted`, `kept` (only a released result) or `failed`. A failed item has a fixed `reason`: `the TRE storage did not answer` or `the container runtime did not answer`, never an error text.
- `Ended` is set once the part's final report is settled. `Reported` is set once Submission accepted the record as it is now. Any change clears it.

At each poll, the Agent goes through the records of the parts that have ended. It deletes again a result whose deletion failed, and sends each record that Submission has not accepted. A later success replaces the `failed` item with `deleted`, and the record is sent again. A result that waits for its review, or that was released, has no `failed` item, so it is never deleted. The sweep of finished runs retries a dataset copy whose removal failed, and a later success replaces its `failed` item with `deleted`. A record that has not ended, for a task that is no longer pending, is a final report whose answer was lost: the Agent reads the part's state (`GET /v1/tasks/<taskId>`) and, if it is final, ends the record as above (a `COMPLETE` part's result kept, any other deleted).

`POST /api/FederatedTask/ReportCleanup` takes a JSON body with the record's items:

```json
{ "task_id": "0b9a3c4e-6f1d-4c1e-9a52-3d7b8e2f1a10",
  "items": [ { "item": "dataset_copy", "action": "deleted", "sha256": "<hex>", "at": "…" },
             { "item": "result", "action": "kept", "sha256": "<hex>", "at": "…" } ] }
```

- 200: recorded. Submission keeps the latest list on the part, with the time it was received, and writes one audit-log entry (`FederatedCleanupReported`) per report.
- `items` is empty when the part had nothing to clean (it was refused before any run).
- 400 `invalid_task`: `task_id` is not a GUID, or an item is not readable (an unknown item or action, `kept` for a dataset copy, a SHA-256 that is not 64 lowercase hex characters, no `at`, or a `reason` missing on a failed item or present on another).
- 404 `task_not_found`: the task belongs to another TRE, or does not exist.
- 409 `invalid_transition`: the task has not ended.

The orchestrator records what the hospital declares. It can't check a deletion. The audit trail and the audit-log entry leave out the `result` item's `sha256`: it is the plaintext's hash, of a rejected result too.

### Reading a study

`GET /api/FederatedTask/GetStudy?studyId=<studyId>[&version=<n>]` returns the study's latest version, or version `n`. `GET /api/FederatedTask/GetStudyVersion?id=<versionId>` returns a version by the ID `Enqueue` gave. Both need `orchestrator-admin` or `orchestrator-auditor`, and answer 404 `study_not_found` for an unknown study, version or ID. This is plain JSON, not TES:

```json
{
  "study_id": "study-001",
  "version": 2,
  "version_id": "5f0c9a52-2b8e-4c41-9d0e-7a3b1c6e8f20",
  "submitted_at": "2026-11-24T18:00:00Z",
  "code_sha256": "<lowercase hex SHA-256 of the code>",
  "state": "open",
  "outcome": null,
  "outcome_reason": null,
  "outcome_message": null,
  "outcome_at": null,
  "deadline_at": "2026-12-01T18:00:00Z",
  "ready_at": null,
  "aggregation_started_at": null,
  "aggregation_error_code": null,
  "result_sha256": null,
  "canceled_at": null,
  "versions": [1, 2],
  "hospitals": [
    { "tre": "hosp-a", "task_id": "0b9a3c4e-6f1d-4c1e-9a52-3d7b8e2f1a10", "phase": "released", "state": "COMPLETE",
      "times": { "queued_at": "…", "running_at": "…", "waiting_for_output_approval_at": "…", "released_at": "…" } },
    { "tre": "hosp-b", "task_id": "7c2d1e0f-3a4b-4c5d-8e9f-0a1b2c3d4e5f", "phase": "queued", "state": "QUEUED",
      "times": { "queued_at": "…" } }
  ]
}
```

- `state` is `open`, `canceling` or `ended`, and `outcome`, `outcome_reason`, `outcome_message` and `outcome_at` are set once the version is decided (see "Studies and versions"). `deadline_at` is fixed at intake. `canceled_at` is `outcome_at` when a person stopped the version (`canceled_by_researcher`, `halted_by_administrator`, `canceled_by_orchestrator`); not for `permit_revoked` or `permit_ended`. `stopped_by` and `stop_reason` say who stopped it and why, when that was a named person. `ready_at`, `aggregation_started_at`, `aggregation_error_code` and `result_sha256` follow the pooling (see "Pooling the results").
- None of this is a TES state. Each hospital's `state` is. The TES API (see "The TES API") maps a version to the standard states without new ones: `open` → `RUNNING`, `canceling` → `CANCELING` (whatever the outcome, until every hospital has confirmed its cleanup; a hospital that never comes back leaves the version there, which blocks nothing), then by the outcome: `ready_for_aggregation` → `RUNNING`, `result_ready` → `COMPLETE`, `failed` → `EXECUTOR_ERROR` for a failure of the researcher's code or `SYSTEM_ERROR` (`invalid_task`, `image_not_approved`, `run_failed`, `internal_error`, `aggregation_timeout`), and `incomplete` or `canceled` → `CANCELED`, each with the reason or error code in metadata, as a rejected part is `CANCELED` with its `error_code` today.
- `versions` lists every version number of the study; only `GetStudy` sends it.
- `hospitals` is in `fed.sites` order. `phase`, `state` and `times` are each hospital's task phase, TES state and `<phase>_at` times, as in "Task phases and state". `error_code` is there for a rejected or failed part, and `scan_rules_version` and `scan_rules_sha256` for a part whose code was scanned (see "Code scan"). Result content never is, nor a hospital's result hash: a small result could be guessed from it.

### Cancelling a study version

`POST /api/FederatedTask/Cancel?id=<versionId>` cancels a whole study version. It needs the `orchestrator-admin` role. It gives the version the `canceled` outcome, reason `canceled_by_orchestrator` with `stopped_by` `orchestrator` (the admin's username is kept in the audit entry only), and cancels every unfinished part, in one save. TES cancel (`POST /v1/tasks/{id}:cancel`) does the same: by DAAMS's client it is recorded as `canceled_by_researcher`, by the orchestrator admin as `canceled_by_orchestrator`. Halting (below) also stops a version this way. A 200 response is the version, as `GetStudyVersion` returns it. There is no cancel of one hospital's part from the API. Cancelling a version that is already `canceled`, by an admin or because its permit ended, answers 200 with the version unchanged and no new audit entry.

- A `queued` part, which no hospital has picked up, moves straight to `canceled`. If the Agent picked it up at the same moment, its `running` report is refused, and it does not run the task.
- A `running` or `waiting_for_output_approval` part moves to `canceling`. It stays in `GetPendingTasksForTre` (listed first, even if the TRE was renamed since) until the hospital confirms. A TRE rename does not fail it. There is no give-up: the confirmation means the hospital closed the review and removed the result, so a hospital whose Agent never comes back leaves its part, and the version, `canceling`. That blocks nothing, and the part can never release.
- Final parts keep their phase. A version with every part final after the cancel is `ended`; one with a part still `canceling` is `canceling`. Either way it no longer blocks a new version of the study.
- A version already cancelled: 200, nothing changes. A version `ready_for_aggregation` is cancelled too: nothing is pooled, and the aggregator's later report is refused. A version with another outcome (`incomplete`, `result_ready` or `failed`): 409 `task_already_finished`. A version whose parts are all final but which the sweep has not decided yet is cancelled. An unknown version ID: 404 `study_not_found`.

While a task is `canceling`, Submission refuses every `ReportResult` (an approved result, a rejection or an error) with 409 `task_canceling`, before any file is written. So a reviewer's decision made at the same moment as a cancel never releases the result: the task can only end `canceled`.

On a `canceling` task, the Agent:

1. stops and removes the run of the task's code, if there is one (a Docker error stops here, and the next poll tries again). This comes first so the old code stops even when the Egress app is unreachable, since a new version of the study may already be queued;
2. withdraws the review if it is still pending, so no decision is accepted any more, and closes the request in the Egress app (an Egress error stops here, and the next poll tries again);
3. deletes the saved result from `federated-outputs` (a store error stops here, and the next poll tries again);
4. reports `ReportProgress` with `canceled`. Before Submission accepts it, it deletes any result file stored for the task (one can exist if a cancel raced a result report). A storage error answers 503 `storage_unavailable`, and the Agent confirms again at the next poll.

Each part is safe to repeat, so if one fails the next poll does them again. The review record and its withdrawn marker stay in the TRE as the audit of what was reviewed; they hold no data.

### Halting a study version

`POST /api/FederatedTask/Halt?id=<versionId>` is how DAAMS's administrator stops a study through Lake Admin, or Lake Admin stops one whose permit was revoked. It needs `orchestrator-admin` (any study) or `federated-submitter` (its own studies; another submitter's is 404 `study_not_found`). It is not a TES route: TES cancel takes no body. The JSON body is one of:

- `{"type": "administrator", "administrator": "<name>", "reason": "<reason>"}`: the name (1 to 256 characters, no control characters) and the reason (1 to 2000 characters, no control characters except line breaks) are required, neither only spaces. The version gets reason `halted_by_administrator`, with `stopped_by` the name and `stop_reason` the reason.
- `{"type": "permit_revoked"}`: the version gets reason `permit_revoked`; any name or reason sent is ignored.

Another type, or missing or broken fields: 400 `invalid_task`, and nothing changes. (A body that isn't JSON gets ASP.NET's own 400.) Otherwise the version stops exactly as a cancel does: the outcome `canceled`, the same clean-up at each hospital, and an audit entry `study_halted` naming the caller (Lake Admin's account), the outcome reason (`halted_by_administrator` or `permit_revoked`), and the administrator's name and reason. A version that is already `canceled`, for any reason, answers 200 unchanged with no new audit entry. A version `ready_for_aggregation` (every hospital finished, nothing pooled yet) is stopped, and nothing is pooled. One that ended otherwise (`incomplete`, `result_ready` or `failed`), 409 `task_already_finished`.

### Pooling the results

Each hospital returns a partial result; the researcher's `aggregate(results)`, in the same file as `site_analysis`, combines them. It runs in the **aggregator**: the Agent image with `FederatedTaskSettings:Role = Aggregator` (see "Aggregator"), not Submission. Starting containers needs the Docker socket, which is root on its host, and Submission, which every hospital and admin talks to and which holds every released result, gets none.

1. The sweep marks a version `ready_for_aggregation` (see "Studies and versions") and records `ready_at`.
2. The aggregator polls `GET /api/FederatedAggregation/GetPendingAggregations` (role `federated-aggregator`), oldest first. Each job has the version's ID, study, number, the task as submitted, `code_sha256`, and `results`: each released hospital's stored file as it is, encrypted to the aggregator's key (crypt4gh, base64), in `fed.sites` order, with the hash its reviewer approved (`resultSha256`) and the hospital, task, operation and dataset it must match. Submission reads none of them. **First, on every poll, the aggregator decrypts each result with its private key, checks that the plaintext's SHA-256 is the approved one, and validates the document as `ReportResult` used to** (`result_unreadable` when a result can't be decrypted or its hash differs, `invalid_result` when the document isn't valid; nothing runs). **Then it checks each hospital's signature**: the job gives each result its `signature`, its `signatureKid`, that key's public JWK from the registry's history (`keyJwk`), and `keyCompromised`. The signature must verify with that key over the ciphertext's and the dataset's hashes (the plaintext is checked against the approved hash on its own), and the key must not be removed as `compromised`. A key removed as `rotated` after the release still holds. If a check fails, the version fails with `invalid_signature`, and nothing runs. From the plaintexts it builds `resultsJson` (each `result.value`) and the ACRO evidence, and it sends each hospital's `n` and dataset SHA-256 with every report after that (`HospitalsJson`), which Submission stores for `hospital.<tre>.n` and the audit. The plaintexts stay in the aggregator's memory and are staged for the run only as `resultsJson`, as before.
3. The aggregator recomputes the code's SHA-256 and compares it with `code_sha256` and the task's `fed.code_sha256` (a mismatch fails with `invalid_task`, and nothing runs). It adds up the hospitals' `n` (from `resultsJson`, not from `aggregate()`): below `SmallNumberMinimum` (see "Aggregator"; default 10) the version fails with `small_numbers` and nothing runs. A study that names one hospital (`fed.sites`), one released result and code with no top-level `def aggregate(`: nothing runs. The aggregator builds the pooled document from that result (`value` is the hospital's `result.value`, `n` its `n`), pools its ACRO tables and reports `aggregated` as in step 4. The image check and the scan below guard running code here, so they don't apply. It checks the task's image against its own `ApprovedImages` (`image_not_approved`), and scans the code with its own rule file (`ScanRulesPath`, default `ScanRules/default.yaml`; see "Code scan"). It doesn't rely on the hospitals' scans: each hospital sets its own rules, and one hospital's looser rules must not decide what runs at the orchestrator. Code the scan refuses fails with `unsafe_code` and nothing runs (the findings are in the aggregator's log only); a scan that can't run fails with `internal_error`; an unusable rule file leaves the version waiting until it is fixed. It reports `running`, stages only the code and `results.json`, and runs `run-analysis --aggregate /code/analysis.py /data/results.json /outputs/result.json` (see `runner/README.md`) under the same container rules and limits as at a hospital (see "Running a code task"): no network, read-only root, no logs kept, `MaxRunMinutes`.
4. On exit it reads `result.json` and reports with `POST /api/FederatedAggregation/ReportAggregation` (`multipart/form-data`: `VersionId`, `Phase`, `ErrorCode`, and the pooled document as file part `result`):
   - `aggregated` (the aggregator's report; the version's outcome becomes `result_ready`): before it reports, the aggregator pools the ACRO tables (see "Small numbers in the pooled result" below) and builds the pooled document. Evidence that does not match across hospitals fails with `invalid_result`; a pooled document over 65,536 bytes with `result_too_large`. Submission checks the pooled document (below) against the version, stores it under `studies/<versionId>/<sha256>.json` in `federated-results`, apart from the site results, and the outcome becomes `result_ready` with `result_sha256`.
   - `failed`: one of `invalid_task`, `image_not_approved`, `unsafe_code`, `code_error`, `invalid_result`, `result_too_large`, `timeout`, `out_of_memory`, `run_failed`, `internal_error`, `small_numbers`, `result_unreadable`, `invalid_signature`. Submission stores the code and a fixed message; it takes no text from the aggregator. For `code_error` only, the aggregator may send `ErrorLine`, the line of the researcher's file that failed, which is added to the message ("… (analysis.py line 7)") so the researcher can find the fault. It is a number: the exception's type, which the code can name, is not passed on. To see the full traceback, run `aggregate` in the SPE with `run-analysis --debug --aggregate` (see `runner/README.md`). A `results.json` the runner can't read is reported as `internal_error`, since the aggregator wrote it.
   - A report for a version that is no longer `ready_for_aggregation` gets 409 `task_already_finished`, except the same final report sent again (200).
5. The aggregator removes a run once its report is accepted. Its sweep also removes runs whose version is no longer pending, but only once they are older than twice `MaxRunMinutes`, as a hospital Agent does: Submission leaves a version out of a poll while its storage is briefly unreachable, and that run must survive. A report sent again is the same bytes (`completedAt` is when the run finished), so it is stored under the same key.
6. Nothing `aggregate()` writes (output, traceback, exception text) reaches Submission or its logs. The runner's own message goes to the aggregator's log only, as at a hospital.

Pooled document:

```json
{
  "schemaVersion": 1, "studyId": "study-001", "version": 2, "versionId": "5f0c9a52-…", "codeSha256": "<hex>",
  "sites": 2, "completedAt": "2026-11-25T15:00:00+00:00",
  "notes": [{ "code": "duplicates_possible",
              "text": "Pooled from several hospitals: a person treated at more than one of them can be counted more than once." }],
  "result": {
    "kind": "aggregate", "n": 240, "value": { "n": 240, "mean_age": 41.0 },
    "tables": [{ "method": "crosstab", "statistic": "count", "rows": ["north", "south"], "columns": ["F", "M"],
                 "cells": [[121, 91], [11, null]], "rowTotals": [212, 11], "columnTotals": [132, 91], "total": 223 }],
    "checks": { "minimum": 10, "withheldCells": 1, "valueChecked": false }
  }
}
```

`sites` is how many hospital results went in, never which. `notes` says how to read the result: fixed notes, each a `code` for programs (DAAMS words it in its own language) and an English `text` for people. For one hospital it is `[]`. From 2 hospitals, it is exactly the `duplicates_possible` note above: no person identifiers cross hospitals, so a person treated at several of them is counted at each. Submission refuses a pooled document whose `notes` are not exactly that. `result.n` must equal `result.value.n`. `tables` and `checks` are always there (`tables` is `[]` when the code made no ACRO tables). The same limits as a site result document apply (65,536 bytes, nesting at most 16 levels).

#### Small numbers in the pooled result

The researcher only ever gets the pooled result, so the small-number rules apply to it, after pooling, and not at each hospital: a cell of 3 at one hospital and 9 at another is a pooled cell of 12, which is safe to release. At the hospital nothing is withheld automatically; the hospital's reviewer approves the result, its ACRO evidence and the `aggregate()` that will combine it (see "Output approval"). The proposal for the research environment and the hospitals, with the trust model, is `docs/proposals/small-numbers-at-aggregation.md`.

- **ACRO tables** (`site_analysis(df, acro)`; see `runner/README.md`, "ACRO tables") are pooled by the aggregator in its own process, with no researcher code: the hospitals' labels are merged (a label missing at a hospital counts 0 there), counts and sums are added, and means are the pooled sum over the pooled count. A pooled cell whose count is below `SmallNumberMinimum` is withheld (`null`), with its sum or mean. A table never keeps exactly one withheld cell: the pooled `n` is released, so that cell would be `n` minus the others; the smallest released cell is withheld with it (secondary suppression). Labels are sorted (as numbers when all are numbers), never in the hospitals' order, which would show which hospital had a category. Count and sum tables get row, column and grand totals over the released cells only (`null` when none is released); mean tables get none. `checks.withheldCells` counts the withheld cells.
- **`aggregate()`'s values** (`result.value`) are not checked for small numbers: `checks.valueChecked` is always `false`, so the DAAMS export reviewer knows to check them.
- **The pooled `n`**: a study whose hospitals' `n` add up to less than the minimum is not pooled at all (`small_numbers`, step 3). It is not retryable.

The check protects against accidental disclosure. Code that pads the data it gives ACRO, or changes the evidence, can defeat it; only the reviewers, who see the code, catch that. Only the minimum threshold is applied; ACRO's dominance and p% rules on pooled sums and means come later. The minimum, `SmallNumberMinimum` (default 10), matches the research environment's ACRO threshold (`safe_threshold` 10 in the `thresholds.yaml` of the research environment's `jupyter-acro`, which the runner is built on), so researchers see the same rule in the SPE.

Results are values, never files: for a graph, `aggregate()` returns the data behind it (bins and counts, points), and the researcher draws it in the SPE. Learning over several rounds is not supported (`fed.round` is 1).

Stuck or broken pooling. A version that waits longer than `AggregationTimeoutMinutes` (default 24 hours) from `ready_at` fails with `aggregation_timeout`, so an aggregator that is down or misconfigured can't leave it waiting for ever. `POST /api/FederatedAggregation/RetryAggregation?id=<versionId>` (`orchestrator-admin`; on the dev stack, `./task.sh retry <version-id>`) puts a version that `failed` with `aggregation_timeout`, `run_failed` or `internal_error` back to `ready_for_aggregation`, with a new `ready_at`: the stored code and released results are the same, so a retry can only produce what the first run would have. Any other failure is the researcher's code, which would fail again, and gets 409. So does a version whose data permit has ended.

The permit's end. A version still `ready_for_aggregation` when its data permit ends is stopped (`canceled`, `permit_ended`) by the sweep or by the aggregator's next poll, whichever comes first. A report the aggregator sends after the end gets 409 `task_already_finished`, and nothing it sent is stored.

**Known limitation:** `aggregate()` is researcher code, so it could pass one hospital's result through unchanged. The hospital's reviewer sees `aggregate()` before approving, and DAAMS export approval checks the pooled result; `result.value` is marked as not checked for small numbers.

**Known limitation: subtraction across versions.** Each study version is pooled, checked and masked on its own; nothing compares it with the study's other versions. So two versions with the same code over different sets of hospitals can isolate one hospital: if version 1 pools A, B and C and version 2 pools A and B, the difference between their pooled results (counts, means, table cells, and the pooled `n`) is C's own, even though C's count is masked in each version (`hospital.<tre>.n`). The researcher receives every approved version, so this is open to them as well as to DAAMS's reviewer. Small-number checks and masking within one version can't close it; only adding calibrated noise to every released result (differential privacy) would, and that is not part of the PoC.

### Reading a pooled result

`GET /api/FederatedTask/GetStudyResult?id=<versionId>` (`orchestrator-admin`, or the submitter of the version; see "Who can call") returns the pooled document as the attachment `<versionId>.json`, with `X-Content-Type-Options: nosniff`, after checking its SHA-256 against `result_sha256`, as `GetTaskResult` does for a hospital's result. It serves only a key under `studies/<versionId>/`, checked on every read, so a hospital's own result is never served from here. Errors: 404 `study_not_found`; 404 `result_not_found` for a version with no pooled result (any outcome but `result_ready`) or a file missing from storage; 503 `storage_unavailable`; 500 `internal_error` when the stored file does not match its hash. Delivering the pooled result to researchers is 4.2.

### Audit trail

`GET /api/FederatedTask/GetStudyAudit?id=<versionId>` (`orchestrator-admin` or `orchestrator-auditor`) shows how a version's result was produced (plain JSON):

```json
{
  "study_id": "study-001", "version": 2, "version_id": "5f0c9a52-…",
  "submitted_by": "orchestrator-admin", "submitted_at": "…", "code_sha256": "<hex>", "deadline_at": "…",
  "outcome": "result_ready", "outcome_reason": "all_final", "outcome_message": "…", "outcome_at": "…",
  "ready_at": "…", "aggregation_started_at": "…", "aggregation_error_code": null, "result_sha256": "<hex>",
  "hospitals": [
    { "tre": "hosp-a", "task_id": "…", "result_ciphertext_sha256": "<hex>", "contributed": true,
      "signature_kid": "hosp-a:1", "key_fingerprint": "SHA256:<base64url>",
      "phases": [ { "phase": "queued", "at": "…" }, { "phase": "running", "at": "…" },
                  { "phase": "waiting_for_output_approval", "at": "…" }, { "phase": "released", "at": "…" } ],
      "cleanup": [ { "item": "dataset_copy", "action": "deleted", "sha256": "<hex>", "at": "…" },
                   { "item": "result", "action": "kept", "sha256": null, "at": "…" } ] },
    { "tre": "hosp-b", "task_id": "…", "result_ciphertext_sha256": null, "contributed": false,
      "not_contributed_reason": "rejected_at_output_approval",
      "phases": [ …, { "phase": "rejected_at_output_approval", "at": "…", "error_code": "rejected_by_reviewer" } ] }
  ],
  "audit_log": [
    { "type": "study_submitted", "user": "orchestrator-admin", "at": "…", "details": "{\"versionId\":\"…\",…}" },
    { "type": "aggregation_retried", "user": "orchestrator-admin", "at": "…", "details": "{…,\"after\":\"run_failed\"}" },
    { "type": "pooled_result_stored", "user": "service-account-federated-aggregator", "at": "…", "details": "{…,\"pooledResultSha256\":\"…\"}" }
  ]
}
```

For each hospital, `contributed` says whether its result went into the study's result (pooled, or released on its own when the study names one hospital). When it didn't, `not_contributed_reason` says why: `rejected_by_input_checks`, `rejected_at_output_approval`, `failed`, `timed_out` (its run hit `MaxRunMinutes`, or it was still working when the study's deadline passed; the deadline is recorded as `study_deadline` on its `canceling` or `canceled` phase, so this holds even if the version is stopped otherwise before it is pooled), `canceled` (the researcher, DAAMS's administrator, the permit or the orchestrator stopped the version, or too few hospitals could still release: outcome reason `minimum_unreachable`; also while its hospital is still confirming the cancel), `no_pooled_result` (it released, but the version ended without a result) or `not_finished` (the version has no outcome yet, or is waiting to be pooled). `result_ciphertext_sha256` is the SHA-256 of the file the hospital released, its result encrypted to the aggregator: the file name of the `released-key` the hospital records in its own bucket. The trail never shows the plaintext's hash, the ACRO evidence's hash (which the aggregator reports and Submission keeps), or a hash of the result in `cleanup`: a small result could be guessed from any of them.

`signature`, `signature_kid` and `key_fingerprint` are the hospital's signature on its release (over the ciphertext's and the dataset's hashes, never the plaintext's), the key it was signed with, and that key's fingerprint (absent without a release). If the key was removed later, `key_removed_at` and `key_removal_reason` (`rotated`, `compromised` or `expired`) say when and why. A result signed before its key was removed as `compromised` is for the reader to judge. `GetTask` shows `signature`, `signature_kid` and `result_ciphertext_sha256` in the task's metadata; the TES views show `signature_kid` only.

`cleanup` is the latest clean-up list the hospital reported (see "Reporting the clean-up"): `[]` when it had nothing to clean, and absent when it has not reported yet (a report still pending, or an Agent from before this change).

Each phase has `actor` (who made the change, see below) and, for a rejection or a failure, `error_message` next to `error_code`: the reviewer's reason for `rejected_at_output_approval`, otherwise the Agent's or Submission's message.

`trail` is everything that happened to the version, in one list in time order: the `audit_log` entries and every hospital's phase changes. At the same instant an entry comes before a phase change; then each kind by id, so every read gives the same order:

```json
"trail": [
  { "at": "…", "type": "study_submitted", "actor": { "kind": "user", "name": "service-account-daams" }, "details": "{…}" },
  { "at": "…", "type": "phase_changed", "actor": { "kind": "user", "name": "service-account-daams" }, "tre": "hosp-a", "task_id": "…", "phase": "queued" },
  { "at": "…", "type": "phase_changed", "actor": { "kind": "hospital", "name": "hosp-b" }, "tre": "hosp-b", "task_id": "…",
    "phase": "rejected_at_output_approval", "error_code": "rejected_by_reviewer", "error_message": "<the reviewer's reason>" },
  { "at": "…", "type": "outcome_decided", "actor": { "kind": "orchestrator", "name": "orchestrator" }, "details": "{…,\"outcome\":\"ready_for_aggregation\",…}" },
  { "at": "…", "type": "result_read", "actor": { "kind": "user", "name": "service-account-daams" }, "details": "{…,\"sha256\":\"…\"}" }
]
```

The actor of every item, and of every `audit_log` entry (`actor`):

| `kind` | `name` | For |
|---|---|---|
| `user` | The token's `preferred_username` | A call by a person or DAAMS's client: submit (and the hospitals' `queued`), cancel, halt (and the hospitals' `canceling`), retry, a TRE rename (the parts it fails), each read of a result |
| `hospital` | The TRE name | The phases a hospital reports, its clean-up report |
| `orchestrator` | `orchestrator` | Submission deciding on its own: the study's outcome, the deadline (the hospitals' `canceling`), the aggregation timeout, the permit end (also when the aggregator's poll finds it) |
| `aggregator` | The aggregator's `preferred_username` | The aggregation starting, failing, and the pooled result stored |

Rows from before the actor was recorded get one when read: a `queued` phase is the submitter's; `canceling` (or `canceled` straight from `queued`) is `stopped_by`'s, or the orchestrator's when that is empty or `orchestrator`; a `failed` with `tre_renamed` is the orchestrator's; any other phase is the hospital's. An entry with no user is the orchestrator's, a stored pooled result the aggregator's, a clean-up report the hospital's.

`audit_log` is the version's entries from the audit log below, oldest first. It keeps a retried aggregation visible (which failure it followed, and who retried) after the version's own fields have moved on, and shows who cancelled.

Without a stored result, `result_sha256` is null and `outcome`, `outcome_reason` and `aggregation_error_code` say why. Reviewer names are not included: they stay in each hospital's review record (`federated-outputs/<taskId>.review.json`); the orchestrator records the decision and its time. `submitted_by` is the submitter's `preferred_username`, recorded from versions submitted after this change.

Audit log. Submission also writes an entry to its audit log (`AuditLogs`) in the same save as each change: `FederatedStudySubmitted` (Enqueue and TES submit), `FederatedStudyCanceled` (Cancel and TES cancel), `FederatedStudyHalted` (Halt), `FederatedPooledResultStored` (with the pooled hash), `FederatedAggregationRetried`, `FederatedCleanupReported` (`cleanup_reported`, with the hospital, the task and the items), `FederatedOutcomeDecided` (`outcome_decided`: the sweep or the aggregator decided the version's outcome; with `outcome`, `outcome_reason` and `error_code`), `FederatedAggregationStarted` (`aggregation_started`), `FederatedResultRead` (`result_read`: `GetStudyResult` served the pooled result; with its `sha256`) and `FederatedHospitalResultRead` (`hospital_result_read`: `GetTaskResult` served one hospital's result; with the hospital, the task and the `sha256`) and `FederatedReleaseRefused` (`release_refused`: a hospital's release refused for its signature, `invalid_signature`; with the hospital, the task and the reason). Each has the user from the token (none for the orchestrator's own decisions), the caller's IP, the actor (`actor`), and the version ID, study and version number as JSON in `HistoricFormData`; a stop also holds its `reason`, `stoppedBy` and `stopReason`. A read is recorded only when the file is served, and before it is: if the entry can't be saved, the route answers 503 `storage_unavailable` and serves nothing.

Retention. Audit entries and the hospitals' phase changes are kept at least `FederatedTaskSettings:AuditRetentionDays` (default 365; Submission refuses to start below 365). The setting states a minimum: nothing deletes them, before or after. To read every study's trail, list the versions with `GET /v1/tasks` (as `orchestrator-admin`: every version, in any state, newest first) and read each one's `GetStudyAudit`.

### Reporting a result

`POST /api/FederatedTask/ReportResult` is `multipart/form-data`.

| Field | Rule |
|---|---|
| `TaskId` | The task GUID. |
| `State` | `COMPLETE`, `CANCELED`, `EXECUTOR_ERROR` or `SYSTEM_ERROR`. |
| `RejectedAt` | `CANCELED` only, and required there: `input_checks` or `output_approval`. Any other value is 400 `invalid_task`. It is not allowed with another state. |
| `ErrorCode`, `ErrorMessage` | Error states and `CANCELED`. See the limits above. A rejection (`CANCELED`) also needs a non-empty `ErrorMessage`. |
| `DatasetSha256` | Any state. 64 lowercase hex characters. The SHA-256 of the dataset the code read, when the Agent has it. |
| `Signature` | `COMPLETE` only, and required there: the hospital's signature on the release (see below). |
| `ScanRulesVersion` | Optional, any state. The version of the code-scan rules the task was checked with (see "Code scan"). At most 64 characters, no control characters. |
| `ScanRulesSha256` | Optional, any state. The SHA-256 of that rule file. 64 lowercase hex characters. |
| `result` (file) | Required for `COMPLETE`. Not allowed for `CANCELED` or an error state. One file only. |

On `COMPLETE` the result file is the only content Submission accepts, with one exception: `ScanRulesVersion` and `ScanRulesSha256`. They are form fields, not part of the result document, so recording the rules does not change the bytes the reviewer approved. The Agent sends both on every final report after the scan ran (released, failed or rejected, including the scan's own rejection), and neither for a task refused before the scan (`invalid_task`, `image_not_approved`).

A report is accepted from any phase that is not final, so a `queued`, `running` or `waiting_for_output_approval` task can be finished. `COMPLETE` moves the task to `released`. `CANCELED` moves it to `rejected_by_input_checks` or `rejected_at_output_approval`, as `RejectedAt` says. `EXECUTOR_ERROR` and `SYSTEM_ERROR` move it to `failed`.

Submission checks the caller first. Only the Agent service account of a TRE is accepted: the token `azp` is the TRE's Keycloak client id, and `preferred_username` is `service-account-<clientId>`, with role `tre-admin`. Anyone else gets 403, whatever the request holds. The TRE comes from the token, never from the form or the file. A request over 73728 bytes is rejected by the framework with 400 `invalid_task`, before this check.

The `result` file:

- It is the result document encrypted with crypt4gh to the aggregator's key (see "Encryption" under "Result document"), at most 66,560 bytes, or the answer is 400 `result_too_large`.
- With it, the field `ResultSha256`: the approved plaintext's SHA-256 (64 lowercase hex), or the answer is 400 `invalid_result`; and `DatasetSha256`, the dataset's SHA-256, when the Agent has it.
- And the field `Signature`: a compact JWS (`ES256`, `kid` the hospital's key, for example `hospital-a:1`) over the release statement `{ "task_id", "tre", "ciphertext_sha256", "dataset_sha256", "iat" }` (`docs/node-contract.md`, obligation 10). The Agent signs it with the key it logs in with. Submission checks it against the hospital's current keys in the registry (see "Node keys") and checks each claim against the request: `ciphertext_sha256` against the uploaded bytes, the others against the form and the task. A statement with any other claim (an old one with `result_sha256`, the plaintext's hash) is refused too, so the stored signature never reveals that hash. If a check fails, the answer is 400 `invalid_signature`, and nothing is stored. Submission stores the signature and its `kid` with the result.
- Submission can't read the document. The Agent checks it before review (UTF-8 JSON, nested at most 16 levels, no duplicate property names, matching the task: `taskId`, `tre`, `studyId`, `operation`, `dataset`), and the aggregator checks it again after decrypting (`invalid_result`).
- The file name of the upload is ignored. Submission builds the storage key itself.

A 200 response has `result`, `result_bucket`, `result_key`, `result_sha256` and `signature_kid`. The last four are only for `COMPLETE`. A release sent again after a lost answer carries a new signature (new ciphertext); it gets the 409 described below, and the first signature stays stored.

If Submission cannot write the file, it answers 503 `storage_unavailable` and the task keeps its phase. If the Agent gets 400 `invalid_result` or `result_too_large`, it sends a follow-up `EXECUTOR_ERROR` report with the same code. A 409 for a `released` task carries `result_sha256` and `result_key`, because the Agent cannot call `GetTask`. The Agent compares the sha256 with its own copy and, if they are equal, tags the TRE copy with the key. The Agent only gets this 409 when two reports for the same task race. It does not ask again later.

The tag can be missing on a released file. This happens when the Agent does not get the 200 (a timeout after Submission saved the result, or an Agent restart), or when tagging fails. Submission then has the task as `released` and never gives it to the Agent again, so nothing adds the tag later. A missing tag does not mean the file was not released. To check, compare the TRE copy's SHA-256 with `result_sha256` from `GetTask`.

Planned follow-ups:

- Re-tag released TRE copies that have no `released-key`.

## Output approval

Every computed result is reviewed at the hospital before it leaves the TRE. The review happens in the Data Egress app (`Egress/`, forked from DARE-Control). Native 5S-TES outputs are reviewed in the same app.

Registering. After the Agent saves the result, it writes the review record (below) as pending, then calls the Egress API's `POST /api/DataEgress/AddNewDataEgress` with the task ID as `SubmissionId`, the kind `federated`, the study ID, the image and command followed by the researcher's code, the result bytes and their SHA-256. The Egress app keeps its own copy of the bytes, so the reviewer reads exactly what was registered, and the Egress app needs no access to `federated-outputs`. It keeps that copy and the code only while they may be needed: once the decision has reached the Agent (or the Agent refused it for good), it clears them after `FederatedReviewSettings:KeepResultDays` (default 30) of the Egress API, and a request the Agent withdrew is cleared at once. The request, decision, reason and SHA-256 stay, and the review page says the result was removed. The job runs at startup and then every hour. It refuses the registration (400) if the SHA-256 is not the hash of that UTF-8 text. A second registration of the same task is accepted as already done. Then the Agent writes the registration marker (below) and reports `waiting_for_output_approval`. If one of these fails, the task keeps its phase and the next poll goes on from where it stopped. If the registration keeps failing (the Egress app is down, unreachable or refuses it) for `EgressUnreachableGiveUpMinutes` (default 1440, one day) since the result was first sent for review, or since the Agent started if that is later, the task fails with `SYSTEM_ERROR` and `internal_error`. Its review is withdrawn first (see "Withdrawing"), because the Egress app may have saved the request even though the call failed. Each poll fetches one token for all its registrations.

The Agent calls the Egress API with a client-credentials token of its own Keycloak client in the Egress realm (`FederatedEgressSettings:BaseUrl`, `ClientId` and `ClientSecret`; the service account has the role `tre-admin`), at `ApiEndpoints:EgressApiUrl`. This section is separate from `DataEgressKeyCloakSettings`, which native egress uses, and has no defaults. If any of the three is not set, the Agent does not register the result. It logs an error once per poll and the task keeps its phase.

Deciding. The reviewer sees the study, the researcher, the data permit and the number of hospitals, as the orchestrator sent them; the result, with each ACRO table as a table (cells under 10 people highlighted, `ReviewResult.SmallCellMinimum`), the values the code returned, the raw JSON and its SHA-256; and the code (the image and command, then the researcher's `analysis.py` itself). In a study with one hospital (`fed.hospitals` is 1), the page says instead "Your result is released on its own": the result is not combined with other hospitals' results, and is released after the small-number checks at the orchestrator and the DAAMS review; it shows `aggregate()` too if the code defines it (or says that it runs but could not be shown on its own), and that values outside ACRO tables are not checked automatically. Otherwise, under the code, "How your result will be combined" shows the researcher's `aggregate()` on its own, with a statement that ACRO tables are checked for small numbers after the hospitals' results are combined, before the researcher sees anything: nothing is withheld at the hospital, so the reviewer decides knowing how the result will be used (see "Small numbers in the pooled result"). The function is taken from the code from the line `def aggregate(` to the next line at column 0. It is shown only when the code defines it once and names `aggregate` nowhere else (Python runs the last binding, so a first definition could be a decoy); otherwise the page says so and points to the full code. The page also says that values outside ACRO tables are not checked automatically. The reviewer decides with "Approve and release" or "Reject…", which asks for the reason; a rejection needs one. The Egress app saves the decision first, then calls the Agent's `POST /api/Submission/EgressResults` with the reviewer, the decision time, the reason and the SHA-256 of the bytes the reviewer saw. If that call fails, the Egress API sends the stored decision again once a minute until the Agent takes it, and the request stays in the "Unprocessed" list until then. The reviewer who made it can also send it again with Complete & Close. A saved decision cannot be changed: if the form differs from it, the Egress app refuses and names the stored decision. A 400, 404 or 409 from the Agent's own `EgressResults` handler is final: its body carries `"refusal": "final_refusal_by_tre_agent"`, and the Egress app then closes the request with "The TRE refused this decision", shows that on its page and stops sending it. The same status without that marker (from a proxy, an ingress or a wrong `TreAPISettings:Address`), network errors and other answers are retried. Only one decision per request is saved: the request rows carry Postgres's `xmin` row version, so if two reviewers complete the same request at once, the later save fails and that reviewer gets "This request was just decided by someone else". A stored decision that has not reached the Agent yet can be sent again only by the reviewer who made it.

For a federated task, `EgressResults` accepts the decision only from the Egress app's own login: the account named in `FederatedTaskSettings:EgressAccount`, with role `data-egress-admin`. Any other caller with a GUID `SubId`, `tre-admin` and other `data-egress-admin` accounts included, gets 403 before the task is looked up, so it cannot tell whether a task has a review. Otherwise it returns 404 for a task with no review record, 400 for a decision with no reviewer, time or SHA-256, or a rejection without a reason, and 409 for a SHA-256 that differs from the registered one, a decision that differs from one already recorded, or a task that was withdrawn. The same decision sent again is accepted with no change. After recording the decision, it queues a Hangfire job (`ActOnDecision`) that releases or rejects the task at once, so a decision does not wait for the task to come up in the poll, which hands out at most 50 tasks. The job is retried if it fails, and the poll acts on a recorded decision too. A `SubId` that is not a GUID runs the native code as before. A GUID with no review record gets 404 and never runs the native code.

The Egress app logs in to the TRE realm with a user that has `data-egress-admin` (stored with `TreCredentials/UpdateCredentials`), with a client whose tokens carry an audience the Agent accepts (`TreKeyCloakSettings:ValidAudiences`).

### Review record

The Agent keeps the review in the TRE bucket next to the result, as `federated-outputs/<taskId>.review.json`. It survives a restart and is readable by custodians with `federated-outputs-read`. It is shaped as a 5S-Crate 0.4 `DisclosureCheck`:

```json
{
  "@type": "AssessAction",
  "additionalType": "https://w3id.org/shp#DisclosureCheck",
  "actionStatus": "http://schema.org/CompletedActionStatus",
  "object": { "sha256": "ae28cc6d7117376e2245e59e139d2a58cea8b65d5bf69de921210decfa84054b" },
  "startTime": "2026-11-11T22:54:09.8825703+00:00",
  "endTime": "2026-11-11T22:54:35.9042277+00:00",
  "agent": "reviewer",
  "description": null
}
```

- `actionStatus` is `PotentialActionStatus` while waiting, `CompletedActionStatus` on approval and `FailedActionStatus` on rejection.
- `object.sha256` is the SHA-256 of the registered result. Only a file with this hash is released.
- `startTime` is the registration time, `endTime` the decision time, and `agent` the reviewer.
- `description` holds the reason. schema.org defines it; the 5S-Crate profile does not, so it is our extension.

After the Egress app accepts the registration, the Agent writes an empty object `federated-outputs/<taskId>.registered` next to the record. A pending record without this marker is registered again at the next poll. A decided record needs no marker, because the decision came from the Egress app.

The bucket has no conditional write, so the poll and the Egress decision never write the same object. The poll (which never runs twice at once) writes the review record only once, as pending, before it calls the Egress app. After that, only the Egress decision writes the record, and the poll writes only the marker. A decision that arrives while the poll registers the task is never overwritten. A record from an older version can have a `registered` field; the Agent ignores it.

Once a result has a review record, it is never computed again. If the saved result is gone, a rejection is still reported as a rejection, and anything else as `result_changed_after_review`.

Withdrawing. If the saved result changes or disappears while its review is still pending, or its registration gives up, the Agent first writes an empty object `federated-outputs/<taskId>.withdrawn`, then asks the Egress app to close the request (`POST /api/DataEgress/WithdrawEgress` with the task ID and a reason), then reports the failure: `result_changed_after_review` when the result changed, `internal_error` when registration gave up. If that report does not get through, the next poll reports it again; a withdrawn review is never registered again. A closed request leaves the reviewers' queue and cannot be decided; its page shows the reason. If the Egress app cannot be reached, the task still fails: the marker makes `EgressResults` refuse any later decision with 409, and the review record stays pending.

## The TES API

DAAMS, or any GA4GH TES 1.1 client, submits, follows, lists and cancels studies with the standard TES routes. They serve federated studies only: the 5S-TES native tasks are not served (see `docs/5s-tes-fork.md`). Every route except `GET /v1/service-info` needs the role `orchestrator-admin` or `federated-submitter` (see "Who can call" below); the two read routes also accept `orchestrator-auditor`, and a hospital's Agent (role `tre-admin` and the TRE's own service account), which sees only its own parts; any other `tre-admin` caller, such as a hospital's human admin, gets 403: that is how a node fetches its work (`docs/node-contract.md`). A call without a token gets 401. No route returns result content.

| Route | What it does |
|---|---|
| `GET /v1/service-info` | Anonymous. Names the service ("SPMS federated TES") and, in `description`, the profile: TES 1.1, federated studies only, the required and optional `fed.*` tags. |
| `POST /v1/tasks` | Submits a study version: the same rules, refusals and audit entry as `Enqueue` (see "Flow" and "The federated TES profile"). Returns `{ "id": "<versionId>" }`. A task without a `fed.sites` tag gets 400 `invalid_task` ("this TES service accepts federated studies only"). Nothing is stored for a refused task. |
| `GET /v1/tasks/{id}` | A study version by its version ID, as one TES task (below); or one hospital's part by its task ID (a hospital's login: only its own parts), as `GET /api/FederatedTask/GetTask` returns it but without `result_bucket`, `result_key`, `result_ciphertext_sha256` and `signature`: a small result could be guessed from its hash, and TES clients sit close to the researcher. Unknown: 404 `task_not_found`. |
| `GET /v1/tasks` | With a hospital's login: that hospital's unfinished parts, most urgent first, at most 50, no paging (how a node fetches its work). With an admin's: study versions, newest first, as TES tasks; with a submitter's, only its own versions. For admins and submitters, `name_prefix` filters on the task's name, `page_size` is 1–2047 (default 256) and `page_token` is the `next_page_token` of the previous page. `state`, `tag_key` and `tag_value` filter both (for a hospital, within its 50 parts). Hospital parts are not listed; they are in their version's metadata. |
| `POST /v1/tasks/{id}:cancel` | Cancels a study version, as `Cancel` does (see "Cancelling a study version"); answers `{}`. A version that is `incomplete`, `result_ready` or `failed`: 409 `task_already_finished`. A hospital's task ID: 400 `invalid_task`, naming its version, which is what to cancel. |

#### Who can call

- **The orchestrator admin** (`orchestrator-admin`) can call every route and sees every study.
- **A submitter** (`federated-submitter`; DAAMS's Keycloak client) can submit (`POST /v1/tasks`), read (`GET /v1/tasks/{id}`), list (`GET /v1/tasks`) and cancel (`POST /v1/tasks/{id}:cancel`) its own study versions and their hospitals' tasks, fetch their pooled result (`GET /api/FederatedTask/GetStudyResult`) and halt them (`POST /api/FederatedTask/Halt`, see "Halting a study version"). Every other route is the admin's: a hospital's own result (`GetTaskResult`), the audit, and the other `/api/FederatedTask` routes.
- **Ownership** is recorded at intake as the token's Keycloak subject (`sub`), the account's fixed id, not its username. A version recorded before submitters existed has no owner and is the admin's only.
- **Another submitter's study is not found:** a version, a hospital's task or a pooled result of another submitter gives 404 (`task_not_found`, or `study_not_found` on `/api/FederatedTask`), never 403, so a caller can't tell it exists. Submitting a new version of a study someone else owns also gives 404 `study_not_found`, checked before the permit and the open-version rule, so the answer never depends on DAAMS. A `fed.request_id` already used by another submitter gives 409 `request_id_conflict`, without the other version's ID.
- **The auditor** (`orchestrator-auditor`) reads every study, its hospitals' tasks and its audit trail (`GET /v1/tasks`, `GET /v1/tasks/{id}`, `GetStudy`, `GetStudyVersion`, `GetTask`, `GetStudyAudit`, `GET /api/FederatedKeys/List`), and nothing else: no result, no submission, no cancel. See `docs/orchestrator-access.md`.
- **A token with both roles** is the admin.
- **A study keeps its owner:** a version the admin adds to a submitter's study stays the submitter's, so the submitter still sees it and can submit the next one.
- **Not TES:** fetching the pooled result and halting a study (`POST /api/FederatedTask/Halt`) are routes of their own. TES has no call to fetch an output (it writes outputs to a URL the client names) and its cancel takes no body.
- **Authentication** is OAuth 2.0: the submitter gets a token with the client-credentials grant and sends it as a bearer token. The client needs an audience mapper for `Orchestrator-API`, as Submission checks the audience. Setting it up: see "DAAMS's client" under "Setup".

`view` (`MINIMAL`, the default; `BASIC`; `FULL`) works as TES defines it: MINIMAL is `id` and `state` only; BASIC leaves out `inputs[].content` (the code); FULL has everything. Another value: 400. Errors use the federated error body (`error_code`, `error_message`; see "API errors"), except a request ASP.NET cannot read at all (a body that is not a TES task, or a `page_size` that is not a number), which gets ASP.NET's own 400 problem details.

A study version as a TES task: the task as submitted (name, tags, executors, inputs, resources), `id` the version ID, `creation_time` the submission time, and `state` from the version's state and outcome: `open` → `RUNNING`; `canceling` → `CANCELING`; then `ready_for_aggregation` → `RUNNING`, `result_ready` → `COMPLETE`, `failed` → `EXECUTOR_ERROR` when the researcher's code failed (`code_error`, `invalid_result`, `result_too_large`, `timeout`, `out_of_memory`, `unsafe_code`, `small_numbers`) or `SYSTEM_ERROR` otherwise (`invalid_task`, `image_not_approved`, `run_failed`, `internal_error`, `aggregation_timeout`, `result_unreadable`), and `incomplete` or `canceled` → `CANCELED`. `logs[0].metadata` holds `study_id`, `version`, `version_state`, `deadline_at`, and when set `permit_ends_at`, `outcome`, `outcome_reason`, `outcome_message`, `outcome_at`, `stopped_by`, `stop_reason`, `error_code` (the aggregation's, when it failed), `error_line` (where `aggregate()` failed, when known) and `result_sha256`, then for each hospital in `fed.sites` order `hospital.<tre>.task_id` and `hospital.<tre>.phase`, and `hospital.<tre>.n` once the version has an outcome and the hospital released (masked below the minimum, see "What DAAMS reads").

Conformance. GA4GH's TES compliance suite, run against the dev stack (`dev/federated/tes-conformance/`): with each submitted task replaced by a valid federated study, 145 checks pass and 2 fail by design (a test that expects exactly its own tags, while a federated task also carries the `fed.*` tags; and one whose body the harness replaces). As published, every failure is the suite submitting a generic task, which this service refuses. So the claim is: GA4GH TES 1.1 for submission, status, listing and cancellation, restricted to a federated task profile. The service-info `id`, `organization` and `version` are `FederatedTaskSettings:ServiceId`, `OrganizationName`, `OrganizationUrl` and `ServiceVersion`; set them per deployment. `ListTasks` also takes TES 1.1's `state`, `tag_key` and `tag_value` filters (a key without a value matches any value; every pair must match). The TES 1.1 task fields `ignore_error`, `streamable` and `path_prefix` are refused by the profile.

Idempotent submission. A submission may carry `fed.request_id`, its submitter's key (1 to 128 letters, digits or `. _ : -`), on both routes. A later submission with the same key and the same task (byte for byte as stored, after Submission clears the fields it sets itself: the same code, dataset, image, resources and tags, with `fed.sites` in the same order) gets the same version ID back and stores nothing, even while that version is still open, so a client that retries after a timeout never creates a second study. The same key with anything different gets 409 `request_id_conflict`. Each key is stored with its version.

### What DAAMS reads

This is the contract DAAMS builds against; tests fail when a field or code changes. DAAMS keeps the version ID that `POST /v1/tasks` returns. In the other direction, intake reads DAAMS's permit answer for every study, including `hospitals` (`taxNumber`, `datasets`): a federated study's permit must list them, or the study is refused with `permit_mismatch` (see "The data permit check").

**A study version**, `GET /v1/tasks/{versionId}`: the task as submitted, so its `tags` always hold `fed.study_id`, `fed.permit_id` and `fed.requested_by`; `state`, mapped as above; and in `logs[0].metadata`:

| Field | When |
|---|---|
| `study_id`, `version`, `version_state` (`open`, `canceling`, `ended`), `deadline_at` | always |
| `permit_ends_at` | when the data permit has an end date: the end of its last day (UTC); the deadline is never later |
| `hospital.<tre>.task_id`, `hospital.<tre>.phase` | always, one pair per hospital in `fed.sites` |
| `hospital.<tre>.n` | once the version has an outcome (no other hospital can release then, so the figures never change and an earlier read can't undo the masking), for each hospital that released and whose result the aggregator decrypted (only the aggregator can read it, so a version that ends without reaching the aggregator, such as `incomplete`, shows none): how many people its result is based on, or `"<minimum"` (`"<10"` by default) when fewer than the minimum (`FederatedTaskSettings:SmallNumberMinimum`). The pooled result's n is the sum of the released ones, so when exactly one hospital is below the minimum, the next-smallest is also shown as `"masked"`: subtraction then gives only the sum of two. For the research environment's reviewer in Lake Admin only: it must never reach the researcher or the SPE results folder, as each hospital approved its result to be combined, not released alone. Never a hospital's values. |
| `outcome`, `outcome_reason`, `outcome_message`, `outcome_at` | once the version has an outcome |
| `stopped_by`, `stop_reason` | when a named person stopped the version: DAAMS's administrator's name and reason (`halted_by_administrator`), or `orchestrator` with no reason (`canceled_by_orchestrator`) |
| `error_code` | when aggregation failed |
| `error_line` | when aggregation failed with `code_error` at a known line: the line of `analysis.py` where the researcher's `aggregate()` failed (the same line as in `outcome_message`). A hospital's failure never carries a line: the code runs on its data before any review. |
| `result_sha256` | once the study's result is stored (pooled, or one hospital's released as it is); DAAMS checks the file `GetStudyResult` returns against it |
| `result_notes` | once a result pooled from 2 or more hospitals is stored: the codes of its notes, comma-separated (today only `duplicates_possible`), the same as the `notes` in the pooled file. DAAMS shows each in its own words, with the result in the research environment's review screen and in the study summary. Suggested wording for `duplicates_possible`: "Pooled from several hospitals: a person treated at more than one of them can be counted more than once." Never set for a one-hospital study. |

For a study summary, DAAMS reads the version's `outcome` first. Once a version has an outcome, its `version_state` is `canceling` while a hospital is still stopping its part, then `ended`, and its TES `state` is `CANCELING` until then, whatever the outcome. This happens with any outcome: parts are cancelled when the deadline passes, when too few results can still be released, and when an admin cancels. So `canceling` (and TES `CANCELING`) only says that hospitals are still stopping; it does not mean an admin cancelled the version.

| DAAMS shows | `outcome` | `version_state` | TES `state` once `ended` |
|---|---|---|---|
| Running | (none) | `open` | `RUNNING` (while `open`) |
| Running (being pooled) | `ready_for_aggregation` | `canceling` or `ended` | `RUNNING` |
| Result ready | `result_ready`, with `result_sha256` | `canceling` or `ended` | `COMPLETE` |
| Incomplete: no result | `incomplete` (`outcome_reason` says why, for example `minimum_unreachable` or `timeout_below_minimum`) | `canceling` or `ended` | `CANCELED` |
| Failed | `failed`, with `error_code` | `canceling` or `ended` | `EXECUTOR_ERROR` or `SYSTEM_ERROR` |
| Stopping, then stopped | `canceled`; `outcome_reason` says why: `canceled_by_researcher` (the researcher), `halted_by_administrator` (DAAMS's administrator, with `stopped_by` and `stop_reason`), `permit_revoked`, `permit_ended`, or `canceled_by_orchestrator` | `canceling`, then `ended` | `CANCELED` |

`outcome_message` is a sentence for people saying why the version ended. An outcome DAAMS doesn't know is shown with that message.

**A study with one hospital**: when the study's `fed.sites` names one hospital, its result is not pooled: `GetStudyResult` returns that hospital's result as its reviewer released it on its own (after the same checks as a pooled one). The research environment's review should say so. A study with several hospitals is always pooled from at least two released results.

**By study**: `GET /v1/tasks?tag_key=fed.study_id&tag_value=<studyId>&view=BASIC` lists the study's versions, newest first, each with its metadata; the first is the current one.

**By permit**: `GET /v1/tasks?tag_key=fed.permit_id&tag_value=<permitId>&view=BASIC` lists every version of every study under the permit, newest first. The permit number matches ignoring case, as in DAAMS. The first version of each `fed.study_id` in the list is that study's current one. The `page_token` is a position in the list, so a version submitted between two page reads shifts the list by one: DAAMS sees one version twice and misses the new one until its next listing. A listing that must not miss a new version reads with a `page_size` large enough for one page (up to 2,047), or starts again from the first page. For a timeline, each version gives its `version`, `fed.code_sha256` (in its tags), `creation_time` (when it was submitted), `deadline_at` and, once it ended, `outcome` and `outcome_at`; each hospital's times (`queued_at`, `running_at`, …) are on its own task, `GET /v1/tasks/{hospital.<tre>.task_id}`. Both pairs can be combined (`tag_key=fed.permit_id&tag_value=…&tag_key=fed.study_id&tag_value=…`). The study and permit filters run on stored columns, so they match a version whatever case its submitter used for the tag keys; `page_size` (up to 2047) and `page_token` page through a long list.

**A hospital's task**, `GET /v1/tasks/{taskId}` (the `hospital.<tre>.task_id` above), in `logs[0].metadata`:

| Field | When |
|---|---|
| `phase`, `round` | always (see "Task phases and state") |
| `<phase>_at` | for each phase reached, the time it was first reached |
| `error_code`, `error_message` | on a refusal or a failure (see "Error codes") |
| `dataset_sha256`, `scan_rules_version`, `scan_rules_sha256` | once the hospital has recorded them |

No hospital result's hash or location is ever returned to a TES client: a small result could be guessed from its hash. DAAMS gets the pooled result's hash on the version instead.

Unknown values: a `phase` or `error_code` DAAMS doesn't know is shown as a generic reason ("the study could not run at this hospital") with the `error_message`. A field DAAMS doesn't know is ignored.

## The federated TES profile

Every federated task is a code task. Submission checks it against these rules at intake, and the Agent checks it again before its input checks.

### Code tasks

A code task runs the researcher's Python file with `run-analysis` in an approved runner image (see `runner/README.md`).

| TES field | Rule |
|---|---|
| `executors` | Exactly 1. `image` must be in Submission's `FederatedTaskSettings:ApprovedRunnerImages`. `env`, `workdir`, `stdin`, `stdout` and `stderr` must not be set (empty values are allowed). |
| `executors[0].command` | Exactly `["run-analysis", "/code/analysis.py", "/data/<dataset>", "/outputs/result.json"]`, or, when the study lists each hospital's own dataset, `["run-analysis", "/code/analysis.py", "/data", "/outputs/result.json"]` (see "A dataset per hospital" below). No other arguments, so `--debug` is refused: its traceback can contain data values. |
| `inputs` | The code input and one dataset input (two in all), in any order; or, for a dataset per hospital, the code input and one dataset input per hospital. The **code input**: `path` `/code/analysis.py`, `type` `FILE`, the code in `content`, no `url`, at most 262,144 bytes (256 KiB) in UTF-8. The **dataset input**: `url` `dataset://<name>`, `path` `/data/<name>`, `type` `DIRECTORY`, no `content` (in TES, `content` would replace the hospital's data). A `name` on the single dataset input is valid TES and is ignored. |
| `outputs` | Exactly 1: `path` `/outputs/result.json`, `type` `FILE`, `url` `result://`. TES requires a `url`; any real address is refused, so no runtime can upload the result past output approval. The result goes through output approval at the hospital and back to Submission, as for every task. |
| `volumes` | Must be null or empty. |
| `resources` | May be left out. If given, `cpu_cores`, `ram_gb` and `disk_gb` must each be more than 0 and at most `MaxCpuCores`, `MaxRamGb` and `MaxDiskGb`. `zones`, `preemptible` and `backend_parameters` must not be set. |
| `tags` | `fed.sites` lists the hospitals (TREs) the study version goes to, separated by `\|`, for example `hosp-a\|hosp-b`. Each entry is trimmed and lowercased. No TRE, an empty entry, a TRE named twice or more than 20 TREs is refused (`invalid_task`), and so is the whole submission if any entry is not a registered TRE (see "Studies and versions"). `fed.study_id` must not be empty. Both are at most 1024 characters, the limit for strings in the result document. `fed.code_sha256` is required: the lowercase hex SHA-256 of the code's UTF-8 bytes. It must match the code, so the hash the hospital reviews is the hash of the code that runs. `fed.round` is optional and must be `1`: a study version runs one round of analysis, and later rounds (federated learning) come after the PoC. Without it the round is 1. `fed.request_id` is optional: the submitter's key for this submission, 1 to 128 letters, digits or `. _ : -` (see "The TES API", idempotent submission). `fed.permit_id` is the data permit the study runs under, as DAAMS knows it: generated (`PT-HDAB-YYYY-NNNNN`) or typed by hand in Lake Admin, so free text of 1 to 50 characters (UTF-16 code units), slashes and spaces included, not starting or ending with a space, without control, invisible or direction-changing characters (Unicode Cc, Cf, Zl, Zp) or broken Unicode, and with no `.` or `..` between slashes (the number is escaped into one path segment of the DAAMS lookup, a slash as `%2F`, but a proxy that decodes `%2F` before routing would read those as path steps). It is kept exactly as sent. Listing by permit ignores case reliably for ASCII letters; for accented letters it depends on the database's locale. `fed.requested_by` is the researcher behind the study, as DAAMS knows them: 1 to 256 characters, without control characters. Both are required at intake (missing: `invalid_task`), and intake checks the permit with DAAMS (see "The data permit check"); a hospital's part carries both, and its review page shows them, but nodes don't require them, and a node that can't read one leaves it out. `fed.hospitals` is set by the orchestrator on each hospital's part: the number of hospitals in the study, which the hospital's review page shows. A value the submitter sends is replaced. It is informational: nodes don't require or validate it. Tags without the `fed.` prefix are kept and ignored. |
| `name`, `description` | Accepted and ignored. |

The dataset name must match `^[a-z0-9][a-z0-9_-]{0,62}$`.

Every rule that fails gives `invalid_task` (or `invalid_dataset_name` for the name), and the message names the rule. Nothing is stored.

The stored task has the operation `run-analysis`. The whole task, with the code, is kept.

Example:

```json
{
  "executors": [
    {
      "image": "<registry>/federated-runner:2.0.1@sha256:e5d407c1afc4fae0cbb68f1ee42dd3fe1aa00f99a99011f866549f56fa1d2cdd",
      "command": ["run-analysis", "/code/analysis.py", "/data/cohort_2024", "/outputs/result.json"]
    }
  ],
  "inputs": [
    { "path": "/code/analysis.py", "type": "FILE", "content": "def site_analysis(df):\n    return {'n': len(df), 'mean_age': float(df['age'].mean())}\n" },
    { "url": "dataset://cohort_2024", "path": "/data/cohort_2024", "type": "DIRECTORY" }
  ],
  "outputs": [{ "path": "/outputs/result.json", "url": "result://", "type": "FILE" }],
  "resources": { "cpu_cores": 2, "ram_gb": 8 },
  "tags": {
    "fed.sites": "my-tre|other-tre",
    "fed.study_id": "study-001",
    "fed.code_sha256": "<lowercase hex SHA-256 of the content>"
  }
}
```

The code reaches only the hospitals in `fed.sites`, as it was submitted. The code travels inside the task. Submission checks its hash at intake, and stores the task once for the version and once for each hospital's part. The stored task is init-only in code and EF refuses to save a change to it; bulk updates and raw SQL are not covered by that guard; Submission runs none on this column (the only raw SQL on these rows is in an old migration and does not touch the task). Each Agent gets only its own TRE's tasks, through `GET /v1/tasks` with its service account. As part of its profile check, before any input check or data read, the Agent recomputes the hash. If the code no longer matches `fed.code_sha256`, the task is rejected (`rejected_by_input_checks`, `code_hash_mismatch`, "the analysis file changed after its hash was taken; submit it again"), and no data is read.

#### Before submission: what DAAMS runs in the researcher's SPE

The researcher never builds a task. The code that is submitted is always `analysis.py` in the study's task folder in their SPE, written by hand or generated from their notebook with `convert-notebook`. A federated SPE runs the federated workbench (`spe-workbench-jupyter-acro-federated`, from the research environment's image repo): the hospitals' libraries, no package installation, and the commands below (see `runner/README.md`, "In the researcher's SPE"). When the researcher asks to submit, DAAMS:

1. Runs `check-analysis --dataset <synthetic copy of a dataset the study names> <path>/analysis.py` in the researcher's SPE (without the path, `analysis.py` in the task folder), or without `--dataset` when the study has no synthetic data. The command checks the code (`site_analysis` defined, at most 262,144 bytes, not the unfilled template), runs the hospitals' default code scan (the Agent's Semgrep and `default.yaml`; a refusal is worded as a hospital's `unsafe_code`), runs `site_analysis` on the synthetic data, then, if the code defines it, `aggregate` on that result given once and then twice, as if one hospital and then two had returned it. Code without `aggregate` passes with a line saying it can only be used in a study with one hospital (a line starting `def aggregate(` that Python doesn't read as the function, in a string say, is refused: the orchestrator would try to run it); code whose `aggregate` fails with one result but passes with two passes with a line saying it can only be used in a study with more than one.
2. Exit 1: shows the output, one line, to the researcher and submits nothing. The line names the function and the line of `analysis.py`, never a data value.
3. Exit 0: reads `analysis.py`, puts its bytes in the task as the code input, with their SHA-256 as `fed.code_sha256`, and sends the task. Decode the file as UTF-8 without removing a byte-order mark: `code_sha256` is the hash of the file's bytes, BOM included, and intake ignores a BOM. The output's second line is `code_sha256 <hex>`, the hash of the bytes that were checked; DAAMS can compare it with its own hash and stop if the file changed in between. If the first line says `no dry run: the synthetic data could not be used: ...`, the synthetic copy is broken (not the code): the study is still submitted, and DAAMS can tell whoever maintains that data.

Each of the two runs has a 5-minute limit (`--timeout <seconds>` to change it); this assumes DAAMS waits while the researcher watches, which the DAAMS team still has to confirm. Known limit: the check runs in the researcher's SPE, so it is mandatory only because DAAMS runs it. If the researcher edits `analysis.py` between the check and DAAMS reading it, and DAAMS skips the hash comparison, code that was not dry-run is sent. The hospitals check whatever arrives either way, and `fed.code_sha256` always matches the code they run. The scan in the SPE uses the hospitals' default rules; a hospital that uses its own rules can still refuse code that passed here.

#### The task DAAMS submits

DAAMS (Lake Admin) builds one TES task per study version and sends it to `POST /v1/tasks` with its own login. The task is the code task above, with:

- the code: `analysis.py` from the researcher's task folder, one `.py` file, inline as the `/code/analysis.py` input, at most 262,144 bytes (a Five Safes RO-Crate comes later, with the same task shape);
- `fed.sites`: the hospitals the permit and the study name, separated by `|`;
- `fed.study_id`: the study, as DAAMS keeps it;
- `fed.code_sha256`: the SHA-256 of the file's bytes;
- `fed.permit_id`: the data permit's number, generated or written by hand (up to 50 characters; see the profile);
- `fed.requested_by`: the researcher who asked to submit;
- `fed.request_id` (recommended): DAAMS's key for this submission, so a retry after a timeout never creates a second study.

**A dataset per hospital.** A data request names one dataset per hospital, each with its own id in the Data Holder Portal. DAAMS lists each as its own TES input, with the hospital (as in `fed.sites`) in the input's `name`, and the command names `/data`, the folder that holds them all:

```json
"inputs": [
  { "path": "/code/analysis.py", "type": "FILE", "content": "<analysis.py>" },
  { "name": "500123456", "url": "dataset://5b1d2c3e-4f5a-4b6c-8d7e-9f0a1b2c3d4e", "path": "/data/5b1d2c3e-4f5a-4b6c-8d7e-9f0a1b2c3d4e", "type": "DIRECTORY" },
  { "name": "500654321", "url": "dataset://9a8b7c6d-5e4f-4a3b-2c1d-0e9f8a7b6c5d", "path": "/data/9a8b7c6d-5e4f-4a3b-2c1d-0e9f8a7b6c5d", "type": "DIRECTORY" }
],
"executors": [{ "image": "<runner image>", "command": ["run-analysis", "/code/analysis.py", "/data", "/outputs/result.json"] }],
"tags": { "fed.sites": "500123456|500654321", "...": "..." }
```

- Exactly one dataset input per hospital in `fed.sites` (the `name` compared ignoring case), none for another hospital, and every dataset input named; each as the dataset input above. Otherwise `invalid_task` (an invalid id: `invalid_dataset_name`), and nothing is stored.
- Each hospital receives an ordinary task: the code input, only its own dataset input (without the `name`), and the command naming its dataset, `/data/<id>`. Its signature is over that task. The stored study keeps every dataset input.
- One dataset per hospital: a hospital can't have two datasets in one study.
- The single-dataset form (one dataset for every hospital) still works; a study with one hospital may use either.
- TES describes one job run in one place, so a study-level task across hospitals is our extension of TES 1.1; each hospital's task is an ordinary TES task. Full TES would be one task per hospital, grouped by study, which moves versions and idempotency out of the orchestrator: later work.

Besides the profile's own refusals, intake can answer:

| Status | Code | When | What DAAMS shows |
|---|---|---|---|
| 400 | `invalid_task` | Anything DAAMS itself built wrong: `fed.permit_id` or `fed.requested_by` missing or malformed, a wrong command, output or resource field | The orchestrator's message; DAAMS's own fault |
| 400 | `image_not_approved` | The image is not an approved runner image | "Approved image required" |
| 400 | `unknown_hospital` | A hospital the study names is not registered | "A hospital in this study is not part of the federation" |
| 400 | `code_hash_mismatch` | The file doesn't match `fed.code_sha256` | "The analysis file changed; submit it again" |
| 400 | `code_too_large` | The file is over 256 KiB | "The analysis file is too large" |
| 400 | `aggregate_missing` | Several hospitals, no `aggregate(results)` | "A study with more than one hospital needs aggregate()" |
| 400 | `permit_missing` | DAAMS doesn't know the permit | "This data permit was not found" |
| 400 | `permit_expired` | DAAMS reports the permit as expired | "This data permit has expired" |
| 400 | `permit_revoked` | DAAMS reports the permit as revoked | "This data permit was revoked" |
| 400 | `permit_not_started` | DAAMS reports the permit as active but not valid yet (its start date is in the future) | "This data permit has not started yet" |
| 400 | `permit_mismatch` | The permit doesn't cover one of the study's hospitals, or that hospital's dataset, or isn't a federated study's permit (DAAMS's answer has no `hospitals`) | "This data permit does not cover this study's hospitals or datasets" |
| 503 | `permit_unavailable` | The permit could not be checked with DAAMS | "Try again later"; nothing was submitted |
| 404 | `study_not_found` | The study belongs to another submitter, or was created before submitters were recorded (checked before the permit) | "This study was not found" |
| 409 | `study_version_open` | The study's latest version is still open; the body has its `version_id` | "A version of this study is still running" |
| 409 | `request_id_conflict` | `fed.request_id` was already used for a different submission, by this submitter or another | "This submission was already used for different content" |

Nothing is stored for a refused task, and no hospital receives anything. Every message is written for the researcher and repeats nothing submitted (no hospital names, permit IDs or code); DAAMS knows what it sent. A code DAAMS doesn't know: show a generic reason and the `error_message`.

#### The data permit check

Intake looks the permit up in DAAMS before it accepts a study, with DAAMS's permit validity endpoint, `GET {DaamsSettings:BaseUrl}/permits/{fed.permit_id}/` (the trailing slash is part of DAAMS's path), and the header `X-API-Key: {DaamsSettings:ApiKey}`. DAAMS's answer is the only judge of whether the permit is valid now: the orchestrator compares no dates for that, so it never disagrees with DAAMS (for example while a renewal is in progress). DAAMS answers a permit past its end date as `expired` even before its daily job marks it so, and moves the end date when the environment is extended.

What the permit covers. For a federated study's permit, DAAMS's answer lists the hospitals it covers, each with its datasets: `"hospitals": [{"taxNumber": "<NIF>", "datasets": ["<uuid>", …]}]`. Intake refuses a study with `permit_mismatch` unless every hospital in `fed.sites` is one of them (`taxNumber`, ignoring case) and the dataset the study names for that hospital (its `dataset://<id>`, from either form) is one of its `datasets` (ignoring case). A permit that covers more hospitals or datasets than the study uses is fine. An answer with no `hospitals` is a permit for something else (DAAMS leaves the field out for every permit that isn't a federated study's), so it is refused too. The message never names the hospital or dataset; Submission's log does. A repeated request (`fed.request_id`) that returns its existing version is not checked again.

The permit's end. For an active permit, intake also reads `endDate` (`YYYY-MM-DD`, inclusive: the permit is valid until the end of that day). The version's deadline becomes midnight after that day in Lisbon (`Europe/Lisbon`, so summer time is handled), converted to UTC, when that comes before the usual deadline; the hospitals' signatures expire with it, so a hospital refuses the task afterwards. A version not yet pooled when the permit ends ends `canceled` with the reason `permit_ended`, and nothing is pooled. A permit DAAMS still calls valid but whose last day is already over in Lisbon refuses the study with `permit_expired`: it could never run. A permit with no `endDate` leaves the deadline as it is. An extended permit applies to versions submitted after the extension. An `endDate` that isn't `YYYY-MM-DD`, or a server without the `Europe/Lisbon` time zone (logged at startup), refuses the study with `permit_unavailable`. A revoked permit is stopped by Lake Admin's halt, not by a date.

| DAAMS answers | Intake |
|---|---|
| 200, `"state": "active"`, `"valid": true`, and `hospitals` covers the study | accepts the study |
| 200, active and valid, but no `hospitals`, or one of the study's hospitals or its dataset not listed | `permit_mismatch` |
| 200, `"state": "active"`, `"valid": false` | `permit_not_started` |
| 200, `"state": "expired"` or `"revoked"` | `permit_expired` or `permit_revoked` |
| 404 | `permit_missing` |
| 401 or 403 (a wrong key) | `permit_unavailable` at once; Submission logs a configuration error |
| a redirect (3xx, never followed, so the key isn't sent elsewhere), another 4xx, a `state` it doesn't know, no `valid`, an active permit's `endDate` that isn't `YYYY-MM-DD` or `hospitals` that isn't a list of `{taxNumber, datasets}` with at least one dataset each, or a body that isn't JSON | `permit_unavailable` at once |
| a timeout, a connection error or a 5xx | tried again twice, after 200 ms and 1 s; still failing: `permit_unavailable` |

The whole check, retries included, stays under 5 seconds, so DAAMS's own call to the orchestrator doesn't time out first (DAAMS's client timeout is to be confirmed). A repeated submission (same `fed.request_id`, same task) gets its version back without a new check: the permit was checked when the study was accepted. The study version keeps the permit and the researcher: `permit_id` and `requested_by` on `GetStudy`, `GetStudyVersion` and `GetStudyAudit`, and in the `study_submitted` audit entry.

The endpoint is DAAMS's existing permit validity API (Lake Admin `getPermitValidity`). It answers a `PermitValidity`: `number`, `state` (`active`, `revoked` or `expired`), `valid` (true only when the permit is active and inside its dates), `startDate` and `endDate`, and for a federated study's permit `hospitals` (each `taxNumber` with its `datasets`; see "What the permit covers" above). The orchestrator reads `state` and `valid`, and for an active permit `endDate` and `hospitals`. DAAMS answers 404 for a permit that isn't a Portal Inovar Saúde permit; federated studies use the same kind of permit, so this is the same as an unknown permit. The orchestrator needs an API key of its own for this endpoint, not the Portal's. A later check (that the researcher is on the permit's team) will also need `team` (usernames).

What the hash check catches: code changed on the way or in storage without its tag. Someone who can write to Submission's database could change both the code and its tag, because they are stored together; the task's signature (below) catches that, since only Vault holds the signing key.

#### Task signing

Intake signs each hospital's task when it accepts the study, and the hospital's Agent refuses a task without a valid signature before it reads any data (spec §4.4, §6.9; node contract, obligation 1).

- **What is signed:** a fixed set of claims built from the task, carried as the payload of a compact JWS: `iss` (`federated-orchestrator`), `iat`, `exp` (the study version's deadline), `task_id`, `tre`, `study_id`, `round`, `dataset`, `image`, `command`, `code_sha256`, `resources`, `permit_id`, `requested_by` and `hospitals`. The header is `{"alg":"ES256","typ":"JWT","kid":"task-signing:<version>"}`. The JWS is the tag `fed.signature`, set when the hospital's task is built and stored with it; a `fed.signature` the submitter sends is replaced. The study version's own TES task is not signed (it never runs).
- **Signing:** Vault's Transit engine (mount `federated-transit`, key `task-signing`, `ecdsa-p256`, not exportable) signs; the key never leaves Vault and Vault's audit log records each signature. Submission asks Vault for the key's current version (the `kid`), then signs with that exact version. If Vault can't sign, the study is refused with 503 `signing_unavailable` and nothing is stored.
- **Checking:** on every poll that acts on a task (running it, registering its result for review, acting on a decision; not cancelling it), the Agent checks the signature against the public keys its hospital configured, then that the signature has not expired (`exp` plus 5 minutes for clocks that differ), then compares every claim with the task it received. A task with no signature, a key it doesn't trust, or a claim that doesn't match is refused at the input checks with `invalid_signature`; a waiting review is withdrawn and nothing is released. A task the Agent can't read (outside the profile, for example a tag repeated in another case) is refused the same way with its own code, at any poll, because its signature can't be checked. The reason is in the Agent's log only.
- **Expiry:** `exp` is the study version's deadline (`StudyTimeoutMinutes` after submission, fixed at intake). After it the version has ended and the part can't contribute, so a hospital refuses a replay of it (a restored backup, or whoever can answer the hospital's poll) once `exp` plus 5 minutes has passed. Within the deadline, the orchestrator's cancel and permit checks still apply.
- **Not covered:** whoever controls the orchestrator's server can use its Vault login, so can get any task signed; the hospital's own checks, isolation and its reviewer still stand between such a task and any data leaving. The HDAB approver does not sign by hand (spec §5.5): the orchestrator signs once DAAMS has approved the study (Dev 15 decision 20).

Settings, Submission (`TaskSigning`): `VaultAddress` (none: every study is refused with `signing_unavailable`, logged at startup), `Mount` (`federated-transit`), `KeyName` (`task-signing`), `AuthMethod` (`approle`, or `kubernetes` on the research environment's cluster), `RoleId` or `RoleIdPath`, `SecretId` or `SecretIdPath`, `KubernetesRole`, `TimeoutSeconds` (2). The Vault policy needs only `update` on `federated-transit/sign/task-signing` and `read` on `federated-transit/keys/task-signing`.

Vault requirements for a deployment:

- **The login works only from Submission.** With AppRole, set `secret_id_bound_cidrs` and `token_bound_cidrs` to Submission's address, so a copied secret is useless elsewhere; with Kubernetes auth, bind the role to Submission's service account and namespace. The dev stack binds the AppRole to Submission's fixed address (`dev/federated/README.md`).
- **Vault's audit log is on** (an audit device), shipped to the research environment's log store, with an alert when the number of signatures is unusual (far above the number of studies DAAMS submits, or at hours it doesn't). A compromised orchestrator signing tasks then gets noticed. The dev stack writes the audit log to Vault's own output.
- **Only Submission can read the AppRole secret;** hospitals get only the public keys.

Settings, Agent (`TaskSigning`): `TrustedKeys`, a list of `KeyId` and `Pem` (for example `TaskSigning__TrustedKeys__0__KeyId=task-signing:1` and `TaskSigning__TrustedKeys__0__Pem=<PEM public key>`; a key id contains `:`, which settings can't take as a name), and `TrustedKeysPath`, a JSON file mapping key id to PEM (`{"task-signing:1": "-----BEGIN PUBLIC KEY-----…"}`), read at startup. With no key, the Agent logs an error and refuses every task. Only the hospital may set these; the orchestrator must never be able to.

### Running a code task

The Agent runs a code task in a Docker container, through the Docker socket (`FederatedTaskSettings:DockerEndpoint`). The poll moves a run one step and never waits for it:

1. The input checks pass (the image is approved, the code passes the code scan, one `.csv` and a `schema.json` are in the dataset folder). If the TRE already holds `MaxConcurrentRuns` code runs, the task is not started and keeps its phase. Every run that is still present counts, including one that has exited and is not removed yet, not only those that are running. A `queued` task stays `queued`.
2. A `queued` task is reported `running`. The Agent hashes the CSV and stages the CSV, `schema.json` and the code into Docker volumes, then starts the container. The poll returns, and the task stays `running`.
3. At each later poll the Agent finds the container. While it runs, nothing happens. If it has run for `MaxRunMinutes`, the Agent kills it and reports `timeout`. The container also stops itself one minute after `MaxRunMinutes` (the command runs under `timeout -s KILL`), so a run ends even while no Agent polls it: the Agent is down, or the task was cancelled while it was down.
4. When the container has exited, the Agent reads `/outputs/result.json`, checks it and maps it (see "Result of a code run"). It saves the result file, removes the run, and the task goes to output approval as any other.
5. If the task fails, the Agent reports the failure and removes the run once the report is accepted. If the report was lost, the next poll finds the run and reports the same outcome again. The code does not run twice.

A `running` code task that has no run and no saved result (the run was lost, or the start failed part-way) is started again, so its code runs again. The Agent logs this as a warning.

The Agent also removes old runs at every poll (the sweep). A run is removed when its task has a saved result, or when the task is not pending and the run is older than twice `MaxRunMinutes`. The sweep also removes staged data that has no run container (volumes, which can hold a copy of the dataset, or a staging container), as a removal or a failed start that was cut short leaves it. If one removal fails, the sweep goes on with the others and the next poll tries again. Use at most one Agent of each role (hospital, aggregator) per Docker daemon. The sweep treats its own staged data without a run container as left over, which is safe only because the same Agent's poll stages and starts runs, one poll at a time. Runs are labelled with their owner (`fed.owner`), so a hospital Agent and the aggregator on one daemon leave each other's alone; a second Agent of the same role could remove the other's staged data while it starts a run.

The container:

- The command is built by the Agent, `run-analysis /code/analysis.py /data/<dataset> /outputs/result.json`. The task's own command, `env` and other executor fields are never used.
- No network. Root file system read-only, user `1001:0`, all capabilities dropped, `no-new-privileges`, at most 256 processes.
- `/data` and `/code` are read-only volumes. `/outputs` is the only writable volume that is kept. `/tmp` is a `noexec` tmpfs.
- Swap is off (the swap limit equals the memory limit).
- stdout and stderr are never kept: the log driver is `none`. Nothing the code prints can be read.
- The Agent reads only `/outputs/result.json`, at most 65,536 bytes. More is `result_too_large`. Nothing else the code writes is read.

Limits:

| Limit | From the task | Default | Maximum |
|---|---|---|---|
| CPU | `resources.cpu_cores` | `DefaultCpuCores` | `MaxCpuCores` |
| Memory | `resources.ram_gb` | `DefaultRamGb` | `MaxRamGb` |
| `/tmp` (disk) | `resources.disk_gb` | `DefaultDiskGb` | `MaxDiskGb` |

A task with no value, or a value that is 0 or less or not a finite number, gets the default. The default is itself capped at the maximum. A value above the maximum is reduced to the maximum, and the Agent logs it. (Submission refuses such a request at intake. The Agent clamps it too, because its own maximum can be lower than Submission's.) A very small value is raised to a floor, and logged: memory at least 256 MiB, `/tmp` at least 16 MiB, CPU at least 0.01 cores. Docker reads 0 as no limit, so a floor keeps every run limited.

Every file the code writes, in `/outputs` or in `/tmp`, is capped at the `/tmp` allowance by an `fsize` ulimit. **Known limitation:** many files that are each under that size can still fill the host's disk through `/outputs`, which is a volume with no size limit. Production needs a size-limited volume, or the limits of the operator's pod.

**Security note:** the Agent needs the Docker socket, which is root-equivalent on the host. This is acceptable for the PoC. Production needs a rootless runtime, a dedicated runner, or the hospital operator that starts the pod (see `runner/README.md`).

### Result of a code run

The Agent maps `result.json` (format in `runner/README.md`) as follows. It never forwards text the code produced.

- `status` `ok`: the Agent checks that `n` is a non-negative integer equal to `result.n`, that `datasetSha256` is the hash it computed before the run, and that the whole result document is valid as Submission checks it. The result is then the `analysis` result document (see "Result document").
- `status` `error` with a code the runner uses: the Agent reports that code with a fixed message (see "Error codes"). The runner's own message can hold the researcher's text, so it goes to the Agent log only.
- Anything else (not JSON, no `status`, an unknown code, a bad `n`, a wrong hash, a document that is not valid): `invalid_result` with the fixed message "the run produced a result file the TRE cannot accept".
- No `result.json`: `out_of_memory` if Docker says the container was killed for memory, else `run_failed`.
- More than 65,536 bytes: `result_too_large`, with the same message as `invalid_result`.

**Known limitation:** at the hospital, a researcher sees only which kind of failure happened, not the column, line or exception. To find the cause, reproduce it in the SPE with synthetic data (`run-analysis --debug` there), or ask the TRE admin, who sees the runner's full message in the Agent log. The reason: an error report does not go through output approval, and the code can write `result.json` itself, so the Agent cannot pass on any text from it.

**Known limitation:** a little still reaches the researcher without output approval, chosen by the code: which failure code it ends with, whether it succeeds at all, and how long it runs (visible in the phase times). No text the code writes is forwarded.

**Known limitation:** the Agent holds the whole CSV in memory while it stages it, so a very large upload can exhaust the Agent's memory. Uploaders must keep a dataset within the runner's 256 MiB limit.

### Task phases and state

A task has a phase. It says where the task is, from intake to release. `GetTask` returns a valid TES task, so `state` is always a standard TES state. The phase is in the metadata.

| Phase | TES `state` | When |
|---|---|---|
| `queued` | `QUEUED` | The task is enqueued. |
| `running` | `RUNNING` | The Agent has picked the task up. |
| `waiting_for_output_approval` | `RUNNING` | The result is saved in the TRE and waits for a reviewer's decision in the Egress app. Set by the Agent. |
| `released` | `COMPLETE` | The result file is stored in the orchestrator. |
| `rejected_by_input_checks` | `CANCELED` | The task was refused before it ran. The error code is one of `invalid_task`, `invalid_signature`, `code_hash_mismatch`, `code_too_large`, `image_not_approved`, `unsafe_code`, `invalid_dataset_name`, `dataset_not_found`, `ambiguous_dataset` or `schema_not_found`. |
| `rejected_at_output_approval` | `CANCELED` | A reviewer refused the result. The error code is `rejected_by_reviewer` and the message is the reviewer's reason. |
| `canceling` | `CANCELING` | The orchestrator cancelled a task a hospital had picked up. The hospital is closing the review and removing the result. |
| `canceled` | `CANCELED` | The task was cancelled: before any hospital picked it up, or after the hospital confirmed its clean-up. |
| `failed` | `EXECUTOR_ERROR` or `SYSTEM_ERROR` | Any other error. The Agent sends the state. `SYSTEM_ERROR` is for `internal_error`, `tre_renamed` and `result_changed_after_review`. `EXECUTOR_ERROR` is for the other codes. |

A task only moves forward: `queued`, `running`, `waiting_for_output_approval`, then one final phase (`released`, a `rejected_*` phase, `failed` or `canceled`). A cancel can also move a `running` or `waiting_for_output_approval` task to `canceling`, which ends in `canceled`. A final phase never changes. The Agent decides between a rejection and a failure by the error code.

The result is in `logs[0].metadata`. Every key and value is a string.

- `phase`: the current phase, as in the table.
- `<phase>_at` for each phase the task has reached, for example `queued_at` and `running_at`. The value is a UTC time in ISO 8601 form (`O` format). A task rejected before it ran has no `running_at`. `logs[0].start_time` is `running_at`. `logs[0].end_time` is the time of the final phase.
- On `released`: `result_bucket`, `result_key` and `result_ciphertext_sha256` (where the encrypted result file is stored in the orchestrator, and its SHA-256), and `signature` and `signature_kid` (the hospital's signature and its key). Never the plaintext's hash: a small result could be guessed from it. On a rejection or a failure: `error_code` and `error_message`.

- The values the code returned are in the result file, not in the metadata.
- `dataset_sha256` is added whenever the Agent read the dataset file, on success and on errors raised after the read (including `invalid_dataset`). It is the lowercase hex SHA-256 of the exact bytes of the CSV. It is absent when the file was not read: every input-check rejection (`invalid_task`, `invalid_signature`, `code_hash_mismatch`, `code_too_large`, `image_not_approved`, `unsafe_code`, `invalid_dataset_name`, `dataset_not_found`, `ambiguous_dataset`, `schema_not_found`), `tre_renamed`, and `internal_error` before the read. An empty file gives `invalid_dataset` with the hash.
- `round` is always there: the round of the study version the task belongs to (`fed.round`), `1` in the PoC.
- `scan_rules_version` and `scan_rules_sha256` are added whenever the code scan ran: the version and SHA-256 of the hospital's rule file at the time of the scan (see "Code scan"). They are on released, failed and rejected tasks alike, including an `unsafe_code` rejection, and absent for a task refused before the scan (`invalid_task`, `image_not_approved`). A task that waited for output approval reports the rules it was checked with, even if the hospital changed its rule file in the meantime.

### How the phases fit the standards

- **GA4GH TES.** `GetTask` always returns a valid TES task with a standard TES `state`. The phase, `error_code` and `error_message` are in `logs[0].metadata`, which TES leaves free-form. TES defines no error codes, so ours clash with nothing. `RUNNING` for `waiting_for_output_approval` means the task is still in progress, which is what a TES client needs to know. TES `PAUSED` would mean someone has to resume the task, and TES has no resume call. The phase tells `running` and `waiting_for_output_approval` apart, so the Agent and DAAMS read the phase, not the state.
- **`CANCELED` for a rejection is a stretch.** TES says `CANCELED` means the user canceled the task. A hospital that refuses a task is not that, but TES has no "rejected" state. `SYSTEM_ERROR` and `EXECUTOR_ERROR` say that something broke, and a refusal is a decision, not a fault. `CANCELED` is the closest: the task stopped on purpose, the state is final, and TES clients don't retry it. A generic TES client that reads only `state` can tell the researcher that they canceled the task. A client that reads the metadata sees the real phase and reason. DAAMS should read the status from the metadata (task 4.3).
- **Upstream 5S-TES** has its own status list. Only `CancelTask` sets `CANCELED`, so there is no rejection mapping to follow.
- **Five Safes RO-Crate (TRE-FX).** The profile records checks, such as validation and sign-off, as actions in the crate. When the crate becomes the audit trail, map the input-check and output-approval rejections to those actions instead of a separate naming. Confirm the profile's exact terms before that work.

### Result document

The result file is one JSON document. The property names are camelCase. `schemaVersion` is `1`. `tre` is the TRE name in lowercase.

```json
{
  "schemaVersion": 1,
  "taskId": "0b9a3c4e-6f1d-4c1e-9a52-3d7b8e2f1a10",
  "tre": "my-tre",
  "studyId": "study-001",
  "operation": "run-analysis",
  "dataset": "cohort_2024",
  "datasetSha256": "9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08",
  "completedAt": "2026-11-05T09:30:00+00:00",
  "result": {
    "kind": "analysis",
    "n": 120,
    "value": { "n": 120, "mean_age": 41.2 }
  }
}
```

`operation` is `run-analysis` and `result.kind` is `analysis`. `result.n` is the non-negative integer the researcher's code returned as `n` (it must equal `result.value.n`), and `result.value` is the dict it returned. Any other kind is refused.

When the code took an ACRO session (`site_analysis(df, acro)`), `result.acro` holds ACRO's evidence: per table, its method, statistic, labels and the counts (and sums) behind each cell, in the format of `runner/README.md` ("ACRO tables"). The Agent and Submission check its shape (at most 64 tables, 1 to 1000 labels per side, counts non-negative integers, sums only for sum and mean tables); messages name the field only. It is absent otherwise.

The whole file is at most 65,536 bytes, and JSON nesting at most 16 levels. The runner limits the researcher's dict, with its ACRO evidence, to 61,440 bytes so that the document fits.

Encryption. Only the aggregator reads a hospital's result. After the reviewer approves, the Agent encrypts the exact approved bytes with crypt4gh (GA4GH) to the aggregator's public key (`FederatedTaskSettings:AggregatorPublicKeyPath`, a file the hospital configures, like the orchestrator's task-signing key) and sends the ciphertext as the file part `result`, with the approved plaintext's SHA-256 in the field `ResultSha256`. Without that key nothing is released: the decision stays recorded and the release is tried again at the next poll. Each crypt4gh run is stopped after `FederatedTaskSettings:Crypt4ghTimeoutSeconds` (default 60) and tried again at the next poll, so a hung run can't hold up the others. Submission doesn't read the file (it can't): it checks the size (at most 66,560 bytes) and that `ResultSha256` is 64 lowercase hex (otherwise 400 `invalid_result`), and records `result_sha256` (the approved hash, as before) and the ciphertext's own hash. A release resent after a lost answer is new ciphertext with the same `ResultSha256`, answered 409 `task_already_reported` with that `result_sha256` as before. The document is checked by the Agent before review and again by the aggregator after decrypting (see "Pooling the results"). Each hospital's `n` and dataset SHA-256 come from the aggregator.

The file is stored under the key `<treId>/<taskId>/<sha256>.c4gh` in the orchestrator bucket `federated-results`. `treId` is the TRE id in Submission and `sha256` is the SHA-256 of the stored file (the ciphertext): encrypting again gives other bytes, so a resend can never overwrite the stored file.

### Reading the result

`GET /api/FederatedTask/GetTaskResult?id=<taskId>` needs `orchestrator-admin`. It reads the file from the orchestrator bucket, checks its SHA-256 against the stored ciphertext's, and returns it as the attachment `<taskId>.c4gh` (`application/octet-stream`) with `X-Content-Type-Options: nosniff`: the ciphertext, which only the aggregator can decrypt. The errors are in the table above: 404 `task_not_found` or `result_not_found`, 503 `storage_unavailable`, and 500 `internal_error` when the file fails the check.

Planned follow-ups:

- Researcher access scoped by study, once a mapping from `study_id` to project exists.

### Error codes

| Code | Meaning |
|---|---|
| `invalid_task` | The task does not follow the profile. The message says which rule failed. |
| `image_not_approved` | At intake: the executor image is not one of `ApprovedRunnerImages` (message "the analysis must run in an approved runner image"). At a hospital: the image is not in this TRE's `ApprovedImages`; the message names the image. |
| `unknown_hospital` | Intake only. A hospital in `fed.sites` is not registered in the federation. The message names none ("a hospital in this study is not part of the federation"); Submission's log says which. |
| `code_hash_mismatch` | The code does not match `fed.code_sha256`: the file changed after its hash was taken (message "the analysis file changed after its hash was taken; submit it again"). At intake, or at a hospital if the code changed on the way. |
| `code_too_large` | The code is larger than 262,144 bytes (256 KiB) in UTF-8. |
| `aggregate_missing` | Intake only. A study with more than one hospital has no top-level `aggregate(results)` to pool their results. |
| `unsafe_code` | The hospital's code scan refused the code (phase `rejected_by_input_checks`, state `CANCELED`). The message lists each finding as `<rule-id> line <n>: <message>`, sorted by line and separated by `; `, for example `import-not-allowed line 1: 'socket' is not on this hospital's list of allowed imports`. It is cut to 512 characters and then ends with `; … and <k> more`. Code that does not parse gives `parse-error line <n>: the code could not be parsed`, and code that declares an encoding other than UTF-8 on line 1 or 2 gives `encoding-not-utf8 line <n>: ...` (Python would run different code from the code the scan reads). The message never repeats code beyond the name a rule quotes. |
| `invalid_dataset_name` | The name does not match `^[a-z0-9][a-z0-9_-]{0,62}$`. |
| `dataset_not_found` | No `.csv` file under `dataset/<name>/`. From a code run, the runner found no dataset file (the input checks normally catch this first); the message is "the runner found no dataset file". |
| `schema_not_found` | No `schema.json` in `dataset/<name>/`. An input check, so the task is rejected, and the message names the dataset. If the runner itself finds no schema, the message is "the runner found no schema.json for the dataset". |
| `ambiguous_dataset` | More than one `.csv` file under `dataset/<name>/`. From a code run, the runner found more than one dataset file (the input checks normally catch this first); the message is "the runner found more than one dataset file". |
| `invalid_dataset` | Runner code. The file is empty, is not UTF-8, is not valid CSV (for example a stray `"` inside a field), or a row has the wrong number of fields. The message is "the runner could not read the dataset as CSV". |
| `internal_error` | An unexpected failure, for example storage is unreachable, or the code scan could not run (message "the code scan could not run"). The message is generic, so that bucket names and hosts do not leave the TRE. The details are in the Agent log. |
| `tre_renamed` | The TRE was renamed in Submission before the task finished. Set by Submission, not the Agent. Enqueue the task again under the new name. |
| `rejected_by_reviewer` | A hospital reviewer rejected the result in the Egress app (phase `rejected_at_output_approval`, state `CANCELED`). The message is the reviewer's reason, at most 512 characters, with control characters removed. No file is released. |
| `result_changed_after_review` | The result was approved, but the saved file in `federated-outputs` no longer has the SHA-256 the reviewer saw, or is gone (state `SYSTEM_ERROR`). Nothing is released. |
| `timeout` | A code run was still going after `MaxRunMinutes`, and the Agent killed it. The message is "the code ran longer than the TRE's limit of N minutes". |
| `out_of_memory` | A code run ended without `result.json` and Docker says it was killed for memory. The message is "the code ran out of memory". |
| `run_failed` | A code run ended without `result.json` for any other reason. The message is "the run ended without a result". |
| `result_unreadable` | Aggregation only (`SYSTEM_ERROR`). A hospital's released result could not be decrypted with the aggregator's key, or its decrypted content does not match the hash its reviewer approved. Nothing is pooled. An admin can retry once the aggregator's key is fixed; if the hospital encrypted to the wrong key, submit a new version. |
| `dataset_too_large` | Runner code, like `invalid_dataset` above. The message is "the dataset is larger than the runner's 256 MiB limit". |
| `invalid_schema` | Runner code. The message is "the dataset's schema.json is not valid". |
| `schema_mismatch` | Runner code. The message is "the dataset does not match its schema.json". |
| `code_error` | Runner code. The message is "the code could not be imported, has no site_analysis, or site_analysis raised an exception". |
| `invalid_transition` | API only (`ReportProgress`). The report asks for an earlier phase. |
| `task_busy` | API only (`ReportProgress`, `ReportResult`). The report lost a race with other reports three times in a row. Send it again. |
| `invalid_result` | Submission refused the result file, and the Agent sends it as the code of a follow-up `EXECUTOR_ERROR`; the message names the field. For a code run, the Agent also uses it when `result.json` is not acceptable (message "the run produced a result file the TRE cannot accept"), or when `site_analysis` returned no valid result (message "site_analysis did not return a valid result"). |
| `result_too_large` | The encrypted result file is over 66,560 bytes. Set by the Agent's follow-up report after a 400 from Submission. For a code run it is also set when `result.json` is over 65,536 bytes (message "the run produced a result file the TRE cannot accept"), or when the runner reports that the value from `site_analysis` is over 61,440 bytes (message "the result returned by site_analysis is larger than 61,440 bytes"). |
| `result_not_found` | API only (`GetTaskResult`). The task has no result file. |
| `task_not_found` | API only, 404. No such task (see "API errors"). |
| `study_not_found` | API only, 404. No such study, version or version ID, or one of another submitter (also from intake, for a new version of another submitter's study). |
| `task_already_reported` | API only, 409. A report for a task that is already final. |
| `study_version_open` | Intake only, 409. The study's latest version is still open; the body has its `version_id`. |
| `request_id_conflict` | Intake only, 409. `fed.request_id` was already used for a different submission. |
| `task_canceling` | API only, 409. A report for a task the orchestrator is cancelling. |
| `task_already_finished` | API only, 409. A cancel or halt for a version that is `incomplete`, `result_ready` or `failed`, or an aggregation report for a version no longer `ready_for_aggregation`. |
| `aggregation_timeout` | A study's outcome: it was ready for aggregation but not pooled within `AggregationTimeoutMinutes` (see "Pooling the results"). |
| `small_numbers` | A study's outcome: the pooled `n` is below `SmallNumberMinimum`, so nothing is pooled (see "Small numbers in the pooled result"). |
| `invalid_key` | API only (key registry, `orchestrator-admin`): the key isn't an EC P-256 public JWK, its fingerprint isn't the one given, the owner isn't a registered TRE or `aggregator`, or a removal names no current key or an unknown reason. |
| `invalid_signature` | A hospital refused the task before running it: its signature (`fed.signature`) is missing, from a key the hospital doesn't trust, or doesn't match the task (phase `rejected_by_input_checks`; see "Task signing"). The details are in the Agent's log. Also aggregation (`SYSTEM_ERROR`): a hospital's signature on its release does not hold, or its key was removed as `compromised` (see "Node keys"). Nothing is pooled; submit a new version. On `ReportResult` it is an API error (see "API errors"). |
| `signing_unavailable` | Intake only, status 503. The orchestrator could not sign the study's tasks (Vault unreachable or refused); try again later. Nothing is stored. |
| `permit_missing` | Intake only. DAAMS doesn't know the study's data permit (see "The data permit check"). |
| `permit_expired` | Intake only. DAAMS reports the study's data permit as expired. |
| `permit_revoked` | Intake, 400: DAAMS reports the study's data permit as revoked. The same word is also an `outcome_reason` (a version Lake Admin halted because its permit was revoked); read it from `error_code` for a refused submission and from `outcome_reason` for a stopped version. Likewise intake's `permit_expired` is not the outcome reason `permit_ended`. |
| `permit_not_started` | Intake only. DAAMS reports the study's data permit as active but not valid yet. |
| `permit_mismatch` | Intake only. The study's data permit doesn't cover one of its hospitals or that hospital's dataset, or it isn't a federated study's permit (see "The data permit check"). |
| `permit_unavailable` | Intake only, status 503. The data permit could not be checked with DAAMS; try again later. |
| `storage_unavailable` | API only. The orchestrator bucket is not reachable. |

## Site setup

### TRE name

Set `TreName` in the Agent's settings to the name of the TRE as registered in Submission. The shipped default is `SAIL`, so every other site must override it. The comparison ignores case.

The Agent does not run a task whose `fed.sites` is not exactly its own `TreName` (a task naming several hospitals is never a hospital's part, so it is not run either). It logs an error, does not read the dataset, and does not report, so the task stays as it is and runs once `TreName` is fixed. If `TreName` is empty, the Agent logs an error and runs no task.

If a TRE is renamed in Submission, its unfinished tasks (`queued`, `running` or `waiting_for_output_approval`) that were enqueued under the old name fail at once with the phase `failed`, `SYSTEM_ERROR` and `tre_renamed`. Enqueue them again under the new name. A change of case only (`My-TRE` to `my-tre`) is not a rename. If the name is changed directly in the database instead, the old tasks are not failed, but they are no longer sent to the Agent.

A TRE that has federated tasks cannot be deleted. The tasks are the record of which results left the TRE.

### Approved images

Set `FederatedTaskSettings:ApprovedImages` to the executor images that this TRE accepts. For example, as an environment variable: `FederatedTaskSettings__ApprovedImages__0=<registry>/federated-runner:<version>@sha256:<digest>`. A single value also works, with images separated by commas: `FederatedTaskSettings__ApprovedImages=<registry>/federated-runner:<version>@sha256:<digest>`. A single value replaces any indexed entries, for example those in `appsettings`. Matching is exact and case-sensitive. Entries are trimmed, and blank entries are ignored.

There is no default, because the site approves the images. Only `appsettings.Development*.json` lists the runner image. If the list is not set, the Agent logs an error. A task that fails the profile is still rejected. Other new tasks are not run or reported. They keep their phase and run when the list is set. A task whose result file is already saved still goes on to output approval. Every federated task runs in the runner image, so a list without it rejects every federated task at this TRE with `image_not_approved`. The Agent cannot tell a deliberate refusal from a typo, so at startup it logs an error when the list is set but has no image named `federated-runner` (with any registry prefix and tag).

The input checks run on every poll until the task's result file is saved, so a resumed `running` task is checked again. After the file is saved, the input checks don't run again: whether the result leaves is the decision of output approval, not of the input checks. If its image was removed from the list in the meantime, the Agent logs a warning and the result still goes on to output approval.

### Code scan

Before the dataset is touched, the Agent scans the researcher's code with [Semgrep](https://semgrep.dev) and the hospital's rule file. It is an automatic, explainable refusal on top of the locked-down run (no network, read-only file system, no capabilities; see "Running a code task"), not the only barrier: static analysis of Python can't prove code harmless. No LLM takes part.

The rules belong to the hospital. The Agent ships a default rule file (`Agent/Agent.Api/ScanRules/default.yaml`, version `2026-12-2`): an allowed list of imports, and forbidden calls even through allowed modules (code made from text, starting processes, file access, and back doors in allowed packages). `dev/federated/README.md` ("Code-scan rules") lists what the default rules cover and what they don't, and how to test a rule file. A hospital may use its own file, so the same code may pass at one hospital and be refused at another.

Settings (`FederatedTaskSettings`):

| Setting | Default | Meaning |
|---|---|---|
| `ScanRulesPath` | not set: the default rules next to the app (`ScanRules/default.yaml`) | The hospital's rule file, Semgrep YAML. Its first line must be `# version: <text>`; the Agent reads the version from it. Mount the file and set, for example, `FederatedTaskSettings__ScanRulesPath=/rules/hospital.yaml`. |
| `SemgrepPath` | `/opt/semgrep/bin/semgrep` | The Semgrep the Agent image installs. |
| `ScanTimeoutSeconds` | `30` | After this Semgrep is killed and the task fails. 0 or less fails every scan; the Agent logs an error at startup. |

The Agent writes the code to a temporary file and runs Semgrep on it offline (local rules only, no metrics, no version check). Suppression comments in the code (`# nosemgrep`) are ignored. It reads no data. The outcomes:

- **No findings**: the checks go on to the dataset.
- **Findings, or code that does not parse**: the task is rejected, `rejected_by_input_checks` with `unsafe_code`, and the message names each rule and line (see "Error codes"). Nothing runs and the dataset is not listed or read.
- **Rule file missing, unreadable, without the `# version:` line, or one Semgrep cannot load (a YAML or rule error)**: every task is held, like an unset `ApprovedImages`. It keeps its phase and is checked again at the next poll; the Agent logs an error. A broken config must not reject research.
  Test a rule file with `ScanRules/test.sh` before you deploy it (see `dev/federated/README.md`).
- **Semgrep fails or times out**: the task fails, `SYSTEM_ERROR` with `internal_error` and the message "the code scan could not run". Semgrep's error output is in the Agent log. A broken install is not the researcher's fault, so it is not a rejection.

The version and SHA-256 of the rule file used are saved with the task in `federated-outputs` as `<taskId>.scan.json` at the time of the scan, and sent on every final report as `ScanRulesVersion` and `ScanRulesSha256` (see "Reporting a result"). Submission stores them and shows them as `scan_rules_version` and `scan_rules_sha256` in `GetTask` metadata and per hospital in `GetStudy` and `GetStudyVersion`, so DAAMS and the audit trail see which rules each hospital applied. They are not shown on the Egress review page. Change the version line whenever the file changes; the SHA-256 changes on its own.

Semgrep makes the Agent image larger: about 980 MB instead of about 420 MB. The image installs a pinned Semgrep from PyPI, with hashes, at build time; nothing is downloaded at run time. How hospitals get or build the Agent image is still open (see `dev/federated/README.md`).

### Runner image

The runner, `<registry>/federated-runner:<version>` (published from this repository; sites approve it by its full name with its digest, see `runner/README.md`, "Publishing the runner"; the dev stack builds it locally as `federated.local/spms-datalake/federated-runner:<version>`; the version is in `images/versions.env`), is the image that a researcher's Python code runs in at the hospital. The researcher's SPE is a notebook that `spms-spe-operator-go` starts from the research environment's `jupyter-acro` (Open Data Hub 2025b, Python 3.12, plus ACRO 1.1.0 with the research environment's thresholds). At the hospital, a version of the same operator on OpenShift will start a locked-down pod from the runner. The runner is built on `jupyter-acro` without its researcher-facing parts (the Jupyter server, JupyterLab, the kernel and their extensions), so it has the SPE's Python, libraries and ACRO thresholds (see the runner README, "Base image"). It has no package installers, and one command: `run-analysis <code.py> <dataset dir> <result.json>`. The command checks the dataset against its `schema.json`, calls the researcher's `site_analysis(df)`, checks the return value and writes `result.json`. No error message contains a data value. The Agent starts it for a code task (see "Running a code task"), so `ApprovedImages` must list it. See [`runner/README.md`](../runner/README.md) for the command, the `result.json` format, the error codes, the pod settings and the tests.

### Output approval

Every result waits for a reviewer, so a site must run the Data Egress app (`Egress/Data-Egress-API` and `Egress/Data-Egress-UI`) and connect it to the Agent in both directions. `dev/federated/docker-compose.yml` and its realm files are a working example.

- **Keycloak realm for the Egress app** (`Data-Egress`): realm roles `data-egress-admin` (reviewers) and `tre-admin`; a reviewer user per person with `data-egress-admin`; the clients `Data-Egress-API` and `Data-Egress-UI`. The UI client must put the realm roles in the ID token (a realm-role mapper with "Add to ID token" on, claim `realm_access.roles`). Without it every page of the UI says "access denied".
- **Agent → Egress app.** A confidential client in the Egress realm with a service account that has `tre-admin`, and an audience mapper (type "Audience", included client audience `Data-Egress-API`, added to the access token). The Egress API accepts only tokens whose audience is in its `DataEgressKeyCloakSettings:ValidAudiences`; without the mapper every registration gets 401, and after `EgressUnreachableGiveUpMinutes` the tasks fail. The dev realm's `tre-agent` client is an example. Set the Agent's `FederatedEgressSettings:BaseUrl` to that realm (for example `https://<keycloak>/realms/Data-Egress`), `ClientId` and `ClientSecret` to the client, and `ApiEndpoints:EgressApiUrl` to the Egress API. Without them the Agent holds every result and logs an error once per poll.
- **Egress app → Agent.** A user in the TRE realm with the realm role `data-egress-admin`, stored in the Egress app with `TreCredentials/UpdateCredentials`, and a client in the TRE realm whose tokens carry an audience listed in the Agent's `TreKeyCloakSettings:ValidAudiences`. Set the Agent's `FederatedTaskSettings:EgressAccount` to this user's username: the Agent records decisions only from it, and a hospital Agent refuses to start without it. Give `data-egress-admin` in the TRE realm only to this login too.
- **Egress app settings.** The shipped `appsettings.json` files point at the upstream project's Keycloak and at localhost, so set all of these, or the Egress app sends the stored login and its secrets elsewhere:
  - Egress API: `TreKeyCloakSettings:BaseUrl`, `ClientId` and `ClientSecret` (the TRE realm and the client above), `TreAPISettings:Address` (the Agent), and `DataEgressKeyCloakSettings:Authority`, `MetadataAddress`, `BaseUrl`, `ClientId`, `ClientSecret` and `ValidAudiences` (the Egress realm, for reviewers' tokens).
  - Egress UI: `DataEgressKeyCloakSettings` (the Egress realm and the UI client) and `DataEgressAPISettings:Address` (the Egress API). Optional: `HospitalName`, shown in the header so a reviewer always sees whose requests these are. The UI loads no fonts or scripts from outside the hospital.
- **Encryption key.** The Egress API encrypts that stored login with `EncryptionSettings:Key` (a Base64 AES key of 16, 24 or 32 bytes). There is no default; the API does not start without it. Keep it secret, and store the login again if the key changes.
- **Token issuer.** The Agent's `TreKeyCloakSettings:Authority` must equal the `iss` of the tokens the Egress app sends, character for character. If the Agent can't reach the issuer's address, set `TreKeyCloakSettings:MetadataAddress` to one it can reach; the signing keys are fetched from there.

### Agent identity

The Agent must run with the TRE service account: `ConfigInputMethod` is `Upload` for the TRE in the Agent's own database. If it is not, the Agent logs a warning and runs no federated task. The service account is the Keycloak client of the TRE (`Tre.KeycloakClientId`), with the role `tre-admin`. It logs in with the node's own key, not a client secret: set `SubmissionKeyCloakSettings:PrivateKeyPath` and `KeyId` (`<tre>:<n>`), and register the public key (see "Node keys"). The Agent signs each release with the same key.

### Buckets and policies

Agent.Api creates the buckets and policies at startup. Settings are in the `FederatedTaskSettings` section of `Agent/Agent.Api/appsettings.json`. Keys that are not set there use the defaults below.

| Setting | Default |
|---|---|
| `DatasetBucket` | `federated-datasets` |
| `DatasetPrefix` | `dataset/` |
| `AllowedExtensions` | `["csv"]` |
| `UploadPolicyName` | `dataset-upload` |
| `OutputBucket` | `federated-outputs` |
| `OutputReadPolicyName` | `federated-outputs-read` |
| `DatasetUnreachableGiveUpMinutes` | `60` |
| `EgressUnreachableGiveUpMinutes` | `1440` |
| `EgressAccount` | none: required for a hospital Agent (`egress-app` in dev) |
| `MaxRunMinutes` | `30` |
| `DefaultCpuCores` | `1` |
| `MaxCpuCores` | `4` |
| `DefaultRamGb` | `8` |
| `MaxRamGb` | `16` |
| `DefaultDiskGb` | `1` |
| `MaxDiskGb` | `4` |
| `MaxConcurrentRuns` | `2` |
| `DockerEndpoint` | `unix:///var/run/docker.sock` |

The last nine settings are for code tasks (see "Running a code task"). `MaxRunMinutes` is the longest a run may take. The Default and Max values are CPU cores, RAM in GB and `/tmp` disk in GB; a request above a max is reduced to it. `MaxConcurrentRuns` is how many code runs this Agent may hold at once; every run still present counts, including one that has exited and is not removed yet. `DockerEndpoint` is the Docker daemon that starts them. At startup the Agent logs an error, and still starts, if `MaxConcurrentRuns` or `MaxRunMinutes` is 0 or less, or if it cannot reach Docker. The values are placeholders until the hospitals confirm their capacity. For a dev stack, see [dev/federated](../dev/federated/README.md).

`AllowedExtensions` sets only which files the upload policy accepts. A list you configure replaces the default. The Agent reads only `.csv` files, whatever this setting holds.

The `dataset-upload` policy allows:

- `s3:ListAllMyBuckets`, `s3:GetBucketLocation`, `s3:GetBucketPolicyStatus` on all buckets.
- `s3:ListBucket`, `s3:ListBucketMultipartUploads` on the dataset bucket.
- `s3:GetObject` on `federated-datasets/dataset/*`.
- `s3:PutObject`, `s3:AbortMultipartUpload`, `s3:ListMultipartUploadParts` on `federated-datasets/dataset/*.csv`, and on `federated-datasets/dataset/*/schema.json` (the schema of a dataset).

It has no delete permission, and no access to `federated-outputs`.

The `federated-outputs-read` policy is for the data custodians. It allows:

- `s3:ListAllMyBuckets`, `s3:GetBucketLocation`, `s3:GetBucketPolicyStatus` on all buckets.
- `s3:ListBucket` on `federated-outputs`.
- `s3:GetObject` on `federated-outputs/*`.

It has no write and no delete permission.

### Give a user access

Link the user to a policy in one of two ways. Use the one your deployment is set up for.

- Add the user to the Keycloak group with the name of the policy: `dataset-upload` for uploaders, `federated-outputs-read` for custodians. RustFS maps the `groups` claim to the policy of the same name.
- Or set the `policy` user attribute to the policy name (the attribute name is `MinioTRESettings:AttributeName`).

Only admins may edit the `policy` attribute. If users can edit their own attributes, they can give themselves any policy. Check this in Keycloak.

### RustFS OIDC settings

Set these on RustFS. Use your own values. Never commit the client secret.

```
RUSTFS_IDENTITY_OPENID_ENABLE=on
RUSTFS_IDENTITY_OPENID_CONFIG_URL=<keycloak>/realms/<realm>
RUSTFS_IDENTITY_OPENID_CLIENT_ID=<client-id>
RUSTFS_IDENTITY_OPENID_CLIENT_SECRET=<client-secret>
RUSTFS_IDENTITY_OPENID_SCOPES=openid,profile,email
RUSTFS_IDENTITY_OPENID_GROUPS_CLAIM=groups
RUSTFS_IDENTITY_OPENID_USERNAME_CLAIM=preferred_username
RUSTFS_IDENTITY_OPENID_EMAIL_CLAIM=email
RUSTFS_IDENTITY_OPENID_REDIRECT_URI=<rustfs>/rustfs/admin/v3/oidc/callback/default
RUSTFS_IDENTITY_OPENID_DISPLAY_NAME=<login button label>
RUSTFS_OUTBOUND_ALLOW_ORIGINS=<keycloak origin, for example http://keycloak:8080>
```

RustFS 1.0.4 blocks outbound calls to private addresses. Without `RUSTFS_OUTBOUND_ALLOW_ORIGINS` (origin only, no path, same host as `CONFIG_URL`), OIDC discovery fails and the log says "discovery blocked by outbound policy".

Two things to check in Keycloak:

- The client needs a `groups` mapper of type Group Membership, with "Full group path" off.
- The `iss` claim in the token must equal the `CONFIG_URL` that RustFS discovers, character for character. Otherwise the console login loops and STS fails with "no OIDC provider configured for issuer". The issuer hostname must be one that the browser, the S3 client and RustFS all reach.

## Orchestrator setup

Submission.Api keeps result files in its own RustFS, not in the TRE and not in the researcher store. Settings are in the section `FederatedResultsStorageSettings`:

| Setting | Default |
|---|---|
| `Url` | none |
| `AccessKey` | none |
| `SecretKey` | none |
| `Bucket` | `federated-results` |
| `AWSRegion` | `us-east-1` |

- Use a separate RustFS. Only Submission.Api may reach it. Do not expose it to TREs or researchers.
- Use a dedicated service account, not the root account. Grant it only these actions:
  - on the bucket `arn:aws:s3:::federated-results`: `s3:CreateBucket`, `s3:GetBucketLocation` (to find or create the bucket), `s3:ListBucket` (so a missing file is reported as missing, not as access denied) and `s3:GetBucketPolicy` (for the startup check below);
  - on the objects `arn:aws:s3:::federated-results/*`: `s3:PutObject` and `s3:GetObject`.

  Submission does not need `s3:ListAllMyBuckets`. Without `s3:GetBucketPolicy` it still works, but logs a warning that it did not check the bucket policy.
- Do not set a bucket policy. Submission logs an error at startup if it finds one.
- Use TLS in production. Plain HTTP is for the local Docker stack only.
- Switch on server-side encryption in RustFS. It is a deployment setting and is not done by the code.
- Keep the keys in secrets or configuration, never in the repository.

Upgrading from inline results: the migration `FederatedResultFiles` drops the old `ResultValue` and `ResultRowCount` columns. A task that was COMPLETE before the migration keeps its state but has no result file, so `GetTaskResult` returns 404 `result_not_found` for it. The values cannot be recovered, not even by a rollback. Deploy Agent.Api and Submission.Api together.

Upgrading to task phases: deploy Submission.Api before (or together with) the Agent. A new Agent gets 404 from an old Submission's `ReportProgress` and does not run tasks. The migration `AddFederatedTaskPhases` fills in the phase of existing rows from their TES state. Input-check errors reported before this change stay `failed`.

Upgrading to study versions: the migration `AddFederatedStudyVersions` deletes every existing federated task, with its phase history, because a task now belongs to a study version and old tasks have none. Their result files stay in `federated-results` but no API call reaches them. `Enqueue` now returns a version ID, and `Cancel` takes one.

Planned follow-ups:

- Store results in the project's output bucket, once a mapping from `study_id` to project exists.

### Code-task intake settings

What a code task may ask for is set in the section `FederatedTaskSettings`:

| Setting | Default | Meaning |
|---|---|---|
| `ApprovedRunnerImages` | none | The executor images a code task may use. Exact, case-sensitive match. Set it per deployment, for example `FederatedTaskSettings__ApprovedRunnerImages__0=<registry>/federated-runner:<version>@sha256:<digest>`; the dev stack's Compose file sets it from `RUNNER_VERSION` in `images/versions.env`. Empty refuses every code task, and Submission logs a warning at start. Outside Development it also warns when an image is in the dev registry `federated.local/`, which hospitals cannot pull. |
| `MaxCpuCores` | `4` | The largest `resources.cpu_cores`. |
| `MaxRamGb` | `16` | The largest `resources.ram_gb`. |
| `MaxDiskGb` | `20` | The largest `resources.disk_gb`. |
| `StudyTimeoutMinutes` | `10080` (7 days) | A study version's deadline, from intake (see "Studies and versions"). |
| `SmallNumberMinimum` | `10` | A released hospital's n below it is shown to DAAMS as `"<minimum"` (`hospital.<tre>.n`), and with exactly one such hospital the next-smallest as `"masked"`. Keep it equal to the aggregator's `SmallNumberMinimum` and to the research environment's ACRO minimum. A value below 1 is used as 1, with a warning at startup. |
| `StudySweepSeconds` | `300` | How often the sweep decides study versions' outcomes. |
| `AggregationTimeoutMinutes` | `1440` (24 hours) | How long a version ready for aggregation may wait before it fails with `aggregation_timeout` (see "Pooling the results"). |
| `KeyValidityDays` | `365` | How long a node key is valid from registration, unless the operator sets an earlier `expires_at` (see "Key expiry"). |
| `KeyWarnDays` | `30` | From how many days before its expiry a key is listed as `expiring` and logged as a warning once a day. |
| `AuditRetentionDays` | `365` | How long audit entries and phase changes are kept, at least (see "Audit trail"). Below 365 Submission doesn't start. Nothing deletes them. |

These are Submission's settings. The Agent has its own `MaxCpuCores`, `MaxRamGb` and `MaxDiskGb` (see "Buckets and policies"), with their own defaults (the disk maximum is 4 there, 20 here), and reduces a request to them. Keep Submission's maxima at or below the Agent's. The poll response carries the code of every queued code task, up to 256 KiB each.

The resource defaults are placeholders until the hospitals confirm their capacity. The 256 KiB limit on the code is fixed. Submission refuses to start if a maximum, `StudyTimeoutMinutes`, `StudySweepSeconds` or `AggregationTimeoutMinutes` is 0 or less.

### DAAMS permit check settings

The section `DaamsSettings` says where intake checks each study's data permit (see "The data permit check"):

| Setting | Default | Meaning |
|---|---|---|
| `BaseUrl` | none | DAAMS's API root, including `/api` (for example `https://daams.example/api`); intake adds `/permits/{id}/`. Without it, every study is refused with `permit_unavailable`, and Submission logs that at startup. There is no switch to skip the check. |
| `ApiKey` | none | The orchestrator's key for that API, sent as `X-API-Key`. Never logged. |
| `TimeoutSeconds` | `1` | The longest one attempt may take; the whole check stays under 5 seconds. |

On the dev stack, a fake DAAMS answers for seven permits (see `dev/federated/README.md`).

### DAAMS's client

A confidential client in the Orchestrator realm (on the dev stack, `daams`), with only the service account enabled (no standard flow, no direct grants), whose service account has the realm role `federated-submitter` and nothing else, and an audience mapper (type "Audience", included client audience `Orchestrator-API`, added to the access token). DAAMS keeps the client secret and gets its token with the client-credentials grant from `<keycloak>/realms/Orchestrator/protocol/openid-connect/token`. Its access token must carry `sub`, which Keycloak adds through the default client scope `basic` (Keycloak 25 and later): if that scope is removed from the client, or lightweight access tokens are turned on, the token has no `sub`, and DAAMS gets 403 on submit and sees no studies. See "Who can call" under "The TES API".

### Aggregator

The aggregator is an Agent.Api deployment with `FederatedTaskSettings:Role = Aggregator` (the default is `Hospital`; any other value stops the Agent at startup). It runs on the research side, not at a hospital, and needs:

- a Keycloak client in the Orchestrator realm whose service account has the realm role `federated-aggregator`, set as `SubmissionKeyCloakSettings` (`ConfigInputMethod` `Upload`, `ClientId`), logging in with its own key: `PrivateKeyPath` and `KeyId` (`aggregator:<n>`), no client secret (see "Node keys");
- the crypt4gh private key that every hospital encrypts to: `FederatedTaskSettings:AggregatorPrivateKeyPath` and its `AggregatorKeyPassphrase`, with `Crypt4ghPath` (default `/opt/crypt4gh/bin/crypt4gh`) and `Crypt4ghTimeoutSeconds` (default 60). Without the key it can't decrypt any result, and every version fails with `result_unreadable`. Hospitals configure the matching public key as `AggregatorPublicKeyPath`;
- `ApiEndpoints:SubmissionApiUrl`;
- `FederatedTaskSettings:ApprovedImages` (required in this role), `DockerEndpoint`, `MaxRunMinutes`, `MaxConcurrentRuns` and the run limits, as a hospital Agent;
- `FederatedTaskSettings:SmallNumberMinimum` (default `10`): the fewest people a pooled result and a pooled ACRO cell may be based on (see "Small numbers in the pooled result"). A value below 1 is used as 1, and the Agent logs it at startup. There is no other floor: the research environment's operator runs the aggregator and chooses the value. The spec's refusal of less protective values (§4.6) is deliberately not built;
- its own databases (Hangfire must not share a hospital Agent's).

It skips the hospital-only setup: no dataset or output buckets, no Egress, no `TreName`. It does scan the code, with its own rule file (see step 3 above). It has the same security note as a hospital Agent: the Docker socket is root on its host; production moves to the research environment's SPE operator, as hospitals move to theirs.

Every container and volume carries the label `fed.owner` (`hospital` or `aggregator`), so a hospital Agent and the aggregator on one Docker daemon never sweep or count each other's runs. Runs from before the label belong to the hospital. Still run at most one Agent of each role per daemon.

## Security

Who may access the orchestrator, what each role and each infrastructure access allows, which logs record it and how
it is audited: `docs/orchestrator-access.md`.

Trust boundaries:

- The TRE trusts only its own RustFS, outgoing HTTPS to Submission.Api, and the hospital's Data Egress app. Nothing outside the hospital calls into the TRE. The Egress app calls the Agent's `EgressResults` with the decision.
- The orchestrator RustFS is reachable only by Submission.Api.

Who can read what:

- Data custodians read the TRE copy in `federated-outputs`, with `federated-outputs-read`. Dataset uploaders cannot.
- A `orchestrator-admin` user fetches a hospital's result through `GetTaskResult`, encrypted: only the aggregator, with its private key, can read it. The pooled result is readable as before.
- A `orchestrator-auditor` user reads every study's audit trail and views, never a result file, and changes nothing.
- A submitter (DAAMS's client) reads only the pooled result of its own studies, through `GetStudyResult`. In a study with one hospital, that is the hospital's result as its reviewer released it on its own.
- Only the Agent service account of a TRE can report, and only for the tasks of that TRE.
- The Agent uses its existing TRE storage credentials for `federated-outputs`. Submission uses its own service account for `federated-results`.

Integrity:

- The Agent releases a result only if its SHA-256 equals the one the reviewer approved (`object.sha256` in the review record), so `result_sha256` is the SHA-256 shown on the review page.
- The Agent declares the SHA-256 of the approved plaintext, and Submission stores it as `result_sha256` (it can't compute it: the file is encrypted). The Agent compares it with the SHA-256 of its own copy before it marks the copy as released; the aggregator checks the decrypted result against it before pooling. Submission computes the ciphertext's own hash and names and checks the stored file by it.
- The TRE copy then has the metadata `released-key` and `released-sha256`. A custodian can show that the released file is byte for byte the TRE copy. The tag can be missing on a released file (see "Reporting a result"). Without it, compare the copy with the approved hash in the review record (`object.sha256` in `<taskId>.review.json`).
- `GetTaskResult` checks the stored ciphertext against its own hash on every read; the aggregator checks the decrypted result against `result_sha256` (the approved hash) before pooling.
- Each release carries the hospital's signature over the ciphertext's and the dataset's hashes, made with the hospital's own key (see "Node keys"). Submission refuses a release without a valid signature, and the aggregator checks it again before pooling. A changed stored result or hash no longer matches the signature.
- Submission logs each accepted release (task id, TRE, size, SHA-256) and never the content.

Known risks:

- Automatic disclosure control covers ACRO tables and the pooled `n` only (see "Small numbers in the pooled result"): pooled cells under the minimum are withheld, a study whose pooled `n` is under the minimum is not pooled, and the review page highlights small ACRO cells at each hospital. Other values the code returns are not checked: the hospital's reviewer and the research environment's export reviewer must catch a value about very few people, or one person's exact value.
- Error reports are not reviewed. Error reports (`EXECUTOR_ERROR`, `SYSTEM_ERROR`, input-check rejections) leave without review. The researcher's code can put data in an exception or in its output, so the Agent never forwards text the code produced: the orchestrator gets a fixed code and message, and the details stay in the TRE logs. The cost is that a researcher sees only the kind of failure (see "Running a code task"). The container's stdout and stderr are never kept.
- The code scan is not complete. Static analysis of Python can't catch every way to reach the network, files or the system, so code that gets past it still runs only in the locked-down container. `dev/federated/README.md` lists the known gaps of the default rules.
- The Agent has the Docker socket, which is root-equivalent on the host, and `/outputs` has no size limit beyond the per-file cap. Both are PoC limits (see "Running a code task").
- The orchestrator's key registry alone proves nothing to a third party: whoever controls the orchestrator could register a key of its own. A third party trusts a hospital's key only through the fingerprint the hospital published outside the orchestrator (see "Verifying a result without the orchestrator").
- Any `orchestrator-admin` user can read the pooled result of every study. A hospital's own result is readable only by the aggregator: whoever holds its private key (and its passphrase) can read every hospital's result, so it is given to the aggregator only.
- Orphan files. Submission writes the file before it saves the `released` phase. If the row save fails, or a concurrent report wins, the file stays in the orchestrator bucket with no row that points to it. The key holds the SHA-256, so it never overwrites another result. No API call can reach an orphan. An orchestrator admin can find and delete orphans in the bucket.

Planned follow-ups:

- Researcher access scoped by study, once a mapping from `study_id` to project exists.
- A rule for the TRE name in `SaveTre`.
- Separate storage credentials for the Agent.

## Node keys

Each hospital's Agent and the aggregator log in to Keycloak with their own key, not a client secret (`private_key_jwt`, RFC 7523). The hospital's Agent also signs each release with the same key. The private key stays at the node (`docs/node-contract.md`, section 2). The orchestrator keeps only the public keys, in its key registry:

| Route | Role | What it does |
|---|---|---|
| `POST /api/FederatedKeys/Register` | `orchestrator-admin` | Body `{ "owner", "jwk", "fingerprint", "expires_at" }`. `owner` is a registered TRE's name, or `aggregator`. `jwk` is an EC P-256 public JWK, as a JSON string. `fingerprint` is its RFC 7638 thumbprint as the hospital gave it, written `SHA256:<base64url>`. `expires_at` is optional: an earlier expiry than the default (`KeyValidityDays` from now), for example when the hospital's agreement ends sooner. It must be in the future. The registry numbers the key `<owner>:<n>` (its `kid`) and answers with the key's record. |
| `POST /api/FederatedKeys/Remove` | `orchestrator-admin` | Body `{ "kid", "reason" }`. `reason` is `rotated` (the hospital changed its key) or `compromised` (the private key may have been copied). |
| `GET /api/FederatedKeys/List?owner=` | `orchestrator-admin`, `orchestrator-auditor` | Every key, current and removed, with `added_at`, `added_by`, `expires_at`, `expiring` (a current key within `KeyWarnDays` of its expiry), `removed_at`, `removed_by` and `removal_reason`. |
| `GET /api/FederatedKeys/{owner}/jwks` | none (internal) | The owner's current keys as a JWKS, without keys past their expiry date. Keycloak reads it. It is not on the public allow-list. |

A key is never replaced or deleted, and a key is registered only once: the same public key can't be registered again, for any owner, even after it was removed. A TRE can't be named `aggregator`. Each registration and each removal is an audit entry (`key_registered`, `key_removed`) with the operator. A refused request gets 400 `invalid_key`.

Each hospital's Keycloak client uses Signed JWT authentication with the JWKS address `<FederatedKeys:JwksBaseUrl>/api/FederatedKeys/<tre>/jwks` (setting `FederatedKeys:JwksBaseUrl`, Submission's address as Keycloak reaches it, else `SubmissionApiUrl`). Submission creates new TREs' clients this way, without a secret, and the onboarding file names the client and holds no credential. After each registration or removal, Submission clears Keycloak's key cache (as the `KeycloakAdmin` account, which needs realm-management `manage-realm` for this), so the change takes effect at once. If the clear fails, Submission keeps the change, logs an error, and answers with `keycloak_cache_cleared: false`. Keycloak may then keep using its old list of keys, so a removed key may still log in. Clear the cache again (`POST /admin/realms/<realm>/clear-keys-cache`, or "Clear keys cache" in the realm's settings) until it succeeds. Access tokens issued before a removal stay valid until they expire (5 minutes by default).

Removal:

- A removed key stops logging in, and Submission refuses new releases signed with it.
- `rotated`: results the key signed while it was current stay valid.
- `compromised`: results the key signed that are not pooled yet are never pooled. Their version fails with `invalid_signature`. Pooled results stay as they are; the audit shows the key's removal, so a reader can judge them.
- `expired`: see "Key expiry". Like `rotated`, results the key signed while it was current stay valid.

### Key expiry

A key expires like a certificate. Each key has an `expires_at`, `KeyValidityDays` (default 365) after its registration unless the operator set an earlier date; keys registered before expiry existed expire 365 days after `added_at`. From that moment the JWKS leaves the key out and Submission refuses releases signed with it (`invalid_signature`). The sweep (every `StudySweepSeconds`) then removes it from the registry as `expired`, as of its expiry date, with a `key_removed` audit entry whose actor is the orchestrator, and clears Keycloak's key cache, so a key Keycloak already knew stops logging in too. The node can't log in until a new key is registered.

From `KeyWarnDays` (default 30) before its expiry a key is listed with `expiring: true`, and the sweep logs a warning for it once a day (`Federated keys: <kid> expires at …`). To rotate before then: the hospital gives the orchestrator's operator a new public key, the operator registers it, the hospital moves its Agent to the new key (`KeyId`), and the operator removes the old one as `rotated`. The node keeps logging in throughout, and results signed with the old key stay valid.

### Login records

Keycloak records every login to the `Orchestrator` realm and every refused one (realm events, `eventsEnabled`): a node's login is a `CLIENT_LOGIN` event with its client (`tre-<name>` or `federated-aggregator`) and `client_auth_method` `client-jwt`; a refused one is a `CLIENT_LOGIN_ERROR` event with the client, the key's `kid` when the assertion named one, and the reason (for example `invalid_client_credentials` for a key that doesn't verify, `client_credentials_setup_required` for a kid the registry doesn't list). Read them in the admin console (realm `Orchestrator`, Events) or with `GET /admin/realms/Orchestrator/events?client=<client>&type=CLIENT_LOGIN_ERROR`. Keycloak keeps them until they are deleted: the realm sets no expiry. A release Submission refuses for its signature is an audit entry (`release_refused`), with the hospital, the task and the reason, and shows in the study's audit trail.

### Renaming a TRE

The registry and the Keycloak client name the TRE's keys by its name. After a rename (see "TRE name"), do these steps, or the TRE's releases are refused with `invalid_signature`:

1. Register the TRE's public key under the new name (a new key: a key can't be registered twice).
2. In Keycloak, set the client's `jwks.url` to `…/api/FederatedKeys/<new name>/jwks`, and give the Agent the new `KeyId`.
3. Remove the keys under the old name as `rotated`, so a TRE created later with the old name can't use them.

### Moving an existing deployment to key login

Clients that existed before this change keep their client secret: Submission doesn't change an existing client. For each hospital's client and `federated-aggregator`:

1. The node makes its key pair and gives the orchestrator's operator the public key and its fingerprint. An operator registers it (`Register`, owner the TRE's name or `aggregator`).
2. In Keycloak, on the client's "Credentials" tab, set "Client Authenticator" to "Signed Jwt" and the algorithm to `ES256`. On the "Keys" tab, turn on "Use JWKS URL" and set it to `<FederatedKeys:JwksBaseUrl>/api/FederatedKeys/<owner>/jwks`. Then regenerate the client secret and don't hand it out, so the former secret no longer logs in.
3. Set the node's `SubmissionKeyCloakSettings:PrivateKeyPath` and `KeyId` (`<owner>:<n>`), remove its `ClientSecret`, and restart it.
4. On Submission, set `FederatedKeys:JwksBaseUrl`, and give its `KeycloakAdmin` account the realm-management role `manage-realm`.

Do all hospitals and the aggregator together: a node with a key but a client that still expects a secret can't log in, and a node with only a secret can log in but can't release.

### Verifying a result without the orchestrator

A third party can check that a hospital released a result, and which one, without the orchestrator's database:

1. Get the hospital's public key and its fingerprint from the hospital, or from its participation agreement with the orchestrator's operator. Compute the key's RFC 7638 thumbprint, and make sure that it is the published fingerprint.
2. Compute the SHA-256 of the stored `.c4gh` file. It must equal the statement's `ciphertext_sha256`.
3. Verify the JWS (`ES256`) with the public key. The statement's `task_id` and `tre` name the release. The signature is in `GetTask` and `GetStudyAudit` (orchestrator admins and auditors), and the stored file in `GetTaskResult`.
4. The file is crypt4gh (authenticated encryption): the signed ciphertext fixes the plaintext, which only the aggregator can read.

## Uploader guide

1. Log in to the RustFS console with your TRE Keycloak account.
2. Open the bucket `federated-datasets`.
3. Use one folder per dataset under `dataset/`. Name it with the dataset's id in the Data Holder Portal (a UUID, for example `dataset/3f6c2a1e-8b4d-4c1a-9e2f-5a7b6c8d9e0f/`): DAAMS names that id in the task, and the permit check matches it. A folder with another name is not found (`dataset_not_found`). The TRE must be registered under the NIF (`taxNumber`) that DAAMS puts in `fed.sites`.
4. Put exactly one lowercase `.csv` file in the folder.
5. To replace a dataset, upload a file with the same name. It overwrites the old one.
6. Numbers use `.` as the decimal point, with no thousands separators. A value that is not of its column's type in `schema.json` fails with `schema_mismatch`.
7. Only files directly in the dataset folder count. Subfolders are ignored.
8. Each column name must be unique. Names are case-sensitive, so `age` and `Age` are different columns.
9. Put a `schema.json` in the same folder, next to the `.csv`. The Agent rejects a task with `schema_not_found` without it. It lists each column in the file's order, with its `name` and its `type`: `integer`, `number`, `string` or `boolean`:

   ```json
   {"columns": [{"name": "age", "type": "integer"}, {"name": "sex", "type": "string"}]}
   ```

   The runner checks the CSV against it (same names, same order, every value of its type). See [`runner/README.md`](../runner/README.md) for the rules. The upload policy allows a file with exactly the name `schema.json` in a dataset folder, as `dataset/<name>/schema.json`, and no other file besides the `.csv`.

You cannot delete files. Ask a RustFS admin if one must be removed. If a folder holds two `.csv` files, tasks fail with `ambiguous_dataset`.

## Deferred SQL datasets

SQL dump datasets are not supported yet. The plan for later:

- A dataset folder may hold a `.sql` dump instead of a CSV. It must be data only: one `CREATE TABLE` and `INSERT INTO ... VALUES` statements.
- Agent.Api checks every statement before it runs any. Any other statement rejects the whole file with a new code, `invalid_sql_dump`.
- The dump loads into an isolated in-memory SQLite database. Uploaded SQL never runs against a real database, and never as a query.
- A plain `pg_dump` will not pass. Export with `--inserts` and remove the `SET` and `SELECT` lines.
- To turn it on: add `sql` to `FederatedTaskSettings:AllowedExtensions` (this also widens the upload policy) and add a `.sql` branch to the dataset reader.

## Known issue: RustFS console loop

The RustFS console loops for non-admin users (rustfs/console#271). The fix is in console v0.1.38. The RustFS 1.0.4 release build pins console v0.1.37, so it does not have the fix. It does not arrive by itself: before you upgrade RustFS, check that the release notes or the build show console v0.1.38 or later. Storage permissions are not affected.

Until then, custodians and uploaders use an S3 client with their Keycloak login (STS) instead of the console.
