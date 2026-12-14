# Single-server deployment: runbook

## Choosing a mode

`ORCHESTRATOR` in `/opt/federated/site.env` sets where the orchestrator runs. Both modes use the same scripts; render
only differs.

| Mode | This server runs | Public ports | Use it when |
|---|---|---|---|
| `local` (default) | The orchestrator (Submission, its Keycloak realm, Vault, its bucket, Postgres) and the hospitals and aggregator | 80, 443 | Everything is ours: a trial or a demo on one server |
| `external` | Only the hospitals and the aggregator, which call an orchestrator elsewhere (SPMS's) | none | SPMS runs the orchestrator |

Everything below describes `local` unless it says otherwise. For `external`, read "External orchestrator" first; the
sections it names apply to both modes.

## Local mode

This deployment runs the orchestrator and the hospitals on one server, for integration tests with DAAMS's lab. The
orchestrator is Submission, the aggregator, Keycloak, Vault, its RustFS and its Postgres. Each hospital has an Agent, a
RustFS, a Postgres, and an Egress API and page. Caddy is the only container with published ports.

From the internet, only two hostnames answer:

- `orchestrator.…` answers the routes DAAMS uses: `/v1/tasks`, `/v1/service-info`, `GetStudyResult` and `Halt`.
- `auth.…` answers the Orchestrator realm's token, keys and discovery.

Everything else (Keycloak's admin console, the hospital realms, the review pages, Submission's admin routes) is on the
tailnet only, at `https://<tailnet-host>:<port>`:

| Port | What |
|---|---|
| 8440 | Keycloak: every realm and the admin console |
| 8450 | Submission: the full API |
| 8440 + *i* | The Egress page of hospital *i* (1-based order in `hospitals.txt`) |
| 8450 + *i* | The Egress API of hospital *i* |

The files on the server:

| Path | What |
|---|---|
| `/opt/federated/src/federated-spe-tre-agent` | A copy of this repo (with `.git`), at the deployed commit |
| `/opt/federated/site.env` | Hostnames, Tailscale name and IP, DAAMS's URL (no secrets) |
| `/opt/federated/secrets/secrets.env` | Every secret (mode 600) |
| `/opt/federated/run/` | The files that `render.py` writes: `compose.json`, `Caddyfile`, `realms/`, `vault/` |
| `/opt/federated/caddy/` | Caddy's certificates |
| `/opt/federated/DEPLOYED_COMMIT` | The commit that `install.sh` deployed |

In the commands below, `fed.sh` is `/opt/federated/src/federated-spe-tre-agent/deploy/single-server/fed.sh`. It is
`docker compose` for this deployment.

## Install from a clean server

1. Install Docker (with the Compose plugin), git, python3, rsync and Tailscale. Connect the server to the tailnet.
2. In the Hetzner firewall, open 80 and 443. Open 22 only from your address, and only for the setup.
3. Copy the code to the server (next section).
4. Copy `deploy/single-server/site.env.example` to `/opt/federated/site.env` and fill it in. Get `TAILNET_HOST` from
   `tailscale status --self` and `TAILSCALE_IP` from `tailscale ip -4`.
   If the runner is published in Harbor, set `RUNNER_IMAGE` to its name with its digest. If it is empty, the server
   builds the runner from the submodule, which takes about 30 minutes.
5. Run `deploy/single-server/install.sh`. The first run prints every new secret once. Store them in 1Password.
6. In `/opt/federated/secrets/secrets.env`, fill in the values that others give:
   - `DAAMS_API_KEY`: the key DAAMS sends.
   - `HARBOR_ROBOT_NAME` and `HARBOR_ROBOT_SECRET`: the pull-only robot account from SRE (only with `RUNNER_IMAGE`).

   Then run `install.sh` again.
7. Initialise Vault (see "First start and Vault").
8. Do the checks in "Check the deployment".

`install.sh` also makes the keys (see "Node keys"): each node's login key, and the aggregator's crypt4gh key pair.
Nothing about them is printed but each node's key name and fingerprint.

## Copy the code to the server

The server has no access to GitHub. The code is copied to it from a checkout on your machine, with `.git`, so that
`git log` and the deployed commit work on the server.

1. In your checkout, check out the commit to deploy. Run `git status` and make sure that there are no local changes.
2. If the server builds the runner (`RUNNER_IMAGE` is empty), run `git submodule update --init` too.
3. Copy the checkout. The `--delete` option removes files that are gone from the commit. The options do not keep your
   machine's file owner, so the files belong to root on the server (git refuses a repo owned by another user). Only
   the .NET build output (`<folder>/<project>/bin` and `obj`) is left out; `runner/bin` is needed:

   ```sh
   rsync -rlptz --delete --exclude .worktrees --exclude .superpowers --exclude '/*/*/bin/' --exclude '/*/*/obj/' \
     ./ root@<server>:/opt/federated/src/federated-spe-tre-agent/
   ```

## First start and Vault

`install.sh` starts Vault sealed and uninitialised. Until task signing is set up, Submission refuses every study with
`signing_unavailable`.

1. Run `deploy/single-server/init-vault.sh`. It shows three unseal keys and a root token, once.
2. Store all four in 1Password. They are never written on the server.
3. Give two of the unseal keys when it asks. Then give the root token (it starts with `hvs.`).
   If the signing step fails, fix the cause and run `deploy/single-server/setup-signing.sh`: it asks for the root token
   again. `init-vault.sh` itself runs only once.
4. Make sure that `fed.sh logs agent-hospital-a` shows the trusted key `task-signing:1`.

## Node keys

Each hospital's Agent and the aggregator log in to Keycloak with their own key, never a client secret, and each Agent
signs its releases with the same key. Two one-shot services make the keys at every `install.sh`, and change nothing once
they exist:

- `node-keys` makes a P-256 key per node, in the node's own volume (`node-key-<hospital>`, `node-key-aggregator`), and
  registers each public key in Submission's key registry as the operator `orchestrator-admin`. Its log shows each
  node's key name (`<owner>:1`) and fingerprint. Keycloak reads the registry as each node's JWKS.
- `aggregator-keys` makes the aggregator's crypt4gh key pair. The private key (`aggregator-key`) is mounted only into
  the aggregator and protected by `AGGREGATOR_C4GH_PASSPHRASE`. Each hospital's Agent reads the public key
  (`aggregator-public`) and encrypts every result to it before release.

The Agents and the aggregator start only after both have finished. If `node-keys` fails with "the registry's keys don't
match the key in its volume", a node's volume and the registry disagree (for example, a volume was deleted but not the
database). Start from empty volumes (see "Upgrade from a deployment with the DARE names"), or remove the node's old key
in the registry and register the new one (`docs/federated-tasks.md`, "Node keys").

