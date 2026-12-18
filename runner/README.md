# Runner image (`federated-runner`)

The image that a researcher's Python code runs in at the hospital. The
researcher writes and tests the code in their SPE, a Jupyter notebook that
`spms-spe-operator-go` starts. At the hospital, the reference Agent starts a
locked-down Docker container from this image to run the code. Hospitals that
run OpenShift will need a run starter for their platform (a version of the
same operator that starts a locked-down pod); that is future work. The
image must have the same Python and libraries as the SPE notebook, plus one
command, `run-analysis`, and no package installers.

The image is built on the research environment's `jupyter-acro`, the SPE's own image, without
the parts only a researcher at a notebook uses: the same Python 3.12, the same
libraries at the same versions, and ACRO 1.1.0 with the research environment's thresholds. See
"Base image" below.

The Agent runs this image for a federated code task. It starts a Docker
container with the restrictions under "Isolation" (see
[`docs/federated-tasks.md`](../docs/federated-tasks.md), "Running a code task",
and [`dev/federated`](../dev/federated/README.md)). A run starter for
OpenShift must start the pod with the same restrictions.

## Command

```sh
run-analysis [--debug] <code.py> <dataset dir> <result.json>
```

`--debug` also prints the full traceback of a failure in the researcher's
code to stderr. Use it only in the SPE, against synthetic data: a traceback
can contain data values. `result.json` is the same with or without it. The
hospital never passes `--debug`; the Agent, not the researcher, sets the
command.

The wrapper does these steps in order. If a step fails, it writes an error
result and stops.

1. Find the one `.csv` file and `schema.json` in the dataset directory.
2. Check that the CSV is not larger than 256 MiB.
3. Read the CSV as UTF-8 with a header row. A byte-order mark (from Excel's
   "CSV UTF-8" export) is allowed. Blank lines are skipped, except in a
   one-column file, where an empty line is an empty cell (blank lines at the
   end of the file are still skipped). Every row must have as many fields as
   the header. A file that cannot be read gives `invalid_dataset`.
4. Check the CSV against `schema.json`: the same column names in the same
   order, and every value is of the column's type. Then convert the columns
   to those types.
5. Import `code.py` and call `site_analysis(df)`, or `site_analysis(df, acro)`
   with a federated ACRO session when the function takes two positional
   parameters (see "ACRO tables").
6. Check the return value (see below), and collect ACRO's evidence.
7. Write `result.json` with the SHA-256 of the CSV bytes.

The researcher's file must define:

```python
def site_analysis(df):  # df is a pandas DataFrame with typed columns
    return {"n": len(df), "mean_age": float(df["age"].mean())}
```

The code is one file. It can import the image's libraries, but not other
files of your own: put helper functions in the same file. (`run-analysis`
starts Python in isolated mode, so `from helpers import x` fails in the SPE
the same way it would at the hospital.)

The return value must be a dict with string keys that can be written as JSON
(no NaN or infinity). It must contain `n`, a non-negative integer: the number
of people the result is based on. Its compact UTF-8 JSON must be 61,440 bytes
(60 KiB) or less. numpy numbers and arrays are converted to plain numbers and
lists.

## ACRO tables

A table built with ACRO is pooled and checked for small numbers by the
aggregator, after the hospitals' results are combined. Values in the returned
dict are pooled by `aggregate()` and are not checked for small numbers; the
pooled result marks them so (see "Pooling the results" in
`docs/federated-tasks.md`).

To use ACRO, take a second parameter. The runner passes an ACRO 1.1.0 session
in federated mode: it records the counts and sums behind each table, applies no
rule and withholds nothing at the hospital.

```python
def site_analysis(df, acro):
    acro.crosstab(df.region, df.sex)                                   # counts
    acro.crosstab(df.region, df.sex, values=df.age, aggfunc="mean")    # means
    acro.pivot_table(df, index="sex", values="age", aggfunc="sum")     # sums
    return {"n": len(df)}
```

A function with one parameter runs as before; `acro` is never imported for it.

The tables that can be pooled: `acro.crosstab` with two grouping variables, or
`acro.pivot_table` with one (`index`, no `columns`), with one statistic out of
`count`, `sum` and `mean`, without `margins` (the aggregator adds the totals).
Any other ACRO output (a regression, a histogram, a median, several statistics,
more grouping variables) fails the run with `invalid_result`, naming the
output's position, so a table is never silently left out.

