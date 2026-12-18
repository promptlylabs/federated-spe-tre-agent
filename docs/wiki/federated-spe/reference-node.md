---
title: Reference Node
description: The supplied hospital node (Agent, runner image and Egress review app), how to load a dataset, and how to review a result.
published: true
date: 2026-12-16T00:00:00.000Z
tags: federated-spe
editor: markdown
dateCreated: 2026-12-16T00:00:00.000Z
---

# Reference Node

The reference node is the hospital software supplied with the Federated SPE. It is built to meet the node contract. Each hospital confirms that its own installation meets each obligation (see [Hospitals: Joining the Federated SPE](/en/federated-spe/hospitals)). A hospital can install it as it is, or build its own node against the same contract.

This page has three parts:

- what the reference node contains and how to install it (for the hospital's IT team).
- **Load your data**: a guide for the person who prepares and uploads the hospital's datasets.
- **Review a result**: a guide for the hospital's reviewer.

## What it contains

| Component | What it does |
|---|---|
| Agent | Polls the orchestrator every minute over outbound HTTPS. Checks each task (signature, code hash, image, code scan, dataset). Starts the run. Registers the result for review. Releases an approved result, signed by the hospital and encrypted for the aggregator. Cleans up and keeps the records. |
| Runner image | The image that the researcher's code runs in: `<registry>/federated-runner:<version>`, approved by its digest. It is built on the SPE's `jupyter-acro` image, so it has the same Python 3.12, the same libraries and ACRO 1.1.0. It has no package installers. |
| Egress app (API and page) | The hospital's review app. The reviewer sees the code and the result, and approves or rejects it. |
| S3 storage | The bucket `federated-datasets` holds the datasets. The bucket `federated-outputs` holds the results, the review records and the clean-up records. The Agent creates both buckets and their access policies at startup. |
| PostgreSQL | The databases of the Agent and the Egress app. |
| Keycloak realms | One realm for the reviewers of the Egress app. One realm for the Egress app's login back to the Agent. |

The Agent starts each run as a Docker container with no network, a read-only file system, user `1001`, no Linux capabilities, and limits on CPU, memory, processes, `/tmp` and time. Docker discards the run's output (log driver `none`). The Agent reads only `/outputs/result.json`.

```mermaid
flowchart LR
    subgraph H["Hospital"]
        AG["Agent"]
        RUN["Run container<br/>(runner image,<br/>no network)"]
        S3[("S3 storage<br/>federated-datasets<br/>federated-outputs")]
        EG["Egress app<br/>(API and page)"]
        REV["Reviewer"]
        DP["Data person"]
    end
    O["Orchestrator"]

    AG -->|"outbound HTTPS:<br/>fetch tasks, report"| O
    AG -->|"start, read result.json"| RUN
    AG -->|"read the dataset,<br/>save the result"| S3
    DP -->|"upload CSV and schema.json"| S3
    AG -->|"register the result"| EG
    REV -->|"approve or reject"| EG
    EG -->|"decision"| AG
```

Nothing outside the hospital calls in. The Egress page is for the hospital's reviewers only, on the hospital's network.

## Installation and use

The [Installation](/en/federated-spe/installation) page has the full procedure. In summary:

1. Get the published runner image name with its digest, and the Agent and Egress images.
2. Make the node key (EC P-256). Send the public key and its fingerprint to the orchestrator's operator. Publish the fingerprint in the hospital's participation agreement.
3. Get the orchestrator's task-signing public key and the aggregator's Crypt4GH public key. Configure them at the node.
4. Set the Agent's settings: `TreName` (the hospital's NIF), the orchestrator's addresses, the key file and key ID, `ApprovedImages` (the runner with its digest), and `EgressAccount`.
5. Set every setting of the Egress app. The shipped settings files point to other addresses. Set `HospitalName` to show the hospital's name in the page header.
6. Create the reviewer accounts, with the realm role `data-egress-admin` in the Egress realm.
7. Load the datasets (see "Load your data").
8. Do the checks: the Agent's log shows the trusted key ID and its polls, and the Egress page opens for a reviewer.

The repository holds two ways to install it:

- `docs/deployment-guide.md`, section 6, describes each component and setting for the hospital's own infrastructure.
- `deploy/single-server/` installs one or more hospitals and the aggregator on one server with Docker Compose (`deploy/single-server/RUNBOOK.md`). With `ORCHESTRATOR=external`, the server calls an orchestrator that runs elsewhere.

The hospital can replace the default code-scan rules with its own (`FederatedTaskSettings:ScanRulesPath`). The same code can then pass at one hospital and be refused at another.

