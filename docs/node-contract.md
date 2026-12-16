# Node contract: what a hospital node must do to join the federated SPE

| | |
|---|---|
| Status | Draft, 2026-12-11 |
| For | Hospitals that build their own node, the orchestrator's operator (to put the obligations in each hospital's agreement), and reviewers |

The orchestrator's side (who may access it, its roles and logs) is in `docs/orchestrator-access.md`.

A **node** is the software at a hospital that takes the hospital's part of a study, runs it on the hospital's data, has the hospital's reviewer approve the result, and reports back to the orchestrator. The supplier's Agent is the reference implementation (section 7). A hospital can run that Agent, or build its own node against this contract.

The words **must**, **must not** and **may** are requirements. `docs/federated-tasks.md` has the full detail of each route and format; this document says what a node has to do with them.

## 1. The protocol in one line

A node fetches its tasks with the standard GA4GH TES 1.1 `ListTasks` call, receives TES tasks with TES states and the `fed.*` tags, and reports progress and results with two calls of the orchestrator's own. TES has no operation for a node to report back, so those two calls are this profile's extension.

So the full TES API is the interface between DAAMS and the orchestrator. A node uses TES's `ListTasks` call, task format and states, and reports back with the orchestrator's own two calls.

## 2. Identity

1. A node logs in to Keycloak (realm `Orchestrator`) with its own client, using the client-credentials grant. The client's service account has the role `tre-admin`.
2. The orchestrator knows the node by that client: each registered hospital (TRE) has one Keycloak client. The node's identity comes from its token, never from a request's content.
3. The node logs in with its own key, not a client secret (RFC 7523, Keycloak "Signed JWT"). The key is an EC P-256 key pair. The node signs a client assertion (ES256, `iss` and `sub` the client ID, `aud` Keycloak's issuer for the realm, a new `jti`, valid at most 60 seconds) with its private key, and sends it as `client_assertion` with `client_assertion_type` `urn:ietf:params:oauth:client-assertion-type:jwt-bearer`. The assertion's header names the key (`kid`, for example `hospital-a:1`). The client has no secret.
4. The private key must never leave the node. It must not be in a bucket, an image, a repository or a message. Where the node keeps it (a file, a secret store, an HSM) is the hospital's decision. Whoever holds it acts as the hospital.
5. The hospital gives the orchestrator's operator the public key and its fingerprint (the RFC 7638 JWK thumbprint, SHA-256, base64url, written `SHA256:<value>`). An operator registers it in the orchestrator's key registry, which numbers it (`<tre>:<n>`). The hospital also publishes the fingerprint outside the orchestrator, in its participation agreement with the orchestrator's operator: that is what lets a third party trust the key without trusting the orchestrator.
6. To change its key, the hospital gives the operator the new public key; once it is registered, the hospital asks the operator to remove the old one as `rotated`. If the private key may have been copied, the hospital tells the operator at once, and the operator removes it as `compromised`. A removed key stops logging in at once, and the orchestrator refuses new releases signed with it. Each key also expires, one year after it is registered unless the operator sets an earlier date: from 30 days before, the operator is warned, and the hospital must have given its new key by then, or it can't log in or release from the expiry date until it does. Results a `rotated` or expired key signed stay valid. Results a `compromised` key signed that are not pooled yet are never pooled.

## 3. Fetching work

| Call | What the node gets |
|---|---|
| `GET /v1/tasks?view=FULL` | Its unfinished parts as a TES `ListTasks` response (`{"tasks": [...]}`), most urgent first: parts to cancel, then running, then queued, then waiting for review. At most 50; no paging. Never another hospital's parts. |
| `GET /v1/tasks/{id}` | One of its own parts. Anything else: 404 `task_not_found`. |

1. A node must poll regularly (the reference Agent: every minute) and act on every part it gets.
2. A node must handle a part to cancel (`state` `CANCELING`, metadata `phase` `canceling`) before it starts new work.
3. Each part is a TES task: `state` is a TES state, and `logs[0].metadata.phase` is the phase (section 5).

## 4. The task

Every part follows the federated TES profile (`docs/federated-tasks.md`, "The federated TES profile"):

- **Executor**: one image, and exactly the command `["run-analysis", "/code/analysis.py", "/data/<dataset>", "/outputs/result.json"]`.
- **Inputs**: the researcher's code inline at `/code/analysis.py`, and one dataset as `dataset://<name>`, which the node resolves to its own copy. For studies from DAAMS, `<name>` is the dataset's id in the Data Holder Portal (a UUID): the node names each dataset's folder with that id when the dataset is placed at the node, so a new study needs no setup. A dataset name matches `^[a-z0-9][a-z0-9_-]{0,62}$`, so the id is in lower case, and the file's extension is `.csv` in lower case. A part always has exactly one dataset, even when the study lists a different one for each hospital.
- **Output**: `/outputs/result.json` to `result://`.
- **Tags**: `fed.sites` (this hospital only), `fed.study_id`, `fed.code_sha256`, `fed.hospitals` (the number of hospitals in the study, set by the orchestrator), optional `fed.round` (always 1) and `fed.request_id`, and `fed.permit_id` (the data permit the study runs under: free text up to 50 characters, which may hold a slash or a space; signed as sent, so a node that can't read it still checks the signature) and `fed.requested_by` (the researcher), as DAAMS sent them. `fed.hospitals`, `fed.permit_id` and `fed.requested_by` are informational: a node must not refuse a task without them, or with a value it can't read. The orchestrator checked the permit with DAAMS before the task reached the node.
- **Signature**: `fed.signature`, the orchestrator's signature on this part: a compact JWS (`alg` `ES256`, `typ` `JWT`, `kid` the orchestrator's key and version, for example `task-signing:1`; signature r‖s, base64url). Its payload holds the claims `iss` (`federated-orchestrator`), `iat`, `exp` (Unix seconds: the study version's deadline), `task_id` (the part's `id`), `tre` (lowercase), `study_id`, `round`, `dataset`, `image`, `command`, `code_sha256`, `resources` (`cpu_cores`, `ram_gb`, `disk_gb`), `permit_id`, `requested_by` and `hospitals`; each must equal the part as received (`tre` and the hospital's own name compared ignoring case), and the node must refuse the part once its clock is more than 5 minutes past `exp`.

## 5. Reporting

Progress: `POST /api/FederatedTask/ReportProgress` with `{ "task_id": "...", "phase": "..." }`.

| Phase the node reports | When | TES state |
|---|---|---|
| `running` | It picked a queued part up | `RUNNING` |
| `waiting_for_output_approval` | The result is registered for its reviewer | `RUNNING` |
| `canceled` | It finished cleaning up a part to cancel | `CANCELED` |

The final report: `POST /api/FederatedTask/ReportResult` (multipart), with the TES state of the outcome:

| State | Meaning | Phase it leads to |
|---|---|---|
| `COMPLETE`, with the result file | The reviewer approved; these are the approved bytes | `released` |
| `CANCELED`, with `RejectedAt` `input_checks` or `output_approval` | The node refused the task, or its reviewer rejected the result | `rejected_by_input_checks` or `rejected_at_output_approval` |
| `EXECUTOR_ERROR` | The researcher's code failed | `failed` |
| `SYSTEM_ERROR` | The node failed | `failed` |

Error codes and messages come from the fixed list in `docs/federated-tasks.md` ("Error codes"). A node must never put text produced by the researcher's code in a report: that text can hold data values.

## 6. Obligations

### Before anything runs

1. The node must check the orchestrator's signature (`fed.signature`, section 4) on every poll that acts on a part, before it reads data, runs code, registers a result for review or acts on a decision, and refuse a part whose signature is missing, from a key it doesn't trust, expired, or doesn't match the part: report `CANCELED` at `input_checks` with `invalid_signature`, and release nothing. A part the node can't read well enough to check its signature is refused in the same way, with the reason it can't be read, even when its result is already saved. Only a part to cancel is handled without the check, so clean-up is never blocked. The node trusts only the public keys its own hospital configured: the orchestrator must never be able to change them.
2. The node must check the part against the profile (section 4), and that the SHA-256 of the code equals `fed.code_sha256`.
3. The node must run only images on its own allow-list (`image_not_approved` otherwise).
4. The node must scan the code with its own rules, and refuse code they flag (`unsafe_code`).
5. The node must check that the dataset exists, with a `schema.json`, before the run.

### The run

6. The code must run isolated: **no network**, a **read-only file system** except a scratch `/tmp` and the output folder `/outputs`, an **unprivileged user**, **no package installers**, and **limits** on CPU, memory, disk and time.
7. The node must **not keep** the run's standard output and error. Researcher code can print data values.
8. The run must produce only `result.json` in the result document format (`docs/federated-tasks.md`, "Result document"): a small JSON object with `n`, at most 65,536 bytes.

### Review and release

9. A person at the hospital must approve every result before it leaves the node. The reviewer must see the researcher's code (including `aggregate()`, which combines the result with the other hospitals' results) and the exact result. The reviewer should also see the researcher and the data permit (`fed.requested_by`, `fed.permit_id`) when the task carries them. When `fed.hospitals` is 1, the reviewer must be told that the result is released on its own, without other hospitals' results (after the small-number checks at the aggregator and review by the HDAB reviewer).
10. The node must release only the exact bytes the reviewer approved, encrypted with crypt4gh (GA4GH) to the aggregator's public key, with the SHA-256 of the approved bytes (`ResultSha256`); it must never release a result unencrypted. It must report a rejection, with the reviewer's reason, as `CANCELED` at `output_approval`. The aggregator's public key is configured by the hospital, like the orchestrator's signing key.
    The node must sign each release with its own key (section 2), in the form field `Signature`: a compact JWS (`alg` `ES256`, `typ` `JWT`, `kid` the key's name, signature r‖s, base64url). Its payload is the release statement: `task_id` (the part's ID, lowercase), `tre` (lowercase), `ciphertext_sha256` (the SHA-256 of the encrypted file it sends), `dataset_sha256` (the dataset's, as in `DatasetSha256`, or null) and `iat` (Unix seconds). It must not carry the plaintext's hash (`result_sha256`): the orchestrator shows the signature to its admins and auditors, and a small result could be guessed from that hash. The encrypted file (crypt4gh, authenticated) already fixes the plaintext. The orchestrator refuses a release whose signature is missing, is not by one of the hospital's current keys, does not verify, does not match what is sent, or signs any other claim (`400 invalid_signature`). The signature covers the ciphertext's hash, not its bytes, so a stored result can be checked without reading it. The orchestrator shows its admins and auditors the signature, its key and the ciphertext's hash, never the plaintext's hash.
11. Nothing is withheld automatically at the node: small numbers are checked after pooling, by the aggregator (`docs/proposals/small-numbers-at-aggregation.md`). The orchestrator only masks each hospital's `n` below the minimum in what DAAMS reads. The reviewer is the node's protection against patient-level data in a result.

### Cancellation and clean-up

12. For a part to cancel, the node must stop the run, withdraw the review, delete the result, and then report `canceled`.
13. The node must delete the staged dataset copy and the run's files when a part ends, released, rejected, failed or cancelled. It must delete a result that never left (rejected, failed or cancelled), and keep a released result as its record of what left. It does this only after the final report about the part is settled.
14. The node must report its clean-up with `POST /api/FederatedTask/ReportCleanup`, until the orchestrator accepts it: each item deleted or kept, with its SHA-256 and time, or a failed deletion with a fixed reason (never an error text). A later success is reported again. A part with nothing to clean is reported with an empty list. The body is in `docs/federated-tasks.md` ("Reporting the clean-up").

### Evidence

15. The node must keep, for at least as long as the orchestrator's `AuditRetentionDays` (one year by default, never less), a record of each part it processed: the task ID, the code's SHA-256, the dataset's SHA-256, the scan rules version, the times of each phase, the reviewer's decision and the result's SHA-256, and the deletion of staged data. Each entry names who or what acted.

### Where the run happens

16. A node may run the code with any technology (Docker, Kubernetes, a version of the SPE operator on the hospital's own OpenShift, or its own TES server such as Funnel or TESK) **if** obligations 6 to 8 and 13 hold. With a TES server, the hospital must configure it for isolation and must turn off the keeping of executor logs: TES servers keep them by default.
17. The hospital is responsible for these obligations on its own infrastructure. The hospital's agreement with the orchestrator's operator states them.

## 7. The reference implementation: the supplier's Agent

The supplier's Agent (`Agent/Agent.Api`) does all of the above:

| Obligation | Where |
|---|---|
| Fetch and report (sections 3 and 5) | `FederatedTaskClient` |
| Key login (section 2) | `KeycloakCommon` with `ClientAssertion`; the key from `SubmissionKeyCloakSettings` `PrivateKeyPath` and `KeyId` |
| Signature (1) | `DoFederatedTaskWork` with `TaskSignature` and the keys in `TrustedTaskKeys` |
| Profile and hash (2), images (3), code scan (4), dataset (5) | `DoFederatedTaskWork`, `SemgrepCodeScanner`, `FederatedInputChecks` |
| Isolated run (6), no logs kept (7), result format (8) | `DockerCodeRunner` and the runner image `<registry>/federated-runner:<version>@sha256:<digest>` (`runner/README.md`, "Publishing the runner"). On OpenShift, a run starter for that platform (a version of the hospital's SPE operator) would start the same image with the same rules |
| Review (9, 10) | Registration with the hospital's Egress app; the reviewer's decision bound to the result's SHA-256; the release signed by `ReleaseSigner` with `ReleaseStatement` |
| Cancellation and clean-up (12, 13) | `DoFederatedTaskWork`, `CodeExecution` |
| Clean-up report (14) | The clean-up record `federated-outputs/<taskId>.cleanup.json` (`CleanupRecords`), sent by `DoFederatedTaskWork` |
| Evidence (15) | The phase history, the result document and each hospital's clean-up at the orchestrator; the review and clean-up records in the TRE bucket; the Agent's log |

The Agent starts each run with Docker. Two run starters are future work: one for hospitals that run OpenShift (a version of the SPE operator), and an adapter that hands the run to a hospital's own TES server, added when a node that runs one joins.
