---
title: "Hospitals: Joining the Federated SPE"
description: What a hospital provides and agrees to, how its node is identified, what its reviewer checks, and how to build its own node.
published: true
date: 2026-12-16T00:00:00.000Z
tags: federated-spe
editor: markdown
dateCreated: 2026-12-16T00:00:00.000Z
---

# Hospitals: Joining the Federated SPE

This page is for the IT and data teams of a hospital that joins the Federated SPE. It applies to every node: the [reference node](/en/federated-spe/reference-node) or a node that the hospital builds itself.

A **node** is the software at the hospital that takes the hospital's part of a study. The node runs the researcher's code on the hospital's data. A reviewer at the hospital approves the result. Then the node sends the result to the orchestrator. The dataset never leaves the hospital: only the result that the reviewer approves does.

The obligations on this page come from the node contract, `docs/node-contract.md` in the code repository. The contract is the binding text. This page explains it in plain words. The hospital's agreement with the orchestrator's operator must state the same obligations.

## What a hospital provides

| Item | What it is |
|---|---|
| A registered name | The hospital's NIF. The orchestrator registers the hospital under this name. DAAMS uses the same NIF in each study. |
| A node | The software that does the obligations below. It opens no inbound ports. It calls the orchestrator over outbound HTTPS only. |
| A node key | An EC P-256 key pair. The node logs in and signs its releases with it (see "The node's identity"). |
| Datasets | One extract per dataset, prepared by the hospital. People who opted out are removed before the extract is loaded. Each dataset is named by its id in the Data Holder Portal. |
| Reviewers | One or more people at the hospital who approve or reject each result before it leaves. |
| Its own trust settings | The orchestrator's task-signing public key, the aggregator's public key, the approved runner image (by digest) and the hospital's code-scan rules. Only the hospital sets these. The orchestrator cannot change them. |

## What a hospital agrees to

### Check every task before it runs

The orchestrator signs each hospital's task. Before the node reads data or runs code, it must:

1. Check the orchestrator's signature against the keys that the hospital configured. Refuse a task with a missing, unknown, expired or wrong signature.
2. Check that the task has the agreed shape, and that the SHA-256 of the code equals the hash in the task.
3. Run only images on the hospital's own approved list.
4. Scan the code with the hospital's own rules, and refuse code that the rules flag.
5. Check that the dataset exists, with its `schema.json`.

### Run the code in isolation

The researcher's code must run with:

- no network,
- a read-only file system, except a scratch `/tmp` and the output folder,
- an unprivileged user and no package installers,
- limits on CPU, memory, disk and time.

The node must not keep the run's standard output and error. Researcher code can print data values. The run produces one small JSON result (at most 65,536 bytes).

### Review before release

A person at the hospital approves every result before it leaves the node. The reviewer sees the researcher's code, including `aggregate()`, and the exact result. Nothing is withheld automatically at the hospital. The reviewer is the hospital's protection against patient-level data in a result. See "What the reviewer checks" below.

### Encrypt to the aggregator, and sign the release

The node releases only the exact bytes that the reviewer approved:

- It encrypts them with Crypt4GH (a GA4GH standard) to the aggregator's public key. It never releases a result without encryption. The orchestrator stores the encrypted result, but cannot read it.
- It signs each release with the hospital's own key. The signature covers the hash of the encrypted file and the hash of the dataset. The orchestrator refuses a release with a missing or wrong signature.

A rejection is reported with the reviewer's reason.

### Clean up

When a part ends (released, rejected, failed or cancelled), the node deletes the staged copy of the dataset and the run's files. It deletes a result that did not leave. It keeps a released result as its record of what left. It reports the clean-up to the orchestrator. If the orchestrator cancels a part, the node stops the run, withdraws the review and deletes the result before it confirms.

### Keep evidence

For as long as the orchestrator's audit retention (one year by default, configurable, never less), the node keeps a record of each part: the task ID, the hashes of the code and the dataset, the version of the scan rules, the time of each phase, the reviewer's decision, the hash of the result, and the deletion of staged data. Each entry names who or what acted.

### Where the run happens

The node can run the code with any technology: Docker, Kubernetes, a version of the SPE operator on the hospital's OpenShift, or the hospital's own TES server. The isolation, the clean-up and the rule on logs must still hold. A TES server keeps executor logs by default: the hospital must turn this off.

The hospital is responsible for these obligations on its own infrastructure. The orchestrator does not check them. They are part of the hospital's agreement.

## The node's identity

Each node has its own key. No shared secret is used.

