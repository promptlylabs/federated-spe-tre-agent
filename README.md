# SPMS Federated SPE

A federated secure processing environment for SPMS, by Promptly Health. A researcher's analysis runs inside each
hospital on that hospital's own data. Only a result that the hospital's reviewer approves leaves the hospital, and the
researcher gets one pooled answer, never one hospital's data.

## How it fits together

- **Orchestrator** (`Submission/Submission.Api`). Receives studies from DAAMS through the GA4GH TES API, checks them
  against the data permit, signs each hospital's task, follows every hospital's part and keeps the audit trail.
- **Hospital Agent** (`Agent/Agent.Api`). Runs at each hospital. It fetches its tasks with outgoing calls only, checks
  them, runs the researcher's code in a locked-down container, and releases an approved result encrypted and signed.
- **Aggregator** (the same Agent image, in the aggregator role). Decrypts the hospitals' results, checks their
  signatures, runs the researcher's `aggregate()` and withholds small numbers in the pooled result.
- **Data Egress app** (`Egress/`). Where each hospital's reviewer approves or rejects a result before it leaves.
- **Runner image** (`runner/`). The fixed environment the researcher's code runs in, the same at every hospital and in
  the researcher's SPE.

## Documentation

- `docs/federated-tasks.md`: how the federated SPE works, its API and its settings.
- `docs/node-contract.md`: what a hospital's node must do.
- `docs/orchestrator-access.md`: who can access the orchestrator, and how SPMS audits it.
- `docs/5s-tes-fork.md`: what this repository takes from 5S-TES and DARE-Control, and what changed.
- `dev/federated/README.md`: the local dev stack and the demo.
- `runner/README.md`: the runner image and the researcher's code contract.
- `Egress/README.md`: the Data Egress app and the hospital reviewer's page.
- `dev/federated/data/demo/README.md`: the demo's synthetic datasets and the researcher's code.
- `docs/proposals/`: design proposals (small numbers at pooling).

## Origin and licence

This repository is built on open-source work from Swansea University, and we credit it here.

- It is a modified copy of [Five Safes TES (5S-TES)](https://github.com/SwanseaUniversityMedical/5s-Tes), copyright
  Swansea University Medical School and contributors, under the Apache License 2.0.
- The Data Egress app in `Egress/` is a modified copy of the one in
  [DARE-Control](https://github.com/SwanseaUniversityMedical/DARE-Control), by the same authors and under the same
  licence (see `Egress/NOTICE`).
- Some GA4GH TES model classes come from Microsoft, under the MIT License.

Promptly Health's own work is proprietary (`LICENSE`). The parts that come from these projects stay under their own
licences: the texts are in `licenses/`, and `NOTICE` lists every source. `docs/5s-tes-fork.md` says which parts the
federated SPE uses, which it doesn't, and what Promptly Health changed. 5S-TES and DARE-Control are not affiliated with
this product and do not endorse it.

Parts of 5S-TES that the federated SPE doesn't use are still in the repository (the native task pipeline, the credentials
service, Teleport, the web front ends); `docs/5s-tes-fork.md` lists them.