Never delete `aggregator-key` on its own: results released to the old key can't be read, and their studies fail with
`result_unreadable`.

## Restart after a reboot

Vault starts sealed after every reboot or restart.

1. Run `deploy/single-server/unseal.sh` and give two unseal keys. The output must show `Sealed false`.
2. Run `fed.sh ps`. Every service except the seeds must be `Up`. Caddy must be `Up` too.
3. If Caddy is not up, Tailscale was probably not up when Docker started it. Run `fed.sh up -d caddy`.

## Update to a new commit

1. Copy the code to the server at the new commit (see "Copy the code to the server").
2. On the server, run `install.sh`. It builds what changed and keeps volumes, secrets and Vault as they are.

## Upgrade from a deployment with the DARE names

A deployment installed before ANZE-6296 has the realm `Dare-Control`, the `dare-*` roles, client secrets instead of
node keys, and the databases `DARE-*`. Keycloak imports a realm only when it doesn't exist, so an update keeps those and
every call then gets 403. The trial server holds no data to keep, so start it again from empty volumes. Vault, its
signing set-up and Caddy's certificates stay.

1. Copy the code to the server at the new commit (see "Copy the code to the server").
2. Stop the deployment and remove the data volumes. Keep `federated_vault-data`, `federated_signing-orchestrator` and
   `federated_signing-public`:

   ```sh
   fed.sh down
   docker volume ls -q | grep '^federated_\(pg\|rustfs\)-' | xargs docker volume rm
   ```

