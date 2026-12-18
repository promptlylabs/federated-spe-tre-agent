---
title: Installation
description: How to install the orchestrator, the aggregator and each hospital's node, in which order, and how to make sure that each part works.
published: true
date: 2026-12-16T00:00:00.000Z
tags: federated-spe
editor: markdown
dateCreated: 2026-12-16T00:00:00.000Z
---

# Installation

This page is for the operators who install the Federated SPE: SPMS operators for the orchestrator, the operator of the aggregator, and each hospital's IT team for its node. It says what each party installs, which settings must change from the defaults, what the parties exchange, the order of the steps, and how to make sure that each part works.

The repository has the full detail. This page reorganises it:

- `docs/deployment-guide.md`: every setting, for each party.
- `deploy/single-server/RUNBOOK.md`: the single-server deployment, step by step.
- `docs/federated-tasks.md`: how each feature works.
- `docs/node-contract.md`: what a hospital's node must guarantee.
- `docs/orchestrator-access.md`: who can access the orchestrator.

## Two ways to deploy

The repository has one packaged deployment: `deploy/single-server/`. It runs on one server with Docker Compose, and it has two modes. The `ORCHESTRATOR` value in `/opt/federated/site.env` selects the mode.

| Mode | This server runs | Public ports | Use it when |
|---|---|---|---|
| `local` (default) | Every part: the orchestrator (Submission, Keycloak, Vault, the results bucket, PostgreSQL), the aggregator and the hospitals | 80 and 443 | One party runs every part, for a test server or a demonstration |
| `external` | Only the hospitals and the aggregator. They call an orchestrator that runs elsewhere, for example at SPMS | None | SPMS runs the orchestrator, and the hospitals and the aggregator are still simulated on one server |

Both modes are for synthetic data only. In both, one server holds every hospital's node and the aggregator's private key. Whoever operates that server can read every hospital's result.

For production with real data, each party installs its own part on its own infrastructure. The rest of this page describes that, in a platform-neutral way.

> **Limit: there are no Kubernetes or OpenShift manifests.** The repository has Dockerfiles and the single-server Compose deployment only. It has no Helm chart, no Kubernetes manifests and no OpenShift templates. A production deployment must write its own, from the settings on this page. The Agent (at each hospital and at the aggregator) starts each run through the Docker socket, which is root on its host. A run starter for OpenShift (a version of the SPE operator) is future work (`docs/deployment-guide.md`, "Known limits").

## What talks to what

Every connection between parties is HTTPS, and a node always opens it. Nothing calls into a hospital or the aggregator. The ports inside each party are the ones the reference images use (`deploy/single-server/fed/compose.py`). A production deployment can change them.

```mermaid
flowchart LR
    subgraph RE["Research environment (SPMS)"]
        LA["Lake Admin / DAAMS"]
        subgraph ORC["Orchestrator"]
            SUB["Submission API<br/>:8080"]
            KC["Keycloak<br/>realm Orchestrator<br/>:8080"]
            VA["Vault Transit<br/>:8200"]
            S3O["S3 bucket<br/>federated-results<br/>:9000"]
            PGO["PostgreSQL<br/>:5432"]
        end
        OPS["Operators and auditors<br/>(internal network only)"]
    end
    subgraph AGG["Aggregator (trusted entity)"]
        AA["Agent, role Aggregator"]
        AD["Docker daemon<br/>runs aggregate(), no network"]
    end
    subgraph H["Each hospital"]
        HA["Agent"]
        HD["Docker daemon<br/>runner, no network"]
        HS3["S3 store<br/>federated-datasets<br/>federated-outputs"]
        EAPI["Egress API"]
        EUI["Egress UI"]
        REV["Reviewers"]
    end

    LA -->|"HTTPS 443: TES, GetStudyResult, Halt"| SUB
    LA -->|"HTTPS 443: token"| KC
    SUB -->|"HTTPS: permit check, X-API-Key"| LA
    SUB --> VA
    SUB --> S3O
    SUB --> PGO
    KC -->|"internal: node JWKS"| SUB
    SUB -->|"internal: clear key cache"| KC
    OPS -->|"internal: admin and audit routes"| SUB
    AA -->|"HTTPS 443, outbound"| SUB
    AA -->|"HTTPS 443, outbound: token"| KC
    AA -->|"socket"| AD
    HA -->|"HTTPS 443, outbound"| SUB
    HA -->|"HTTPS 443, outbound: token"| KC
    HA --> HS3
    HA -->|"socket"| HD
    HA -->|"register result"| EAPI
    EAPI -->|"decision"| HA
    EUI --> EAPI
    REV -->|"HTTPS, hospital network"| EUI
```