1. The hospital makes an EC P-256 key pair at the node.
2. The hospital gives the orchestrator's operator the public key and its fingerprint. The fingerprint is the RFC 7638 thumbprint (SHA-256, base64url), written `SHA256:<value>`.
3. The operator registers the key. The registry gives it a key ID, for example `500123456:1`.
4. The hospital publishes the fingerprint outside the orchestrator, in its participation agreement. A third party can then trust the key without trust in the orchestrator.

Rules for the key:

- The private key never leaves the node. It is never in a bucket, an image, a repository or a message. Whoever holds it acts as the hospital.
- The node logs in with the key and gets a short-lived token. The orchestrator takes the hospital's identity from the token, never from the content of a request.
- A key expires after `KeyValidityDays` (365 by default, configurable), unless the operator sets an earlier date. From `KeyWarnDays` (30 by default, configurable) before the expiry, the operator gets a warning. Give the new public key before the expiry date. Otherwise the node cannot log in or release from that date.
- To change the key, give the operator the new public key. When it is registered, ask the operator to remove the old key as `rotated`. Results that the old key signed stay valid.
- If the private key can be copied by someone else, tell the operator at once. The operator removes the key as `compromised`. Results that this key signed, and that are not pooled yet, are never pooled.

## What the reviewer checks

The reviewer's decision is the last control before a result leaves the hospital. The aggregator applies small-number rules to ACRO tables after pooling. Everything else depends on the people who review: the hospital's reviewer first, then the HDAB reviewer in Lake Admin.

Before you approve a result, check these items. The list applies to every node. For the screens of the reference node, see [Reference Node](/en/federated-spe/reference-node).

| Item | What to look for |
|---|---|
| The study and the permit | The study, the researcher and the data permit are the ones that your hospital expects. |
| The code (`site_analysis`) | The code computes counts, sums, means or models, not lists of records. Look for code that returns rows, identifiers, dates or other values copied from single records. Output that the code prints is discarded and does not leave. |
| `aggregate()` | This function combines your result with the results of the other hospitals. Make sure that it combines them. A function that returns one hospital's result unchanged (for example `return results[0]`) passes your result to the researcher as it is. |
| The result | The values are the values that the code is meant to produce. `n` is the number of people that the result is based on. Make sure that it is plausible for your dataset. |
| ACRO tables and small cells | Cells that describe fewer than 10 people are withheld after pooling, by the aggregator, before the researcher sees anything. Your hospital can still decide not to release them, for example under a local rule. |
| Values outside ACRO tables | These values are not checked for small numbers automatically. A mean of two people, a minimum or a maximum, or a count returned as a plain value can describe one person. You and the HDAB reviewer are the only check. |
| Single-hospital studies | If your hospital is the only one in the study, your result is not combined with other results. It goes to the researcher on its own, after the aggregator's small-number checks and the HDAB review. Review it as a final result. |
| New versions of a study | A study can come back as a new version, with the same code, over a different set of hospitals. The difference between two pooled results can show one hospital's own figures. Only differential privacy prevents this, and the Federated SPE does not apply it. |

If you are not sure, reject the result and give the reason. The researcher sees the reason. The researcher can submit a corrected study as a new version.

## Build your own node

### When to build one

Most hospitals install the [reference node](/en/federated-spe/reference-node). A hospital builds its own node when, for example:

- it must run the code on its own platform (OpenShift, Kubernetes, or its own TES server), and the reference node only starts runs with Docker today.
- it has its own review or approval workflow, and the result must go through it.
- its rules do not let it run software from an outside supplier at that place in its network.

### The node contract in short

The full contract is `docs/node-contract.md` in the code repository. The details of each route and format are in `docs/federated-tasks.md`.

| Part | What the node does |
|---|---|
| Identity | Logs in to Keycloak (realm `Orchestrator`) with the client-credentials grant and a client assertion signed with its key (RFC 7523, "Signed JWT"). The assertion is ES256, with `iss` and `sub` the client ID, `aud` the realm's issuer, a new `jti`, a lifetime of at most 60 seconds, and the key ID in `kid`. The client has no secret. Its service account has the role `tre-admin`. |
| Fetching work | Polls `GET /v1/tasks?view=FULL` (the GA4GH TES 1.1 `ListTasks` call) regularly. The reference node polls every minute. The answer holds only this hospital's unfinished parts, most urgent first, at most 50. A part to cancel comes first: handle it before new work. |
| The task | Each part is a TES task: one image, the command `["run-analysis", "/code/analysis.py", "/data/<dataset>", "/outputs/result.json"]`, the code inline, one dataset as `dataset://<id>`, and the `fed.*` tags. `fed.signature` is the orchestrator's JWS (ES256) over the part. Check every claim in it against the part. |
| Reporting | `POST /api/FederatedTask/ReportProgress` for the phases `running`, `waiting_for_output_approval` and `canceled`. `POST /api/FederatedTask/ReportResult` (multipart) for the final outcome: `COMPLETE` with the encrypted result and the signature, `CANCELED` for a refusal or a rejection, `EXECUTOR_ERROR` or `SYSTEM_ERROR` for a failure. `POST /api/FederatedTask/ReportCleanup` for the clean-up. |

