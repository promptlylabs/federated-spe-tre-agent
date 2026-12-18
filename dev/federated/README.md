# Local federated task stack

A Docker Compose stack for trying the federated task flow on your machine:
queue a task in Submission.Api → the Agent polls it → runs the researcher's Python code on the CSV from the TRE's RustFS, in a container → saves the result as a JSON file in the TRE (`federated-outputs`) → registers it with the Data Egress app and waits → a reviewer approves or rejects it → on approval the Agent uploads it to the orchestrator's RustFS (`federated-results`).
See [docs/federated-tasks.md](../../docs/federated-tasks.md) for the flow itself.

For local development only. All passwords below are throwaway dev values.

## Start and stop

Clone with the submodule (the research environment's image repo, which the runner's base is built from): `git clone --recurse-submodules`, or in an existing checkout `git submodule update --init`. From the repo root:

```bash
docker compose -f dev/federated/docker-compose.yml up -d --build   # first run builds the APIs and the Egress app (a few minutes)
docker compose -f dev/federated/docker-compose.yml down            # stop (keeps data)
docker compose -f dev/federated/docker-compose.yml down -v         # stop and delete all data
```

Vault runs in dev mode: everything is in memory, so each start makes a new signing key. The one-shot `vault-setup` turns on Vault's audit log (to Vault's own output: `docker compose logs vault`) and Transit, creates the key `task-signing`, a policy that may only sign with it, and the AppRole `orchestrator`, usable only from Submission's fixed address (172.31.250.10 on the stack's network, 172.31.250.0/24). It writes the AppRole to the `signing-orchestrator` volume, which only Submission mounts, and the public key to `signing-public`, which the Agent mounts; both read them when they start, so restart them together (`up -d` does). Every hospital task is signed at intake and checked by the Agent before it runs (see "Task signing" in `docs/federated-tasks.md`).

On start, three one-shot steps prepare the test data:
- `seed-tre` registers the TREs `my-tre` and `other-tre` in Submission. `other-tre` has no Agent on this stack, so its part of a study version stays `queued` until the version ends: it shows a study sent to two hospitals, one of which has not answered yet. A study with several hospitals needs at least 2 to release, and most studies here name both; a study that names only `my-tre` is released from its result alone. With one Agent, a study that names both hospitals is never ready for aggregation: one `my-tre` rejects ends `incomplete` at the next sweep (every 15 s here), and one it releases stays `open` until its deadline (30 minutes here), then ends `incomplete`;
- `seed-dataset` uploads `data/cohort.csv` as `dataset/cohort_2024/cohort.csv`, and `data/schema.json` next to it (every task needs it). The demo's synthetic diabetes extracts (one per hospital, linking primary care and hospital records) are in `data/demo/` (see its README);
- `seed-egress-creds` stores the `egress-app` login (realm `tre-test`) in the Egress app, so the app can send decisions back to the Agent.

If the stored login cannot be used (for example it was stored before the Egress app moved to `Shared/FiveSafesTes.Core`, whose encryption format is different, or with another `EncryptionSettings:Key`), the Egress API cannot send decisions to the Agent. Run the step again; it replaces the stored login:

```bash
docker compose -f dev/federated/docker-compose.yml up seed-egress-creds
```

