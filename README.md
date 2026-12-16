# Federated SPE

A federated secure processing environment. A researcher's analysis runs inside each
hospital on that hospital's own data. Only a result that the hospital's reviewer approves leaves the hospital, and the
researcher gets one pooled answer, never one hospital's data.

## How it fits together

- **Orchestrator** (`Submission/Submission.Api`). Receives studies from DAAMS (the research environment's data access
  management system; see "Glossary") through the GA4GH TES API, checks them
  against the data permit, signs each hospital's task, follows every hospital's part and keeps the audit trail.
- **Hospital Agent** (`Agent/Agent.Api`). Runs at each hospital. It fetches its tasks with outgoing calls only, checks
  them, runs the researcher's code in a locked-down container, and releases an approved result encrypted and signed.
- **Aggregator** (the same Agent image, in the aggregator role). Decrypts the hospitals' results, checks their
  signatures, runs the researcher's `aggregate()` and withholds small numbers in the pooled result.
- **Data Egress app** (`Egress/`). Where each hospital's reviewer approves or rejects a result before it leaves.
- **Runner image** (`runner/`). The fixed environment the researcher's code runs in, the same at every hospital and in
  the researcher's SPE.

## Glossary

- **Orchestrator**: the central service (Submission) that receives studies, checks their data permit, signs each
  hospital's task, follows every hospital's part and keeps the audit trail. The orchestrator's operator runs it.
- **Aggregator**: the service that decrypts the hospitals' released results, runs the researcher's `aggregate()` and
  withholds small numbers in the pooled result. The aggregator's operator runs it.
- **Hospital, TRE**: a data holder that takes part in studies. The code calls each hospital a TRE (trusted research
  environment).
- **Node**: the software at a hospital, or at the aggregator, that fetches its work from the orchestrator and reports
  back. `docs/node-contract.md` says what a hospital's node must do.
- **Agent**: the supplier's reference node (`Agent/Agent.Api`). The same image runs at each hospital and as the
  aggregator.
- **Egress**: the Data Egress app, where a hospital's reviewers approve or reject each result before it leaves.
- **Runner**: the fixed container image that the researcher's code runs in, at each hospital and at the aggregator.
- **Study, study version**: a study is one piece of research under a data permit (`fed.study_id`). Each submission of
  code to it is a new study version.
- **DAAMS**: the research environment's data access management system. It grants data permits and submits studies for
  researchers.
- **Lake Admin**: DAAMS's administration application. Researchers' studies are submitted, followed and cancelled
  through it, DAAMS's administrators halt studies in it, and the HDAB reviewer reviews each pooled result there
  before the researcher gets it. It also serves the data permit API that the orchestrator checks.
- **Data Holder Portal**: where hospitals describe their datasets. A dataset's id there names it in a study.
- **NIF**: the Portuguese tax number (número de identificação fiscal). Each hospital is registered under its NIF.
- **HDAB**: health data access body: the body that approves access to health data for research.
- **SPE**: secure processing environment: the researcher's workbench, where the code is written and tested.
- **SPE operator**: the service that starts each researcher's SPE workbench on OpenShift. A version of it could start
  runs at hospitals that use OpenShift.
- **ACRO**: Automatic Checking of Research Outputs, a Python library for statistical disclosure control (for example,
  checks for small numbers).
- **crypt4gh**: the GA4GH standard for encrypted files. Each hospital encrypts its result with it to the aggregator's
  key.
- **TES (GA4GH)**: the Task Execution Service API, the standard API that DAAMS uses to submit and follow studies.
- **Tailscale, tailnet**: the private network that the single-server deployment uses for administrator access. The
  admin pages are reachable only from it.
- **The research environment**: the organisation that runs DAAMS, the researchers' SPEs and the orchestrator. Its IT
  is the orchestrator's operator in this deployment.
- **The supplier**: the organisation that wrote the federated SPE and maintains this repository. It has no access to
  the deployed orchestrator.
- **The HDAB reviewer**: the person at the health data access body (HDAB) who reviews each pooled result in Lake
  Admin before the researcher gets it. This is not the export review: only after this review, and once the result is
  in their SPE, can the researcher ask to export it, through the research environment's existing export approval.
- **The specification**: the project's requirements specification for the federated SPE.

## Documentation

- `docs/deployment-guide.md`: the starting point for operators: how to deploy the orchestrator, the aggregator and
  each hospital.
- `deploy/single-server/RUNBOOK.md`: how to install and run the single-server deployment.
- `docs/federated-tasks.md`: how the federated SPE works, its API and its settings.
- `docs/node-contract.md`: what a hospital's node must do.
- `docs/orchestrator-access.md`: who can access the orchestrator, and how it is audited.
- `docs/5s-tes-fork.md`: what this repository takes from 5S-TES and DARE-Control, and what changed.
- `dev/federated/README.md`: the local dev stack and the demo.
- `runner/README.md`: the runner image and the researcher's code contract.
- `Egress/README.md`: the Data Egress app and the hospital reviewer's page.
- `dev/federated/data/demo/README.md`: the demo's synthetic datasets and the researcher's code.
- `docs/proposals/`: design proposals (small numbers at pooling).
- `docs/wiki/`: the product pages for the SPMS docs wiki, for operators, hospitals, researchers, Lake Admin and
  auditors.
- `docs/handover.md`: what is handed over to SPMS and what SPMS takes on.
- `docs/acceptance-report.md`: each test case of the specification and its evidence.

## Origin and licence

This repository is built on open-source work, which it credits here.

- It is a modified copy of [Five Safes TES (5S-TES)](https://github.com/SwanseaUniversityMedical/5s-Tes), copyright
  Swansea University Medical School and contributors, under the Apache License 2.0.
- The Data Egress app in `Egress/` is a modified copy of the one in
  [DARE-Control](https://github.com/SwanseaUniversityMedical/DARE-Control), by the same authors and under the same
  licence (see `Egress/NOTICE`).
- Some GA4GH TES model classes come from Microsoft, under the MIT License.

The supplier's own work in this repository is proprietary (`LICENSE`). The parts that come from these projects stay
under their own licences: the texts are in `licenses/`, and `NOTICE` lists every source. `docs/5s-tes-fork.md` says
which parts the federated SPE uses, which it doesn't, and what the supplier changed. 5S-TES and DARE-Control are not affiliated with
this product and do not endorse it.

The 5S-TES components that the federated SPE doesn't build, deploy or test were removed. The native task pipeline is
still inside the services it runs; `docs/5s-tes-fork.md` lists both.