Notes:

- Keycloak reads each node's public keys from Submission (`/api/FederatedKeys/<owner>/jwks`). This route must stay internal: Keycloak only.
- Inside a hospital, the Egress app calls the Agent with each decision. That call stays on the hospital's network.
- The orchestrator never starts a container. Only the aggregator and the hospitals run code.

## Prerequisites

| For | You need |
|---|---|
| Every party | A container runtime and an image registry it can pull from. HTTPS certificates for the addresses other parties call. A clock synchronised with NTP: a node's login assertion is valid for 60 seconds. |
| Orchestrator | PostgreSQL. Keycloak 26. HashiCorp Vault with the Transit secrets engine. An S3-compatible store (RustFS or Ceph RGW). The `Europe/Lisbon` time zone data in the Submission image (the .NET base image has it). DAAMS's permit API address and an API key for it. |
| Aggregator | A host with Docker that the aggregator's operator controls, and PostgreSQL. |
| Each hospital | A host with Docker for the Agent, given to the Agent alone (the Docker socket is root on its host). PostgreSQL. An S3-compatible store. Keycloak or the hospital's identity provider for the reviewers. |
| The runner image | Published by SPMS to its own registry with `images/publish-runner.sh`, which prints the image's full name with its digest. Every party approves the runner by that exact name and digest. |

Build the other images from the release commit: `Submission/Submission.Api/Dockerfile`, `Agent/Agent.Api/Dockerfile`, `Egress/Data-Egress-API/Dockerfile`, `Egress/Data-Egress-UI/Dockerfile`.

## What the parties exchange

Only public values pass between parties. Private keys and secrets never leave the party that made them.

| From | To | What |
|---|---|---|
| Orchestrator | Each hospital, the aggregator | The address of Submission and of the `Orchestrator` realm |
| Orchestrator | Each hospital | The task-signing public key (PEM) and its key ID, `task-signing:<version>` |
| Each hospital, the aggregator | Orchestrator | The node's public key (JWK) and its fingerprint (`SHA256:…`) |
| Each hospital | Orchestrator | Its TRE name (the NIF) and the IDs of the datasets it holds |
| Aggregator | Each hospital | The aggregator's Crypt4GH public key |
| SPMS (runner publisher) | Every party | The runner image's full name with its digest |
| Orchestrator | DAAMS | The address of Submission, the token URL, and the `daams` client's ID and secret, by a secure channel |

Each hospital also publishes its key's fingerprint outside the orchestrator, for example in its participation agreement. A third party trusts a hospital's key only through that fingerprint.

## Order of the steps

1. **Orchestrator:** install the Keycloak realm, the Vault key, the bucket, PostgreSQL and Submission. Register the hospitals.
2. **Aggregator:** make the Crypt4GH key pair and the node key. Send the public halves.
3. **Each hospital:** make the node key. Install storage, the Egress app and the Agent with the values from steps 1 and 2.
4. **Orchestrator:** register every node key. From then on, each node can log in.
5. **DAAMS:** get the `daams` client, and a data permit that names the hospitals and their datasets.
6. **All:** do the end-to-end check.

