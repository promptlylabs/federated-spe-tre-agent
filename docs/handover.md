# Handover

This document says what is handed over to SPMS with the Federated SPE, where each part is, and what SPMS takes on. The specification ("Especificação funcional, técnica e operacional – SPEs Federados para Ensaios Clínicos Multi-país") says what the solution does and what is out of scope; this document does not repeat it.

## What is handed over

| Item | What it is | Where |
|---|---|---|
| Source code | This repository: the orchestrator (Submission API), the Agent (nodes and aggregator), the review app (Egress), the runner image, the deployment scripts, the tests and the dev stack | A copy of the repository at the delivery commit, made with `git archive` (no git history) |
| Runner image | Version 2.0.1, built on `spe-runtime-jupyter-acro` 1.2.1 (`SPMS_TAG`), digest `sha256:e5d407c1afc4fae0cbb68f1ee42dd3fe1aa00f99a99011f866549f56fa1d2cdd` | Rebuilt and published by SPMS in its own registry (see "What SPMS takes on") |
| Workbench images | The SPE's `jupyter-acro` image and its runtime variant, which the runner is built on | SPMS's own `spms-spe-workbench-images` repository. The copy's submodule `upstream/spms-spe-workbench-images` is empty: point it to that repository, at `SPMS_TAG` |
| Product documentation | The pages for the SPMS docs wiki | `docs/wiki/`, to copy into `spms-datalake-docs` as they are |
| Technical documentation | Deployment guide, node contract, API and behaviour reference, access and audit, runbook | `docs/`, `deploy/single-server/RUNBOOK.md`, `runner/README.md`, `Egress/README.md` |
| Specification | The revised specification, clean and with tracked changes | Delivered with this handover, outside the repository |
| Acceptance report | Each test case of the specification and its evidence | `docs/acceptance-report.md` |

## Ownership and licences

SPMS owns the code (`LICENSE`). Parts come from Five Safes TES and DARE-Control (Apache License 2.0) and from Microsoft's GA4GH TES model classes (MIT); they stay under their own licences, listed in `NOTICE` with their texts in `licenses/`. `docs/5s-tes-fork.md` says what comes from each project and what changed.

## Keys and secrets

No key or secret is handed over. Every deployment generates its own:

- `deploy/single-server/install.sh` generates the deployment's passwords, client secrets, storage keys, encryption keys and the aggregator's Crypt4GH passphrase (`deploy/single-server/fed/secret_names.py` lists them).
- Each node makes its own login key; only the public key is registered at the orchestrator.
- The aggregator makes its own Crypt4GH key pair; only the public key is given to the hospitals.
- The task-signing key is created in SPMS's Vault Transit and never leaves it.

Entered by hand, from others: DAAMS's API key for the orchestrator, and the registry's pull-only account that a server pulls the runner image with.

The keys and secrets of the trial environment used during the project are not reused and are not part of this handover.

## What SPMS takes on

| Responsibility | Where it is described |
|---|---|
| Deploy and operate the orchestrator (SPE master) | [Installation](wiki/federated-spe/installation.md), [Operations](wiki/federated-spe/operations.md) |
| Choose who operates the aggregator in production: an entity the hospitals trust with their results | Specification, "Pontos em aberto"; [Architecture](wiki/federated-spe/architecture.md) |
| Publish the runner image to SPMS's registry, and publish each new version | `runner/README.md`, "Publishing the runner"; [Development Guide](wiki/federated-spe/development.md) |
| Register hospitals and node keys; rotate and revoke keys; rotate the task-signing key | [Operations](wiki/federated-spe/operations.md) |
| Back up the state that cannot be rebuilt, above all the aggregator's private key | [Operations](wiki/federated-spe/operations.md), "Backup and recovery" |
| Review Five Safes TES for relevant changes, mainly security fixes, and cherry-pick them one by one | `docs/5s-tes-fork.md`, "Following upstream" |
| Document the federated parts on Lake Admin's side (the federated request type, submitting from the SPE, the HDAB review of the combined result) | Lake Admin team; content in [Lake Admin Integration](wiki/federated-spe/lake-admin-integration.md) |

## After handover

After handover the developers operate no part of the system and give no maintenance or support. SPMS, the aggregator's
operator and each hospital are responsible for their own deployments.

## Known limits and open points

- The solution is a proof of concept for a delimited use case, validated on synthetic data with three simulated hospitals. It has not run with real hospitals or real data.
- There are no deployment manifests for SPMS's Kubernetes/OpenShift platform. The deployment guide says what each part needs; the single-server deployment shows a working setup.
- In the single-server deployment, the aggregator runs on the same server as the simulated hospitals, which is acceptable with synthetic data only.
- Comparing successive versions of a study can isolate a few people; only differential privacy fully prevents it.
- Open points, from the specification: the opposition filter (Dev 16) for each study's data; who operates the aggregator in production; how a run starts at hospitals that use OpenShift.

## Related documents

- [Federated SPE](wiki/federated-spe.md): product overview.
- [Acceptance report](acceptance-report.md).
- `docs/5s-tes-fork.md`: what comes from Five Safes TES, and how to follow it.