The evidence is written next to `result`, one entry per table, in ACRO's order:

```json
"acro": {"tables": [
  {"method": "crosstab", "statistic": "mean", "rows": ["north", "south"], "columns": ["F", "M"],
   "count": [[67, 50], [2, 1]], "sum": [[3270.1, 2369.2], [101.0, 121.0]]}
]}
```

`rows` and `columns` are the table's labels as text. `count` holds whole
numbers; `sum` is there for `sum` and `mean` (a cell with no people has sum 0).
The returned dict and the evidence together must be 61,440 bytes or less.

## Pooling: `aggregate(results)`

```sh
run-analysis [--debug] --aggregate <code.py> <results.json> <result.json>
```

The orchestrator runs this once the hospitals have released their results (see
"Pooling the results" in `docs/federated-tasks.md`). `results.json` is a JSON
array with one item per hospital that released a result: the dict its
`site_analysis` returned. It holds no hospital names. The same file defines
both functions. `aggregate` must work with one result too if the study has one
hospital. A study with
only one hospital may leave it out: the orchestrator then releases that
hospital's result as it is, after the same checks, and runs no code.

```python
def aggregate(results):  # a list of the dicts site_analysis returned
    n = sum(r["n"] for r in results)
    return {"n": n, "mean_age": sum(r["n"] * r["mean_age"] for r in results) / n}
```

The return value has the same rules as `site_analysis`'s (a dict, JSON, `n`,
61,440 bytes at most), and failures are reported the same way, with
`aggregate` in the message. The output has no `datasetSha256`. A
`results.json` that cannot be read or is not a list of dicts gives
`invalid_dataset`. Results are values, never files: for a graph, return the
data behind it (bins and counts, points) and draw it in the SPE.