## The orchestrator

### Components

| Component | Notes |
|---|---|
| Submission | The API that DAAMS, the nodes and the operators call. Set `ASPNETCORE_ENVIRONMENT=Production`. It runs its database migrations when it starts. It needs no container runtime. |
| PostgreSQL | Submission's database. It holds every study and the audit trail. |
| Keycloak | Realm `Orchestrator`. |
| Vault | Transit engine with the key `task-signing`. |
| S3 store | One bucket for results, `federated-results` by default. |

### Keycloak realm `Orchestrator`

`dev/federated/keycloak/Orchestrator-realm.json` is a complete example of the realm.

1. Create the realm `Orchestrator`. Set its frontend URL to its public address. This address is the `iss` of every token.
2. Create the realm roles `orchestrator-admin`, `orchestrator-auditor`, `tre-admin`, `federated-aggregator` and `federated-submitter`.
3. Create the clients in the table below.
4. Give every client an audience mapper: type "Audience", included client audience `Orchestrator-API`, added to the access token. Without it, Submission refuses the client's tokens.
5. Turn on login events and admin events. Set the expiry of both to at least the audit retention (`AuditRetentionDays`, one year by default).
6. Create the users in the second table below.

| Client | Login | Service account role | Notes |
|---|---|---|---|
| `Orchestrator-API` | Client secret | none | Submission's own client. Direct access grants on, for the operators' logins. |
| `daams` | Client secret | `federated-submitter` | DAAMS's client. Service account only. Keep the default client scope `basic`: the token must carry `sub`. |
| `tre-<NIF>`, one per hospital | Signed JWT, no secret | `tre-admin` | `jwks.url` = `<Submission, as Keycloak reaches it>/api/FederatedKeys/<NIF>/jwks`. Service account only. |
| `federated-aggregator` | Signed JWT, no secret | `federated-aggregator` | `jwks.url` = `<Submission>/api/FederatedKeys/aggregator/jwks`. Service account only. |

| User | Role | Who |
|---|---|---|
| One per operator, named | `orchestrator-admin` | Operators: register hospitals and keys, cancel, retry |
| One per auditor, named | `orchestrator-auditor` | Auditors: read every audit trail, never a result |
| `keycloak-admin` (any name) | client role `realm-management` → `manage-realm` | Submission uses it to clear Keycloak's key cache when a node key changes |

### Vault Transit

1. Mount Transit (`federated-transit` by default).
2. Create the key `task-signing`, type `ecdsa-p256`, not exportable.
3. Write a policy that allows only `update` on `<mount>/sign/task-signing` and `read` on `<mount>/keys/task-signing`.
4. Give Submission a login with that policy. Use AppRole (bind the secret ID and its tokens to Submission's address) or Kubernetes auth (bind the role to Submission's service account and namespace).
5. Turn on an audit device. It records every signature. Send it to a log store, and alert on an unusual number of signatures.
6. Read the public key of each key version (`<mount>/keys/task-signing`). Send it to every hospital with its ID `task-signing:<version>`.

`dev/federated/vault/setup.py` does steps 1 to 6 on the dev stack and on the single server.

### S3 bucket

- Use a dedicated account with only these actions: on the bucket, `s3:CreateBucket`, `s3:GetBucketLocation`, `s3:ListBucket` and `s3:GetBucketPolicy`; on its objects, `s3:PutObject` and `s3:GetObject`.
- Do not set a bucket policy. Submission logs an error at startup if it finds one.
- Use TLS and server-side encryption. Only Submission can reach the store.
- Submission creates the bucket at startup if its account may. Otherwise, create it first.

### Submission settings

Environment variables use `__` between sections. A setting not listed here keeps its default (`docs/federated-tasks.md`, "Code-task intake settings").