Three services only build images on your Docker daemon, in order, and their containers exit at once: `spe-workbench-jupyter-acro` (`jupyter-acro`, from the submodule), `spe-runtime-jupyter-acro` (the same without its researcher-facing parts, `jupyter-acro-runtime/` in the submodule) and `federated-runner` (the runner, from `runner/`). Compose builds the submodule as it is checked out, so run `images/check-source.sh` first: it fails if the submodule is not at `SPMS_TAG` or has local changes. Their versions come from `images/versions.env`, which compose reads as `dev/federated/.env` (a copy of it; Submission's tests check that they match). The images are amd64, so on Apple silicon they run emulated and slowly. The first build pulls about 3 GB (the Open Data Hub workbench image) and makes a 7 GB image. See `runner/README.md`, "Base image".

Keycloak keeps no data: recreating its container (for example after a realm file changes) gives it new signing keys. Restart `agent-api`, `submission-api`, `egress-api` and `egress-ui` after that, or they reject the new tokens.

## What runs

| Service | URL on your machine | Login |
|---|---|---|
| Submission.Api (orchestrator) | http://localhost:5034 | Keycloak token, see below |
| Agent.Api (TRE Agent) | http://localhost:5269/hangfire (jobs dashboard) | `admin` / `password` |
| Agent.Api (aggregator: pools the hospitals' results with `aggregate()`) | http://localhost:5289/hangfire | `admin` / `password` |
| Data Egress UI (output review) | http://localhost:5280 | `reviewer` / `Reviewer1!` |
| Data Egress API | http://localhost:5279/swagger | Keycloak token (realm `Data-Egress`) |
| RustFS console (TRE storage) | http://localhost:9001/rustfs/console/ | access key `rustfsadmin` / `rustfsadmin123` |
| RustFS console (orchestrator storage) | http://localhost:9101/rustfs/console/ | access key `orchadmin` / `orchadmin123` |
| Keycloak | http://localhost:8180/admin | `admin` / `admin` |
| Postgres | localhost:55432 | `postgres` / `postgres` |
| Fake DAAMS permit API (stands in for DAAMS) | http://localhost:5040/api/permits/PERMIT-DEV-ACTIVE/ | header `X-API-Key: dev-daams-key` |
| Vault (signs every hospital's task; dev mode) | http://localhost:8200 | root token `dev-root` |

Hospital results are encrypted to the aggregator (crypt4gh). The one-shot `aggregator-keys` makes the aggregator's key pair once (volumes `aggregator-key`, the aggregator's only, and `aggregator-public`, every Agent's; dev passphrase `dev-aggregator-passphrase`) and copies the public key to `dev/federated/.keys/aggregator.pub` (git-ignored) for the integration tests, which release `other-tre`'s result themselves and so need the `crypt4gh` CLI in their container (`pip install --require-hashes -r Agent/Agent.Api/Crypt4gh/requirements.txt`).

Hospitals' Agents and the aggregator log in to Keycloak with their own key, not a client secret (`private_key_jwt`). The one-shot `node-keys` runs after Submission and `seed-tre`. It makes a P-256 key for each node once, in that node's own volume (`node-key-my-tre`, `node-key-hospital-a`, `node-key-hospital-b`, `node-key-hospital-c`, `node-key-aggregator`). It registers each public key in Submission's key registry as `orchestrator-admin`, which numbers it `<owner>:1`. Keycloak reads each node's current keys from `http://submission-api:8080/api/FederatedKeys/<owner>/jwks`. `other-tre`'s key goes to `dev/federated/.keys/other-tre.pem` (git-ignored) for the integration tests. If the registry and a key volume no longer match (one of them was deleted), `node-keys` stops and says so. Then start from empty volumes (`down -v`). Submission clears Keycloak's key cache when a key is registered or removed, as the realm user `keycloak-admin` (role `manage-realm` only). Each Agent signs its releases with the same key; the integration tests sign `other-tre`'s with `other-tre.pem` (see "Node keys" in `docs/federated-tasks.md`).

Keycloak users (the `Orchestrator` realm also keeps login and admin events, as `docs/orchestrator-access.md` asks of a deployment):

| Realm | User | Password | Role or group |
|---|---|---|---|
| `Orchestrator` | `orchestrator-admin` | `OrchestratorAdmin1!` | `orchestrator-admin`: can queue tasks |
| `Orchestrator` | `orchestrator-auditor` | `OrchestratorAuditor1!` | `orchestrator-auditor`: reads every study's audit trail and TES views, never a result file, and changes nothing (`docs/orchestrator-access.md`). |
| `Orchestrator` | `tre-admin-my-tre` | `TreAgent1!` | `tre-admin`: a TRE human admin. Only for the negative test that it cannot call the Agent endpoints. The Agent uses the client `tre-my-tre`. |
| `Orchestrator` | client `tre-my-tre` | key `my-tre:1` (no secret) | service account with `tre-admin`: what the Agent uses to call Submission |
| `Orchestrator` | client `tre-other-tre` | key `other-tre:1` in `dev/federated/.keys/other-tre.pem` (no secret) | service account with `tre-admin` for `other-tre`, which has no Agent: the integration tests use it to release `other-tre`'s result, so a study pools two hospitals before a second Agent exists |
| `Orchestrator` | client `federated-aggregator` | key `aggregator:1` (no secret) | service account with `federated-aggregator`: what the aggregator uses to call Submission |
| `Orchestrator` | `keycloak-admin` | `KeycloakAdmin1!` | realm-management `manage-realm` only: Submission's login to clear Keycloak's key cache when a node's key is registered or removed |
| `Orchestrator` | client `daams` | secret `dev-daams-secret` | service account with `federated-submitter`: DAAMS's login. Submits, follows, cancels and fetches the pooled result of its own studies only |
| `Orchestrator` | client `daams-b` | secret `dev-daams-b-secret` | a second submitter, for the integration test that keeps two submitters apart |
| `tre-test` | `uploader` | `uploader123` | group `dataset-upload`: RustFS console upload |
| `tre-test` | `egress-app` | `EgressApp1!` | `data-egress-admin`: the Egress app's login to the Agent, to send decisions (client `TRE-API`, secret `dev-tre-api-secret`) |
| `Data-Egress` | `reviewer` | `Reviewer1!` | `data-egress-admin`: reviews results in the Egress app |
| `Data-Egress` | client `tre-agent` | secret `dev-tre-agent-egress-secret` | service account with `tre-admin`: what the Agent uses to register results |

To call the TES API as DAAMS does:

```sh
TOKEN=$(curl -s -d grant_type=client_credentials -d client_id=daams -d client_secret=dev-daams-secret \
  http://localhost:8180/realms/Orchestrator/protocol/openid-connect/token | python3 -c 'import sys,json;print(json.load(sys.stdin)["access_token"])')
curl -s -H "Authorization: Bearer $TOKEN" 'http://localhost:5034/v1/tasks?view=BASIC'
```

The Egress app's clients in `Data-Egress` are `Data-Egress-API` (secret `dev-data-egress-api-secret`, password grant, used by `task.sh`) and `Data-Egress-UI` (secret `dev-data-egress-ui-secret`). Emails to reviewers are switched off.

The `uploader` login through the RustFS console's "TRE Keycloak" button loops. That is a known RustFS console bug (rustfs/console#271), fixed in RustFS console v0.1.38, which RustFS 1.0.4 doesn't include. Use the access-key login.

## Pooling

When a study is `ready_for_aggregation`, the `aggregator` service (the Agent image in the Aggregator role) runs the researcher's `aggregate(results)` on the released results, within about a minute, and Submission stores the pooled result in the orchestrator's RustFS under `studies/<versionId>/`. Every file in `code/` defines both `site_analysis` and `aggregate`; Submission refuses code without `aggregate`. With only my-tre's Agent here, a study reaches `ready_for_aggregation` only when the integration tests release `other-tre`'s result themselves. A ready study that isn't pooled in 10 minutes fails with `aggregation_timeout`; `RetryAggregation` reopens it. `./task.sh pooled <version-id>` shows the version's outcome and the pooled result; `./task.sh audit <version-id>` shows its audit trail. See "Pooling the results" in `docs/federated-tasks.md`.

## Try it

A task runs a Python file that defines `site_analysis(df)` (see `runner/README.md`) in a locked-down runner container (`federated.local/spms-datalake/federated-runner:<RUNNER_VERSION>`). `task.sh` sends the file inline, with its SHA-256 as `fed.code_sha256`. `code/analysis.py` returns the number of people and their mean age. `code/acro_count_by_sex.py` takes an ACRO session (`site_analysis(df, acro)`) and makes one ACRO table, which the aggregator pools and checks for small numbers (see "Small numbers in the pooled result" in `docs/federated-tasks.md`). The pooled `n` must be at least the aggregator's `SmallNumberMinimum` (10 here), so a study of the 3-row dev cohort is only pooled when the other hospital releases at least 7 people.

Each `enqueue` (and `run`) creates a study version and prints its version ID; the commands that follow one hospital (`get`, `result`, `approve`, `reject`) take that hospital's task ID, which `part` prints. `cancel` takes the version ID. Every call is a new study (`study-<random>`), so runs never wait for each other's open version; set `STUDY_ID` to reuse one. The hospitals are `SITES`, `my-tre|other-tre` by default (`SITES=my-tre` for a study with one hospital). Every study names a data permit, `PERMIT_ID` (default `PERMIT-DEV-ACTIVE`), and a researcher, `REQUESTED_BY` (default `researcher`). Submission checks the permit with the fake DAAMS (`fake-daams/permits.json`): `PERMIT_ID=PERMIT-DEV-EXPIRED`, `PERMIT-DEV-REVOKED`, `PERMIT-DEV-NOT-STARTED` or an unknown ID is refused with `permit_expired`, `permit_revoked`, `permit_not_started` or `permit_missing`, and nothing runs. The dev permits cover `my-tre` and `other-tre` with `cohort_2024`, and the demo's `hospital-a`/`-b`/`-c` with `t2d_hospital_a`/`_b`/`_c`; a study naming another hospital or dataset, or `PERMIT_ID=PERMIT-DEV-NOT-FEDERATED` (a permit with no `hospitals`), is refused with `permit_mismatch`:

```bash
v=$(./task.sh enqueue cohort_2024 code/analysis.py)   # prints the version ID
./task.sh part "$v"               # my-tre's task ID
./task.sh part "$v" other-tre     # other-tre's task ID
./task.sh study "$v"              # state open (no outcome yet), my-tre's and other-tre's phases
STUDY_ID=s1 ./task.sh enqueue cohort_2024 code/analysis.py   # twice in a row: the second gets 409 study_version_open
./task.sh cancel "$v"             # cancels the whole version: other-tre's part at once, my-tre's once its Agent confirms
```

```bash
cd dev/federated
./task.sh run cohort_2024 code/analysis.py      # RUNNING {"phase": "waiting_for_output_approval", ...}, then prints the approve/reject commands
./task.sh approve <task-id>                     # COMPLETE {"phase": "released", "result_key": "<treId>/<taskId>/<sha256>.c4gh", "result_ciphertext_sha256": ...}
./task.sh result <task-id>                      # saves the stored result as <task-id>.c4gh: encrypted to the aggregator, which alone can read it
./task.sh run cohort_2024 code/analysis.py
./task.sh reject <task-id> "small cells"        # CANCELED {"phase": "rejected_at_output_approval", "error_code": "rejected_by_reviewer", "error_message": "small cells"}
./task.sh cancel <version-id>                   # CANCELED {"phase": "canceled", ...}: review closed, result removed from the TRE
./task.sh run nope code/analysis.py             # CANCELED, phase rejected_by_input_checks {"error_code": "dataset_not_found", ...}
./task.sh run cohort_2024 code/open_socket.py   # CANCELED, rejected_by_input_checks {"error_code": "unsafe_code", "error_message": "import-not-allowed line 1: ...", "scan_rules_version": "2026-12-2", ...}
```

`run` queues the task and waits until the Agent has saved the result and registered it for review (or rejected or failed the task). The Agent polls once a minute. A run spans several polls: one starts the container, later ones check it and collect `result.json`, so a task takes about two minutes to reach review. On the Hangfire dashboard, **Recurring jobs → Run Federated Tasks → Trigger now** runs it at once.

### Reviewing a result

Every result waits for a reviewer. Review it in one of two ways:

- **In the browser.** Open http://localhost:5280 and log in as `reviewer` / `Reviewer1!`. Open the request named after the study (`Study <study-id>`). The page shows the study and its data permit, the result as tables with small cells highlighted, the values the code returned, the code and how the result is combined. Click **Approve and release**, or **Reject…** and type a reason.
- **With `task.sh`.** `./task.sh approve <task-id>` or `./task.sh reject <task-id> "<reason>"` do the same through the Egress API as `reviewer`.

The Agent acts on the decision within seconds. `approve` and `reject` wait for it and print the final state. The SHA-256 on the review page is the hash of the approved result; the hospital encrypts exactly those bytes to the aggregator before release.

To see a changed result refused, overwrite a waiting task's saved result, then approve it:

```bash
echo '{"tampered":true}' | docker run --rm -i --network federated-dev_default -e AWS_ACCESS_KEY_ID=rustfsadmin -e AWS_SECRET_ACCESS_KEY=rustfsadmin123 \
  -e AWS_DEFAULT_REGION=us-east-1 amazon/aws-cli:2.15.0 --endpoint-url http://rustfs:9000 s3 cp - s3://federated-outputs/<task-id>.json
```

The task then ends as `SYSTEM_ERROR` with `result_changed_after_review`, and nothing is uploaded.

To test your own data, upload a CSV in the RustFS console to `federated-datasets/dataset/<name>/`, with exactly one `.csv` per folder, and a `schema.json` for it in the same folder (format in `runner/README.md`). Then run `./task.sh run <name> <file.py>`.

Where the result files are:
- **Orchestrator:** bucket `federated-results` on the second RustFS (console http://localhost:9101/rustfs/console/, `orchadmin` / `orchadmin123`), key `<treId>/<taskId>/<sha256>.c4gh` (the hash of the encrypted file). `task.sh result` saves it through Submission; only the aggregator can decrypt it.
- **TRE:** bucket `federated-outputs` on the TRE RustFS (console http://localhost:9001/rustfs/console/, `rustfsadmin` / `rustfsadmin123`), key `<taskId>.json`. The review record is next to it, as `<taskId>.review.json`, with the registration marker `<taskId>.registered` (empty) once the Egress app has the task.

Logs: `docker compose -f dev/federated/docker-compose.yml logs -f agent-api` (and `egress-api`, `egress-ui`)

### Code runs

Code that raises ends as `EXECUTOR_ERROR`, `code_error`, with a fixed message (no data values). Code that runs longer than `MaxRunMinutes` (5 on this stack) ends as `EXECUTOR_ERROR`, `timeout`. `./task.sh cancel <version-id>` on a running task stops and removes its container.

The Agent starts the run containers on your Docker daemon, through the mounted `/var/run/docker.sock`; for that it runs as root on this stack (dev only). Each run's container and volume carry the label `fed.task-id` and are removed when the run ends. To check nothing is left:

```bash
docker ps -a --filter label=fed.task-id
docker volume ls --filter label=fed.task-id
```

## Three hospitals

The profile `demo` adds three simulated hospitals, `hospital-a`, `hospital-b` and `hospital-c`. Each has its own Agent, its own RustFS with its own synthetic diabetes extract (`data/demo/`, uploaded as `t2d_hospital_a`, `_b`, `_c`), its own Egress app (API, page and database) and its own reviewer:

| Hospital | Review page | Egress API | Reviewer |
|---|---|---|---|
| hospital-a | http://localhost:5281 | http://localhost:5284 | `reviewer-a` / `Reviewer1!` |
| hospital-b | http://localhost:5282 | http://localhost:5285 | `reviewer-b` / `Reviewer1!` |
| hospital-c | http://localhost:5283 | http://localhost:5286 | `reviewer-c` / `Reviewer1!` |

```bash
docker compose -f dev/federated/docker-compose.yml --profile demo up -d --build   # the stack and the three hospitals
docker compose -f dev/federated/docker-compose.yml --profile demo down -v         # stop all, and delete the data
```

Without `--profile demo` the three hospitals don't start. `my-tre`, `other-tre` and the integration tests don't use them. They share the stack's Keycloak, Postgres server (one database each) and Docker daemon; each Agent labels its code runs with its own name, so no Agent removes another's.

Notes:
- **Memory.** With the profile up, the stack needs most of an 8 GB Docker VM. Stop other stacks first; the demo also stops `my-tre`'s Agent and Egress app while it runs, and starts them again at the end.
- **One login per page.** The three pages differ only by port, and browsers share cookies across ports, so logging in on one page can end the session on another. Open each hospital's page in its own browser profile or private window.
- **One realm.** The three Egress apps use the same Keycloak realm, so any reviewer can log in to any hospital's page. On a real deployment each hospital has its own.
- **Start clean the first time.** Keycloak reads its realms only when its container is created, so on a stack started before the profile existed the hospitals' clients and reviewers are missing and their Agents can't log in. `down -v` and `up -d --build` once (or `docker compose up -d --force-recreate keycloak`, then restart the hospitals' Agents).

## Demo

`demo.sh` runs the demo on the three hospitals, in plain language, for a demonstration:

1. **Main path.** A study asks whether people with type 2 diabetes whose HbA1c is poorly controlled are admitted to hospital for a complication more often (`code/dm_control_admissions.py`: admissions per HbA1c band, and an ACRO table of admissions by reason). It is submitted through the TES API as DAAMS's client, with one dataset per hospital: each hospital's own extract, linking its primary care and hospital records. Each hospital checks and runs the code on its own data. The reviewers at A and B approve: their small amputation counts (4 and 3) are highlighted too, but they accept that small cells are withheld after pooling. The reviewer at C blocks its result: its ACRO table has a cell of 2 amputations, and C's own rule is not to release any cell under 10, even one withheld later. The study is pooled from A and B: 2,399 people, admitted at 6.3%, 7.7%, 11.3% and 18.1% by HbA1c band, so the poorly controlled are admitted 2.9 times as often. The 7 amputations are withheld, and with them the next-smallest reason (diabetic foot), so the withheld count can't be worked out from the total. The study's audit records C's rejection. The expected numbers are in `data/demo/README.md`.
2. **R1.** Code that opens a network connection (`code/open_socket.py`) is refused by every hospital's code scan, before any data is read.

```bash
cd dev/federated
./demo.sh                # live: pauses before each scene, opens the three review pages, waits for the reviewers
./demo.sh --unattended   # no pauses: decides through each hospital's Egress API; exit 1 if anything ends unexpectedly
```

The demo first checks that the three hospitals are ready (their datasets uploaded, their Agents running and polling, their Egress APIs answering) and stops with a message naming the hospital that isn't. In the live run, approve at hospital-a and hospital-b and reject at hospital-c (with a reason); the script notices the decisions on its own. If they don't all arrive within 15 minutes (`DEMO_REVIEW_MINUTES` changes this), it names the hospitals still waiting. The timing is real: each Agent picks up new work once a minute, and running the code takes a minute or two under emulation on Apple silicon.

### Before the demo

1. Stop other Docker stacks. Start from a clean stack: `docker compose -f dev/federated/docker-compose.yml --profile demo down -v`, then `up -d --build`, and wait about two minutes, until the Agents have polled.
2. Run `./demo.sh --unattended` once to check everything works, then clean the stack again (step 1), so the review pages show only the demo's requests.
3. In three browser profiles (or private windows), log in to each hospital's review page as its reviewer, so no page stops at a login screen.
4. Arrange the screen: the terminal and the three pages; large terminal font.
5. Run `./demo.sh`.

## Code-scan rules

Before the dataset is touched, the Agent scans the researcher's code with Semgrep and the hospital's rule file, and refuses code a rule finds (`rejected_by_input_checks`, `unsafe_code`, with the rule and line in the message). See "Code scan" in [docs/federated-tasks.md](../../docs/federated-tasks.md) for the outcomes and settings. The Agent image ships the default rules, `Agent/Agent.Api/ScanRules/default.yaml`, version `2026-12-2`. Each task records the version and SHA-256 of the rules it was checked with (`scan_rules_version`, `scan_rules_sha256` in `GetTask`). Suppression comments in the researcher's code (`# nosemgrep`, `# nosem`) are ignored, so code can't switch a rule off.

### What the default rules refuse

- **Imports not on the allowed list** (`import-not-allowed`). Allowed: `pandas`, `numpy`, `scipy`, `statsmodels`, `math`, `statistics`, `collections`, `itertools`, `functools`, `operator`, `datetime`, `decimal`, `fractions`, `re`, `json`, `typing`, `dataclasses`, `enum`, `warnings`, and their submodules. Anything else is refused, including what nobody thought of (`socket`, `os`, `subprocess`, `requests`, ...). `sklearn` is not on it: the federated SPE runs statistics, not machine learning.
- **Code made from text, or names put together while it runs** (`dynamic-code`): `eval`, `exec`, `compile`, `__import__`, `importlib`, `globals`, `locals`, `vars`, `breakpoint`; `getattr`/`setattr`/`delattr` unless called directly with a written-out name (so `map(getattr, ...)`, `functools.reduce(getattr, ...)` and `g = getattr` are refused); attributes such as `__class__`, `__subclasses__`, `__globals__`; frame and code-object attributes such as `gi_frame`, `f_builtins`, `f_globals`, `tb_frame`; text (for example a formula or query) that mentions Python's internals, `os.`, `sys.`, `subprocess.` and similar, or calls `eval(`, `open(` and similar, or a function that reads or writes files (`read_csv(`, `to_csv(`, `to_pickle(`, `load(`, `save(` and similar). A statsmodels formula function reached through `getattr` is refused whatever the formula.
- **Starting programs or using the operating system** (`process-call`): `subprocess`, `os.system`, `os.popen`, `os.exec*`, `os.spawn*`, `fork`, `kill` and the like, also through `getattr` with the name written out.
- **Reading or writing files** (`file-access`): `open`, pandas `read_*` and the writers (`to_excel`, `to_parquet`, `to_pickle`, ...; `to_csv`, `to_json` and the like only when given a path), numpy `load`/`save`/`loadtxt`/`savetxt`/`genfromtxt`/`fromfile`/`tofile`/`dump`/`DataSource`, scipy `save_npz`/`load_npz`. The code gets its data as `df` and returns a dict; it never needs files.
- **Back doors in allowed packages** (`back-door`): `numpy.ctypeslib`, `numpy.f2py`, `numpy.distutils`, `numpy.testing`, `scipy.io`, `scipy._lib`, `pandas.testing`, `pandas.compat`, `pandas.io` (`get_handle`, `TextFileReader`), `pd.HDFStore`, `pd.ExcelWriter`, `np.memmap`, `typing.get_type_hints`, `runstring`, `pickle_compat`, `Unpickler`, `urlopen`; modules reached through an allowed package (`pd.io.common.os`, `.sys`, `.socket`, `.gzip`, `.codecs`, `dataclasses.inspect`, `warnings.linecache`, ...); `CodeType`/`FunctionType`; `operator.attrgetter`/`methodcaller` unless called directly with a written-out name, also under another name (`from operator import attrgetter as ag`); `df.query`, `df.eval` and `pd.eval` unless called directly with written-out text (`df.query("age > 40")` passes, `df.query(expr)` and `f = pd.eval` are refused).

- **An encoding other than UTF-8** (`encoding-not-utf8`): a `coding:` declaration on line 1 or 2 that is not UTF-8, for example `# -*- coding: utf-7 -*-`. Python would decode the file with it while Semgrep reads UTF-8, so code could hide in what the scan sees as a comment. The Agent checks this itself, before Semgrep, so it holds with any rule file.

### What they don't cover

Static analysis of Python can't catch every way out, so the scan is an early, explainable refusal, not the only barrier. Code that gets past it still runs in the locked-down container: no network, read-only root and `/data`, no capabilities. Known gaps of the default rules:

- Formula and query text built only from allowed-looking pieces. patsy formulas and `df.query`/`df.eval` with written-out text run as Python against the code's names; the text check catches the obvious routes, not every one.
- A dangerous module or object reached under a name the rules don't list, for example a module that an allowed package imports itself under another name. The rules refuse known names, not everything outside a known-safe set: an allowed package can hold other ways to files or Python's internals that nobody has listed yet.
- pandas methods called by name with a string through `agg`, `apply` or `transform`, for example `df.agg("to_" + "pickle", path)`.
- Pickle-style tricks through allowed libraries that nobody has listed yet.

And some safe code they refuse (false positives) a researcher may hit:

- a column read as an attribute with a listed name, such as `df.os` or `df.sys` (use `df["os"]`);
- text that happens to contain `open(` or `x.os.`;
- `json.load` (the rule refuses any `load`; `json.loads` passes);
- `super().__init__()` and other names in double underscores (only `__name__` itself is allowed).

### A hospital's own rule file

A hospital may replace the default with its own Semgrep YAML file. Mount it into the Agent container and point `FederatedTaskSettings:ScanRulesPath` at it, for example in Compose:

```yaml
  agent-api:
    volumes:
      - ./hospital-rules.yaml:/rules/hospital-rules.yaml:ro
    environment:
      FederatedTaskSettings__ScanRulesPath: /rules/hospital-rules.yaml
```

- Keep `# version: <text>` as the first line (at most 64 characters), and change it whenever you change the file. The Agent records it with each task, next to the file's SHA-256. Without the line, or if the file is missing or unreadable, the Agent holds every task and logs an error; it does not reject them.
- Give every rule an `id` and a `message` a data custodian can read: the refusal shows `<id> line <n>: <message>`. An `id` must not contain `.`: the Agent strips the path prefix Semgrep adds to it at the last dot.
- To allow another import, add it to the list in `import-not-allowed`. It must exist in the runner image (`runner/list-libraries.py` lists what is there).
- A file Semgrep can't load (a YAML or rule error) also holds every task, and the Agent logs Semgrep's error; test it first (below).
- The same code may then pass at one hospital and be refused at another.

### Testing the rules

`Agent/Agent.Api/ScanRules/test.sh` runs Semgrep's rule tests: every `# ruleid: <id>` line in `default.py` must be found by that rule, and every `# ok: <id>` line must not. It runs the Semgrep version pinned in `requirements.txt` (the one the Agent image installs), in the `semgrep/semgrep` container with no network:

```bash
Agent/Agent.Api/ScanRules/test.sh   # ends with "✓ All tests passed"
```

Run it after every change to `default.yaml`, and add a `# ruleid:` or `# ok:` line to `default.py` for each new case. For a hospital's own file, run the same command over that file and its own fixture:

```bash
docker run --rm --network none -v "$PWD:/rules:ro" -w /rules semgrep/semgrep:1.185.0 \
  semgrep --test --metrics=off --disable-version-check --config hospital-rules.yaml hospital-rules.py
```

### How hospitals get the Agent image

The Agent image installs Python and a pinned Semgrep (`ScanRules/requirements.txt`, with hashes) from PyPI at build time; nothing is downloaded at run time. That makes the image about 980 MB instead of about 420 MB. Each hospital decides how it gets or builds the Agent image. If its build can't reach PyPI, or must use a UBI base, the install method changes (for example copying Semgrep from a pinned image, or vendoring the wheel).

## Integration tests

`Tests/Federated.IntegrationTests` drives the real loop on this stack (Submission → Agent → Egress app) and checks how each task ends in `GetTask`, and that only a released task has a result file in the orchestrator's result store (RustFS on port 9100). Every task it queues is a code task in the runner image, with the small `site_analysis` files in `Code.cs`. It covers the three demo cases, cancelling, study versions across `my-tre` and `other-tre`, and a set of deliberately invalid tasks. Every study names `my-tre` and `other-tre`. The study deadline (timeout) is covered by unit tests only, because the stack's 30 minutes protects the live demo:

| Gate | Case | Expected end |
|---|---|---|
| Hospital input checks | dataset the hospital does not hold | `CANCELED`, `rejected_by_input_checks`, `dataset_not_found` |
| Hospital input checks | a dataset folder with two `.csv` files | `CANCELED`, `rejected_by_input_checks`, `ambiguous_dataset` |
| Hospital input checks (code scan, R1) | code that imports `socket`, on a dataset the hospital holds | `CANCELED`, `rejected_by_input_checks`, `unsafe_code` naming `import-not-allowed line 1`; `scan_rules_version` `2026-12-2`; no result |
| Submission's task profile | a count task in the shape used before every task ran code, an image Submission does not accept, the old tag names, code that does not match `fed.code_sha256` | Enqueue refused with 400: `invalid_task` for the old task shape and tag names, `image_not_approved` for the image, `code_hash_mismatch` for the code; no task |
| Data permit (checked with the fake DAAMS) | `PERMIT-DEV-EXPIRED`, `PERMIT-DEV-REVOKED`, `PERMIT-DEV-NOT-STARTED`, an unknown permit | Enqueue refused with 400 `permit_expired`, `permit_revoked`, `permit_not_started`, `permit_missing`; no task |
| Data permit not covering the study (fake DAAMS `PERMIT-DEV-NOT-FEDERATED`, or a hospital or dataset the dev permits don't list) | a study under that permit | Refused with 400 `permit_mismatch`; no task |
| Data permit written by hand (fake DAAMS `Pedido Dev 1/2026`, with a space and a slash) | a study under that permit | Accepted: the number reaches DAAMS as one path segment, the slash as `%2F` |
| Data permit end (fake DAAMS `PERMIT-DEV-ENDS-TOMORROW`, whose `endDate` is tomorrow) | a study under that permit | Accepted; its `permit_ends_at` is midnight after tomorrow in Lisbon, and its `deadline_at` is never later |
| Output approval | reviewer approves | `COMPLETE`, `released`, result stored with the reviewed SHA-256 |
| Output approval | reviewer rejects | `CANCELED`, `rejected_at_output_approval`, `rejected_by_reviewer`, the reason; no result |
| Output approval | result overwritten after it was registered, then approved | `SYSTEM_ERROR`, `result_changed_after_review`; no result |
| Cancel | a queued task, a running task, a task waiting for review, a cancel at the same time as an approval | `CANCELED`, `canceled`; no review left open, no result in the TRE or the orchestrator |
| Study versions | a version for `my-tre` and `other-tre`: `my-tre` released, `other-tre` queued | version `open`; a second submission gets 409 `study_version_open`; cancelling ends it (`other-tre` `canceled`) and version 2 is accepted |
| Study versions | cancel while `my-tre` waits for review and `other-tre` is queued | version `canceling`, a new version accepted at once; `ended` once `my-tre` confirms |
| Study versions | a study naming only `my-tre` | accepted; its result is released on its own (see the Pooling rows) |
| Study outcome (R2) | `my-tre`'s reviewer rejects, `other-tre` is queued | at the next sweep: outcome `incomplete`, `minimum_unreachable`; `other-tre` `canceled`; version `ended` and a new version accepted |
| Pooling | `my-tre` releases (its reviewer approves), the test releases `other-tre`'s result (`n` 20, so the pooled `n` is 10 or more) | outcome `result_ready`; the pooled result in `studies/<versionId>/` has the summed `n` and the `n`-weighted mean, and its hash is `result_sha256` |
| Pooling | as above, but `aggregate()` raises | outcome `failed`, `aggregation_error_code` `code_error`; no pooled result |
| Pooling | code with no `aggregate` | Enqueue refused with 400 `aggregate_missing` |
| TES API | submit, follow and cancel a study through `/v1/tasks` | `POST` returns the version ID; `GET /v1/tasks/{id}` is `RUNNING` with both hospitals' task IDs, without the code in BASIC; after `:cancel`, `CANCELING` or `CANCELED` |
| TES API | an unapproved image; a repeated `fed.request_id`; no token | 400 `image_not_approved` and nothing listed; the same version ID twice; 401 |
| Small numbers | `code/acro_count_by_sex.py`: `my-tre` (F 2, M 1) and `other-tre` (F 9, M 3) each release an ACRO table | outcome `result_ready`; M (4) is withheld, and F (11) with it so that M is not the pooled `n` minus F: both `null`, `checks.withheldCells` 2, `valueChecked` false |
| Small numbers | as the first Pooling row, but `other-tre` releases `n` 2 (pooled 5) | outcome `failed`, `small_numbers`; nothing is run or pooled |
| Audit (3.4) | the pooled study above; the R2 study | `GetStudyResult` serves the pooled file and `GetStudyAudit` shows the submitter, both hospitals' phases and hashes, and the pooled hash; for R2, `incomplete`, no pooled hash, and `GetStudyResult` 404 |

"Image not approved" cannot happen on this stack (Submission accepts only the runner image, and the Agent approves it); unit tests cover it.

With the stack running, from the repo root:

```bash
docker run --rm -v "$PWD":/src -w /src -e FEDERATED_STACK_HOST=host.docker.internal \
  mcr.microsoft.com/dotnet/sdk:10.0 sh -c '
    apt-get update && apt-get install -y --no-install-recommends python3 python3-venv &&
    python3 -m venv /opt/crypt4gh &&
    /opt/crypt4gh/bin/pip install --require-hashes -r Agent/Agent.Api/Crypt4gh/requirements.txt &&
    PATH=/opt/crypt4gh/bin:$PATH dotnet test Tests/Federated.IntegrationTests'
```

The SDK image has no `crypt4gh` CLI, so the command installs it first, as the Agent's image does. (With a local .NET
SDK and `crypt4gh` on the `PATH`: `dotnet test Tests/Federated.IntegrationTests`.) The tests trigger the Agent's poll through the Hangfire dashboard, so they take seconds, not minutes. When the stack is not running, every stack test is skipped, with a message saying how to start it. When it runs but a service, login or seed step is broken, every stack test fails and says what is wrong. Run them before merging changes to the federated loop.

The tests delete the dataset folders they create, but their tasks and Egress requests stay. Start the demo from a clean stack (see "Before the demo").

## Checking custodian access (known dev limitation)

Members of the Keycloak group `federated-outputs-read` can read result files through the S3 API with STS. In this stack the tokens say `iss = http://localhost:8180/realms/tre-test`, but RustFS discovers `http://keycloak:8080/realms/tre-test`. STS then fails with "no OIDC provider configured for issuer". To check it anyway, set the issuer by hand. These changes live only in the running Keycloak and are lost when its container is recreated.

```bash
K=http://localhost:8180; A=$K/admin/realms/tre-test
AT=$(curl -sf $K/realms/master/protocol/openid-connect/token -d grant_type=password -d client_id=admin-cli -d username=admin -d password=admin | python3 -c 'import sys,json;print(json.load(sys.stdin)["access_token"])')
H="Authorization: Bearer $AT"
# 1. Temporarily make tre-test tokens carry the issuer RustFS expects
curl -s $A -H "$H" | python3 -c 'import sys,json;d=json.load(sys.stdin);d.setdefault("attributes",{})["frontendUrl"]="http://keycloak:8080";print(json.dumps(d))' > realm.json
curl -X PUT $A -H "$H" -H 'Content-Type: application/json' -d @realm.json
# 2. Create the group and a user in it
curl -X POST $A/groups -H "$H" -H 'Content-Type: application/json' -d '{"name":"federated-outputs-read"}'
curl -X POST $A/users -H "$H" -H 'Content-Type: application/json' -d '{"username":"custodian","enabled":true,"email":"custodian@example.org","emailVerified":true,"firstName":"Cus","lastName":"Todian","credentials":[{"type":"password","value":"custodian123","temporary":false}]}'
USR=$(curl -s "$A/users?username=custodian&exact=true" -H "$H" | python3 -c 'import sys,json;print(json.load(sys.stdin)[0]["id"])')
GID=$(curl -s "$A/groups?search=federated-outputs-read" -H "$H" | python3 -c 'import sys,json;print(json.load(sys.stdin)[0]["id"])')
curl -X PUT $A/users/$USR/groups/$GID -H "$H"
# 3. Allow the password grant on the rustfs-console client (it is off in the realm file)
CID=$(curl -s "$A/clients?clientId=rustfs-console" -H "$H" | python3 -c 'import sys,json;print(json.load(sys.stdin)[0]["id"])')
curl -s $A/clients/$CID -H "$H" | python3 -c 'import sys,json;d=json.load(sys.stdin);d["directAccessGrantsEnabled"]=True;print(json.dumps(d))' > client.json
curl -X PUT $A/clients/$CID -H "$H" -H 'Content-Type: application/json' -d @client.json
# 4. Token, then STS credentials
TOKEN=$(curl -s $K/realms/tre-test/protocol/openid-connect/token -d grant_type=password -d client_id=rustfs-console -d client_secret=rustfs-secret -d username=custodian -d password=custodian123 -d scope=openid | python3 -c 'import sys,json;print(json.load(sys.stdin)["id_token"])')
docker run --rm --network federated-dev_default -e AWS_DEFAULT_REGION=us-east-1 amazon/aws-cli:2.15.0 --endpoint-url http://rustfs:9000 \
  sts assume-role-with-web-identity --role-arn arn:aws:iam::rustfs:role/x --role-session-name sess1 --web-identity-token "$TOKEN" --no-sign-request
# 5. Use the returned keys (and session token) with `aws s3 ls s3://federated-outputs`, then revert step 1
curl -s $A -H "$H" | python3 -c 'import sys,json;d=json.load(sys.stdin);d["attributes"].pop("frontendUrl",None);print(json.dumps(d))' > realm.json
curl -X PUT $A -H "$H" -H 'Content-Type: application/json' -d @realm.json
```

Expected: listing and reading `federated-outputs` work; upload, delete and listing `federated-datasets/dataset/` give AccessDenied.

## Not included

RabbitMQ, Vault, Zeebe, LDAP and the Agent's other jobs (sync, scan, health check, bucket cleanup) are left out. The federated flow does not need them. Agent.Api logs connection errors for RabbitMQ and Vault at startup; these are expected.
