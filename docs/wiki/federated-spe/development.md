---
title: Development Guide
description: How the federated SPE code is organised, and how to build, test, change and release it.
published: true
date: 2026-12-16T00:00:00.000Z
tags: federated-spe
editor: markdown
dateCreated: 2026-12-16T00:00:00.000Z
---

# Development Guide

This guide is for the engineers who maintain the federated SPE code. It describes where the code is, how to build and test it, how to change the database, how to release the runner image, and how to follow 5S-TES.

The repository is a modified copy of [Five Safes TES (5S-TES)](https://github.com/SwanseaUniversityMedical/5s-Tes). The Data Egress app is a modified copy of the one in [DARE-Control](https://github.com/SwanseaUniversityMedical/DARE-Control). The federated code is next to the inherited code, in the same services.

## Code map

```mermaid
flowchart LR
    subgraph Orchestrator
        S[Submission.Api]
    end
    subgraph Aggregator
        AG[Agent.Api<br/>Role = Aggregator]
    end
    subgraph Hospital node
        A[Agent.Api]
        E[Data-Egress-API<br/>Data-Egress-UI]
        R[runner image]
    end
    C[Shared/FiveSafesTes.Core] -.-> S
    C -.-> A
    C -.-> E
    A -->|polls, reports| S
    AG -->|polls, reports| S
    A -->|starts| R
    AG -->|starts| R
    A -->|registers result| E
    E -->|decision| A
```

| Folder | What it is | Origin |
|---|---|---|
| `Submission/Submission.Api` | The orchestrator: TES API for DAAMS, intake, permit check, task signing, study versions, sweep, key registry, audit | 5S-TES shell, federated code added |
| `Agent/Agent.Api` | The node: a hospital Agent, or the aggregator (`FederatedTaskSettings:Role = Aggregator`) | 5S-TES shell, federated code added |
| `Egress/Data-Egress-API`, `Egress/Data-Egress-UI` | The hospital reviewer's app, with the federated review page | DARE-Control, federated review added |
| `Shared/FiveSafesTes.Core` | Shared models. The federated models are in `Models/FederatedTasks/`. The TES models are in `Models/Tes/`. | 5S-TES, federated models added |
| `Credentials/Credentials.Models` | Models of the native credentials service. The Agent still references them. | 5S-TES, not used by the federated flow |
| `runner/` | The runner image and the `run_analysis` Python package (`run-analysis`, `check-analysis`, `convert-notebook`) | Federated |
| `images/` | Scripts that build and check the runner's base images, and publish the runner. `versions.env` holds the versions. | Federated |
| `upstream/spms-spe-workbench-images` | Git submodule: the research environment's image repository, which `jupyter-acro` is built from | External |
| `dev/federated/` | The dev stack (Docker Compose), `task.sh`, `demo.sh`, the fake DAAMS, the demo data and code, the TES conformance run | Federated |
| `deploy/single-server/` | The single-server deployment: `install.sh`, the `fed` Python package that renders Compose, Caddy and realm files, and its tests | Federated |
| `Tests/Federated.IntegrationTests` | Integration tests that drive the dev stack | Federated |
| `*.Tests` projects | Unit tests of each service | Federated tests in inherited projects |

The federated code has "Federated" in its names. Inside the inherited services, the native 5S-TES pipeline (RabbitMQ, submissions per project, `SubmissionHelper.cs`, `DoAgentWork.cs`, the credentials service calls) is still present but takes no part in the federated flow. `docs/5s-tes-fork.md` lists what is used, what is not used, and what was removed.

### Key files

| Component | Repository path |
|---|---|
| TES API (`/v1/tasks`) | `Submission/Submission.Api/Controllers/TESController.cs` |
| Admin, node and auditor API | `Submission/Submission.Api/Controllers/FederatedTaskController.cs` |
| Aggregator API | `Submission/Submission.Api/Controllers/FederatedAggregationController.cs` |
| Node key registry and JWKS | `Submission/Submission.Api/Controllers/FederatedKeysController.cs` |
| Intake and fan-out | `Submission/Submission.Api/Services/FederatedStudyIntake.cs`, `FederatedStudyFanOut.cs` |
| Permit check with DAAMS | `Submission/Submission.Api/Services/DaamsPermits.cs`, `PermitEnd.cs` |
| Task signing (Vault Transit) | `Submission/Submission.Api/Services/TaskSigning/VaultTransitSigner.cs` |
| Study outcomes and deadline | `Submission/Submission.Api/Services/FederatedStudySweep.cs`, `FederatedStudyVersions.cs` |
| Cancel and halt | `Submission/Submission.Api/Services/FederatedStudyCancel.cs` |
| Audit trail | `Submission/Submission.Api/Services/FederatedAudit.cs` |
| Result storage | `Submission/Submission.Api/Services/RustFsFederatedResultStore.cs` |
| Orchestrator settings | `Submission/Submission.Api/Models/FederatedTaskSettings.cs`, `DaamsSettings.cs`, `TaskSigningSettings.cs` |
| Hospital poll | `Agent/Agent.Api/DoFederatedTaskWork.cs` |
| Aggregation and ACRO pooling | `Agent/Agent.Api/DoFederatedAggregationWork.cs`, `Agent/Agent.Api/FederatedTasks/AcroPooling.cs` |
| Input checks and code scan | `Agent/Agent.Api/FederatedTasks/FederatedInputChecks.cs`, `SemgrepCodeScanner.cs` |
| Locked-down Docker run | `Agent/Agent.Api/FederatedTasks/DockerCodeRunner.cs`, `CodeExecution.cs` |
| Output approval | `Agent/Agent.Api/FederatedTasks/EgressOutputApproval.cs`, `OutputReview.cs` |
| Encryption and release signature | `Agent/Agent.Api/FederatedTasks/Crypt4ghCipher.cs`, `ReleaseSigner.cs` |
| Node settings | `Agent/Agent.Api/Models/FederatedTaskSettings.cs` |
| Default scan rules and their fixture | `Agent/Agent.Api/ScanRules/default.yaml`, `default.py` |
| Federated models (profile, phases, error codes) | `Shared/FiveSafesTes.Core/Models/FederatedTasks/` |
| Federated review in the Egress app | `Egress/Data-Egress-API/Services/FederatedDecisionDelivery.cs`, `FederatedReviewRetention.cs`, `Egress/Data-Egress-UI/Helpers/FederatedReviewFormatter.cs` |
| Runner command and checks | `runner/src/run_analysis/` (`cli.py`, `dataset.py`, `researcher.py`, `result.py`, `acro_evidence.py`) |
| SPE workbench tools | `runner/src/run_analysis/workbench.py`, `check.py`, `notebook.py`, `templates/` |
| Image versions | `images/versions.env` |
| Runner release workflow | `.github/workflows/release-runner.yml` |

## Before you start

You need:

- Docker. The runner images are amd64 only. On Apple silicon, Docker runs them under emulation, which is slow.
- The submodule. Clone with `git clone --recurse-submodules`, or run `git submodule update --init` in an existing clone. The submodule URL points to a private repository. Without access to it, you cannot build the runner from source (see `runner/README.md`, "Base image").
- The .NET 10 SDK, or the `mcr.microsoft.com/dotnet/sdk:10.0` container. All projects target `net10.0`.
- Python 3 with pytest, for the single-server tests.

## Build

The dev stack builds every service and image from source:

```bash
docker compose -f dev/federated/docker-compose.yml up -d --build
```

The first run takes several minutes. It pulls about 3 GB for the Open Data Hub workbench image and makes a 7 GB runner image. Before it, run `images/check-source.sh`. It fails if the submodule is not at `SPMS_TAG` or has local changes. Compose builds the submodule as it is checked out.

To build the .NET code only:

```bash
dotnet build 5S-TES.sln
```

To build the runner and its base images only:

```bash
runner/test.sh image
```

The service images build from the repository root as the context, with the Dockerfile of each service (`Submission/Submission.Api/Dockerfile`, `Agent/Agent.Api/Dockerfile`, `Egress/Data-Egress-API/Dockerfile`, `Egress/Data-Egress-UI/Dockerfile`).

## Run the tests

| Suite | Command (from the repository root) | Needs |
|---|---|---|
| Orchestrator unit tests | `dotnet test Submission/Submission.Api.Tests` | .NET SDK |
| Agent unit tests | `dotnet test Agent/Agent.Api.Tests` | .NET SDK. Docker and the runner image for the Docker tests. The crypt4gh CLI for the crypt4gh tests. |
| Egress unit tests | `dotnet test Egress/Data-Egress-API.Tests` | .NET SDK |
| Scan rules | `Agent/Agent.Api/ScanRules/test.sh` | Docker |
| Runner | `runner/test.sh` | Docker, the submodule |
| Single-server deployment | `python3 -m pytest deploy/single-server/tests` | Python 3, pytest |
| Integration tests | See below | The dev stack, the crypt4gh CLI |

Without a local .NET SDK, run a .NET suite in the SDK container:

```bash
docker run --rm -v "$PWD":/src -w /src mcr.microsoft.com/dotnet/sdk:10.0 dotnet test Submission/Submission.Api.Tests
```

Notes on the suites:

- **Agent tests that need Docker** (`[DockerFact]`, in `DockerCodeRunnerTests.cs`) are skipped when the Docker socket cannot be reached or the runner image is not present. Build the image with `runner/test.sh image`.
- **Crypt4gh tests** are skipped when the `crypt4gh` CLI is not installed.
- **Submission tests** also check files outside the code. For example, `RunnerImageVersionsTests` fails if `dev/federated/.env` is not an exact copy of `images/versions.env`, or if the default `SmallNumberMinimum` is not `SPMS_SAFE_THRESHOLD`.
- **Scan rules:** every `# ruleid: <id>` line in `default.py` must be found by that rule, and every `# ok: <id>` line must not. The script runs the Semgrep version pinned in `Agent/Agent.Api/ScanRules/requirements.txt`, with no network. The output ends with `All tests passed`. Add a line to `default.py` for each new case.
- **Runner:** `runner/test.sh` with no argument first runs `images/check-workbench-copy.sh`, then the unit tests, then the image checks. `runner/test.sh unit` runs only the unit tests. Extra arguments go to pytest, for example `runner/test.sh unit -k dataset`. `runner/test.sh image` builds the image and checks the isolation. The unit tests run inside a `test` stage of the runner Dockerfile, on the image's own Python and pandas.

### Integration tests

`Tests/Federated.IntegrationTests` drives the real loop on the dev stack: Submission, the Agent, the Egress app and the aggregator. `dev/federated/README.md`, "Integration tests", lists each case.

1. Start the dev stack (see [The dev stack and the demo](#the-dev-stack-and-the-demo)). The stack writes `dev/federated/.keys/aggregator.pub` and `dev/federated/.keys/other-tre.pem`, which the tests need.
2. Make sure that the `crypt4gh` CLI is installed where the tests run. The tests stand in for the second hospital and encrypt its result with it. Install it from `Agent/Agent.Api/Crypt4gh/requirements.txt`.
3. Run the tests from the repository root. In the SDK container, install the CLI first:

   ```bash
   docker run --rm -v "$PWD":/src -w /src -e FEDERATED_STACK_HOST=host.docker.internal \
     mcr.microsoft.com/dotnet/sdk:10.0 sh -c '
       apt-get update && apt-get install -y --no-install-recommends python3 python3-venv &&
       python3 -m venv /opt/crypt4gh &&
       /opt/crypt4gh/bin/pip install --require-hashes -r Agent/Agent.Api/Crypt4gh/requirements.txt &&
       PATH=/opt/crypt4gh/bin:$PATH dotnet test Tests/Federated.IntegrationTests'
   ```

   With a local .NET SDK and the CLI on your `PATH`: `dotnet test Tests/Federated.IntegrationTests`.

The tests trigger the Agent's poll through the Hangfire dashboard, so they take seconds. If the stack is not running, every stack test is skipped with a message. If a service, login or seed step is broken, every stack test fails and says what is wrong.

The tests delete the dataset folders they create, but their tasks and Egress requests stay. Before a demo, start from a clean stack.

## The dev stack and the demo

`dev/federated/docker-compose.yml` runs the orchestrator (Submission, Keycloak, Vault in dev mode, Postgres, an orchestrator RustFS), one hospital (`my-tre`: Agent, TRE RustFS, Egress API and UI), the aggregator, and a fake DAAMS permit API. A second hospital, `other-tre`, is registered but has no Agent.

```bash
docker compose -f dev/federated/docker-compose.yml up -d --build   # start
docker compose -f dev/federated/docker-compose.yml down            # stop, keep the data
docker compose -f dev/federated/docker-compose.yml down -v         # stop, delete all data
```

`dev/federated/README.md`, "What runs", lists each service with its URL and login. All passwords there are throwaway development values.

To send a study and review it, use `task.sh` from `dev/federated`:

```bash
cd dev/federated
./task.sh run cohort_2024 code/analysis.py   # submit, wait until the result waits for review
./task.sh approve <task-id>                  # approve as the reviewer, wait for the release
./task.sh study <version-id>                 # the version's state and each hospital's phase
./task.sh pooled <version-id>                # the outcome and the pooled result
./task.sh audit <version-id>                 # the audit trail
```

The head of `dev/federated/task.sh` lists every command.

The demo runs on three simulated hospitals (`hospital-a`, `hospital-b`, `hospital-c`), each with its own Agent, RustFS, Egress app and synthetic dataset:

```bash
docker compose -f dev/federated/docker-compose.yml --profile demo up -d --build
cd dev/federated
./demo.sh --unattended   # no pauses; decides through each hospital's Egress API; exit 1 if anything ends unexpectedly
./demo.sh                # live: pauses before each scene and waits for the three reviewers
```

With the demo profile, the stack needs most of an 8 GB Docker VM. Stop other stacks first. `dev/federated/README.md`, "Before the demo", gives the steps for a live demonstration.

Keycloak keeps no data. If you recreate its container, restart `agent-api`, `submission-api`, `egress-api` and `egress-ui`, or they reject the new tokens. Vault also runs in memory: each start makes a new signing key, so restart Submission and the Agents together (`up -d` does this).

## Database migrations

Submission, the Agent and the Egress API use Entity Framework Core with PostgreSQL. Each service applies its pending migrations when it starts, with `db.Database.Migrate()` in its `Program.cs`. The Agent also migrates the credentials database (`Credentials/Credentials.Models`). You do not run migrations by hand on a deployment.

| Service | DbContext | Migrations |
|---|---|---|
| Submission | `Submission/Submission.Api/Repositories/DbContexts/ApplicationDbContext.cs` | `Submission/Submission.Api/Migrations` |
| Agent | `Agent/Agent.Api/Repositories/DbContexts/ApplicationDbContext.cs` | `Agent/Agent.Api/Migrations` |
| Egress API | `Egress/Data-Egress-API/Repositories/DbContexts/ApplicationDbContext.cs` | `Egress/Data-Egress-API/Migrations` |

To add a migration:

1. Change the model.
2. Install the EF Core command-line tool if you do not have it (`dotnet tool install --global dotnet-ef`). The repository has no tool manifest.
3. Make the migration in the service's project, for example:

   ```bash
   dotnet ef migrations add AddMyColumn --project Submission/Submission.Api
   ```

4. Read the generated `Up` and `Down` methods. If the migration moves data with SQL, add a test that checks the operations. `Submission/Submission.Api.Tests/FederatedStudyVersionsMigrationTests.cs` is an example.
5. Commit the migration, its `.Designer.cs` file and the changed `ApplicationDbContextModelSnapshot.cs`.
6. Rebuild and start the service on the dev stack. It applies the migration at startup.

## Publish a new runner version

The runner is the image that the researcher's code runs in. A version is never reused: every change of the runner, or of its base, gets a new `RUNNER_VERSION`. Sites approve the runner by its name with its digest.

1. In `images/versions.env`, set a new `RUNNER_VERSION`. For a new base tag, also set `SPMS_TAG`, `SPMS_THRESHOLDS_SHA256` and `SPMS_SAFE_THRESHOLD`, and follow `runner/README.md`, "Moving to a new `SPMS_TAG`".
2. Copy `images/versions.env` to `dev/federated/.env`. Submission's tests fail if the two files differ.
3. Run `runner/test.sh`. It checks the workbench copy of the tools, runs the unit tests, builds the image and checks it.
4. Merge the change to `main`.
5. Publish from `main`:
   - **On GitHub:** open **Actions > Release the runner image > Run workflow**, on `main`. The workflow runs `images/publish-runner.sh --check`, then `runner/test.sh`, then `images/publish-runner.sh`. The job summary gives the name with its digest.
   - **On another CI or by hand:** run `runner/test.sh`. Then run `docker login <registry>` with an account that can push, and `images/publish-runner.sh <registry>/<repository>`. The script prints `Approve it by digest: <name>@sha256:<digest>`.
6. Add a row to the "Published versions" table in `runner/README.md`, with the name and digest that the release printed.
7. Give the name with its digest to the sites. Each site puts it in its Agent's `ApprovedImages` (on the single-server deployment, `RUNNER_IMAGE` in `site.env`). The orchestrator puts it in `ApprovedRunnerImages`. DAAMS puts the same value in each task's executor `image`.

`images/publish-runner.sh` refuses to push a version that is already in the registry. The workflow needs a one-time setup by a repository administrator: a `release` environment limited to `main`, its variables and secrets, and a read-only deploy key for the workbench images repository. `runner/README.md`, "Publishing the runner", gives the steps.

> A change to the SPE workbench tools (`runner/src/run_analysis`, the command wrappers, the scan rules) reaches the researchers' SPEs only through the workbench images repository. Copy it with `images/sync-workbench.sh <images repo>`, merge it there, tag it, and move the submodule to the new tag. `images/check-workbench-copy.sh` fails while the two copies differ.
{.is-info}

## Follow 5S-TES upstream

This repository is not merged with 5S-TES again. It forked at commit `217614eab7e9275194d8f3f7da4b2e972f0d10f2` (14 October 2026). The federated code rewrote the files that 5S-TES still changes most, so a merge would bring conflicts for features that the federated SPE does not use.

Watch 5S-TES for changes that matter here, mainly security fixes in the code that the federated SPE uses. Take each change on its own:

1. Fetch upstream. The remote `upstream` is `https://github.com/SwanseaUniversityMedical/5s-Tes.git`.

   ```bash
   git fetch upstream
   git log <last reviewed commit>..upstream/main
   ```

2. For a change that applies, make a branch and cherry-pick it with `-x`, so that the message records the upstream commit:

   ```bash
   git cherry-pick -x <commit>
   ```

3. Resolve the conflicts and run the tests as for any change.
4. Add the commit to `NOTICE` and to the table in `docs/5s-tes-fork.md` as "cherry-picked".
5. Update the last reviewed commit in `docs/5s-tes-fork.md`, "Following upstream", even when you take no change.

Changes to components that were removed (the web front ends, the credentials service, Teleport, the 5S-TES development stack) do not apply. `docs/5s-tes-fork.md` lists them.

## Coding conventions

From `CONTRIBUTING.md`:

- Make one branch for each change, named after the change.
- Give pull requests a title in the form `type(scope): summary`, with a summary, the key decisions and a test plan.
- Run the unit suites before you ask for a review. Run the integration tests before you merge a change to the federated loop.
- For code that you did not write (from 5S-TES, DARE-Control or another project):
  1. Make sure that its licence allows the use, and keep its terms.
  2. Keep every copyright and licence header unchanged.
  3. Add the project to `NOTICE`, with its address, copyright holder, licence and upstream commit. Put the licence text in `licenses/` if it is not there.
  4. Keep the content of its own `NOTICE` file, if it has one.
  5. Say in `docs/5s-tes-fork.md`, or in a README next to the code, what it is and what you changed.
- Never remove or change the copyright, licence or `NOTICE` text of another project.

Conventions that the code and the docs follow:

- Put the federated code in classes and folders with "Federated" in the name, next to the inherited code.
- When you change behaviour, update `docs/federated-tasks.md`. When you change what a hospital node must do, update `docs/node-contract.md`.
- When you change an error code, a status or a field that DAAMS reads, update "What DAAMS reads" in `docs/federated-tasks.md`. `DaamsContractTests` fails when a field or code changes.
- Messages that can reach a researcher never contain data values, hospital names, permit IDs or code.

## Related Documentation

- [Federated SPE](/en/federated-spe)
- [Researchers: Writing a Federated Study](/en/federated-spe/researchers)
- Repository: `docs/federated-tasks.md` (the flow, the API and the settings), `docs/5s-tes-fork.md`, `dev/federated/README.md`, `runner/README.md`, `Egress/README.md`, `deploy/single-server/RUNBOOK.md`
