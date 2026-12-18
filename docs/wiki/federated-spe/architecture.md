---
title: Architecture
description: The parts of the Federated SPE, how one study flows through them, their lifecycles, the security model and the main design decisions.
published: true
date: 2026-12-16T00:00:00.000Z
tags: federated-spe
editor: markdown
dateCreated: 2026-12-16T00:00:00.000Z
---

# Architecture

This page is for SPMS engineers and architects. It describes the parts of the Federated SPE, who operates each part, how one study goes through them, and why the design is as it is.

The repository document `docs/federated-tasks.md` has the full detail of every route, format and setting. This page gives the structure and points to it.

## The three parts

The Federated SPE has three parts. DAAMS (Lake Admin) is outside the Federated SPE, but it is the only client that submits studies.

| Part | What it is | Operated by | Runs researcher code? |
|---|---|---|---|
| **Orchestrator** (SPE master) | Submission (the API that DAAMS and the nodes call), the Keycloak realm `Orchestrator`, Vault Transit (signs each hospital's task), PostgreSQL (studies and audit trail) and an S3 bucket (`federated-results`) | SPMS, on its own infrastructure. No researcher has access. | No |
| **Aggregator** | The Agent in the aggregator role (`FederatedTaskSettings:Role = Aggregator`). It decrypts the released results, checks the hospitals' signatures, runs the researcher's `aggregate()` and applies the small-number rules. | An entity that the hospitals trust with their results. It does not have to be the orchestrator's operator. | Yes, `aggregate()` only, in the runner image |
| **Node** (one per hospital) | The Agent in the hospital role, the runner image, the Data Egress app (where the hospital's reviewer approves each result), an S3 store with the hospital's datasets and review records, and PostgreSQL | Each hospital, on its own infrastructure | Yes, `site_analysis()`, in the runner image |

The Agent is the reference node. A hospital can install it, or build its own node against the node contract (`docs/node-contract.md`). See [Hospitals: Joining the Federated SPE](/en/federated-spe/hospitals) and [Reference Node](/en/federated-spe/reference-node).

Nothing at the orchestrator starts containers. Submission has no container runtime. Only the nodes and the aggregator run code.

### Component diagram

```mermaid
flowchart LR
    subgraph RE["Research environment"]
        SPE["Researcher's SPE<br/>(analysis.py)"]
        LA["Lake Admin / DAAMS"]
        HDAB(["HDAB reviewer"])
    end

    subgraph ORCH["Orchestrator (SPE master), operated by SPMS"]
        SUB["Submission API<br/>(TES + federated routes)"]
        KC["Keycloak<br/>realm Orchestrator"]
        VAULT["Vault Transit<br/>key task-signing"]
        PG[("PostgreSQL<br/>studies, audit trail")]
        S3[("S3 federated-results<br/>encrypted results")]
    end

    subgraph AGG["Aggregator, operated by a trusted entity"]
        AGENTA["Agent<br/>role Aggregator"]
        RUNA["Runner container<br/>aggregate()"]
    end

    subgraph NODE["Node at each hospital"]
        AGENTH["Agent<br/>role Hospital"]
        RUNH["Runner container<br/>site_analysis()"]
        EG["Data Egress app"]
        TS[("S3 federated-datasets<br/>federated-outputs")]
        REV(["Hospital reviewer"])
    end

    SPE --> LA
    LA -->|"TES: submit, follow, cancel<br/>GetStudyResult, Halt"| SUB
    SUB -->|"getPermitValidity"| LA
    LA --- HDAB
    SUB --> VAULT
    SUB --> PG
    SUB --> S3
    AGENTH -->|"outbound HTTPS:<br/>poll and report"| SUB
    AGENTH -->|"key login"| KC
    AGENTA -->|"outbound HTTPS:<br/>poll and report"| SUB
    AGENTA -->|"key login"| KC
    AGENTH --> RUNH
    AGENTH --> TS
    AGENTH --> EG
    REV --> EG
    EG -->|"decision"| AGENTH
    AGENTA --> RUNA
```

Every arrow between parties starts at the caller. The nodes and the aggregator only call out. Inside a hospital, the Egress app calls the Agent with each decision. Nothing outside a hospital calls into it.

## One study, from submission to the HDAB review

```mermaid
sequenceDiagram
    autonumber
    participant LA as Lake Admin (DAAMS)
    participant SUB as Orchestrator (Submission)
    participant V as Vault Transit
    participant N as Node (Agent)
    actor HR as Hospital reviewer
    participant AG as Aggregator
    actor HDAB as HDAB reviewer

    LA->>SUB: POST /v1/tasks (TES task with fed.* tags)
    SUB->>LA: GET /permits/{fed.permit_id}/ (getPermitValidity)
    LA-->>SUB: state, valid, endDate, hospitals (NIF) and datasets
    SUB->>V: sign one task per hospital (JWS ES256)
    SUB-->>LA: { id: versionId }
    loop every minute
        N->>SUB: GET /v1/tasks?view=FULL (own parts only)
    end
    N->>N: check signature, code hash, image, code scan, dataset and schema.json
    N->>SUB: ReportProgress (running)
    N->>N: run site_analysis() with no network, read-only, unprivileged
    N->>SUB: ReportProgress (waiting_for_output_approval)
    HR->>N: approve or reject (in the Egress app)
    N->>SUB: ReportResult: approved bytes encrypted for the aggregator (Crypt4GH), signed with the hospital's key
    SUB->>SUB: sweep: enough released results, outcome ready_for_aggregation
    AG->>SUB: GetPendingAggregations
    AG->>AG: decrypt, check hashes and signatures, check pooled n, scan the code
    AG->>AG: run aggregate(), pool ACRO tables, withhold small cells
    AG->>SUB: ReportAggregation (pooled document)
    SUB->>SUB: outcome result_ready
    LA->>SUB: GET /v1/tasks/{versionId} (state, outcome, hospital n masked)
    LA->>SUB: GET /api/FederatedTask/GetStudyResult
    HDAB->>LA: review the pooled result: release to the researcher's SPE, or reject
```

After the HDAB reviewer releases the result, it reaches the researcher's SPE. Export out of the SPE follows the existing export circuit ([SPE: Importing and Exporting Files](/en/lake-admin/spe/airlock)). If the HDAB reviewer rejects the result, the researcher gets only a notification.

Each step in short:

1. **Intake.** Submission checks the task against the federated TES profile, confirms the data permit with DAAMS, and signs one task per hospital. A refused task stores nothing, and no hospital receives anything.
2. **Fan-out.** Each hospital gets the same code, byte for byte, with its own `fed.sites`, its own dataset and its own signature.
3. **At the node.** The Agent checks the task, runs the code in a locked-down container, saves the result in the hospital's bucket, and registers it with the Egress app.
4. **Review at the hospital.** The reviewer sees the code (including `aggregate()`), the exact result, the researcher and the data permit. Only the exact approved bytes leave.
5. **Outcome.** A sweep in Submission (every 300 seconds by default) decides each open study version.
6. **Pooling.** The aggregator combines the released results and reports the pooled document. Submission stores it but cannot change it, and cannot read the hospitals' results.
7. **HDAB review.** Lake Admin reads the pooled result and each hospital's `n` (masked below the minimum) for the HDAB reviewer.

## Study version lifecycle

### Studies, versions and parts

- A **study** is one `fed.study_id`. DAAMS sets it when it creates the data permit.
- A **study version** is one submission of code to the study's hospitals. Submission numbers versions 1, 2, 3 for each study. Only one version of a study can be open at a time.
- A **hospital's part** is one hospital's task in a version, with its own task ID and phase.

### Phases of a hospital's part

| Phase | TES `state` | Meaning |
|---|---|---|
| `queued` | `QUEUED` | The task waits for the hospital's node. |
| `running` | `RUNNING` | The node picked the task up. |
| `waiting_for_output_approval` | `RUNNING` | The result is saved at the hospital and waits for the reviewer. |
| `released` | `COMPLETE` | The approved result is stored at the orchestrator, encrypted. |
| `rejected_by_input_checks` | `CANCELED` | The node refused the task before it ran (for example `invalid_signature`, `unsafe_code`, `dataset_not_found`). |
| `rejected_at_output_approval` | `CANCELED` | The hospital's reviewer rejected the result (`rejected_by_reviewer`). |
| `canceling` | `CANCELING` | The version was stopped. The hospital is closing the review and deleting the result. |
| `canceled` | `CANCELED` | Stopped before the node picked it up, or after the node confirmed its clean-up. |
| `failed` | `EXECUTOR_ERROR` or `SYSTEM_ERROR` | The researcher's code failed, or the node failed. |

```mermaid
stateDiagram-v2
    [*] --> queued
    queued --> running
    queued --> rejected_by_input_checks
    queued --> canceled
    running --> waiting_for_output_approval
    running --> rejected_by_input_checks
    running --> failed
    running --> canceling
    waiting_for_output_approval --> released
    waiting_for_output_approval --> rejected_at_output_approval
    waiting_for_output_approval --> failed
    waiting_for_output_approval --> canceling
    canceling --> canceled
    released --> [*]
    rejected_by_input_checks --> [*]
    rejected_at_output_approval --> [*]
    failed --> [*]
    canceled --> [*]
```

A part only moves forward. A final phase never changes.

### Outcome of a version

Every version ends with one outcome. Only `released` parts count.

| Outcome | Reason | When |
|---|---|---|
| `ready_for_aggregation` | `all_final` | Every part is final and enough parts are `released`: 1 in a study with one hospital, otherwise at least 2. |
| `ready_for_aggregation` | `timeout` | The deadline passed with enough parts `released`. The parts still working are cancelled. |
| `incomplete` | `minimum_unreachable` | Too few parts are `released` or can still be. The orchestrator decides this at once, not at the deadline. |
| `incomplete` | `timeout_below_minimum` | The deadline passed with too few parts `released`. |
| `canceled` | `canceled_by_researcher` | The researcher cancelled the version in Lake Admin (a TES cancel by DAAMS's client). |
| `canceled` | `halted_by_administrator` | DAAMS's administrator halted the version, with a name and a reason. |
| `canceled` | `permit_revoked` | Lake Admin halted the version because its data permit was revoked. |
| `canceled` | `canceled_by_orchestrator` | An orchestrator administrator cancelled the version. |
| `canceled` | `permit_ended` | The data permit ended before the version was pooled. Nothing is pooled. |
| `result_ready` | (the ready reason) | The aggregator stored the study's result. |
| `failed` | (the ready reason) | Pooling failed. `aggregation_error_code` gives the cause. |

```mermaid
stateDiagram-v2
    [*] --> open: submitted
    open --> ready_for_aggregation: enough released
    open --> incomplete: minimum unreachable or timeout below minimum
    open --> canceled: cancel, halt, permit revoked or ended
    ready_for_aggregation --> result_ready: aggregator stores the result
    ready_for_aggregation --> failed: pooling fails
    ready_for_aggregation --> canceled: cancel, halt or permit ended
    failed --> ready_for_aggregation: RetryAggregation (infrastructure failures only)
    result_ready --> [*]
    incomplete --> [*]
    canceled --> [*]
    failed --> [*]
```

The version also has a `version_state`: `open` until it has an outcome, then `canceling` while a hospital still confirms its clean-up, then `ended`. Only an `open` version blocks a new version of the same study.

The deadline is fixed at intake. It is the submission time plus `FederatedTaskSettings:StudyTimeoutMinutes` (7 days by default), or the end of the data permit's last day (Lisbon time), whichever comes first. The deadline limits how long one hospital can hold up the others. It does not limit a run.

The TES API shows a version with standard TES states: `open` and `ready_for_aggregation` are `RUNNING`, `canceling` is `CANCELING`, `result_ready` is `COMPLETE`, `failed` is `EXECUTOR_ERROR` or `SYSTEM_ERROR`, and `incomplete` and `canceled` are `CANCELED`. The real outcome and reason are in `logs[0].metadata`.

### Node key lifecycle

Each node (each hospital and the aggregator) logs in with its own EC P-256 key. The orchestrator keeps only the public keys, in its key registry.

```mermaid
stateDiagram-v2
    [*] --> current: Register (operator, with the hospital's fingerprint)
    current --> expiring: KeyWarnDays (30 by default) before expires_at
    current --> rotated: Remove, reason rotated
    current --> compromised: Remove, reason compromised
    expiring --> rotated: Remove, reason rotated
    expiring --> compromised: Remove, reason compromised
    expiring --> expired: expires_at reached (sweep)
    rotated --> [*]
    compromised --> [*]
    expired --> [*]
```

| Step | What happens |
|---|---|
| Register | An `orchestrator-admin` registers the public JWK with the fingerprint that the hospital gave. The registry numbers the key `<owner>:<n>`. The key expires after `KeyValidityDays` (365 by default), or at an earlier date that the operator sets. |
| Expiring | From `KeyWarnDays` (30 by default) before its expiry, the key is listed as `expiring` and Submission logs a warning once a day. |
| Rotated | The hospital sends a new key, the operator registers it, then removes the old key as `rotated`. Results signed with the old key stay valid. |
| Compromised | The private key was possibly copied. The key stops logging in at once. Results that it signed and that are not pooled yet are never pooled. |
| Expired | The sweep removes the key on its expiry date. The node cannot log in or release until a new key is registered. Results signed before stay valid. |

A key is never deleted or replaced, and a public key can be registered only once. Each registration and removal is an audit entry with the operator's name.

## Security model

| Control | How it works |
|---|---|
| **Outbound-only nodes** | Each node fetches its tasks over HTTPS with the standard TES `GET /v1/tasks`. It opens no inbound port. Nodes never talk to each other. |
| **Node keys** | Each node logs in to Keycloak with a signed assertion from its own private key (`private_key_jwt`, RFC 7523). It gets a short-lived access token (5 minutes, the realm's setting in Keycloak). The private key never leaves the node. The hospital also publishes the key's fingerprint outside the orchestrator, in its participation agreement. |
| **Signed tasks** | Submission signs each hospital's task as a compact JWS (ES256) in the tag `fed.signature`. The key is in Vault Transit and never leaves Vault. The node trusts only the public keys that its own hospital configured. It refuses a task with a missing, untrusted, expired or mismatched signature before it reads any data. |
| **Permit check** | Before any task is signed, Submission confirms the data permit with DAAMS: state, end date, hospitals (by NIF) and datasets. |
| **Checks at the node** | The node checks the code's SHA-256 against `fed.code_sha256`, the image against its own allow-list (by digest), the dataset and its `schema.json`, and scans the code with Semgrep rules. |
| **Isolated run** | The code runs with no network, a read-only root file system, user `1001:0`, all capabilities dropped, `no-new-privileges`, no package installers, and limits on CPU, memory, disk, processes and time. Standard output and error are never kept. |
| **Human approval at the hospital** | A reviewer approves every result before it leaves. The node releases only the exact bytes the reviewer approved (checked by SHA-256). |
| **Signed and encrypted results** | The node encrypts the approved result with Crypt4GH for the aggregator's public key, and signs a release statement over the ciphertext's hash and the dataset's hash with its own key. Submission refuses a release without a valid signature. The aggregator checks it again before pooling. |
| **Orchestrator cannot read results** | Submission stores each hospital's result encrypted, under its SHA-256. Only the aggregator has the private key. An `orchestrator-admin` can download a hospital's result file, but only as ciphertext. |
| **Disclosure control after pooling** | The aggregator withholds ACRO table cells under the minimum (10 by default) after pooling, plus one more cell when only one is withheld (secondary suppression). It does not pool a study whose pooled `n` is under the minimum. Other values are marked "not checked" (`checks.valueChecked: false`). |
| **Second human approval** | The HDAB reviewer reviews the pooled result in Lake Admin before it reaches the researcher's SPE. |
| **Audit trail** | Every step of a study is recorded with its actor. Entries are kept at least `AuditRetentionDays` (365, the minimum). Nothing deletes them. The `orchestrator-auditor` role reads only. |

Who can access the orchestrator, and how to audit it, is in `docs/orchestrator-access.md`. See also [Audit and Data Protection](/en/federated-spe/audit-and-data-protection).

## Design decisions

### Changes from Five Safes TES

The Federated SPE is built on a fork of Five Safes TES (5S-TES). It keeps the architecture pattern: a central service holds the work, an Agent inside each secure environment polls it, and a person approves every output before it leaves. The solution itself is different.

| Topic | 5S-TES | Federated SPE | Why |
|---|---|---|---|
| Unit of work | A submission per project, with a child submission per environment | A study with versions. Each version has a part per hospital, a deadline and one outcome. | A study runs at several hospitals and must end with one result, or one clear reason why there is none. |
| What runs at the hospital | Any container image that the submitter names | One Python file, in a fixed runner image that each hospital approves by digest. The runner is built on the SPE's `jupyter-acro` image. | A hospital can review a short Python file. It cannot review an arbitrary image. The researcher's SPE and the hospitals run the same environment. |
| What comes back | Output files from each environment, to the researcher | A small JSON result document from each hospital, encrypted for the aggregator and signed by the hospital | A small, typed result can be reviewed and checked. Files cannot be checked automatically. |
| Combining results | The researcher combines the outputs | The aggregator runs the researcher's `aggregate()`. The researcher gets only the pooled result. | The result of one hospital never reaches the researcher. |
| Disclosure control | The reviewer reads the outputs | The hospital's reviewer, then small-number checks on the pooled result | Small numbers are checked where they are released, after pooling. |
| Study rules | Each environment approves or not | At least 2 hospitals must release in a multi-hospital study, a deadline, a cancel that waits for each hospital, an audit trail | One hospital that does not answer cannot hold up a study. Every step can be traced. |
| Who can submit | Project membership and per-project credentials | DAAMS only, with the data permit, through its own Keycloak client (`federated-submitter`) | The research environment grants access with data permits in DAAMS. |
| Messaging | RabbitMQ and HTTP | HTTP only. Nodes and the aggregator poll. | One channel and one set of secrets fewer. |
| Results in storage | Per-project buckets | Results stored by their SHA-256, checked when stored, read back and reviewed | Each step can prove that it has the bytes the previous step approved. |

The fork is independent. Relevant upstream changes, mainly security fixes in the code that the Federated SPE uses, are cherry-picked one at a time (`docs/5s-tes-fork.md`, "Following upstream").

### Decisions in the specification

| Topic | Decision | Reason |
|---|---|---|
| Topology | Orchestrator at SPMS, with no researcher access. Aggregator apart, run by an entity the hospitals trust. A node at each hospital. No direct communication between nodes. | The environment that orders runs at other nodes is not under a researcher's control. |
| Technology | C# on a fork of 5S-TES, not the TypeScript services planned at first | Security, maintenance, and an open-source base that is already in use in secure research environments |
| Channel | Nodes poll a GA4GH TES based API over outbound HTTPS, not a gRPC gateway with mutual TLS at each node | No inbound port at the hospital, so hospital IT approves it more easily. Node keys, signed tasks and signed, encrypted results protect the messages end to end. |
| Task signing | The orchestrator signs each task automatically after DAAMS approves the study (ES256, key in Vault Transit) | The DAAMS approval already covers the check against the data permit. A manual HDAB signature with a hardware security module is not necessary for this delivery. |
| Researcher authorization | The DAAMS data permit, carried in the task and confirmed by the orchestrator with DAAMS | A submission by DAAMS, confirmed in this way, is taken as the authorization. |
| Task code | One code file per task, checked at each node by SHA-256, in a fixed runner image | One file is easier to review than a container image per task. |
| Results per node | In a multi-hospital study, only the pooled result reaches the researcher | Separate results show each hospital's values. |
| Partial answers | A study can name one hospital. A multi-hospital study needs at least two released results. | With one contributor, the pooled result is one hospital's result. |
| Approvals | Automatic checks at each node, then the hospital's reviewer, then the HDAB reviewer in Lake Admin. Human approvals are never automatic. | Two people see each result before it reaches the researcher. |

### Not built (evolution)

These items are outside this delivery:

- Node states and onboarding by the HDAB team.
- A gRPC channel with mutual TLS and Crypt4GH on each message.
- GA4GH Passport visas at the orchestrator's entry.
- Differential privacy.
- Data enrichment and translation layers (OMOP, FHIR, EEHRxF).
- Buckets for external datasets.
- Federated learning (`fed.round` is always 1).
- The opposition filter at the node (the hospital removes people who opted out when it builds the extract).

## Known limits

- **Subtraction across study versions.** Each version is pooled, checked and masked on its own. Two versions with the same code over different sets of hospitals can isolate one hospital: the difference between their pooled results is that hospital's result. Small-number checks inside one version cannot prevent this. Only differential privacy (calibrated noise on every released result) prevents it, and the Federated SPE does not use it.
- **The aggregator in the single-server deployment.** In `deploy/single-server/`, the aggregator runs on the same server as the hospitals' nodes (and, in `local` mode, the orchestrator). Whoever operates that server can read the hospitals' results. This is acceptable with synthetic data only. Before real data, the aggregator moves to an operator that the hospitals trust.
- **Values outside ACRO tables.** The values that `aggregate()` returns outside ACRO tables are not checked automatically. They are marked "not checked". The hospitals' reviewers and the HDAB reviewer must check them.
- **`aggregate()` is researcher code.** It can pass one hospital's result through unchanged. The hospital's reviewer sees `aggregate()` before approving, and the HDAB reviewer checks the pooled result.
- **Container runtime.** The reference Agent starts runs through the Docker socket, which is root-equivalent on its host. Hospitals that run OpenShift will need a run starter for their platform (a version of the SPE operator). This is future work.
- **Audit entries in the database.** Someone with write access to Submission's database can change audit entries. The hospitals' release signatures and Vault's audit log cannot be changed in this way.

## Key files

| Component | Repository path |
|---|---|
| TES API (submit, get, list, cancel) | `Submission/Submission.Api/Controllers/TESController.cs` |
| Federated routes (report, halt, cancel, read, audit) | `Submission/Submission.Api/Controllers/FederatedTaskController.cs` |
| Aggregation routes | `Submission/Submission.Api/Controllers/FederatedAggregationController.cs` |
| Node key registry | `Submission/Submission.Api/Controllers/FederatedKeysController.cs` |
| Intake and fan-out | `Submission/Submission.Api/Services/FederatedStudyIntake.cs`, `FederatedStudyFanOut.cs` |
| Outcome sweep | `Submission/Submission.Api/Services/FederatedStudySweep.cs` |
| Cancel and halt | `Submission/Submission.Api/Services/FederatedStudyCancel.cs` |
| Data permit check | `Submission/Submission.Api/Services/DaamsPermits.cs` |
| Task signing | `Submission/Submission.Api/Services/TaskSigning/VaultTransitSigner.cs` |
| Key expiry | `Submission/Submission.Api/Services/FederatedKeyExpiry.cs` |
| Audit trail | `Submission/Submission.Api/Services/FederatedAudit.cs` |
| Result storage | `Submission/Submission.Api/Services/RustFsFederatedResultStore.cs` |
| Outcomes and reasons | `Shared/FiveSafesTes.Core/Models/FederatedTasks/FederatedStudyOutcome.cs` |
| Task and release signatures | `Shared/FiveSafesTes.Core/Models/FederatedTasks/TaskSignature.cs`, `ReleaseStatement.cs` |
| Node work (hospital) | `Agent/Agent.Api/DoFederatedTaskWork.cs` |
| Aggregator work | `Agent/Agent.Api/DoFederatedAggregationWork.cs` |
| Input checks, code scan, isolated run | `Agent/Agent.Api/FederatedTasks/FederatedInputChecks.cs`, `SemgrepCodeScanner.cs`, `DockerCodeRunner.cs` |
| Release signing and encryption | `Agent/Agent.Api/FederatedTasks/ReleaseSigner.cs`, `Crypt4ghCipher.cs` |
| ACRO pooling and small cells | `Agent/Agent.Api/FederatedTasks/AcroPooling.cs` |
| Hospital review app | `Egress/` (`Egress/README.md`) |
| Runner image | `runner/` (`runner/README.md`) |
| Single-server deployment | `deploy/single-server/` (`RUNBOOK.md`) |
| Integration tests | `Tests/Federated.IntegrationTests` |
| Full reference | `docs/federated-tasks.md`, `docs/node-contract.md`, `docs/orchestrator-access.md`, `docs/deployment-guide.md`, `docs/5s-tes-fork.md` |

## Related Documentation

- **[Federated SPE](/en/federated-spe)**: overview of the product.
- **[API Reference](/en/federated-spe/api-reference)**: the orchestrator's routes, roles and error codes.
- **[Lake Admin Integration](/en/federated-spe/lake-admin-integration)**: how Lake Admin submits and follows studies.
- **[Hospitals: Joining the Federated SPE](/en/federated-spe/hospitals)**: the node contract.
- **[Reference Node](/en/federated-spe/reference-node)**: the Agent, the runner and the Egress app at a hospital.
- **[Audit and Data Protection](/en/federated-spe/audit-and-data-protection)**: the audit trail and access to the orchestrator.
- **[Installation](/en/federated-spe/installation)**: how to deploy each part.