| Setting | Value |
|---|---|
| `ConnectionStrings__DefaultConnection` | Submission's PostgreSQL |
| `SubmissionKeyCloakSettings__Authority`, `__BaseUrl` | The realm's public address, `https://<keycloak>/realms/Orchestrator`. It must equal the tokens' `iss`, character for character. |
| `SubmissionKeyCloakSettings__MetadataAddress` | `<realm address>/.well-known/openid-configuration`. An internal address works if the issuer stays the public one. |
| `SubmissionKeyCloakSettings__ClientId`, `__ClientSecret` | `Orchestrator-API` and its secret |
| `KeycloakAdmin__Username`, `__Password` | The `manage-realm` account |
| `FederatedKeys__JwksBaseUrl` | Submission's address as Keycloak reaches it |
| `FederatedResultsStorageSettings__Url`, `__AccessKey`, `__SecretKey`, `__Bucket` | The S3 store |
| `TaskSigning__VaultAddress`, `__Mount`, `__KeyName` | Vault. Without `VaultAddress`, every study is refused with `signing_unavailable`. |
| `TaskSigning__AuthMethod` | `approle` (with `RoleId` and `SecretId`, or `RoleIdPath` and `SecretIdPath`) or `kubernetes` (with `KubernetesRole`) |
| `FederatedTaskSettings__ApprovedRunnerImages__0` | The runner's full name with its digest |
| `FederatedTaskSettings__SmallNumberMinimum` | `10`. Keep it equal to the aggregator's value and to the SPE's ACRO minimum. |
| `FederatedTaskSettings__ServiceId`, `__OrganizationName`, `__OrganizationUrl` | The TES service-info values for this deployment |
| `DaamsSettings__BaseUrl`, `DaamsSettings__ApiKey` | DAAMS's permit API (`…/api`) and the orchestrator's key for it. Without them, every study is refused with 503 `permit_unavailable`. |

Settings you can change, with their defaults:

| Setting | Default | Meaning |
|---|---|---|
| `FederatedTaskSettings__StudyTimeoutMinutes` | `10080` (7 days) | The deadline of a study version, from submission. The permit's end date can make it earlier. |
| `FederatedTaskSettings__StudySweepSeconds` | `300` | How often Submission decides study outcomes |
| `FederatedTaskSettings__AggregationTimeoutMinutes` | `1440` (24 hours) | How long a version can wait for the aggregator before it fails with `aggregation_timeout` |
| `FederatedTaskSettings__KeyValidityDays` | `365` | How long a node key is valid after its registration |
| `FederatedTaskSettings__KeyWarnDays` | `30` | From how many days before expiry a key shows as `expiring` |
| `FederatedTaskSettings__AuditRetentionDays` | `365` | The minimum time audit entries are kept. Submission does not start below 365. |
| `FederatedTaskSettings__MaxCpuCores`, `__MaxRamGb`, `__MaxDiskGb` | `4`, `16`, `20` | The largest resources a study can ask for. Set them at or below what the hospitals allow. |

### What to expose, and to whom

| Address | Route | Who calls it |
|---|---|---|
| Keycloak | `POST /realms/Orchestrator/protocol/openid-connect/token` | DAAMS, every node |
| Keycloak | `GET /realms/Orchestrator/.well-known/openid-configuration`, `GET /realms/Orchestrator/protocol/openid-connect/certs` | Every node |
| Submission | `GET /v1/tasks`, `GET /v1/tasks/{id}`, `POST /api/FederatedTask/ReportResult`, `ReportProgress`, `ReportCleanup` | Each hospital |
| Submission | `GET /api/FederatedAggregation/GetPendingAggregations`, `POST /api/FederatedAggregation/ReportAggregation` | The aggregator |
| Submission | `/v1/tasks`, `/v1/tasks/*`, `/v1/service-info`, `GET /api/FederatedTask/GetStudyResult`, `POST /api/FederatedTask/Halt` | DAAMS |
| Submission | `/api/FederatedKeys/{owner}/jwks` | Keycloak only, internal |
| Submission | Every other route, `/swagger` and `/hangfire` | Operators and auditors, on an internal network only |