Try `aggregate` in the SPE before you submit. `check-analysis` (see "In the
researcher's SPE") does this on one synthetic dataset, with its result given
once, then twice. To try it on several, run `site_analysis` on two or more synthetic
datasets, put the dicts it returned in a JSON array, and run
the orchestrator's command on it:

```sh
run-analysis analysis.py synth_a/ /tmp/a.json   # repeat for each synthetic dataset
python3 -c 'import json,sys; print(json.dumps([json.load(open(f))["result"] for f in sys.argv[1:]]))' /tmp/a.json /tmp/b.json > /tmp/results.json
run-analysis --debug --aggregate analysis.py /tmp/results.json /tmp/pooled.json
```

`--debug` prints the full traceback, which the orchestrator never shows. At the
orchestrator, a failure is reported only as its code, plus the line of your file
for `code_error` (for example "aggregate() could not be imported, is missing, or
raised an exception (analysis.py line 7)").

## `schema.json`

```json
{"columns": [{"name": "age", "type": "integer"}, {"name": "sex", "type": "string"}]}
```

The types are `integer`, `number`, `string` and `boolean` (`true` or `false`,
any case). The pandas dtypes are `Int64`, `Float64`, `string` and `boolean`.
An empty cell is allowed in every column and becomes a missing value. An
`integer` is ASCII digits with an optional sign (`-12`, `+7`). A `number` is a
plain decimal with an optional exponent (`3`, `-1.5`, `.5`, `2E-3`). Spaces,
digit underscores (`1_000`), a trailing dot (`5.`), other digits and `nan` or
`inf` are not accepted. String cells may be as long as the file.

## `result.json`

```json
{"status": "ok", "datasetSha256": "<hex>", "n": 120, "result": {"n": 120, "mean_age": 41.2}}
{"status": "error", "datasetSha256": "<hex>", "code": "schema_mismatch", "message": "column 'age', line 7: not an integer"}
```

An error result has `datasetSha256` only when the CSV was read.

| Code | Cause |
|---|---|
| `dataset_not_found` | No `.csv` file in the dataset directory, or no directory. |
| `ambiguous_dataset` | More than one `.csv` file. |
| `dataset_too_large` | The CSV is larger than 256 MiB. |
| `invalid_dataset` | The CSV cannot be read, is empty, is not UTF-8, is not valid CSV, or a row has the wrong number of fields. |
| `schema_not_found` | No `schema.json`. |
| `invalid_schema` | `schema.json` cannot be read, is not valid, has an unknown type or names a column twice. |
| `schema_mismatch` | The CSV columns are not the schema's, or a value is not of its column's type. |
| `code_error` | The researcher's file could not be imported, has no `site_analysis` (or `aggregate` with `--aggregate`), or the function raised an exception (also `sys.exit`). |
| `invalid_result` | The return value is not a dict, cannot be written as JSON, or has no valid `n`; or an ACRO output cannot be pooled (see "ACRO tables"). |
| `result_too_large` | The return value, with its ACRO evidence, is larger than 61,440 bytes. |
| `internal_error` | ACRO is missing from the image (only for `site_analysis(df, acro)`). The hospital's Agent reports it as `invalid_result`; the runner's message is in the Agent log. |

No message contains a value from the dataset. Messages name columns, line
numbers, types, sizes and file names. When the header differs from the
schema, the message repeats only the names that are schema columns and counts
the others (`found [age, +1 unknown]`): a file with no header row, or a line
above it, would otherwise put data in the message. Line numbers are lines in the
file, counting blank lines and lines inside quoted cells. For an exception, the message gives only
its type and the line in the researcher's file
(`site_analysis raised KeyError at analysis.py line 2`), because the
exception text can contain data values.

Exit code: 0 when `result.json` was written (ok or error), 2 for wrong
arguments, 1 when `result.json` could not be written. A failure of the wrapper
itself that it cannot report (for example running out of memory while parsing)
also ends without `result.json`; whatever runs the image treats a missing file
or a non-zero exit as a failure.

## Isolation

The image runs as user 1001 by default. On OpenShift the pod runs as a random
user ID in group 0, so `/outputs` is writable by group 0.

The isolation comes from whatever starts the run (the Agent's Docker run, or a
pod on OpenShift), not from the image. A pod must have:

- `readOnlyRootFilesystem: true`, non-root, no privilege escalation;
- a NetworkPolicy that denies all ingress and egress;
- the dataset as a read-only volume;
- `/outputs` as the only writable volume that is kept;
- a writable scratch `/tmp` (an `emptyDir`, discarded with the pod). matplotlib,
  `tempfile` and joblib need it; the image points `TMPDIR` and `MPLCONFIGDIR`
  there;
- enough memory for the dataset: parsing peaks at about 25 times the CSV size
  (1.5 GiB for 64 MiB), so about 6 GiB for a file at the 256 MiB limit.

`runner/test.sh image` checks the same things with `docker run --network none
--read-only --tmpfs /tmp`, as a stand-in for the pod.

The researcher's code can write anything to stdout and stderr, for example
`print(df)`. Only `result.json` is kept free of data values. Whatever runs the
image must not keep or return the container's logs. The Agent's Docker runs use
the log driver `none`, so stdout and stderr are discarded, and the Agent reads
only `/outputs/result.json` (at most 65,536 bytes). Any other run starter must
do the same.

The Agent's Docker run also has no network, a read-only root file system, user
`1001:0`, all capabilities dropped, `no-new-privileges`, at most 256 processes,
swap off, and limits for CPU, memory and `/tmp` from the task and the TRE's
settings. An `fsize` ulimit caps every file the code writes at the `/tmp`
allowance. Many smaller files can still fill the host's disk through
`/outputs`, because a Docker volume has no size limit. That is a known limit:
a size-limited volume, or a pod's limits, would close it.

pip, uv, micropipenv, virtualenv, and the pip and setuptools wheels that
`ensurepip` uses are removed, so code cannot install packages. The list of
installed libraries is in `/opt/runner/libraries.txt` in the image.

Known limit: the researcher's code runs in the same Python process as the
wrapper, so it can change the wrapper's behaviour, for example write
`result.json` itself. Output approval still sees the file before it leaves the
hospital.

## Try it

```sh
runner/test.sh image   # builds jupyter-acro, the runtime image and the runner, then checks the runner
. images/versions.env
docker run --rm --platform linux/amd64 --network none --read-only --tmpfs /tmp \
  -v "$PWD/runner/examples:/in:ro" -v "$PWD/out:/outputs" \
  federated.local/spms-datalake/federated-runner:$RUNNER_VERSION run-analysis /in/analysis.py /in/cohort /outputs/result.json
```

`out/` must exist and be writable by user 1001 (for example `chmod 0777 out`).

The federated SPE workbench has `run-analysis`, `check-analysis` and
`convert-notebook` (`images/sync-workbench.sh` copies them in), so the same
command works there against synthetic data:

```sh
run-analysis analysis.py ./synthetic/cohort ./result.json
```

## In the researcher's SPE

The package also has two commands and two templates for the researcher's SPE.
The hospital image doesn't install the commands. A federated SPE runs the
federated workbench, `spe-workbench-jupyter-acro-federated`, built in the research
environment's image repo (`jupyter-acro-federated/`) on top of `jupyter-acro`:

- **The same libraries as the runner**, plus the notebook parts the runner
  leaves out, and **no package installation** (pip, uv, micropipenv,
  virtualenv and ensurepip are removed), so code that needs a package the
  hospitals don't have fails in the SPE too. The list is in
  `/opt/app-root/share/federated/libraries.txt`.
- **The task folder:** the research environment names the study's task folder in
  `FEDERATED_TASK_DIR` and the synthetic data's folder (one subfolder per
  dataset, each with its CSV and `schema.json`) in `FEDERATED_SYNTHETIC_DIR`.
  The research environment can change both names; they are set only in
  `src/run_analysis/workbench.py`. When JupyterLab starts, the templates are
  copied into the task folder, and a file already there is never replaced.
  Without the variables nothing is copied, the workbench logs why
  (`run_analysis: no templates placed: ...`), and the commands need their
  paths. Hidden folders in the synthetic data's folder (Jupyter's
  `.ipynb_checkpoints`) are not datasets.