3. Run `install.sh`. It adds the new secrets (`ORCHESTRATOR_API_SECRET`, `ORCHESTRATOR_ADMIN_PASSWORD`,
   `KEYCLOAK_REALM_ADMIN_PASSWORD`, `AGGREGATOR_C4GH_PASSPHRASE` and `TRE_API_<HOSPITAL>_SECRET`) and prints them once:
   store them in 1Password. The old `DARE_*`, `TRE_<HOSPITAL>_SECRET` and `FEDERATED_AGGREGATOR_SECRET` lines are no
   longer used; you can delete them from `secrets.env`. `DAAMS_CLIENT_SECRET` stays.
4. Run `unseal.sh` (Vault restarted sealed).
5. Do the checks in "Check the deployment".
6. Tell DAAMS that the token URL is now `https://auth.spe-lab.promptlyhealth.ai/realms/Orchestrator/protocol/openid-connect/token`.
   The client (`daams`) and its secret stay the same.

## Add a hospital

1. Add a line to `deploy/single-server/hospitals.txt`: `<name> <dataset_id> <seed_folder>`.
2. Run `install.sh`. It adds the new hospital's secrets and prints them once: store them in 1Password.

Keycloak imports a realm only when the realm does not exist. So the new hospital's realms are added, and the existing
realms do not change. But Orchestrator already exists, so the new hospital's client `tre-<name>` is not imported:

3. In Keycloak's admin console (tailnet, port 8440), import the client `tre-<name>` from
   `/opt/federated/run/realms/Orchestrator-realm.json` into realm Orchestrator (Clients > Import client). It logs in
   with the hospital's key (its JWKS URL is in the file). Then give its service account the realm role `tre-admin`.
4. Run `fed.sh up -d node-keys`, to register the new hospital's key, then `fed.sh restart agent-<name>`.

## Give someone the audit role

The role `orchestrator-auditor` reads every study's audit trail and views, never a result file, and changes nothing
(`docs/orchestrator-access.md`).

A new deployment gets the role, and Keycloak's login and admin events, from the dev realm. A deployment whose
Orchestrator realm existed before them does not, because Keycloak imports a realm only once. Add them once, by hand:

1. In Keycloak's admin console (tailnet, port 8440), realm Orchestrator: Realm roles > Create role, name
   `orchestrator-auditor`.
2. Realm settings > Events: under User events settings, turn on Save events; under Admin events settings, turn on Save
   events and Include representation. Set the expiration to at least `AuditRetentionDays` (one year).
3. For each auditor: Users > Add user (a named person, never shared), set a password, then Role mapping > Assign role
   `orchestrator-auditor`. Give them no other role.

To remove someone's access, delete the user or remove the role (the change shows in the admin events).

## Rotate the signing key

1. Get the root token from 1Password. Then rotate the key:

   ```sh
   fed.sh exec vault sh -c 'VAULT_TOKEN=$(cat) vault write -address=http://127.0.0.1:8200 -f federated-transit/keys/task-signing/rotate'
   ```

   Give the token on standard input, then press Ctrl-D.
2. Run `deploy/single-server/setup-signing.sh` and give the root token. It writes the public keys of every key version
   for the Agents, so studies signed before the rotation still verify, and restarts Submission and the Agents.

## Narrow 443 to SPMS's range

When SPMS gives their outbound IP range, change the firewall rule for 443 from "any" to that range. Run hcloud with
the token in the environment, never on the command line:

```sh
export HCLOUD_TOKEN="$(cat ~/.hcloud-trusted-token)"
hc() { docker run --rm -e HCLOUD_TOKEN hetznercloud/cli:v1.71.0 "$@"; }
hc firewall describe fed-trial-1
hc firewall delete-rule fed-trial-1 --direction in --protocol tcp --port 443 --source-ips 0.0.0.0/0 --source-ips ::/0
hc firewall add-rule fed-trial-1 --direction in --protocol tcp --port 443 --source-ips <SPMS range>
```

Keep port 80 open: Let's Encrypt renews the certificates through it. When the setup is done, remove the rule for 22 in
the same way. After that, use Tailscale SSH.

## Check the deployment

1. From a machine outside the tailnet, run `deploy/single-server/check-public.sh 46.224.121.88 <tailnet-host>`. Set
   `ALLOW_SSH=1` while the port-22 rule exists. Every line must say `ok`.