Allow the nodes' routes only from the nodes' addresses. Submission serves Swagger in every environment: block `/swagger` at the ingress.

### Register the hospitals

Each hospital is a row in Submission's `Tres` table, with its name (the NIF) and its Keycloak client. Studies name hospitals by this name. The key registry accepts keys only for a registered hospital. See the [Operations Guide](/en/federated-spe/operations#register-a-hospital) for the steps.

### Register the node keys

For each key that a hospital or the aggregator sends, call `POST /api/FederatedKeys/Register` as an `orchestrator-admin` user. The first key of an owner becomes `<owner>:1`, the key ID that the node's settings name. See the [Operations Guide](/en/federated-spe/operations#register-a-node-key).

### Checks

1. `GET /v1/service-info` answers 200 from DAAMS's network.
2. A `daams` token works: `GET /v1/tasks` answers 200.
3. `GET /api/FederatedKeys/<owner>/jwks`, from inside, lists each registered key.
4. Submission's log has no error about Vault, the bucket policy, `DaamsSettings` or the `Europe/Lisbon` time zone.
5. Without DAAMS's API key, a study gets 503 `permit_unavailable`. With the key and a valid permit, the study is accepted.

## The aggregator

The aggregator is an Agent with the role `Aggregator`. It decrypts the hospitals' released results, checks their signatures, and runs the researcher's `aggregate()` in the runner image. It has no dataset bucket and no Egress app.

### Keys

- **Crypt4GH key pair.** Make it with `crypt4gh-keygen` (in the Agent image at `/opt/crypt4gh/bin/`), with a passphrase. Keep the private key and the passphrase at the aggregator. Send the public key to every hospital.
- **Node key.** Make an EC P-256 key pair. Keep the private key in a file that only the aggregator reads. Send the public JWK and its RFC 7638 fingerprint to the orchestrator. `deploy/single-server/node_keys.py` with `NODE_KEYS_MODE=export` makes one and writes the public half.

### Settings

| Setting | Value |
|---|---|
| `FederatedTaskSettings__Role` | `Aggregator`. Any value other than `Hospital` or `Aggregator` stops the Agent at startup. |
| `ApiEndpoints__SubmissionApiUrl` | Submission's address |
| `SubmissionKeyCloakSettings__BaseUrl`, `__Authority`, `__MetadataAddress` | The `Orchestrator` realm and its discovery address |
| `SubmissionKeyCloakSettings__Server`, `__Protocol`, `__RequireHttpsMetadata` | The realm's host, `https`, `true` |
| `SubmissionKeyCloakSettings__ClientId`, `__Username` | `federated-aggregator` |
| `SubmissionKeyCloakSettings__ConfigInputMethod` | `Upload` |
| `SubmissionKeyCloakSettings__PrivateKeyPath`, `__KeyId` | The node key file, and `aggregator:1` |
| `TreKeyCloakSettings__Authority`, `__MetadataAddress` | The `Orchestrator` realm and its discovery address |
| `FederatedTaskSettings__AggregatorPrivateKeyPath`, `__AggregatorKeyPassphrase` | The Crypt4GH private key and its passphrase |
| `FederatedTaskSettings__ApprovedImages` | The runner's full name with its digest. Required in this role. |
| `FederatedTaskSettings__SmallNumberMinimum` | `10` |
| `ConnectionStrings__DefaultConnection`, `__CredentialsConnection` | Its own databases, never a hospital's |
| `EncryptionSettings__Key` | 32 random bytes, Base64 |
| `JobSettings__federatedTaskSchedule` | `1`. Turn the other jobs off (see `NO_JOBS` in `deploy/single-server/fed/compose.py`). |