- **How the tools get there:** `images/sync-workbench.sh <images repo>` copies
  this package, the command wrappers, the library lister, the Agent's default
  scan rules and its pinned Semgrep into the images repo's
  `jupyter-acro-federated/federated/`. `images/check-workbench-copy.sh` (run by
  `runner/test.sh`) fails when the copy at the submodule's tag differs from
  this repo's, when that tag has no workbench folder, or when the submodule is
  not checked out at `SPMS_TAG` with no local changes. So a change here ships
  to SPEs only through an images-repo PR, a new tag and the submodule moved to
  it. `images/check-workbench.sh <image>` checks a built workbench against the
  runner: the same libraries (less the notebook parts) and the same
  `result.json` on the example analysis, every key and its type included.

- `templates/analysis.py` and `templates/notebook_analysis.ipynb` (in
  `src/run_analysis/`): what every SPE starts with. Comments explain the flow
  and what the two functions get and return. Both functions raise
  `NotImplementedError` until the researcher writes them. The notebook's
  exploration cell (tagged `spe-only`) loads the synthetic data with
  `load_synthetic()`, the way a hospital loads its dataset, so `df` has the
  columns and types `site_analysis` gets.
- `convert-notebook [--force] [<notebook.ipynb> [<analysis.py>]]` (without a
  path: `notebook_analysis.ipynb` in the task folder) writes
  `analysis.py` (by default next to the notebook) from the notebook, the same
  bytes every time:
  - only code cells are kept; cells tagged `spe-only`, markdown cells, outputs
    and execution counts are left out;
  - `!` shell commands (also `x = !ls`), `%pip`, `%conda`, `%sx`, `%system`,
    `%%bash`, `%%sh`, `%%script`, `%%system` and any other cell magic refuse
    the notebook, naming the cell; `%%time`, `%%timeit` and `%%capture` keep
    their body; `%time`, `%timeit` and `%prun` keep the statement after them;
    other line magics are removed. As in Jupyter, a cell magic counts only on
    the first non-blank line of a cell (elsewhere it refuses the notebook), and
    `%` and `!` count only at the start of a logical line: inside a string,
    brackets or after a backslash they are Python and are kept;
  - line endings and trailing spaces are normalised, cells are separated by two
    blank lines, and the first line says the file was generated
    (`# Generated from <notebook> by convert-notebook. Edit the notebook, not this file.`);
  - it overwrites `analysis.py` only if the file is missing, was generated, or
    is still the untouched template; a hand-written file needs `--force`;
  - after writing, it runs the code checks of `check-analysis` and prints any
    problem (exit 1, the file stays written), or that the code can only be used
  in a study with one hospital (no `aggregate`). It runs no code.
