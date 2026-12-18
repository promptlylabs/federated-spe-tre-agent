# Federated SPE: deployment guide

This guide says what each party sets up to run federated studies: the orchestrator, the aggregator and each hospital
(TRE). It names every setting that must change from the defaults, what passes between the parties, the order of the
steps, and how to check each part. Details of each feature are in `docs/federated-tasks.md`; what a hospital must
guarantee is in `docs/node-contract.md`; who may access the orchestrator is in `docs/orchestrator-access.md`.

`deploy/single-server/` is a working example of every part on one server, in Docker Compose. Its renderer
(`fed/compose.py`, `fed/realms.py`) produces the exact settings this guide lists, and `RUNBOOK.md` operates it. It has
two modes: everything on one server (`ORCHESTRATOR=local`), or the hospitals and the aggregator against an orchestrator
elsewhere (`ORCHESTRATOR=external`).

## 1. The parts and who runs them

| Part | What it is | Runs at | Runs code? |
|---|---|---|---|
| Orchestrator | Submission (the API DAAMS and the nodes call), its Keycloak realm `Orchestrator`, Vault Transit (signs every hospital's task), Postgres, an S3 bucket for results | The orchestrator's operator (the research environment's IT) | No |
| Aggregator | An Agent with the role `Aggregator`: decrypts the hospitals' released results and runs the researcher's `aggregate()` | The aggregator's operator: an entity the hospitals trust with their results, not necessarily the orchestrator's operator (see "Known limits" for the pilot) | Yes, in the runner image |
| Hospital (TRE) | An Agent (runs the researcher's code on the hospital's dataset), the Egress app (the hospital's reviewers approve each result), an S3 store for the dataset and the review records, Postgres, a Keycloak (or the hospital's identity provider) for its reviewers | Each hospital | Yes, in the runner image |
| DAAMS | Submits studies and reads the pooled results through Submission's TES API | The research environment | No |

How a study flows: DAAMS submits a study to Submission. Submission checks the data permit with DAAMS, signs one task per
hospital and holds them. Each hospital's Agent polls Submission, checks the task's signature and the code, runs the code
on its own dataset in a locked-down container, and asks its reviewers. An approved result leaves the hospital encrypted
to the aggregator and signed with the hospital's key. The aggregator polls Submission for studies ready to pool,
decrypts and checks each result, pools them and reports the pooled result. DAAMS reads it.

Network: every connection is opened by a node toward Submission and the orchestrator's Keycloak, over HTTPS. Nothing
calls into a hospital or the aggregator. Inside a hospital, the Egress app calls the Agent with each decision.

## 2. What passes between the parties

Only public values pass between parties. Private keys and secrets never leave the party that made them.

| From | To | What | Why |
|---|---|---|---|
| Orchestrator | Each hospital, aggregator | Submission's address, the Orchestrator realm's address | The nodes poll and log in there |
| Orchestrator | Each hospital | The task-signing public key (PEM) and its key ID (`task-signing:<version>`) | A hospital runs only tasks the orchestrator signed |
| Each hospital, aggregator | Orchestrator | The node's public key (JWK) and its fingerprint (`SHA256:…`) | The node logs in and signs releases with its key; the orchestrator registers it |
| Each hospital | Orchestrator | The TRE name (the NIF) and the dataset IDs it holds | Studies name hospitals and datasets; the permit must list them |
| Aggregator | Each hospital | The aggregator's crypt4gh public key | Each result leaves the hospital encrypted to it |
| The project, which publishes the runner (`runner/README.md`, "Publishing the runner") | Everyone who runs code | The runner image's full name with its digest | Each site approves the image by digest |
| Orchestrator | DAAMS | Submission's address, the token URL, the `daams` client's ID and secret (by a secure channel) | DAAMS submits studies |

Each hospital also publishes its key's fingerprint outside the orchestrator (for example in its participation
agreement): a third party trusts a hospital's key only through that fingerprint.

## 3. Order of the steps

1. Orchestrator: Keycloak realm, Vault key, bucket, Postgres, Submission (section 4). Register the TREs (4.7).
2. Aggregator: make its crypt4gh key pair and its node key; send the public halves (section 5).
3. Each hospital: make its node key; set up storage, Egress and the Agent with the values from steps 1 and 2 (section 6).
4. Orchestrator: register every node key (4.8). Each node logs in from then on.
5. DAAMS: gets its client, and a permit that names the hospitals and datasets.
6. End-to-end check (section 7).

## 4. Orchestrator

### 4.1 Components

| Component | Notes |
|---|---|
| Submission | Image built from `Submission/Submission.Api/Dockerfile`, from the release commit. Starts the database migrations itself. Set `ASPNETCORE_ENVIRONMENT=Production`. |
| Postgres | Submission's database (`ConnectionStrings:DefaultConnection`). Back it up: it holds the audit trail. |
| Keycloak | Realm `Orchestrator` (4.2). Keycloak 26. |
| Vault | Transit secrets engine with the key `task-signing` (4.3). |
| S3 store | One bucket for results, `federated-results` by default (4.4). Any S3-compatible store (RustFS, Ceph RGW). |

Nothing at the orchestrator starts containers: Submission needs no container runtime.

### 4.2 Keycloak realm `Orchestrator`

The realm's frontend URL must be its public address: it is the `iss` of every token, and Submission's
`SubmissionKeyCloakSettings:Authority` must equal it character for character. `dev/federated/keycloak/Orchestrator-realm.json`
is a complete example of the realm.

Realm roles: `orchestrator-admin`, `orchestrator-auditor`, `tre-admin`, `federated-aggregator`, `federated-submitter`.

Turn on events (login and admin events): they are the record of who logged in, and of every refused login with the
reason. Set their expiry to the audit retention, at least a year.

Clients:

| Client | Login | Service account role | Notes |
|---|---|---|---|
| `Orchestrator-API` | Client secret | none | Submission's own client. Direct access grants on, for the operators' logins. |
| `daams` | Client secret | `federated-submitter` | DAAMS's client. Service account only. Its token must carry `sub` (default client scope `basic`). |
| `tre-<NIF>`, one per hospital | Signed JWT (key), no secret | `tre-admin` | `jwks.url` = `<Submission, as Keycloak reaches it>/api/FederatedKeys/<NIF>/jwks`. Service account only. |
| `federated-aggregator` | Signed JWT (key), no secret | `federated-aggregator` | `jwks.url` = `<Submission>/api/FederatedKeys/aggregator/jwks`. Service account only. |

Every client above has an audience mapper: type "Audience", included client audience `Orchestrator-API`, added to the
access token. Without it Submission refuses the client's tokens.

Users:

| User | Role | Who |
|---|---|---|
| A named operator per person | `orchestrator-admin` | Operators: register TREs and keys, cancel, retry |
| A named auditor per person | `orchestrator-auditor` | Auditors: read every audit trail, never a result |
| `keycloak-admin` (or any name) | client role `realm-management` → `manage-realm` | Submission's account to clear Keycloak's key cache when a node key is registered, removed or expires |

### 4.3 Vault Transit

- A Transit mount (`federated-transit` by default) with an ECDSA P-256 key `task-signing`.
- A policy that allows only `update` on `<mount>/sign/task-signing` and `read` on `<mount>/keys/task-signing`.
- A login for Submission: AppRole (role ID and secret ID, bound to Submission's address if possible) or Kubernetes auth
  (Submission's service account).
- Turn on Vault's audit device: it records every signature. The dev stack turns it on (`dev/federated/vault/setup.py`);
  the single-server deployment does not, so turn it on there by hand (`vault audit enable file file_path=stdout`).
- Read the public key of each key version (`<mount>/keys/task-signing`) and send it to the hospitals with its ID
  `task-signing:<version>`. Rotating the key: keep the previous version trusted at the hospitals until the tasks it
  signed have ended (each hospital lists both key IDs and restarts its Agent; with `deploy/single-server`, see
  `RUNBOOK.md`, "Rotate the orchestrator's task-signing key").

### 4.4 S3 bucket

A dedicated account with only: on the bucket, `s3:CreateBucket`, `s3:GetBucketLocation`, `s3:ListBucket`,
`s3:GetBucketPolicy`; on its objects, `s3:PutObject` and `s3:GetObject`. No bucket policy. Submission creates the bucket
at startup if it may; otherwise create it first. Submission uses path-style requests and the region `us-east-1`. Use TLS
and server-side encryption. The store must be reachable by Submission only.

### 4.5 Submission settings

Environment variables (`__` separates sections). Every one not listed keeps its default (`docs/federated-tasks.md`,
"Code-task intake settings").

| Setting | Value |
|---|---|
| `ConnectionStrings__DefaultConnection` | Submission's Postgres |
| `SubmissionKeyCloakSettings__Authority`, `__BaseUrl` | The Orchestrator realm's public address, `https://<keycloak>/realms/Orchestrator` |
| `SubmissionKeyCloakSettings__MetadataAddress` | `<realm address>/.well-known/openid-configuration` (an internal address works if the issuer stays the public one) |
| `SubmissionKeyCloakSettings__ClientId`, `__ClientSecret` | `Orchestrator-API` and its secret |
| `KeycloakAdmin__Username`, `__Password` | The `manage-realm` account (4.2) |
| `FederatedKeys__JwksBaseUrl` | Submission's address as Keycloak reaches it (the `jwks.url` prefix of the node clients) |
| `FederatedResultsStorageSettings__Url`, `__AccessKey`, `__SecretKey`, `__Bucket` | The S3 store (4.4) |
| `TaskSigning__VaultAddress`, `__Mount`, `__KeyName` | Vault (4.3) |
| `TaskSigning__AuthMethod` | `approle` (with `RoleId`/`SecretId`, or `RoleIdPath`/`SecretIdPath` for files from a mounted secret) or `kubernetes` (with `KubernetesRole`) |
| `FederatedTaskSettings__ApprovedRunnerImages__0` | The runner's full name with its digest, as published in the project's registry (`runner/README.md`, "Publishing the runner") |
| `FederatedTaskSettings__SmallNumberMinimum` | `10`, equal to the aggregator's and to the research environment's ACRO minimum |
| `FederatedTaskSettings__ServiceId`, `__OrganizationName`, `__OrganizationUrl` | The TES service-info values for this deployment |
| `DaamsSettings__BaseUrl`, `DaamsSettings__ApiKey` | DAAMS's permit API (`…/api`) and the orchestrator's key for it. Without them every study is refused with 503 `permit_unavailable`. |

The image needs the `Europe/Lisbon` time zone data (the .NET base image has it) to apply a permit's end date.

### 4.6 What to expose, and to whom

| Address | Route | Who calls it |
|---|---|---|
| Keycloak | `POST /realms/Orchestrator/protocol/openid-connect/token` | DAAMS, every node |
| Keycloak | `GET /realms/Orchestrator/.well-known/openid-configuration`, `GET /realms/Orchestrator/protocol/openid-connect/certs` | Every node (read before each login; the aggregator also checks Orchestrator tokens with them) |
| Submission | `GET /v1/tasks`, `GET /v1/tasks/{id}`, `POST /api/FederatedTask/ReportResult`, `ReportProgress`, `ReportCleanup` | Each hospital |
| Submission | `GET /api/FederatedAggregation/GetPendingAggregations`, `POST /api/FederatedAggregation/ReportAggregation` | The aggregator |
| Submission | `/v1/tasks`, `/v1/tasks/*`, `/v1/service-info`, `GET /api/FederatedTask/GetStudyResult`, `POST /api/FederatedTask/Halt` | DAAMS |
| Submission | `/api/FederatedKeys/{owner}/jwks` | Keycloak only, internally |
| Submission | Everything else (operators' and auditors' routes, `/swagger`, `/hangfire`) | Operators and auditors, on an internal network only |

Allow the nodes' routes only from the nodes' addresses. Submission serves Swagger in every environment: block
`/swagger` at the ingress.

### 4.7 Register the hospitals (TREs)

Each hospital is a row in Submission's `Tres` table: its name (the NIF) and the Keycloak client it logs in with. Studies
name hospitals by this name, Submission knows which hospital is calling from the client, and the key registry accepts
keys only for a registered TRE.

There are two ways to register a TRE:

- Submission's TRE form creates the TRE's Keycloak client itself (`tre-agent-<name>`, with no secret) and records the
  client in Vault through `VaultSettings`.
- A deployment that doesn't use the form inserts the rows directly, with clients named `tre-<NIF>`. The single-server
  deployment does this, and its realm already has these clients.

```sql
INSERT INTO "Tres" ("Name", "AdminUsername", "About", "FormData", "LastHeartBeatReceived", "KeycloakClientId")
SELECT '<NIF>', 'tre-admin-<NIF>', '<display name>', '{}', now(), 'tre-<NIF>'
WHERE NOT EXISTS (SELECT 1 FROM "Tres" WHERE lower("Name") = '<NIF>');
```

### 4.8 Register the node keys

For each key a hospital or the aggregator sends (owner, JWK, fingerprint), as an `orchestrator-admin` user:

```
POST /api/FederatedKeys/Register
{ "owner": "<NIF or aggregator>", "jwk": "<the JWK, as a JSON string>", "fingerprint": "SHA256:…" }
```

The registry checks the fingerprint, numbers the key `<owner>:<n>` and clears Keycloak's key cache, so the node logs in
at once. The first key of an owner is `<owner>:1`, the key ID the node's settings name. Keys expire after
`KeyValidityDays` (365): from 30 days before, `GET /api/FederatedKeys/List` shows them as `expiring` and Submission logs
a warning daily. Register the replacement before, then remove the old key as `rotated`. See `docs/federated-tasks.md`,
"Node keys".

### 4.9 Checks

- `GET /v1/service-info` answers 200 from DAAMS's network.
- A `daams` token works: `GET /v1/tasks` gives 200.
- `GET /api/FederatedKeys/<owner>/jwks` lists each registered key.
- Without DAAMS's API key, a study gets 503 `permit_unavailable`; with it and a valid permit, the study is accepted.

## 5. Aggregator

### 5.1 Components

An Agent (image from `Agent/Agent.Api/Dockerfile`) with `FederatedTaskSettings__Role=Aggregator`, its own Postgres
databases, and a container runtime to run `aggregate()` in the runner image (today the Docker socket; see "Known limits").
No dataset bucket, no Egress.

### 5.2 Keys

- **crypt4gh key pair**: `crypt4gh-keygen` (in the Agent image at `/opt/crypt4gh/bin/`) with a passphrase. The private
  key and the passphrase stay with the aggregator. Send the public key to every hospital.
- **Node key**: an EC P-256 key pair; the private key in a file only the aggregator reads. Send the public JWK and its
  RFC 7638 fingerprint to the orchestrator (4.8). `deploy/single-server/node_keys.py` makes one and writes the public
  half (`NODE_KEYS_MODE=export`).

### 5.3 Settings

| Setting | Value |
|---|---|
| `FederatedTaskSettings__Role` | `Aggregator` |
| `ApiEndpoints__SubmissionApiUrl` | Submission's address |
| `SubmissionKeyCloakSettings__BaseUrl`, `__Authority`, `__MetadataAddress` | The Orchestrator realm (`https://<keycloak>/realms/Orchestrator`, and its discovery) |
| `SubmissionKeyCloakSettings__Server`, `__Protocol`, `__RequireHttpsMetadata` | The realm's host, `https`, `true` |
| `SubmissionKeyCloakSettings__ClientId`, `__Username` | `federated-aggregator` |
| `SubmissionKeyCloakSettings__ConfigInputMethod` | `Upload` |
| `SubmissionKeyCloakSettings__PrivateKeyPath`, `__KeyId` | The node key file, and `aggregator:1` |
| `TreKeyCloakSettings__Authority`, `__MetadataAddress` | The Orchestrator realm and its discovery (the aggregator's API checks Orchestrator tokens) |
| `FederatedTaskSettings__AggregatorPrivateKeyPath`, `__AggregatorKeyPassphrase` | The crypt4gh private key and its passphrase |
| `FederatedTaskSettings__ApprovedImages` | The runner's full name with its digest |
| `FederatedTaskSettings__SmallNumberMinimum` | `10` |
| `ConnectionStrings__DefaultConnection`, `__CredentialsConnection` | Its own databases, never a hospital's |
| `EncryptionSettings__Key` | 32 random bytes, Base64 |
| `JobSettings__federatedTaskSchedule` | `1`; the other jobs off (see `NO_JOBS` in `deploy/single-server/fed/compose.py`) |

### 5.4 Checks

- Its log shows polls of `GetPendingAggregations`, not login errors.
- A study whose hospitals released is pooled: `GetStudyAudit` shows `result_sha256` and each hospital's contribution.

## 6. Each hospital (TRE)

What the hospital guarantees (isolation, keys, records) is in `docs/node-contract.md`. This section is how the reference
implementation meets it.

### 6.1 Components

| Component | Notes |
|---|---|
| Agent | Image from `Agent/Agent.Api/Dockerfile`. Polls Submission, checks each task, runs the code, registers the result for review, releases it. Needs a container runtime for the runs (today the Docker socket). |
| Runner image | The published runner, pulled by digest. The researcher's code runs in it with no network, a read-only file system, no Linux capabilities and resource limits. |
| S3 store | The bucket `federated-datasets` (the extracts) and `federated-outputs` (results and review records). The Agent creates both and their policies at startup. |
| Egress API and UI | The hospital's review app. Images from `Egress/Data-Egress-API/Dockerfile` and `Egress/Data-Egress-UI/Dockerfile`. |
| Postgres | The Agent's and the Egress app's databases. |
| Identity | Two realms (or the hospital's identity provider): one for the Egress app (reviewers, `<name>-egress`), one for the Egress app's login back to the Agent (`<name>-tre`). `dev/federated/keycloak/Data-Egress-realm.json` and `tre-test-realm.json` are examples. |

### 6.2 Identity and keys

- **TRE name**: the NIF, as registered at the orchestrator (4.7). The Agent's `TreName`.
- **Node key**: an EC P-256 key pair. The private key stays in a file only the Agent reads; never in a bucket, an image,
  a repository or a message. Send the public JWK and its fingerprint to the orchestrator (4.8), and publish the
  fingerprint outside the orchestrator.
- **Trusted task-signing key**: the PEM and key ID from the orchestrator, in `TaskSigning__TrustedKeysPath` (a JSON
  file `{"task-signing:1": "-----BEGIN PUBLIC KEY-----…"}`) or `TaskSigning__TrustedKeys__0__KeyId` / `__Pem`. Only the
  hospital sets it.
- **Aggregator's public key**: the crypt4gh public key file, in `FederatedTaskSettings__AggregatorPublicKeyPath`.

### 6.3 Data

Each dataset is a folder `dataset/<dataset id>/` in `federated-datasets`, with the extract as a `.csv` and its
`schema.json` (the variables and types the code may read). The dataset ID is the Data Holder Portal's UUID, in lower
case. The hospital builds the extract with the people who opted out already removed; the extract is fixed for a study by
its hash, which every signed release names. Uploaders get the policy `dataset-upload`, which can't delete or read results
(`docs/federated-tasks.md`, "Buckets and policies").

### 6.4 Agent settings

| Setting | Value |
|---|---|
| `TreName` | The NIF |
| `ApiEndpoints__SubmissionApiUrl` | Submission's address |
| `SubmissionKeyCloakSettings__…` | As the aggregator's (5.3), with `ClientId` and `Username` `tre-<NIF>` and `KeyId` `<NIF>:1` |
| `TaskSigning__TrustedKeysPath` | The trusted task-signing key (6.2) |
| `FederatedTaskSettings__AggregatorPublicKeyPath` | The aggregator's crypt4gh public key |
| `FederatedTaskSettings__ApprovedImages` | The runner's full name with its digest |
| `FederatedTaskSettings__EgressAccount` | The Egress app's login to the Agent (`egress-app`): the only account whose decisions count |
| `FederatedTaskSettings__ScanRulesPath` | Optional: the hospital's own code-scan rules (`docs/federated-tasks.md`, "Code scan") |
| `MinioTRESettings__Url`, `__AccessKey`, `__SecretKey` | The hospital's S3 store |
| `TreKeyCloakSettings__Authority`, `__MetadataAddress`, `__ValidAudiences` | The `<name>-tre` realm (tokens from the Egress app) |
| `DataEgressKeyCloakSettings__Authority`, `__MetadataAddress` | The `<name>-egress` realm |
| `ApiEndpoints__EgressApiUrl` | The Egress API |
| `FederatedEgressSettings__BaseUrl`, `__ClientId`, `__ClientSecret` | The `<name>-egress` realm and the Agent's client there (`tre-agent`, service account with `tre-admin`, audience `Data-Egress-API`) |
| `ConnectionStrings__DefaultConnection`, `__CredentialsConnection` | The Agent's databases |
| `EncryptionSettings__Key` | 32 random bytes, Base64 |
| `JobSettings__federatedTaskSchedule` | `1`; the other jobs off |

### 6.5 Egress app

Set every Egress setting: the shipped `appsettings.json` files point elsewhere. The list is in `docs/federated-tasks.md`,
"Output approval": the Egress API's `TreKeyCloakSettings`, `TreAPISettings:Address` (the Agent),
`DataEgressKeyCloakSettings`, `EncryptionSettings:Key`; the UI's `DataEgressKeyCloakSettings`, `DataEgressAPISettings`
and `HospitalName` (shown on every page). Then store the `egress-app` login in the Egress app
(`TreCredentials/UpdateCredentials`, as a reviewer). Give reviewers the realm role `data-egress-admin` in the Egress realm.

### 6.6 Network

Outgoing HTTPS only: to Submission and to the Orchestrator realm. The Egress UI is reached by the hospital's reviewers
only, on the hospital's network. Nothing from outside the hospital calls in.

### 6.7 Checks

- The Agent's log shows the trusted key ID and its polls, not "no key to sign" or a login error.
- The Egress page opens for a reviewer, with the hospital's name.
- A test study (DAAMS permit naming this hospital and dataset) reaches the Agent, waits for review, and after approval
  shows `released` in `GetStudyAudit`, with this hospital's signature and key.

## 7. End-to-end check

With the orchestrator, the aggregator and at least two hospitals up, and a DAAMS permit naming them:

1. DAAMS (or an operator) submits a study naming the hospitals and their datasets.
2. Each hospital's reviewer approves its result in Egress.
3. The study is pooled: `GetStudy` shows the outcome `result_ready`; `GetStudyResult` returns the pooled result with the
   note `duplicates_possible`.
4. `GetStudyAudit` (as an auditor) shows every step with its actor, each hospital's signed release and key, and the
   pooled result's hash.
5. A study with code that opens a network connection is refused at every hospital's code scan, before any data is read.

`dev/federated/demo.sh` runs these steps on the dev stack (`--unattended` without pauses).

## 8. Operations

| Task | Where |
|---|---|
| Rotate a node key, or replace one before it expires | `docs/federated-tasks.md`, "Node keys" and "Key expiry" |
| Rotate the task-signing key | `deploy/single-server/RUNBOOK.md`, "Rotate the signing key" |
| Add a hospital | Sections 4.7, 4.8 and 6; `RUNBOOK.md`, "Add a hospital" |
| Give someone the audit role | `RUNBOOK.md`, "Give someone the audit role"; `docs/orchestrator-access.md` |
| Read the audit | `GetStudyAudit`; Keycloak events; Vault's audit log; each hospital's `federated-outputs/<taskId>.review.json` |
| Upgrade | Deploy Submission before or with the Agents; migrations run at Submission's start. Read the release notes for migrations that change data. |

## 9. Known limits

- **Where the aggregator runs.** Whoever runs the aggregator holds the key that decrypts every hospital's result, so
  the aggregator's operator must be an entity the hospitals trust with their results. It does not have to be the
  orchestrator's operator: who it is, is a governance decision. In the DAAMS lab pilot the aggregator runs on the
  supplier's single server, which is acceptable with synthetic data only. Before real data it moves to the operator
  chosen. The Agent starts runs with Docker only, so that means a VM with Docker that this operator controls; a
  Kubernetes Job per run would need a new code runner in the Agent.
- **Container runtime.** The reference Agent starts runs through the Docker socket, which is root on its host.
  Hospitals that run OpenShift will need a run starter for their platform (a version of the SPE operator). That is
  future work.
- **Values outside ACRO tables** that `aggregate()` returns are checked by people (the hospitals' reviewers and the
  HDAB reviewer), not automatically.
- **Successive submissions** of the same study can be compared to isolate a few people; only differential privacy
  prevents it.
- **Audit entries** can be changed by someone with write access to Submission's database; the hospitals' release
  signatures and Vault's audit log can't.
