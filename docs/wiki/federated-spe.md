---
title: Federated SPE
description: Federated analysis across hospitals' secure processing environments, coordinated from the national SPE.
published: true
date: 2026-12-16T00:00:00.000Z
tags: federated-spe
editor: markdown
dateCreated: 2026-12-16T00:00:00.000Z
---

# Federated SPE

## Overview

The Federated SPE lets a researcher run one study on the data of several hospitals without moving the data. The researcher writes the analysis code in their SPE. DAAMS submits the approved study to the **orchestrator**. Each hospital's **node** fetches its part, runs the code on the hospital's own data, and a reviewer at the hospital approves the result before it leaves. The **aggregator** combines the approved results. The HDAB reviewer checks the combined result in Lake Admin before it reaches the researcher's SPE.

The dataset stays at the hospital. Only code, tasks and results that a reviewer at the hospital approves cross the network, and each result travels signed by the hospital and encrypted for the aggregator. Whether a result can still identify someone depends on the researcher's code and on the reviews (see [Audit and Data Protection](/en/federated-spe/audit-and-data-protection)).

```mermaid
flowchart LR
    R["Researcher<br/>(SPE)"] -->|"code"| LA["Lake Admin<br/>(DAAMS)"]
    LA -->|"study"| O["Orchestrator<br/>(SPE master)"]
    N1["Node<br/>hospital A"] -->|"fetches tasks,<br/>returns results"| O
    N2["Node<br/>hospital B"] -->|"fetches tasks,<br/>returns results"| O
    A["Aggregator"] -->|"fetches released results,<br/>returns the combined result"| O
    O -->|"combined result"| LA
    LA -->|"after the HDAB review"| R
```

## Quick Links

- [Architecture](/en/federated-spe/architecture)
- [Installation](/en/federated-spe/installation)
- [Operations Guide](/en/federated-spe/operations)
- [Help and Troubleshooting](/en/federated-spe/help)
- [API Reference](/en/federated-spe/api-reference)
- [Lake Admin Integration](/en/federated-spe/lake-admin-integration)
- [Hospitals: Joining the Federated SPE](/en/federated-spe/hospitals)
- [Reference Node](/en/federated-spe/reference-node)
- [Researchers: Writing a Federated Study](/en/federated-spe/researchers)
- [Audit and Data Protection](/en/federated-spe/audit-and-data-protection)
- [Development Guide](/en/federated-spe/development)
- [Changelog](/en/federated-spe/changelog)

## Key Features

### The researcher's own code, under the same controls everywhere
The researcher writes one Python file: `site_analysis()` runs at each hospital and `aggregate()` combines the results. There is no catalogue of predefined queries. Every hospital runs the same code, byte for byte, in the same approved image.

### Nothing leaves a hospital without its approval
Each node checks the task's signature, the code's hash, the image and the dataset, and scans the code before it runs. The run has no network, a read-only file system and no privileges. A reviewer at the hospital sees the code and the result, and approves or rejects it.

### The coordinator cannot read the results
The orchestrator stores each released result encrypted for the aggregator (Crypt4GH). Only the aggregator decrypts them, and only to combine them. The aggregator must be run by an entity the hospitals trust, apart from the orchestrator's operator. Who runs it in production is not yet decided.

### Small numbers are controlled after pooling
A study with several hospitals is combined only from at least two released results. In ACRO tables, cells under the minimum (10 by default, the same as the SPE's ACRO threshold) are withheld after pooling, with the next-smallest cell when needed. Other values are marked "not checked" for the reviewers.

### Every step is recorded
The audit trail records each step of a study with its author, from submission to clean-up at each hospital. It is kept for a configurable period: one year by default (`AuditRetentionDays`), never less than one year. Auditors have a read-only role.

### Nodes identify themselves with their own keys
Each node logs in with its own key and receives a short-lived token. Keys expire (one year by default), warn 30 days before, and can be rotated or revoked. Results signed with a revoked key are not combined.

## Architecture Highlights

| Part | Runs where | Role |
|---|---|---|
| Orchestrator (SPE master) | SPMS infrastructure | Receives studies from DAAMS, checks the data permit, signs one task per hospital, tracks the study, stores encrypted results, keeps the audit trail |
| Aggregator | An entity the hospitals trust | Decrypts the released results, checks the hospitals' signatures, runs `aggregate()`, applies the small-number rules |
| Node | Each hospital | Fetches its tasks over outbound HTTPS, runs the code on the hospital's data, gets the hospital's approval, releases the result signed and encrypted |

Hospitals can install the [reference node](/en/federated-spe/reference-node) or build their own, as long as it follows the [node contract](/en/federated-spe/hospitals). Nodes open no inbound ports and never talk to each other.

## Technology Stack

- **Services**: C# on .NET 10 (orchestrator API, Agent, review app), derived from Five Safes TES and DARE-Control
- **Analysis runtime**: Python 3.12 runner image built on the SPE's `jupyter-acro` image, with ACRO 1.1.0
- **Job API**: based on GA4GH TES 1.1, with `fed.*` tags
- **Identity**: Keycloak (OIDC, `private_key_jwt` for nodes)
- **Signing**: HashiCorp Vault Transit (JWS ES256)
- **Result encryption**: Crypt4GH
- **Storage**: PostgreSQL and S3-compatible object storage
- **Code scan**: Semgrep, offline

## Status

**Current delivery**: December 2026, runner 2.0.1 (see the [Changelog](/en/federated-spe/changelog)).
**Status**: proof of concept for a delimited use case. Validated end to end on synthetic data with three simulated hospitals. Not yet deployed with real hospitals or real data.

## Related Documentation

- **[Application Management (DAAMS)](/en/lake-admin/daams)**: the federated data request and the data permit.
- **[SPE: Importing and Exporting Files](/en/lake-admin/spe/airlock)**: the export circuit, used after the combined result reaches the SPE.
- **[SPE Operator](/en/spe-operator)**: the operator that runs the researcher's SPE workbench.
