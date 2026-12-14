# Access to the orchestrator

The orchestrator is the coordinating SPE of the federated SPE. It holds every study's code, each hospital's released
result, every pooled result and the audit trail. The specification puts it under the same access rules as an SPE.

This document states who may access the orchestrator, what each role can do, which logs record access, and how the
orchestrator is audited. The orchestrator's operator (the operator below) runs the orchestrator; in this deployment
that is the research environment's IT. The supplier has no access to it. The document is written as requirements on
the operator's deployment; section 6 ends with the points each deployment decides.

The aggregator, which runs the researcher's `aggregate()`, is run by the aggregator's operator. That must be an entity
the hospitals trust with their results, because whoever holds the aggregator's key can read every hospital's result. It
does not have to be the orchestrator's operator. In the pilot the aggregator
runs on the supplier's server, with synthetic data only (`docs/deployment-guide.md`, "Known limits").

## 1. Who

- **The operator's staff only**, each named. No shared accounts.
- **Never a researcher.** A researcher reaches a study only through DAAMS. DAAMS gets the study's status and figures (its
  TES view, with each hospital's n) and the pooled result, never a hospital's result or the audit trail, and has no access to the orchestrator itself.
- **Never the supplier.** The supplier has no account, credential or network path to the orchestrator, its data or
  its logs.
- **Never a hospital's staff.** Each hospital's Agent reaches the orchestrator only through its own service account
  (below), for its own parts.

## 2. Roles and what they allow

### Application roles (Keycloak realm `Orchestrator`)

| Role | Held by | Can | Can't |
|---|---|---|---|
| `orchestrator-admin` | Named operators | Submit, cancel and halt studies, retry an aggregation, read every study, its trail and every pooled result, download a hospital's result file (encrypted to the aggregator's key, so only the aggregator can read it), manage TREs and users, register and remove the hospitals' and the aggregator's public keys | Change a hospital's phase or report for it; sign a release as a hospital (it holds no hospital's private key) |
| `orchestrator-auditor` | Named auditors, not operators | Read every study's audit trail (`GetStudyAudit`, with each release's signature and key), the key registry with its history (`FederatedKeys/List`), and views (`GetStudy`, `GetStudyVersion`, `GetTask`, TES `GET /v1/tasks`); the views include the researcher's code and where each result is stored (bucket and key), and each hospital's result only as the SHA-256 of its encrypted file | Read a result file (`GetStudyResult`, `GetTaskResult`), submit, cancel, halt, retry, manage TREs or users. A token that is also a submitter still acts only on its own studies |
| `federated-submitter` | DAAMS's client (a service account) | Submit studies through TES, follow, cancel and halt its own studies, read their pooled results | See another submitter's studies, read a hospital's result |
| `federated-aggregator` | The aggregator (a service account) | Fetch the versions ready to pool with the released results, report the pooled result | Anything else |
| `tre-admin` | Each hospital's Agent (one service account per hospital) | Fetch its own parts, report their progress, result and clean-up | See another hospital's parts, read a study |

The study's audit trail (`docs/federated-tasks.md`, "Audit trail") records, with their actor: submission, cancels and
halts, each hospital's phases and clean-up, the orchestrator's decisions, the pooling and each read of a result file
(before it is served). It does not record reads of the trail or of the views (`GetStudyAudit`, `GetStudy`,
`GetStudyVersion`, `GetTask`, TES `GET`), nor TRE and user management: for those, only Keycloak's events show who
logged in.

### Infrastructure access

These give more than any application role. Hold each only for the operators who run that part, and log it.

| Access | What it allows beyond the application | What must log it |
|---|---|---|
| The host or cluster running Submission (and the aggregator, where the same operator runs it) | Everything below; read or change any data; run code as the aggregator | Host or cluster access logs (logins, `exec`, configuration changes) |
| Postgres (`Orchestrator` database) | Change any row: phases, stored hashes, the audit trail itself | Postgres connection and statement logs for anyone but Submission's own account |
| The result bucket (`federated-results`) | Read every pooled result (each hospital's is encrypted to the aggregator's key); replace a file (the next read then fails its hash check) | The bucket's access log |
| The Keycloak admin console | Grant any role, create clients and secrets, change a hospital's client to accept another key, so any access above; it can't make a release that verifies against the hospital's published fingerprint | Keycloak admin events (on in the shipped realm definition: `adminEventsEnabled`, `adminEventsDetailsEnabled`) |
| Vault (the task-signing key) | Sign a task that every hospital's Agent accepts | Vault's audit device |
| The aggregator's private key and passphrase | Decrypt every hospital's result | Hold it with the aggregator only, as a secret; the host or cluster access logs |

Each hospital signs its releases with its own key (`docs/federated-tasks.md`, "Node keys"):

- An operator with bucket access, or who changes a stored result's columns, can't get past the hospital's
  signature: Submission and the aggregator check it.
- An operator with Postgres access can still replace a hospital's key in the registry with their own and sign again,
  and the in-system checks then pass, with no audit entry. Only the check against the fingerprint the hospital
  published outside the orchestrator (its participation agreement) catches this. Audits must do that check
  (section 5).
- An operator who registers a key of their own for a hospital can sign as that hospital inside the orchestrator. The
  registration is an audit entry with the operator, and its fingerprint is not the one the hospital published.

Known limits:

- Any `orchestrator-admin` can read every study's pooled result. Keep the role to the few operators who need it, and give
  auditors `orchestrator-auditor` instead.

## 3. Granting and removing access