Optional: `FederatedTaskSettings__ScanRulesPath` (its own code-scan rules), `MaxRunMinutes`, `MaxConcurrentRuns` and the run limits, as at a hospital.

### Checks

1. The aggregator's log shows polls of `GetPendingAggregations`, and no login error.
2. After a study whose hospitals released, `GetStudyAudit` shows `result_sha256` and each hospital's contribution.

## Each hospital

What the hospital guarantees is in `docs/node-contract.md` and on [Hospitals: Joining the Federated SPE](/en/federated-spe/hospitals). This section is how the [reference node](/en/federated-spe/reference-node) meets it.

### Components

| Component | Notes |
|---|---|
| Agent | Polls Submission, checks each task, runs the code, registers the result for review, releases it. Needs the Docker socket. |
| Runner image | The published runner, pulled by digest. The code runs with no network, a read-only file system, no Linux capabilities and resource limits. |
| S3 store | Buckets `federated-datasets` (the extracts) and `federated-outputs` (results and review records). The Agent creates both, with their policies, at startup. |
| Egress API and Egress UI | The hospital's review app |
| PostgreSQL | The Agent's and the Egress app's databases |
| Identity | Two realms, or the hospital's identity provider: `<name>-egress` for the reviewers, and `<name>-tre` for the Egress app's login back to the Agent. `dev/federated/keycloak/Data-Egress-realm.json` and `tre-test-realm.json` are examples. |

### Identity and keys

- **TRE name:** the NIF, as registered at the orchestrator. Set it as the Agent's `TreName`.
- **Node key:** an EC P-256 key pair. Keep the private key in a file that only the Agent reads. Never put it in a bucket, an image, a repository or a message. Send the public JWK and its fingerprint to the orchestrator, and publish the fingerprint outside the orchestrator.
- **Trusted task-signing key:** the PEM and key ID from the orchestrator. Only the hospital sets it.
- **Aggregator's public key:** the Crypt4GH public key file.

### Data folder

1. Put each dataset in its own folder `dataset/<dataset id>/` in the bucket `federated-datasets`.
2. Name the folder with the dataset's UUID in the Data Holder Portal, in lower case.
3. Put exactly one `.csv` file and its `schema.json` in the folder.
4. Remove the people who opted out before you upload the extract.
5. Give uploaders the policy `dataset-upload`. It cannot delete files or read results.

The uploader guide is in `docs/federated-tasks.md`, "Uploader guide". The extract must stay under the runner's 256 MiB limit.

### Agent settings

| Setting | Value |
|---|---|
| `TreName` | The NIF |
| `ApiEndpoints__SubmissionApiUrl` | Submission's address |
| `SubmissionKeyCloakSettings__…` | As for the aggregator, with `ClientId` and `Username` `tre-<NIF>`, and `KeyId` `<NIF>:1` |
| `TaskSigning__TrustedKeysPath` | A JSON file `{"task-signing:1": "-----BEGIN PUBLIC KEY-----…"}`. Or `TaskSigning__TrustedKeys__0__KeyId` and `__Pem`. |
| `FederatedTaskSettings__AggregatorPublicKeyPath` | The aggregator's Crypt4GH public key |
| `FederatedTaskSettings__ApprovedImages` | The runner's full name with its digest |
| `FederatedTaskSettings__EgressAccount` | The Egress app's login to the Agent (`egress-app`). Only its decisions count. A hospital Agent does not start without it. |
| `FederatedTaskSettings__ScanRulesPath` | Optional: the hospital's own code-scan rules |
| `MinioTRESettings__Url`, `__AccessKey`, `__SecretKey` | The hospital's S3 store |
| `TreKeyCloakSettings__Authority`, `__MetadataAddress`, `__ValidAudiences` | The `<name>-tre` realm (tokens from the Egress app) |
| `DataEgressKeyCloakSettings__Authority`, `__MetadataAddress` | The `<name>-egress` realm |
| `ApiEndpoints__EgressApiUrl` | The Egress API |
| `FederatedEgressSettings__BaseUrl`, `__ClientId`, `__ClientSecret` | The `<name>-egress` realm and the Agent's client there (`tre-agent`: service account with `tre-admin`, audience `Data-Egress-API`) |
| `ConnectionStrings__DefaultConnection`, `__CredentialsConnection` | The Agent's databases |
| `EncryptionSettings__Key` | 32 random bytes, Base64 |
| `JobSettings__federatedTaskSchedule` | `1`. Turn the other jobs off. |