- `check-analysis [--dataset <dir>] [--timeout <seconds>] [<analysis.py>]`
  (without a path: `analysis.py` in the task folder) is what DAAMS runs before
  it submits (see `docs/federated-tasks.md`, "Before submission: what DAAMS
  runs in the researcher's SPE"). It checks
  that the code defines `site_analysis` at the top level, is at most 262,144
  bytes and isn't the unfilled template. Then it runs the hospitals' default
  code scan, the Agent's pinned Semgrep with `Agent/Agent.Api/ScanRules/default.yaml`
  (`/opt/semgrep` and `/opt/app-root/share/federated/scan-rules.yaml` in the
  workbench): a finding fails the check with the hospital's own words
  (`the hospitals' code scan refuses this code: import-not-allowed line 1:
  ...`). The code is scanned as `analysis.py`, whatever the file is called,
  as the Agent does. In the workbench, a missing Semgrep or rule file fails
  the check; elsewhere (a developer's machine) it prints `no code scan: ...`
  and goes on. A hospital with its own rules can still refuse more. With
  `--dataset`, it runs `site_analysis` on that synthetic dataset with
  `run-analysis`, then, if the code defines `aggregate` at the top level,
  `aggregate` on the result given once and then twice, each within the
  timeout (default 300 seconds). Exit 0 prints `analysis.py passed (...)` and
  `code_sha256 <hex>`, with a line between them when the code has no
  `aggregate`: it can then only be used in a study with one hospital (intake
  refuses it for a study with more), or when `aggregate` fails with one result
  but passes with two: it can then only be used in a study with more than one
  hospital. Exit 1 prints one line saying what failed. A synthetic dataset that can't be read or doesn't match
  its schema skips the dry run (exit 0, `no dry run: ...`): it's the data's
  fault, not the code's.

```sh
convert-notebook notebook_analysis.ipynb
check-analysis --dataset ./synthetic/cohort analysis.py
```

## Tests

```sh
runner/test.sh          # unit tests, then image checks
runner/test.sh unit     # unit tests only; extra arguments go to pytest (-k dataset)
runner/test.sh image    # build the image and check isolation
```

The unit tests run in a `test` stage of the Dockerfile, on the image's own
Python and pandas. The image checks run the example locked down, and check
that the installers are gone, the user is 1001, a random user in group 0 can
write `/outputs`, Python is 3.12, ACRO has the research environment's thresholds, code can neither
open a network connection nor change the dataset, matplotlib, numpy, scipy and
scikit-learn import under a read-only root file system, and the library list
equals `images/expected-libraries.txt`. Both first build the runner's
base with `images/build.sh` (see "Base image").

The image is amd64 only. On Apple silicon, Docker runs it under emulation.

## Base image

Three images, each built from the one before, each with a name it keeps:

| Image | Name | Built from |
|---|---|---|
| `jupyter-acro` | `<registry>/spms-datalake/spe-workbench-jupyter-acro:<SPMS_TAG>` | `jupyter-acro/` in the `spms-spe-workbench-images` repo at that tag (submodule `upstream/spms-spe-workbench-images`): the Open Data Hub 2025b workbench image (Python 3.12) by digest, plus ACRO 1.1.0 with the research environment's thresholds. It is the image the researcher's SPE runs. |
| The runtime image | `<registry>/spms-datalake/spe-runtime-jupyter-acro:<SPMS_TAG>` | `jupyter-acro-runtime/` in the same repo: `jupyter-acro` less the Jupyter server, JupyterLab, the kernel and their extensions (its `removed-packages.txt` lists all 23 packages) |
| The runner | `<registry>/federated-runner:<RUNNER_VERSION>` (the dev stack builds it as `federated.local/spms-datalake/federated-runner:<RUNNER_VERSION>`) | the runtime image, plus `run-analysis`, less every package installer |

`<registry>` is where the images are published, which the research environment decides. For local
builds it is `federated.local`: `FEDERATED_REGISTRY` in `images/build.sh` and
`runner/test.sh`, fixed on the dev stack. Tasks, Submission's
`ApprovedRunnerImages`, each hospital's `ApprovedImages` and the task
signatures all use the runner's full name. Outside Development, Submission
logs a warning while `ApprovedRunnerImages` still holds the `federated.local`
image, which no hospital can pull. `SPMS_TAG`, the thresholds and
`RUNNER_VERSION` are set in one place, `images/versions.env`. A version is
never reused: the runtime image takes `jupyter-acro`'s tag, and every change of
the runner or of its base gives the runner a new version.

The runner's `Dockerfile` takes its base as the build argument `BASE_IMAGE`:

- Locally (the dev stack, the tests), `images/build.sh` builds `jupyter-acro`
  and the runtime image from the submodule, after `images/check-source.sh` has
  checked that the submodule is at `SPMS_TAG` with no local changes. The
  runner is built on that with `ALLOW_UNPINNED_BASE=1`. These are the same
  inputs as the SPE's image, not the same bytes: the published images have
  other digests.
- A runner that is published is built on the published runtime image by
  digest:
  `--build-arg BASE_IMAGE=<registry>/spms-datalake/spe-runtime-jupyter-acro@sha256:<digest>`.
  The build refuses a `BASE_IMAGE` without `@sha256:` unless
  `ALLOW_UNPINNED_BASE=1`.

The submodule's URL points to the supplier's private repository, and a copy of
this repository handed over without it has an empty `upstream/spms-spe-workbench-images`.
To build the images from source there, point the submodule at the research
environment's own workbench images repository, at the same `SPMS_TAG`. A deployment does not
need the submodule: it uses the published runner by digest.

ACRO's thresholds come from the base. `images/versions.env` holds the SHA-256
of `jupyter-acro/thresholds.yaml` at `SPMS_TAG` (`SPMS_THRESHOLDS_SHA256`) and
its `safe_threshold` (`SPMS_SAFE_THRESHOLD`, 10). `images/check-source.sh`
checks both against the submodule, and the image checks compare ACRO's
`default.yaml` in the image with the SHA-256. `run-analysis` starts ACRO in
federated mode, which records the evidence and applies no rule, so the research
environment's `federated: false` default changes nothing at the hospital. The aggregator
applies the rules after pooling, with its own `SmallNumberMinimum`; its
default, and the orchestrator's, equal `SPMS_SAFE_THRESHOLD` (the Agent's and
Submission's tests check it). A deployment that sets `SmallNumberMinimum` must
keep it equal too.

### Moving to a new `SPMS_TAG`

1. Check out the new tag in `upstream/spms-spe-workbench-images` and commit
   the submodule.
2. In `images/versions.env`, set `SPMS_TAG`, a new `RUNNER_VERSION`, and
   `SPMS_THRESHOLDS_SHA256` and `SPMS_SAFE_THRESHOLD` from the tag's
   `jupyter-acro/thresholds.yaml`. Copy the file to `dev/federated/.env`.
   If `safe_threshold` changed, change both `DefaultSmallNumberMinimum`
   constants (the Agent's and Submission's `FederatedTaskSettings`).
   Nothing else names the version: the dev stack's Compose file gives
   Submission and the Agents the runner image from `RUNNER_VERSION`, and
   the tests that run the image read it from `images/versions.env`.
3. Run `images/build.sh`, then `images/list-expected-libraries.sh`, and
   commit `images/expected-libraries.txt`: `jupyter-acro`'s libraries less
   the removed packages and the installers. Pass the image the SPE runs, by
   digest, to take the list from it instead of the local build.
4. Run `runner/test.sh`. It fails if a removed package is gone from the new
   tag, if an installer survives, or if the runner's libraries differ from
   `images/expected-libraries.txt`.
5. After the change is merged, publish the new version (see "Publishing the
   runner").

### Moving to a new runtime image digest

When a runtime image is published, or republished under the same tag, build
the runner with `BASE_IMAGE=<name>@sha256:<new digest>` and a new
`RUNNER_VERSION`, then run `runner/test.sh image` against it. The image's
library list must still equal `images/expected-libraries.txt`.

### Publishing the runner

Sites pull the runner from the project's image registry:
`<registry>/<repository>:<RUNNER_VERSION>`. The project publishes it from
`main`, on any CI that can run Docker and reach the registry, with two
commands:

1. `runner/test.sh` builds the runner on `jupyter-acro` from the submodule at
   `SPMS_TAG` and checks it (the workbench drift check, the unit tests and the
   image checks). The submodule must point to the research environment's
   workbench images repository.
2. `images/publish-runner.sh <registry>/<repository>`, after `docker login
   <registry>` with an account that may push, publishes it and prints the name
   with its digest. It stops if that `RUNNER_VERSION` is already published: a
   published version is never replaced. `--check` only checks that.

Make sure first that `main` has the new `RUNNER_VERSION` in
`images/versions.env`. Sites approve the printed name with its digest (on the
single-server deployment, `RUNNER_IMAGE` in `site.env`).

Published versions. A site approves the full name with its digest
(Submission's `ApprovedRunnerImages`, each Agent's `ApprovedImages`), and
DAAMS puts the same value in each task's executor `image`:

| Version | Base (`SPMS_TAG`) | Name with digest | Published |
|---|---|---|---|
| 2.0.1 | `spe-runtime-jupyter-acro` 1.2.1 | `<registry>/federated-runner:2.0.1@sha256:e5d407c1afc4fae0cbb68f1ee42dd3fe1aa00f99a99011f866549f56fa1d2cdd` | 9 Dec 2026 |

Add a row for each new version, from the name with its digest that the release prints.

On GitHub, the workflow `.github/workflows/release-runner.yml` runs those two
commands (Actions > "Release the runner image" > Run workflow, on `main`), and
the job summary gives the name with its digest. It needs this setup once, by a
repo admin:

1. In this repo, make an environment named `release` (Settings >
   Environments) and limit it to the `main` branch.
2. Add these variables to it: `RUNNER_REPOSITORY` (`<registry>/<repository>`),
   `WORKBENCH_IMAGES_SSH_URL` (the workbench images repository's SSH address)
   and, if the job needs a runner other than `ubuntu-latest`, `RELEASE_RUNS_ON`.
3. Add an account that may push to the registry, as the secrets
   `HARBOR_USERNAME` and `HARBOR_PASSWORD` (any registry; the names are kept
   from the first one used).
4. Give the workflow read access to the workbench images repository. On your
   machine, make a key pair:

   ```sh
   ssh-keygen -t ed25519 -N '' -C 'federated-spe-tre-agent release workflow' -f /tmp/spms-images-deploy
   ```

5. In the workbench images repository, add `/tmp/spms-images-deploy.pub` as a
   deploy key (Settings > Deploy keys). Keep "Allow write access" off.
6. Add the private key to the environment, then remove both files:

   ```sh
   gh secret set SPMS_IMAGES_DEPLOY_KEY --env release -R <owner>/federated-spe-tre-agent < /tmp/spms-images-deploy
   rm /tmp/spms-images-deploy /tmp/spms-images-deploy.pub
   ```

7. Make sure that the CI runner the job uses (`RELEASE_RUNS_ON`) has enough
   disk for the 7 GB images.

The workflow checks the submodule's host key against GitHub's: for a
workbench images repository elsewhere, change the `known_hosts` line. To
replace a key or the registry account, do the same steps again with new
values, then remove the old deploy key from the workbench images repository.

### Libraries

The runner has exactly the libraries in `images/expected-libraries.txt`:
`jupyter-acro`'s less the removed packages and pip, uv, micropipenv and
virtualenv (`runner/test.sh` checks it). The same list is in
`/opt/runner/libraries.txt` in the image. Among them, at tag `1.2.1`: pandas
2.3.3, numpy 2.3.5, scipy 1.16.3, statsmodels 0.15.0, scikit-learn 1.7.2,
matplotlib 3.10.8, plotly 6.3.1, pyarrow 21.0.0, lifelines 0.30.3 and ACRO
1.1.0. seaborn is not in the SPE's image, so not here either. The code scan
allows fewer than this (see "Code scan" in `docs/federated-tasks.md`).

The images are large: the runtime image and the runner are about 7 GB each,
nearly all of it the Open Data Hub workbench image. A hospital pulls it once
per version.

Researcher code must use only these libraries. A package that the researcher
installs in the SPE notebook does not exist at the hospital.