Two rules apply to every report. The error codes come from a fixed list. A report never contains text that the researcher's code produced, because that text can hold data values.

```mermaid
sequenceDiagram
    autonumber
    participant N as Node (hospital)
    participant K as Keycloak (realm Orchestrator)
    participant O as Orchestrator (Submission)
    participant R as Reviewer (hospital)

    N->>K: Token request with a client assertion signed by the node key
    K-->>N: Short-lived access token
    loop Every minute
        N->>O: GET /v1/tasks?view=FULL
        O-->>N: This hospital's unfinished parts (TES tasks with fed.* tags)
    end
    N->>N: Check signature, code hash, image, code scan, dataset and schema.json
    alt A check fails
        N->>O: ReportResult CANCELED, RejectedAt input_checks, error code
    else All checks pass
        N->>O: ReportProgress running
        N->>N: Run the code in isolation (no network, read-only)
        N->>R: Show the code, aggregate() and the result
        N->>O: ReportProgress waiting_for_output_approval
        alt Reviewer approves
            R-->>N: Approve
            N->>N: Encrypt the approved bytes to the aggregator (Crypt4GH) and sign the release statement
            N->>O: ReportResult COMPLETE, encrypted result, ResultSha256, Signature
        else Reviewer rejects
            R-->>N: Reject, with a reason
            N->>O: ReportResult CANCELED, RejectedAt output_approval, the reason
        end
    end
    N->>N: Delete the staged dataset copy and the run's files
    N->>O: ReportCleanup (items deleted or kept, with SHA-256 and time)
```

### Where your node connects

Your node calls two services. Ask the orchestrator's operator for their addresses.

| Service | Route | Method | Who can call |
|---|---|---|---|
| Keycloak, realm `Orchestrator` | `/realms/Orchestrator/.well-known/openid-configuration` | GET | Anyone (discovery: gives the issuer and the token endpoint) |
| Keycloak, realm `Orchestrator` | `/realms/Orchestrator/protocol/openid-connect/token` | POST | The hospital's client, with its signed assertion |
| Submission | `/v1/tasks?view=FULL` | GET | The hospital's service account (`tre-admin`): its own parts only |
| Submission | `/v1/tasks/{id}` | GET | The hospital's service account: one of its own parts, otherwise 404 |
| Submission | `/api/FederatedTask/ReportProgress` | POST | The hospital's service account only |
| Submission | `/api/FederatedTask/ReportResult` | POST | The hospital's service account only |
| Submission | `/api/FederatedTask/ReportCleanup` | POST | The hospital's service account only |

Submission accepts a report only from a TRE's service account: the token's `azp` is that TRE's Keycloak client, and the token has the role `tre-admin`. A hospital's human admin with `tre-admin` gets 403 on the report routes.

Your node also needs three keys from outside the orchestrator, which the hospital configures:

- the orchestrator's task-signing public key (PEM) and its key ID, for example `task-signing:1`.
- the aggregator's Crypt4GH public key.
- the node's own private key.

### The minimal example to read

The integration tests contain a small simulated node: the class `OtherTreAgent` in `Tests/Federated.IntegrationTests/Stack.cs`. It stands in for the hospital `other-tre`, which has no Agent on the dev stack. Read it, with the helper classes next to it, to see the protocol in a few hundred lines of C#. It shows these steps:

