---
title: Changelog
description: Deliveries of the Federated SPE and the published runner images.
published: true
date: 2026-12-16T00:00:00.000Z
tags: federated-spe
editor: markdown
dateCreated: 2026-12-16T00:00:00.000Z
---

# Changelog

## Runner image

Sites approve the runner image by its full name with its digest. Each version is published once and never replaced. To publish a new version, see [Development Guide](/en/federated-spe/development).

| Version | Base image (`SPMS_TAG`) | Name with digest | Published |
|---|---|---|---|
| 2.0.1 | `spe-runtime-jupyter-acro` 1.2.1 | `<registry>/federated-runner:2.0.1@sha256:e5d407c1afc4fae0cbb68f1ee42dd3fe1aa00f99a99011f866549f56fa1d2cdd` | 9 December 2026 |

`<registry>` is the registry where SPMS publishes the runner. Add a row for each new version, with the name and digest that the release prints.

## Deliveries

### December 2026: first delivery

The core of federated analysis, end to end, for a delimited use case: a national study over hospitals that each hold their own data.

**Studies**
- DAAMS submits an approved study as a task based on GA4GH TES. The orchestrator confirms the data permit with DAAMS (state, end date, hospitals and datasets) and refuses a study outside it.
- One signed task per hospital, with a deadline that never passes the permit's end date (default study timeout: 7 days).
- A study can name one hospital; a study with several hospitals needs at least two released results.
- Study versions: each new submission of code to the same study is a new version.
- The researcher cancels through Lake Admin; DAAMS's administrator halts a study with a name and reason; a revoked permit halts the study.

**Nodes**
- Outbound-only nodes; each node logs in with its own key (`private_key_jwt`) and gets a short-lived token.
- Node keys expire (365 days by default), warn 30 days before, and can be rotated or revoked.
- Input checks before any data is read: task signature, code hash, approved image, dataset and schema, and an offline code scan.
- Isolated runs: no network, read-only file system, no privileges, time and memory limits.
- Review of every result at the hospital, in the Egress app; approved results leave signed by the hospital and encrypted for the aggregator.
- Clean-up of each study's temporary data at the hospital, recorded with hashes.

**Aggregation and disclosure control**
- A separate aggregator decrypts the released results, checks the hospitals' signatures and runs the researcher's `aggregate()` in an isolated container.
- ACRO tables are pooled from each hospital's evidence; small cells are withheld after pooling, with secondary suppression; a pooled n under the minimum is not combined.
- The pooled result carries a note when a person may be counted at more than one hospital.

**Researchers**
- A runner image with the same Python and libraries as the SPE, a workbench with templates, and a test run on synthetic data.

**Audit and access**
- Audit trail per study with the author of each step, kept for a configurable period (one year by default, never less); an auditor role that only reads.

**Deployment**
- A single-server deployment for the orchestrator, the aggregator and simulated hospitals, and a mode that runs the hospitals and the aggregator against an external orchestrator.

**Not in this delivery** (evolution): node states and onboarding, a gRPC channel with mutual TLS, GA4GH Passport identities, differential privacy, data enrichment, buckets for external datasets, federated learning, and the opposition filter at the node.

## Related Documentation

- **[Federated SPE](/en/federated-spe)**: product overview and status.
- **[Development Guide](/en/federated-spe/development)**: publishing a new runner version.