Run limits (`MaxRunMinutes` 30, `MaxConcurrentRuns` 2, CPU, RAM and disk defaults and maxima) are in `docs/federated-tasks.md`, "Buckets and policies". Set them to the hospital's capacity.

### Egress app

The shipped `appsettings.json` files point at other addresses. Set every value below, or the Egress app sends its stored login elsewhere.

| App | Setting | Value |
|---|---|---|
| Egress API | `ConnectionStrings__DefaultConnection` | The Egress database |
| Egress API | `DataEgressKeyCloakSettings__Authority`, `__MetadataAddress`, `__BaseUrl`, `__ClientId`, `__ClientSecret`, `__ValidAudiences` | The `<name>-egress` realm, for the reviewers' tokens |
| Egress API | `TreKeyCloakSettings__BaseUrl`, `__ClientId`, `__ClientSecret` | The `<name>-tre` realm and its client |
| Egress API | `TreAPISettings__Address` | The Agent |
| Egress API | `EncryptionSettings__Key` | A Base64 AES key (16, 24 or 32 bytes). The API does not start without it. |
| Egress API | `FederatedReviewSettings__KeepResultDays` | Optional, default `30`: days the app keeps a result and code after the decision reached the Agent |
| Egress UI | `DataEgressKeyCloakSettings__…` | The `<name>-egress` realm and the UI client |
| Egress UI | `DataEgressAPISettings__Address` | The Egress API |
| Egress UI | `HospitalName` | The hospital's name, shown on every page |

Then:

1. In the `<name>-egress` realm, give the UI client a realm-role mapper with "Add to ID token" on. Without it, every page says "access denied".
2. Give each reviewer the realm role `data-egress-admin` in the `<name>-egress` realm.
3. In the `<name>-tre` realm, give the `egress-app` user the realm role `data-egress-admin`. Give it to no other user.
4. Store the `egress-app` login in the Egress app: `POST /api/TreCredentials/UpdateCredentials`, as a reviewer.

### Network

- Outgoing HTTPS only, to Submission and to the `Orchestrator` realm.
- The Egress UI is for the hospital's reviewers only, on the hospital's network.
- Nothing from outside the hospital calls in.

### Checks

1. The Agent's log shows `Federated tasks: trusted signing keys task-signing:<n>` and its polls.
2. The log has no `no trusted signing key`, no `no key to sign`, and no login error (`GetTokenForUserGuts`).
3. The Egress page opens for a reviewer and shows the hospital's name.
4. A test study, with a DAAMS permit that names this hospital and its dataset, reaches the Agent and waits for review. After approval, `GetStudyAudit` shows `released` for this hospital, with its signature and key.

## The end-to-end check

Do this with the orchestrator, the aggregator and at least two hospitals installed, and a DAAMS permit that names them.

1. Submit a study that names the hospitals and their datasets, from DAAMS or as an operator.
2. At each hospital, approve the result in the Egress app.
3. Make sure that `GetStudy` shows the outcome `result_ready`.
4. Make sure that `GetStudyResult` returns the pooled result with the note `duplicates_possible`.
5. As an auditor, read `GetStudyAudit`. It must show every step with its actor, each hospital's signed release and key, and the pooled result's hash.
6. Submit a study whose code opens a network connection. Every hospital must refuse it with `unsafe_code`, before it reads any data.