Through the operator's own identity and access process:

- Each role and each infrastructure access is granted to a named person, on request, by someone other than that person.
- No shared accounts. Service accounts are never used by a person. Each hospital and the aggregator log in with their own
  key (Signed JWT): Keycloak holds no secret for them, only the address of their public keys in Submission's key
  registry. DAAMS's client has its own secret.
- Access is removed when the person leaves the role, the same day.
- Who holds each role and each access is reviewed periodically, by someone who does not operate the orchestrator.
- A hospital's service account is created when the hospital joins and disabled when it leaves. An operator registers
  the hospital's public key when it joins, with the fingerprint the hospital gave, and removes it as `rotated` when the
  hospital changes its key, or as `compromised`, the same day, if the private key may have been copied. Each key expires
  after a year (`expires_at`); the orchestrator flags it 30 days before, and removes it as `expired` on the day. Keys are
  removed, never deleted.

## 4. Logs

| Log | Records | Where |
|---|---|---|
| The audit trail | Every study's events with their actor: submission, each hospital's phases and clean-up, the orchestrator's decisions, the pooling, each read of a result, cancels and halts | `GetStudyAudit`; `AuditLogs` and the phase changes in Postgres |
| Keycloak events | Logins, failed logins with the reason, and each token issued, including the nodes' key logins (events), and every change to roles, users and clients (admin events). Not each API call a token is used for | Keycloak, realm `Orchestrator`: Events in the admin console, or `GET /admin/realms/Orchestrator/events` |
| Vault's audit device | Every request to Vault, including each signature | Vault |
| Postgres | Connections and statements by anyone but Submission | Postgres logs |
| The result bucket | Every read and write | The bucket's access log |
| Host or cluster | Logins, `exec` into containers, configuration changes | The platform |

Requirements:

- Each log is kept at least as long as `FederatedTaskSettings:AuditRetentionDays` (one year by default, never less).
  Keycloak's own event expiry is set to match.
- Nothing deletes audit entries or phase changes (`docs/federated-tasks.md`, "Audit trail").
- The logs are reviewed by someone who does not operate the orchestrator, periodically and on any incident.
- Operators can't change or delete the logs they appear in. Ship them to storage the operators can't write.

## 5. How to audit the orchestrator

As `orchestrator-auditor`:

1. List the studies: `GET /v1/tasks?view=BASIC` (every version, in any state, newest first; 256 per page, follow
   `next_page_token`; filter by `tag_key=fed.study_id` or `fed.permit_id`). The default view, `MINIMAL`, has only each
   version's id and state.
2. For each, read the trail: `GET /api/FederatedTask/GetStudyAudit?id=<versionId>`. It shows, in time order and with
   their actor: who submitted it, each hospital's phases (with a rejection's reason), the orchestrator's decisions, the
   pooling, each hospital's clean-up, and every read of a result.
3. Where a hospital's records are needed, ask that hospital's custodian (the auditor has no access to a hospital): the
   released result's `released-key` in its TRE bucket must end in the hospital's `result_ciphertext_sha256` from the
   trail (`<sha256>.c4gh`), and
   its review and clean-up records must match the trail's phases and `cleanup`.
4. Read the key registry: `GET /api/FederatedKeys/List`. Each key's fingerprint must be the one its hospital published
   (its participation agreement), and each registration and removal names its operator. A key removed as
   `compromised` marks the results it signed before then for review. A key removed as `expired` was removed by the
   orchestrator on its `expires_at`.
5. Read the logs in section 4 for the same period: who logged in, who changed roles or clients, who used the database,
   the bucket or Vault outside Submission.
6. Check the access review (section 3): every holder of each role and access is named and still needs it.

## 6. Deployment requirements

- Reachable over the network only by DAAMS, the hospitals' Agents, the aggregator and the operators.
- Every secret (client secrets, database and bucket credentials, Vault's login) in the deployment's secret store (a
  Kubernetes Secret, Vault, or on the single server `secrets.env` with mode 600), never in the repository or images.
  The task-signing key never leaves Vault.
- The hospitals' and the aggregator's Keycloak clients use Signed JWT with the JWKS address in Submission's key registry
  (`/api/FederatedKeys/<owner>/jwks`), reachable by Keycloak only, not on the public allow-list. Submission's
  `KeycloakAdmin` account, which creates the client of a TRE registered through Submission's TRE form
  (`docs/deployment-guide.md`, section 4.7), also needs realm-management `manage-realm`, to clear
  Keycloak's key cache when a key is registered or removed.
- Backups of Postgres and the result bucket kept at least as long as the retention minimum, with the same access rules
  as the live data.
- The aggregator runs the researcher's `aggregate()` locked down, like a hospital's run (no network, limits). The
  reference Agent starts that run with Docker. On OpenShift it needs a run starter for that platform (a version of the
  SPE operator), which is future work (`docs/deployment-guide.md`, "Known limits").

### Decided by each deployment

- Where the orchestrator runs. In this deployment: the research environment's Data Lake infrastructure (OpenShift) and
  its Vault, which task signing uses.
- Who holds `orchestrator-admin` and `orchestrator-auditor`, and who grants them.
- Who reviews the logs.
- Where the logs are shipped so that operators can't change them, and Keycloak's event retention there.
- How often access and logs are reviewed.

## Related

- `docs/federated-tasks.md`: "Audit trail", "Security", "Orchestrator setup".
- `docs/node-contract.md`: what a hospital's node must do. This document is the orchestrator's side.