2. From a machine on the tailnet, open `https://<tailnet-host>:8441`. Log in as `reviewer-hospital-a`.
3. Run `fed.sh ps -a`. `node-keys`, `aggregator-keys`, `seed-tres` and the seeds must have exited 0. `fed.sh logs
   node-keys` must list each hospital and the aggregator with `<owner>:1`. Every Agent's log must show the trusted key
   `task-signing:1` and its polls; none may log "no key to sign" or a missing aggregator key.
4. Until DAAMS gives its API key and a permit of its lab, every study is refused with 503 `permit_unavailable`: the
   orchestrator can't check the permit, and runs nothing without it. That is the expected answer until then. Check it
   with DAAMS's client from outside the tailnet: get a token as `daams`, then `POST https://<orchestrator>/v1/tasks`
   with any study must give `permit_unavailable`, not 401 or 403.
5. With a permit: copy `deploy/single-server/demo.env.example` outside the repo and fill it in (the operator is
   `orchestrator-admin`, with `ORCHESTRATOR_ADMIN_PASSWORD`). Run `FEDERATED_ENV=<file> dev/federated/demo.sh
   --unattended`. The main path must pool hospitals A and B (2,399 people, admitted 2.9 times as often at HbA1c 9% or
   more, amputations withheld) and record hospital C's rejection. R1 must be refused at every hospital.
6. Do the reboot check. Submit a study, reboot, run `unseal.sh`, and submit a second study. Both must release, and the
   Agents' logs must show the same `task-signing` version for both.

## What to send DAAMS

Send these privately (1Password share, not email or chat):

- The orchestrator: `https://orchestrator.spe-lab.promptlyhealth.ai`. The TES API is `/v1/tasks`.
- The token endpoint: `https://auth.spe-lab.promptlyhealth.ai/realms/Orchestrator/protocol/openid-connect/token`
  (client credentials).
- The client: `daams`, and its secret `DAAMS_CLIENT_SECRET`.
- The hospital names and dataset ids from `hospitals.txt`.

## External orchestrator

With `ORCHESTRATOR=external` the orchestrator runs at SPMS: Submission, its Keycloak (realm `Orchestrator`), Vault Transit
for task signing, Postgres and its results bucket. This server runs the hospitals (Agent, Egress, RustFS, Postgres, their
Keycloak realms) and the aggregator. It only calls out, to two https addresses: nothing on the internet needs to reach it.

### What SPMS opens and sets up

Ask SPMS's SRE for:

- **Network:** incoming https from this server's address (and its IPv6 address, if their hostnames have AAAA records) to
  two hostnames, nothing else, and nothing toward us.
  - Keycloak: only `POST /realms/Orchestrator/protocol/openid-connect/token`, and the realm's discovery
    (`/.well-known/openid-configuration`) and keys (`/protocol/openid-connect/certs`). Every node reads the discovery
    document and the keys before it asks for a token, and the aggregator also checks Orchestrator tokens with them.
  - Submission: `GET /v1/tasks` and `GET /v1/tasks/{id}`, `POST /api/FederatedTask/ReportResult`, `ReportProgress` and
    `ReportCleanup` (the hospitals), and `GET /api/FederatedAggregation/GetPendingAggregations` and `POST
    /api/FederatedAggregation/ReportAggregation` (the aggregator).
- **The two addresses:** Submission's (`ORCHESTRATOR_URL`) and the Orchestrator realm's (`AUTH_URL`,
  `https://<host>/realms/Orchestrator`). The realm's frontend hostname must be the one in `AUTH_URL`: it is the issuer
  the nodes' tokens carry, and the Authority Submission checks. If their certificates are not from a public authority,
  their CA: the Agents trust only public ones today.
- **The task-signing public key** (PEM) and its key ID (`task-signing:<version>`): `TASK_SIGNING_KEY_FILE` and
  `TASK_SIGNING_KEY_ID`.
- **The hospitals:** one TRE per line of the hospital list, named by NIF, each with a client `tre-<NIF>`, and the client
  `federated-aggregator`, all with Signed JWT login (`jwks.url` = Submission's internal
  `/api/FederatedKeys/<owner>/jwks`).
- **Submission's settings:** `FederatedTaskSettings:ApprovedRunnerImages` = this server's `RUNNER_IMAGE` (with its
  digest), `SmallNumberMinimum` = 10, `DaamsSettings:BaseUrl` and DAAMS's API key; the pod must reach Lake Admin and trust
  its CA.