`dev/federated/demo.sh` does these steps (`--unattended` runs them without pauses).

## Single-server installation

`deploy/single-server/RUNBOOK.md` is the full procedure. In summary, for `local` mode:

1. Install Docker with the Compose plugin, git, python3, rsync and Tailscale. Connect the server to a private network that limits who reaches the admin routes (the single-server deployment uses Tailscale).
2. Open ports 80 and 443 in the server's firewall. Open 22 only from your address, for the setup.
3. Copy the repository to `/opt/federated/src/federated-spe-tre-agent`, with `.git`, at the commit to deploy.
4. Copy `deploy/single-server/site.env.example` to `/opt/federated/site.env` and fill it in. Set `RUNNER_IMAGE` to the published runner with its digest. If it is empty, the server builds the runner (about 30 minutes).
5. Run `deploy/single-server/install.sh`. The first run prints every new secret once. Keep them in a secure secret store.
6. Fill in `DAAMS_API_KEY`, `HARBOR_ROBOT_NAME` and `HARBOR_ROBOT_SECRET` in `/opt/federated/secrets/secrets.env`. Then run `install.sh` again.
7. Run `deploy/single-server/init-vault.sh`. It shows three unseal keys and a root token once. Keep all four in a secure secret store: the server does not keep them.
8. Do the checks in the runbook's "Check the deployment".

`install.sh` also makes each node's key, registers it, and makes the aggregator's Crypt4GH key pair. Only the private network reaches the Egress pages, Keycloak's admin console and Submission's admin routes.

For `external` mode, read the runbook's "External orchestrator". The orchestrator's operator must open the nodes' routes to this server, give the two addresses and the task-signing public key, create the `tre-<NIF>` and `federated-aggregator` clients, and register the keys from `/opt/federated/run/node-keys/node-keys.json`. Each key must become `<owner>:1`.

## Known limits

- **No Kubernetes or OpenShift packaging.** See the note at the top of this page.
- **Where the aggregator runs.** Whoever runs the aggregator can read every hospital's result. Its operator must be an entity that the hospitals trust with their results. It does not have to be the orchestrator's operator.
- **Docker socket.** The Agent starts runs through the Docker socket, which is root on its host. Give the Agent a host of its own.
- **One Agent per role per Docker daemon.** A second Agent of the same role on one daemon can remove the other's staged data.
- **No backup in the single-server deployment.** See [Backup and recovery](/en/federated-spe/operations#backup-and-recovery).

## Key files

| Component | Repository path |
|---|---|
| Deployment guide (every setting) | `docs/deployment-guide.md` |
| Single-server runbook | `deploy/single-server/RUNBOOK.md` |
| Single-server renderer (exact settings) | `deploy/single-server/fed/compose.py`, `deploy/single-server/fed/realms.py` |
| Example realms | `dev/federated/keycloak/` |
| Vault setup | `dev/federated/vault/setup.py`, `deploy/single-server/setup-signing.sh` |
| Node key tool | `deploy/single-server/node_keys.py` |
| Runner publication | `images/publish-runner.sh`, `runner/README.md` |
| Submission image | `Submission/Submission.Api/Dockerfile` |
| Agent image | `Agent/Agent.Api/Dockerfile` |
| Egress images | `Egress/Data-Egress-API/Dockerfile`, `Egress/Data-Egress-UI/Dockerfile` |

## Related Documentation

- [Federated SPE](/en/federated-spe)
- [Architecture](/en/federated-spe/architecture)
- [Operations Guide](/en/federated-spe/operations)
- [Help and Troubleshooting](/en/federated-spe/help)
- [Hospitals: Joining the Federated SPE](/en/federated-spe/hospitals)
- [Reference Node](/en/federated-spe/reference-node)
- [Audit and Data Protection](/en/federated-spe/audit-and-data-protection)
- [SPE Operator](/en/spe-operator)