| Step | Where in `Stack.cs` | What it does |
|---|---|---|
| Log in | `ClientTokenSource.RequestAsync` and `Assertion` | Reads Keycloak's issuer from the discovery document. Builds an ES256 client assertion (`iss`, `sub`, `aud`, `jti`, `iat`, `exp` = now + 60 s, `kid` `other-tre:1`). Sends it with `grant_type=client_credentials`. Reuses the token until 30 seconds before it expires. |
| Poll | `OtherTreAgent.PollStatusAsync` | Calls `GET /api/FederatedTask/GetPendingTasksForTre` with the token. This route returns the same list as `GET /v1/tasks?view=FULL`, as a plain array. The test only reads the status code. |
| Report progress | `OtherTreAgent.ProgressAsync` | Sends `running`, then `waiting_for_output_approval`, to `ReportProgress`. |
| Build the result | `OtherTreAgent.ReportReleaseAsync` | Builds the result document (`schemaVersion`, `taskId`, `tre`, `studyId`, `operation`, `dataset`, `datasetSha256`, `completedAt`, `result`). Computes the SHA-256 of the plaintext. |
| Encrypt | `Crypt4gh.EncryptAsync` | Encrypts the document with the `crypt4gh` command-line tool to the aggregator's public key. |
| Sign | `NodeKeys.Sign` | Signs the release statement (`task_id`, `tre`, `ciphertext_sha256`, `dataset_sha256`, `iat`) as a compact JWS (ES256) with the node key. |
| Release | `OtherTreAgent.ReportReleaseAsync` | Posts the multipart form to `ReportResult`: `TaskId`, `State` `COMPLETE`, `ResultSha256`, `DatasetSha256`, `Signature`, and the file `result`. |

The example is not a complete node. It does not check the task signature, scan the code, run the code, ask a reviewer, handle a cancel or report the clean-up. The test gets the task ID from the orchestrator and chooses the result itself. A real node must do every obligation of the contract. The reference implementation of each obligation is listed in section 7 of `docs/node-contract.md`.

### Try your node against the dev stack

The dev stack in `dev/federated` runs the orchestrator, one hospital with the reference Agent (`my-tre`) and the aggregator on one machine. The second registered hospital, `other-tre`, has no Agent. Your node can act as `other-tre`. See `dev/federated/README.md` to start the stack.

1. Start the stack: `docker compose -f dev/federated/docker-compose.yml up -d --build`.
2. Configure your node with these values:

   | Setting | Value on the dev stack |
   |---|---|
   | Keycloak | `http://localhost:8180`, realm `Orchestrator` |
   | Submission | `http://localhost:5034` |
   | Client and key ID | `tre-other-tre`, key ID `other-tre:1` |
   | Node private key | `dev/federated/.keys/other-tre.pem` (the stack writes it) |
   | Aggregator public key | `dev/federated/.keys/aggregator.pub` |
   | Task-signing public key | `trusted-keys.json` in the Docker volume `signing-public` (for example `docker run --rm -v federated-dev_signing-public:/s alpine cat /s/trusted-keys.json`) |

3. Give your node a copy of a dataset named `cohort_2024`, with a CSV and a `schema.json`. You can use `dev/federated/data/cohort.csv` and `dev/federated/data/schema.json`.
4. Submit a study for both hospitals: `cd dev/federated && v=$(./task.sh enqueue cohort_2024 code/analysis.py)`.
5. Get your part's task ID: `./task.sh part "$v" other-tre`.
6. Let your node poll, run and release. Approve `my-tre`'s result at http://localhost:5280 (`reviewer` / `Reviewer1!`).
7. Follow the study with `./task.sh study "$v"`. When both hospitals release, the aggregator pools the results. `./task.sh pooled "$v"` shows the pooled result, and `./task.sh audit "$v"` shows the audit trail with your node's signature.

The study deadline on the dev stack is 30 minutes (`StudyTimeoutMinutes`). The pooled `n` must be at least 10, so your result must have `n` of 7 or more. Do not run the integration tests at the same time, because they also act as `other-tre`.

### There is no automated checker yet

No tool checks that a hospital's own node meets the contract. The dev stack shows that your node can log in, fetch, release and be pooled. It does not show that your node isolates the run, deletes staged data, keeps evidence or refuses bad tasks. Test each obligation yourself. Record how your node meets each one for the hospital's agreement.

## Related Documentation

- **[Reference Node](/en/federated-spe/reference-node)**: the supplied node, data loading and the review screen.
- **[Installation](/en/federated-spe/installation)**: install the orchestrator, the aggregator and the hospitals.
- **[Architecture](/en/federated-spe/architecture)**: how the parts fit together.
- **[API Reference](/en/federated-spe/api-reference)**: the routes and formats.
- **[Audit and Data Protection](/en/federated-spe/audit-and-data-protection)**: what is recorded and who can read it.
- **[Researchers: Writing a Federated Study](/en/federated-spe/researchers)**: what the researcher's code must look like.