## Load your data

This guide is for the person at the hospital who prepares and uploads datasets. You need an account with the `dataset-upload` policy. This account can upload, but it cannot delete files or read results.

### How a study finds your dataset

Each dataset has an id in the Data Holder Portal (a UUID). The data request and the data permit name this id for your hospital. DAAMS puts the id in the study, and the orchestrator makes sure that the permit covers it. The node then reads the folder with that name. A new study needs no setup at the node.

A study uses one dataset at each hospital.

### The folder layout

Put each dataset in its own folder in the bucket `federated-datasets`:

```
federated-datasets/
  dataset/
    3f6c2a1e-8b4d-4c1a-9e2f-5a7b6c8d9e0f/    <- the dataset id from the Data Holder Portal, in lower case
      cohort.csv                              <- exactly one .csv file
      schema.json                             <- the columns and their types
```

- The folder name is the dataset id in lower case. A folder with another name is not found (`dataset_not_found`).
- Put exactly one `.csv` file in the folder. The extension must be lower case. Two `.csv` files give `ambiguous_dataset`.
- Put `schema.json` in the same folder. Without it, every task is refused (`schema_not_found`).
- Only files directly in the folder count. Subfolders are ignored.

### The CSV file

| Rule | Detail |
|---|---|
| Size | At most 256 MiB. |
| Encoding | UTF-8. A byte-order mark is allowed (Excel's "CSV UTF-8" export writes one). |
| Format | Comma-separated, with a header row. Cells with commas or line breaks are in double quotes. |
| Header | Each column name is unique. Names are case-sensitive: `age` and `Age` are different columns. The columns are the ones in `schema.json`, in the same order. |
| Rows | Every row has as many fields as the header. Blank lines are skipped. |
| Numbers | A `.` as the decimal point. No thousands separators, no spaces, no `1_000`, no `nan` or `inf`. |
| Empty cells | Allowed in every column. An empty cell is a missing value. |
| Content | People who opted out are removed before you upload. |

### The `schema.json` file

`schema.json` lists each column in the order of the file, with its name and its type:

```json
{"columns": [
  {"name": "patient_ref", "type": "string"},
  {"name": "age", "type": "integer"},
  {"name": "hba1c_last", "type": "number"},
  {"name": "on_insulin", "type": "boolean"}
]}
```

| Type | Accepted values | Example |
|---|---|---|
| `integer` | ASCII digits, with an optional sign | `42`, `-12`, `+7` |
| `number` | A plain decimal, with an optional exponent | `3`, `-1.5`, `.5`, `2E-3` |
| `string` | Any text | `M`, `E11.9` |
| `boolean` | `true` or `false`, in any case | `true`, `FALSE` |

A trailing dot (`5.`) is not a valid number. Each name appears once. An unknown type gives `invalid_schema`.

The researcher's code reads the columns with these types. The researcher tests the code in the SPE against synthetic data with the same columns. Agree the schema with the people who prepare the synthetic data.

### Load a dataset

1. Get the dataset id from the Data Holder Portal. Write it in lower case.
2. Prepare the extract as one CSV file. Remove the people who opted out.
3. Write `schema.json` for the file.
4. Check the dataset with the runner image (see "Check a dataset before use").
5. Connect an S3 client to the hospital's storage with your Keycloak login (STS).
6. Upload the CSV to `federated-datasets/dataset/<dataset id>/`.
7. Upload `schema.json` to the same folder.

Use an S3 client, not the storage console. The RustFS console login loops for accounts that are not admins (a known console fault). Storage permissions are not affected.

On the single-server deployment, `deploy/single-server/hospitals.txt` gives each hospital a dataset id and a seed folder. `install.sh` uploads the `cohort.csv` and `schema.json` of that folder as the hospital's dataset.

### Replace a dataset

Upload a file with the same name to the same folder. It replaces the old file. A file with a different name adds a second `.csv`, and tasks then fail with `ambiguous_dataset`.

You cannot delete files. If a file must be removed, ask the storage admin.

Each release names the SHA-256 of the dataset that the code read. After a replacement, the audit trail shows a different dataset hash for later studies.

### Check a dataset before use

Run the runner image on the dataset with a small test file. Do this on a machine at the hospital that is allowed to hold the data. The runner does the same checks as at a real run. Its messages never contain a value from the data.

1. Make a folder `check` with a file `analysis.py`:

   ```python
   def site_analysis(df):
       return {"n": len(df)}
   ```

2. Make an empty folder `out` that user 1001 can write to (for example `chmod 0777 out`).
3. Run the approved runner image on the dataset folder:

   ```sh
   docker run --rm --platform linux/amd64 --network none --read-only --tmpfs /tmp \
     -v "$PWD/check:/in:ro" -v "$PWD/<dataset folder>:/data:ro" -v "$PWD/out:/outputs" \
     <runner image> run-analysis /in/analysis.py /data /outputs/result.json
   ```

4. Read `out/result.json`. If `status` is `ok`, `n` is the number of rows. If `status` is `error`, read `code` and `message`.
5. Delete `out/result.json` after the check.

| Code | Cause | What to do |
|---|---|---|
| `dataset_not_found` | No `.csv` file in the folder. | Add the CSV, with a lower-case `.csv` extension. |
| `ambiguous_dataset` | More than one `.csv` file. | Keep one. |
| `dataset_too_large` | The CSV is larger than 256 MiB. | Make the extract smaller. |
| `invalid_dataset` | The file is empty, is not UTF-8, is not valid CSV, or a row has the wrong number of fields. | Fix the line that the message names. |
| `schema_not_found` | No `schema.json`. | Add it. |
| `invalid_schema` | `schema.json` is not valid, has an unknown type or names a column twice. | Fix `schema.json`. |
| `schema_mismatch` | The columns differ from the schema, or a value is not of its column's type. | Fix the header, the schema or the value on the line that the message names. |

## Review a result

This guide is for the hospital's reviewer. Each study that runs at your hospital produces one result. Nothing leaves the hospital until a reviewer here approves it. For what to look for in a result, see "What the reviewer checks" in [Hospitals: Joining the Federated SPE](/en/federated-spe/hospitals).

### Find the request

1. Open your hospital's Egress page and sign in with your reviewer account. The header shows your hospital's name.
2. Select **Requests**. The page opens on the tab **Waiting for review**.
3. Find the request. Each row shows **Request** (the study's name, or `Study <study id>`), **Study**, **Researcher**, **Status** and **Decided**.
4. Select **Review**.

The tab **All requests** shows every request, decided or not. Use **Open** to read a decided request.

The Egress app can send an email to the reviewers when a request arrives. This works only if your hospital turned email on.

### What the page shows

| Section | What it holds |
|---|---|
| Header | The request's title, its status, its number (**Request #**) and, after a decision, when and by whom it was decided. |
| **Study and data permit** | **Study** (the study id), **Researcher**, **Permit identifier** and **Hospitals in the study**, as the orchestrator sent them. |
| **Result** | Each ACRO table as a table (**ACRO table 1 · count**, and more). Cells that describe fewer than 10 people are highlighted, and a warning above the tables gives their number. |
| **Values the code returned** | The other values in the result, as a table. These values are not checked for small numbers automatically. |
| **Raw result** | The result exactly as it would be released. Open it to read the full JSON. |
| **SHA-256 of the result** | The hash of the result that you decide on. The node releases only a file with this hash. |
| **The researcher's code** | **analysis.py**: the code that ran on your data. Open it to read the full code. |
| **How your result is combined** | `aggregate()`: the function that the aggregator runs on the results of the hospitals. If the page cannot show it on its own, it tells you to read the full code. |

If your hospital is the only one in the study, the page says so: your result is released on its own, after the small-number checks by the aggregator and the HDAB review. The page then shows `aggregate()`, if the code has it, with the note that the aggregator applies it to your result alone.

### Approve and release

1. Read the study, the code, `aggregate()` and the result.
2. Select **Approve and release**.

The node encrypts the result for the aggregator and signs it with your hospital's key. The orchestrator stores it but cannot read it.

### Reject

1. Select **Reject…**.
2. In **Reason for rejecting (the researcher sees it)**, write why. A reason is required.
3. Select **Reject this result**.

The result stays at your hospital and is deleted. The researcher sees your reason. Do not put data values in the reason.

### What happens after your decision

The Egress app saves your decision first. Then it sends the decision to the Agent. The Agent acts on it within seconds.

| Status on the Egress page | What it means |
|---|---|
| **Waiting for review** | Nobody decided yet. |
| **Approved** | A reviewer approved the result. The node releases it to the orchestrator. |
| **Rejected** | A reviewer rejected the result. The node tells the orchestrator, with the reason. |

The orchestrator then records your hospital's part of the study as:

| Phase at the orchestrator | What it means |
|---|---|
| `released` | Your result is stored, encrypted for the aggregator. When enough hospitals release, the aggregator combines the results. The HDAB reviewer checks the combined result in Lake Admin before the researcher gets it. |
| `rejected_at_output_approval` | Your result did not leave. In a study with several hospitals, the study can still be combined from at least two other released results. |

### What you cannot undo

- A saved decision cannot be changed. If you send a different decision for the same request, the app refuses it and shows the saved decision.
- An approved result leaves the hospital. You cannot withdraw it from the orchestrator.
- One decision counts per request. If two reviewers decide at the same time, the second one sees "This request was just decided by someone else. Reload it to see the decision."

### How long the app keeps the result and the code

The Egress app keeps its copy of the result and the code until 30 days after the decision reached the Agent (the setting `FederatedReviewSettings:KeepResultDays`). Then it removes them. A request that the node withdrew is cleared at once. The request, the decision, the reason and the SHA-256 stay. The page then says that the result and the code were removed.

The node keeps its own records in the bucket `federated-outputs`. It keeps a released result as its record of what left, with the review record (`<task id>.review.json`). It deletes a rejected result. The review record keeps the hash of the rejected result.

### If something goes wrong

- **The list is empty, but a study was submitted.** The Agent polls every minute, and a run takes some minutes. Wait, then reload the page. If the request does not arrive, ask your IT team to read the Agent's log.
- **Every page says that access is denied.** Your account does not have the role `data-egress-admin`, or the realm does not send the role. Ask your IT team.
- **"This decision is saved but hasn't reached the TRE yet."** The app sends the decision again every minute. To send it at once, select **Complete & Close**. Only the reviewer who made the decision can do this.
- **"This request was closed by the TRE and can't be decided".** The node withdrew the request. The message gives the reason. For example, the study was cancelled, or the saved result changed after registration. Nothing is released.
- **"The TRE refused this decision".** The Agent refused the decision for good. It is not sent again. Ask your IT team to read the Agent's log.
- **"The result and the researcher's code were removed from this app".** The retention period ended. The SHA-256 still identifies the result that was decided on.
- **The decision could not be completed.** If the decision was saved, it has not reached the node yet. Select **Complete & Close** again.

## Key files

| Component | Repository path |
|---|---|
| Agent (fetch, check, run, release, clean up) | `Agent/Agent.Api/DoFederatedTaskWork.cs` |
| Calls to the orchestrator | `Agent/Agent.Api/FederatedTasks/FederatedTaskClient.cs` |
| Input checks and dataset lookup | `Agent/Agent.Api/FederatedTasks/FederatedInputChecks.cs`, `Agent/Agent.Api/FederatedTasks/DatasetReader.cs` |
| Code scan and default rules | `Agent/Agent.Api/FederatedTasks/SemgrepCodeScanner.cs`, `Agent/Agent.Api/ScanRules/default.yaml` |
| Isolated run | `Agent/Agent.Api/FederatedTasks/DockerCodeRunner.cs` |
| Release signature and encryption | `Agent/Agent.Api/FederatedTasks/ReleaseSigner.cs`, `Agent/Agent.Api/FederatedTasks/Crypt4ghCipher.cs` |
| Registration with the Egress app | `Agent/Agent.Api/FederatedTasks/EgressReviewClient.cs` |
| Runner (`run-analysis`, dataset and schema checks) | `runner/src/run_analysis/`, `runner/README.md` |
| Review page | `Egress/Data-Egress-UI/Views/Data/GetEgress.cshtml` |
| Request list | `Egress/Data-Egress-UI/Views/Data/_EgressList.cshtml` |
| Decision delivery and retention | `Egress/Data-Egress-API/Services/FederatedDecisionDelivery.cs`, `Egress/Data-Egress-API/Services/FederatedReviewRetention.cs` |
| Single-server deployment | `deploy/single-server/`, `deploy/single-server/RUNBOOK.md` |
| Uploader guide and site settings | `docs/federated-tasks.md` ("Site setup", "Uploader guide", "Output approval") |

## Related Documentation

- **[Hospitals: Joining the Federated SPE](/en/federated-spe/hospitals)**: the obligations of every node, and what the reviewer checks.
- **[Installation](/en/federated-spe/installation)**: the full installation procedure.
- **[Operations Guide](/en/federated-spe/operations)**: daily operation, keys and updates.
- **[Help and Troubleshooting](/en/federated-spe/help)**: other problems.
- **[Researchers: Writing a Federated Study](/en/federated-spe/researchers)**: what the researcher's code does.
- **[SPE: Importing and Exporting Files](/en/lake-admin/spe/airlock)**: the export circuit for the combined result in the SPE.