- **Registering our node keys** (below), as SPMS's operator.

DAAMS talks to SPMS's orchestrator directly, inside SPMS: SRE sends DAAMS Submission's address, the token URL and the
`daams` client's secret, and checks once that a `daams` token works on `GET /v1/tasks`.

### Install

1. Install the server as in "Install from a clean server", steps 1 and 3, but open no port but 22 (from your address,
   for the setup).
2. Write `/opt/federated/site.env` with `ORCHESTRATOR=external`, `ORCHESTRATOR_URL`, `AUTH_URL`,
   `TASK_SIGNING_KEY_ID`, the PEM at `TASK_SIGNING_KEY_FILE`, and `RUNNER_IMAGE` (required here: the orchestrator approves
   the same name and digest). For the DAAMS lab set `HOSPITALS_FILE=hospitals.lab.txt`
   (the hospitals by NIF, with the Data Holder Portal's dataset UUIDs). The `local`-only keys are not needed.
3. Run `install.sh`. It generates only this server's secrets: no Submission, Vault or DAAMS ones. Store the printed
   ones in 1Password. It then stops and asks for the image registry's pull-only robot account: fill in
   `HARBOR_ROBOT_NAME` and `HARBOR_ROBOT_SECRET` in `/opt/federated/secrets/secrets.env` and run `install.sh` again.
   There is no Vault to initialise.
4. Send `/opt/federated/run/node-keys/node-keys.json` to SPMS's operator. It holds each node's public key and
   fingerprint only (`owner`, `kid`, `jwk`, `fingerprint`): the private keys never leave their volumes. The operator
   registers each with `POST /api/FederatedKeys/Register` (owner, jwk, fingerprint) after the TREs exist. Each must
   become `<owner>:1`, the key ID the nodes' settings name; if a different number comes back, tell us before going on.
   Until then the nodes can't log in, and their logs say so.

### Check

1. From a machine outside the tailnet: `MODE=external deploy/single-server/check-public.sh <public-ip> <tailnet-host>`
   (`ALLOW_SSH=1` while the port-22 rule exists). No port may be open.
2. `fed.sh ps -a`: `node-keys`, `aggregator-keys` and the seeds exited 0. Every Agent's log shows the trusted key
   `TASK_SIGNING_KEY_ID` and its polls; the aggregator's shows its polls.
3. A study submitted at SPMS for the hospitals in the list reaches each hospital, runs on its own dataset and is
   pooled. Until DAAMS's API key is set at SPMS, studies get 503 `permit_unavailable`.

### Rotate the orchestrator's task-signing key

The orchestrator's operator sends the new version's public key and ID. Keep the old version trusted until every task it
signed has ended: list both, in the same order, comma-separated, for example
`TASK_SIGNING_KEY_ID=task-signing:1,task-signing:2` and
`TASK_SIGNING_KEY_FILE=/opt/federated/task-signing-1.pem,/opt/federated/task-signing-2.pem`. Run `install.sh`, then
restart the Agents, which read the trusted keys only when they start:
`fed.sh restart $(fed.sh config --services | grep '^agent-')`. Each Agent's log lists the key IDs it trusts. Remove the
old version the same way once its tasks have ended.

### Known limit: the aggregator runs here

In this mode the aggregator, which decrypts each hospital's result to pool them, runs on this server, so whoever
operates this server could read the hospitals' results. That is acceptable with synthetic data. Before real data the
aggregator moves to an operator that the hospitals trust with their results. That operator does not have to be the one
that runs the orchestrator. It can run the aggregator on Kubernetes, as one Job per run behind the Agent's code runner
(not built yet), or on a VM with Docker.

## Limits

- **One Docker daemon.** Every Agent starts its runs through the same daemon. The `fed.owner` label keeps each Agent's
  runs apart. A hospital's own server would have its own daemon.
- **One Keycloak server.** Each hospital has its own realms, but the server and its admin are shared.
- **`KeycloakDemoMode=true`.** In this code it only lets the services call Keycloak over HTTP on the internal Docker
  network (`http://keycloak:8080`). It adds no demo users or data. `DemoMode` is `false`.
- **Backups.** Postgres, RustFS and Vault data are Docker volumes on the server's disk. Nothing else is backed up.
  The unseal keys and the root token are in 1Password.
