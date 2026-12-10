# Single-server deployment: runbook

This deployment runs the orchestrator and the hospitals on one server, for integration tests with DAAMS's lab. The
orchestrator is Submission, the aggregator, Keycloak, Vault, its RustFS and its Postgres. Each hospital has an Agent, a
RustFS, a Postgres, and an Egress API and page. Caddy is the only container with published ports.

From the internet, only two hostnames answer:

- `orchestrator.…` answers the routes DAAMS uses: `/v1/tasks`, `/v1/service-info`, `GetStudyResult` and `Halt`.
- `auth.…` answers Dare-Control's token, keys and discovery.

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

## Restart after a reboot

Vault starts sealed after every reboot or restart.

1. Run `deploy/single-server/unseal.sh` and give two unseal keys. The output must show `Sealed false`.
2. Run `fed.sh ps`. Every service except the seeds must be `Up`. Caddy must be `Up` too.
3. If Caddy is not up, Tailscale was probably not up when Docker started it. Run `fed.sh up -d caddy`.

## Update to a new commit

1. Copy the code to the server at the new commit (see "Copy the code to the server").
2. On the server, run `install.sh`. It builds what changed and keeps volumes, secrets and Vault as they are.

## Add a hospital

1. Add a line to `deploy/single-server/hospitals.txt`: `<name> <dataset_id> <seed_folder>`.
2. Run `install.sh`. It adds the new hospital's secrets and prints them once: store them in 1Password.

Keycloak imports a realm only when the realm does not exist. So the new hospital's realms are added, and the existing
realms do not change. But Dare-Control already exists, so the new hospital's client `tre-<name>` is not imported:

3. In Keycloak's admin console (tailnet, port 8440), import the client `tre-<name>` from
   `/opt/federated/run/realms/Dare-Control-realm.json` into realm Dare-Control (Clients > Import client). Then give its
   service account the realm role `dare-tre-admin`.
4. Run `fed.sh restart submission-api agent-<name>`.

## Give someone the audit role

The role `dare-control-auditor` reads every study's audit trail and views, never a result file, and changes nothing
(`docs/orchestrator-access.md`). It needs a Submission with ANZE-6227: update to a commit that has it first.

A new deployment gets the role, and Keycloak's login and admin events, from the dev realm. A deployment whose
Dare-Control realm already exists does not, because Keycloak imports a realm only once. Add them once, by hand:

1. In Keycloak's admin console (tailnet, port 8440), realm Dare-Control: Realm roles > Create role, name
   `dare-control-auditor`.
2. Realm settings > Events: under User events settings, turn on Save events; under Admin events settings, turn on Save
   events and Include representation. Set the expiration to at least `AuditRetentionDays` (one year).
3. For each auditor: Users > Add user (a named person, never shared), set a password, then Role mapping > Assign role
   `dare-control-auditor`. Give them no other role.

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
3. To run the demo, make an admin user for it:
   1. In the admin console (port 8440, realm Dare-Control), add a user.
   2. Give it a password and the realm role `dare-control-admin`.
4. Copy `deploy/single-server/demo.env.example` outside the repo and fill it in. It needs a permit from DAAMS's lab.
5. Run `FEDERATED_ENV=<file> dev/federated/demo.sh --unattended`. The main path must pool hospitals A and B to n 229,
   mean age 64.5. R1 must be refused at every hospital.
6. Do the reboot check. Submit a study, reboot, run `unseal.sh`, and submit a second study. Both must release, and the
   Agents' logs must show the same `task-signing` version for both.

## What to send DAAMS

Send these privately (1Password share, not email or chat):

- The orchestrator: `https://orchestrator.spe-lab.promptlyhealth.ai`. The TES API is `/v1/tasks`.
- The token endpoint: `https://auth.spe-lab.promptlyhealth.ai/realms/Dare-Control/protocol/openid-connect/token`
  (client credentials).
- The client: `daams`, and its secret `DAAMS_CLIENT_SECRET`.
- The hospital names and dataset ids from `hospitals.txt`.

## Limits

- **One Docker daemon.** Every Agent starts its runs through the same daemon. The `fed.owner` label keeps each Agent's
  runs apart. A hospital's own server would have its own daemon.
- **One Keycloak server.** Each hospital has its own realms, but the server and its admin are shared.
- **`KeycloakDemoMode=true`.** In this code it only lets the services call Keycloak over HTTP on the internal Docker
  network (`http://keycloak:8080`). It adds no demo users or data. `DemoMode` is `false`.
- **Backups.** Postgres, RustFS and Vault data are Docker volumes on the server's disk. Nothing else is backed up.
  The unseal keys and the root token are in 1Password.
