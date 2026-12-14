# What this repository takes from 5S-TES, and what it changed

This repository is a modified copy of [Five Safes TES](https://github.com/SwanseaUniversityMedical/5s-Tes) (5S-TES), under the Apache License 2.0 (`licenses/Apache-2.0.txt`). The federated SPE is built on it. This document says where each part of the repository comes from, which parts of 5S-TES the federated SPE uses, which parts it does not use, what it changed, and why.

Status: 2026-12-10.

## Where each part comes from

| Part | From | Licence | What the supplier did |
|---|---|---|---|
| Submission, the Agent, the shared core library, the credentials service, Teleport and the other 5S-TES components | [5S-TES](https://github.com/SwanseaUniversityMedical/5s-Tes), last synced at commit `217614eab7e9275194d8f3f7da4b2e972f0d10f2` (14 October 2026) | Apache 2.0 | Changed the parts the federated SPE uses, and added the federated code next to them (see below); the rest is unchanged |
| GA4GH TES model classes (mostly `Shared/FiveSafesTes.Core/Models/Tes`) | Microsoft, included in 5S-TES | MIT (`licenses/MIT-Microsoft.txt`) | Unchanged; each file keeps its header |
| The Data Egress app (`Egress/Data-Egress-API`, `Egress/Data-Egress-UI`) | [DARE-Control](https://github.com/SwanseaUniversityMedical/DARE-Control), commit `573be5fc6295bd91417e69b8ddaaeb594a259be2` | Apache 2.0 | Added the federated review and its tests (`Egress/README.md`) |
| The federated SPE: the orchestrator's study workflow and TES API for DAAMS, permit checks, task signing, the aggregator, small-number checks, result encryption, node keys and signed results, the audit trail and roles, the runner image and code scan, the dev stack, the demo and these docs | The supplier | Proprietary (`LICENSE`) | Written for the federated SPE |
| Front-end libraries (Bootstrap, jQuery, jQuery Validation, DataTables, clipboard.js, Font Awesome) | Their projects, as bundled by 5S-TES and DARE-Control | Their own, in their folders and file headers | Unchanged |

In numbers, since the 5S-TES commit above: of its 855 files, 804 are unchanged, 44 were changed and 7 were removed. 494 files were added: 136 are the Data Egress app from DARE-Control, and 358 are the supplier's (65 of them database migrations). Every change is in this repository's git history. `NOTICE` lists the sources with their copyright, and neither 5S-TES nor DARE-Control ships a `NOTICE` file of its own.

## In short

The federated SPE uses the same architecture pattern as 5S-TES: a central service holds the work, an Agent inside each TRE polls it, and a person in each TRE approves every output before it leaves. It also uses the GA4GH TES task as its job format, and Keycloak for identities.

The solution itself is different. The unit of work, what runs in the TRE, what comes back, how results are combined, and how disclosure is controlled are all new (see "What changed, and why"). The 5S-TES job pipeline (RabbitMQ, Funnel, projects and their credentials) is not used by the federated SPE. The GA4GH TES routes (`/v1/tasks`) are kept, but now serve federated studies only.

## What the federated SPE uses from 5S-TES

All of these parts were changed for the federated SPE.

| Part | Where | Used for |
|---|---|---|
| Service shells | `Submission/Submission.Api`, `Agent/Agent.Api`, `Egress/Data-Egress-API`, `Egress/Data-Egress-UI` | Hosting, Keycloak login, Postgres, Swagger |
| TRE registry | the `Tres` table in Submission | The hospitals that exist, and the Keycloak client of each |
| Audit log | the `AuditLogs` table in Submission | The audit trail of a study |
| GA4GH TES model classes | `Shared/FiveSafesTes.Core` | The task format: a federated task is a TES task |
| Hangfire | the Agent | The poll that does the work at a hospital and at the aggregator |
| Egress app | `Egress/` | The output approval by the hospital's reviewer, with a federated review page |
| Keycloak realms | `dev/federated/keycloak/` | The layout of the realms and roles |

## What the federated SPE does not use

These parts of 5S-TES are in the repository but take no part in the federated SPE. The federated dev stack (`dev/federated/`) runs without them.

| Part | Where |
|---|---|
| The native TES task pipeline. The TES routes in `Submission/Submission.Api/Controllers/TESController.cs` now serve federated studies only ("The TES API" in `docs/federated-tasks.md`); the native submission forms of `Submission.Web` that post to them are refused | `Submission/Submission.Web` |
| Submissions, with a child submission per TRE, projects and their memberships | the `Submissions` tables and the project code in Submission |
| RabbitMQ messaging between the services | `Shared/FiveSafesTes.Core/Rabbit`, setup in each `Program.cs` |
| The native processing in the Agent, and the Funnel TES executor | `Agent/Agent.Api/Services/SubmissionHelper.cs`, `funnel/` |
| Credentials minted per project, OPA policies, LDAP | `Credentials/`, `OPASettings/`, `ldap-init/` |
| Teleport and Kibana | `Teleport/`, `kibana-provisioning/` |
| The web front ends | `Submission/Submission.Web` (except a small federated addition), `Agent/Agent.Web`, `Agent/agent-web` |

Unused code still has a cost: people read it, build it and review it. The native TES routes, which accepted anonymous callers, were replaced by the federated ones. Removing the rest of the native pipeline is a planned follow-up (see "Planned follow-ups").

## What changed, and why

| | 5S-TES | Federated SPE | Why |
|---|---|---|---|
| Unit of work | A submission per project, with a child submission per TRE | A study, with versions; each version has a part per hospital, with phases, a deadline and one outcome (`docs/federated-tasks.md`, "Studies and versions") | A study runs at several hospitals and must end with one result, or one clear reason why there is none |
| What runs in the TRE | Any container image that the submitter names, run by Funnel | An image from the hospital's `ApprovedImages`, today the runner image `<registry>/federated-runner:<version>@sha256:<digest>`, built on the research environment's `jupyter-acro`, with a fixed command, no network, a read-only file system and no package installers. The code is scanned before it runs, and the dataset is checked against its `schema.json` (`runner/README.md`) | A hospital can review a short Python file. It cannot review an arbitrary image. A fixed image also makes the researcher's SPE and the hospitals run the same environment |
| What comes back | Output files from each TRE, to the researcher | A small JSON result document from each hospital, with size limits, encrypted to the aggregator (crypt4gh) and signed by the hospital; the orchestrator stores it but can't read it | A small, typed result can be reviewed and checked. Files cannot be checked automatically |
| Combining results | The researcher gets the output of each TRE and combines it | The researcher's `aggregate()` runs centrally in the aggregator. The researcher gets only the pooled result | The result of one hospital never reaches the researcher |
| Disclosure control | The TRE's reviewer reads the outputs | The TRE's reviewer, then small-number checks on the pooled result with ACRO's evidence (`docs/proposals/small-numbers-at-aggregation.md`) | Small numbers are checked where they are released, after pooling |
| Study rules | Each TRE approves or not | At least 2 hospitals must release in a study with several (a study with one hospital releases its result on its own, after the same checks), a deadline, cancellation that waits for each hospital, an audit trail | One hospital that does not answer cannot hold up a study, and every step can be traced |
| Who can submit | Project membership, and credentials minted per project | The DAAMS data permit, as `fed.study_id`. DAAMS's own Keycloak client, with the role `federated-submitter`: only its own studies, no admin rights | The research environment grants access with data permits in DAAMS |
| Job API | The GA4GH TES routes create, get, list and cancel 5S-TES tasks; get and list accept anonymous callers | The same TES routes serve federated study versions only, to the admin (`orchestrator-admin`) and to a submitter for its own studies (`federated-submitter`); `fed.request_id` makes a submission idempotent | DAAMS, or any TES client, uses the standard API; nothing is readable without a token |
| Messaging | RabbitMQ between the services, and HTTP | HTTP only. The Agents and the aggregator poll Submission | One channel and one set of secrets fewer |
| Results in storage | Per-project buckets | Results stored by their SHA-256, and checked against it when stored, read back and reviewed | Each step can prove that it has the bytes the previous step approved |

## The federated code

The federated SPE adds its own code next to the 5S-TES code, with "Federated" in the names: `FederatedTaskController`, `FederatedAggregationController` and their services in Submission, `FederatedTasks/` and `DoFederatedTaskWork` and `DoFederatedAggregationWork` in the Agent, `Models/FederatedTasks/` in `Shared/FiveSafesTes.Core`, the federated review in the Egress app, the runner image in `runner/`, and the dev stack in `dev/federated/`. `docs/federated-tasks.md` describes how it works.

## Planned follow-ups

- **Remove the native pipeline.** Delete the parts in "What the federated SPE does not use", and move the federated code into projects of its own. Then decide if the remaining shells are worth keeping or are simpler to write again. That depends on the production design: a version of the SPE operator may start the run at hospitals that run OpenShift, and the output review may move to Lake Admin (Dev 09).
- **Security between the services.** Every call carries a Keycloak token, each hospital has its own client, and the routes check roles. Before production: TLS on every connection (the dev stack uses plain HTTP), a token kept until it expires instead of a new one for each call, and possibly mutual TLS for the Agents.
- **More runner images.** A researcher can name an image, but each hospital runs only the images in its `ApprovedImages`. For R or other languages, the plan is more runner images with the same contract (`run-analysis`, `result.json`, locked down), not images of the researcher's choice.
