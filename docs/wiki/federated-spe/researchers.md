---
title: 'Researchers: Writing a Federated Study'
description: How to write, test and submit a federated analysis from your SPE, follow it and read its result.
published: true
date: 2026-12-16T00:00:00.000Z
tags: federated-spe
editor: markdown
dateCreated: 2026-12-16T00:00:00.000Z
---

# Researchers: Writing a Federated Study

This guide is for researchers who run a federated study. You do all your work in your SPE and in Lake Admin. You never use the orchestrator or a hospital's systems.

In a federated study, the data stays at each hospital. Your Python code goes to the hospitals and runs there. Only a small result that a reviewer at the hospital approves leaves the hospital. You receive one combined result, never a hospital's data.

## How a federated study works

1. **Request access.** In DAAMS, make a data request of the type federated study. The request names the hospitals and one dataset for each hospital.
2. **Get the data permit.** The HDAB approves the request and grants a data permit. The permit lists the hospitals and their datasets.
3. **Write and test your code in the SPE.** Your federated SPE has the same Python and libraries as the hospitals, and a synthetic copy of the data. The synthetic copy has the same columns and types as the real data.
4. **Submit the study in Lake Admin.** Lake Admin checks your code, then sends it to the orchestrator. The orchestrator checks your permit with DAAMS and sends a signed copy of the task to each hospital.
5. **Each hospital checks and runs your code.** The hospital scans the code, runs it on its own dataset in a locked container, and shows the result to its reviewer. The reviewer approves or rejects the result.
6. **The results are combined.** In a study with several hospitals, your `aggregate()` function combines the approved results. Small numbers in ACRO tables are withheld.
7. **The HDAB reviewer reviews the result** in Lake Admin. Only after this review does the result go to your SPE. A rejection at this step is final.
8. **Export, if you need to.** To take the result out of your SPE, use the existing export process (see [Importing and Exporting Files](/en/lake-admin/spe/airlock)).

```mermaid
flowchart LR
    R[You, in the SPE] -->|analysis.py| LA[Lake Admin]
    LA -->|study| O[Orchestrator]
    O --> A[Hospital A]
    O --> B[Hospital B]
    O --> C[Hospital C]
    A -->|approved result| G[Aggregator]
    B -->|approved result| G
    C -->|approved result| G
    G -->|combined result| H[HDAB reviewer in Lake Admin]
    H -->|approved| R
```

Rules that apply to every study:

- **Several hospitals.** A study that names two or more hospitals needs at least 2 approved results. The system does not send you a hospital's own result. You receive the combined result that your `aggregate()` produces, after the HDAB review.
- **One hospital.** A study can name one hospital. Then that hospital's result is released on its own, after the same checks as a combined result. `aggregate()` is optional in this case.
- **Deadline.** Each submission has a deadline: 7 days by default, and never later than the last day of your data permit. When the deadline passes, the hospitals that did not finish are stopped.
- **One open version.** Each submission of code to a study is a new **study version**. While a version is still running, you cannot submit a new one. Wait for it to end, or cancel it.
- **Your permit.** If the permit ends or is revoked before the result is combined, the study stops and nothing is combined.

## Write the code

Your analysis is one Python file, `analysis.py`. It has two functions:

| Function | Runs where | Gets | Returns |
|---|---|---|---|
| `site_analysis(df)` or `site_analysis(df, acro)` | At each hospital, on its dataset | `df`, the hospital's dataset as a pandas DataFrame. `acro`, an ACRO session, if you ask for one. | A dict with `n` and your values |
| `aggregate(results)` | Once, at the aggregator | `results`, a list of the dicts that `site_analysis` returned, one for each hospital that released | The combined dict, with `n` |

The smallest correct file:

```python
def site_analysis(df):
    return {"n": len(df), "mean_age": float(df["age"].mean())}


def aggregate(results):
    n = sum(r["n"] for r in results)
    return {"n": n, "mean_age": sum(r["n"] * r["mean_age"] for r in results) / n}
```

Write everything in this one file. You cannot import other files of your own. Put helper functions in the same file.

### The data that `site_analysis` gets

Each dataset has a `schema.json` next to its CSV file. The schema gives each column a type. `df` has these types:

| Type in `schema.json` | pandas type | Accepted values |
|---|---|---|
| `integer` | `Int64` | Digits with an optional sign, for example `-12` or `+7` |
| `number` | `Float64` | A decimal number with an optional exponent, for example `3`, `-1.5` or `2E-3` |
| `string` | `string` | Any text |
| `boolean` | `boolean` | `true` or `false`, in any case |

An empty cell is a missing value (`<NA>`) in every column type. Your code must handle missing values.

The synthetic copy in your SPE has the same `schema.json` as the hospitals' data. If your code works on the synthetic copy, the columns and types are correct for the hospitals too.

### What `site_analysis` returns

The return value must follow these rules:

- It is a dict with text keys.
- It can be saved as JSON: numbers, text, `True`/`False`, `None`, lists and dicts. NaN and infinity are not allowed. numpy numbers and arrays are changed to plain numbers and lists.
- It contains `n`, a whole number of 0 or more: the number of people the result is based on.
- Its size as compact JSON is 61,440 bytes (60 KiB) or less, with the ACRO tables included.

A result is a set of values, never a file. For a graph, return the data behind it (bins and counts, or points). Draw the graph in your SPE when you receive the result.

### What `aggregate` returns

`aggregate(results)` follows the same rules as `site_analysis`: a dict, JSON, `n`, and 61,440 bytes or less.

- **Several hospitals:** `aggregate` is required. If your code does not define `def aggregate(` at the top level of the file, Lake Admin cannot submit it (`aggregate_missing`).
- **One hospital:** `aggregate` is optional. Without it, the hospital's result is released as it is.
- `results` contains no hospital names. Do not rely on the order of the list.
- `aggregate` must work with any number of results from 2 upwards, and with one result if the study has one hospital.
- Make `n` the total number of people, usually `sum(r["n"] for r in results)`.

The aggregator first adds up the `n` of each hospital. If the total is less than the minimum (10 by default), the study is not combined (`small_numbers`) and your code does not run.

### ACRO tables

Use ACRO tables for counts, sums and means by group. The aggregator combines ACRO tables itself and checks them for small numbers **after** it combines them. A cell of 3 people at one hospital and 9 at another becomes a combined cell of 12, which is above the minimum and is not withheld.

The values you return in the dict do not get this check. The combined result marks them as "not checked", and the HDAB reviewer must check them by hand. Thus, an ACRO table is the better choice for any count by group.

To use ACRO, give `site_analysis` a second parameter. Do not import `acro`: the runner gives you the session.

```python
def site_analysis(df, acro):
    acro.crosstab(df.region, df.sex)                                   # counts
    acro.crosstab(df.region, df.sex, values=df.age, aggfunc="mean")    # means
    acro.pivot_table(df, index="sex", values="age", aggfunc="sum")     # sums
    return {"n": len(df)}
```

The aggregator can combine these tables:

- `acro.crosstab` with two grouping variables.
- `acro.pivot_table` with one `index` and no `columns`.
- One statistic: `count`, `sum` or `mean`.
- No `margins`. The aggregator adds the totals.

Any other ACRO output (a regression, a histogram, a median, several statistics, more grouping variables) stops the run with `invalid_result`.

What happens to the tables after they are combined:

- A cell with fewer than 10 people (the default minimum) is withheld. It shows as `null`, with its sum or mean.
- A table never has exactly one withheld cell. Otherwise you could calculate it from the total. The smallest released cell is withheld too (secondary suppression).
- Labels are sorted. The order never shows which hospital had a category.
- Count and sum tables get row, column and grand totals of the released cells only. Mean tables get no totals.

You do not get the ACRO tables in your `aggregate(results)`. The aggregator combines them separately and adds them to the result.

### Libraries

Your SPE has exactly the libraries that the hospitals have. Among them are pandas, numpy, scipy and statsmodels. The full list is in `/opt/app-root/share/federated/libraries.txt` in your SPE.

You cannot install packages. pip, uv and the other installers are removed, in the SPE and at the hospitals. A package that is not in the list does not exist at the hospital.

### What the hospitals do not allow

Your code runs with no network, a read-only file system and no privileges. Each hospital sets a time limit and a memory limit for the run.

Before the hospital reads any data, it scans your code with a set of rules. If a rule finds something, the hospital refuses the task (`unsafe_code`). The message names the rule and the line. The default rules refuse:

| Rule | What it refuses |
|---|---|
| `import-not-allowed` | Any import that is not on the allowed list: `pandas`, `numpy`, `scipy`, `statsmodels`, `math`, `statistics`, `collections`, `itertools`, `functools`, `operator`, `datetime`, `decimal`, `fractions`, `re`, `json`, `typing`, `dataclasses`, `enum`, `warnings`, and their submodules. `sklearn` and `matplotlib` are not on the list. |
| `dynamic-code` | Code made from text: `eval`, `exec`, `compile`, `__import__`, `importlib`, `globals`, `locals`, `vars`, `breakpoint`. Also `getattr`, `setattr` and `delattr`, unless you call them directly with a written-out name. Also names in double underscores (only `__name__` is allowed), and text that mentions Python internals or file functions. |
| `process-call` | Starting programs or using the operating system: `subprocess`, `os.system`, `fork`, `kill` and similar. |
| `file-access` | Reading or writing files: `open`, `pd.read_*`, `to_excel`, `to_pickle`, `np.load`, `np.save` and similar. `to_csv` and `to_json` are refused only when you give them a path. |
| `back-door` | Parts of the allowed packages that reach files, the system or compiled code, for example `numpy.ctypeslib`, `scipy.io`, `pandas.io` and `pd.HDFStore`. Also `df.query`, `df.eval` and `pd.eval`, unless you give them written-out text: `df.query("age > 40")` passes, `df.query(expr)` is refused. |
| `encoding-not-utf8` | A `coding:` line on line 1 or 2 that is not UTF-8. |

Comments such as `# nosemgrep` do not switch a rule off.

Some safe code is also refused. Write it in another way:

| Refused | Write instead |
|---|---|
| `df.os`, `df.sys` (a column read as an attribute) | `df["os"]`, `df["sys"]` |
| `json.load(...)` | `json.loads(...)` |
| `super().__init__()` and other double-underscore names | A plain function, or a dict |
| Text that contains `open(` or `x.os.` | Other text |

A hospital can use its own, stricter rules. The same code can then pass at one hospital and be refused at another. The check in your SPE uses the default rules.

## Work in a notebook

You can write your analysis in `notebook_analysis.ipynb` instead of `analysis.py`. Lake Admin always submits `analysis.py`, so you must convert the notebook first:

```sh
convert-notebook notebook_analysis.ipynb
```

The command writes `analysis.py` next to the notebook. It keeps only the code cells and removes:

- Cells with the tag `spe-only`. Use these cells to explore the synthetic data and try your functions.
- Markdown cells, outputs and execution counts.
- Line magics such as `%matplotlib`. `%time`, `%timeit` and `%prun` keep the statement after them. `%%time`, `%%timeit` and `%%capture` keep their cell body.

The command refuses a notebook that has `!` shell commands, `%pip`, `%conda`, `%%bash`, `%%sh` or another cell magic outside the `spe-only` cells. The message names the cell.

To tag a cell, open **View > Cell toolbar > Tags**, or use the property inspector.

`convert-notebook` replaces `analysis.py` only when the file is missing, was made by `convert-notebook`, or is still the unchanged template. To replace an `analysis.py` that you wrote by hand, add `--force`. After it writes the file, the command runs the same code checks as `check-analysis` and prints any problem. It does not run your code.

## Test your code on the synthetic data

Your federated SPE has:

- **The task folder.** Lake Admin reads `analysis.py` from this folder. When your SPE starts, it puts two templates there: `analysis.py` and `notebook_analysis.ipynb`. It never replaces a file that is already there.
- **The synthetic data folder.** It has one subfolder for each dataset of your study. Each subfolder has a CSV file and its `schema.json`.
- **Three commands:** `run-analysis`, `check-analysis` and `convert-notebook`.

To load the synthetic data in a notebook cell, use `load_synthetic()`. It loads the data the same way as a hospital does, so `df` has the same columns and types:

```python
from run_analysis.workbench import load_synthetic

df = load_synthetic()          # with more than one dataset: load_synthetic("<dataset>")
```

Keep this cell tagged `spe-only`. The import is not on the allowed list, so the hospitals would refuse it.

### Run `site_analysis`

1. Open a terminal in the task folder.
2. Run your code on a synthetic dataset:

   ```sh
   run-analysis --debug analysis.py <synthetic dataset folder> /tmp/a.json
   ```

3. Read `/tmp/a.json`. If `status` is `ok`, `result` holds the dict that your code returned. If `status` is `error`, `code` and `message` tell you what failed.
4. If your code raised an exception, read the full traceback that `--debug` writes to the terminal.

> `--debug` is for the synthetic data in your SPE only. A traceback can show data values. The hospitals never use `--debug`.
{.is-warning}

### Run `aggregate`

1. Run `site_analysis` on each synthetic dataset, as above. Write each result to its own file (`/tmp/a.json`, `/tmp/b.json`).
2. Put the results in one list:

   ```sh
   python3 -c 'import json,sys; print(json.dumps([json.load(open(f))["result"] for f in sys.argv[1:]]))' /tmp/a.json /tmp/b.json > /tmp/results.json
   ```

3. Run `aggregate` on the list, as the aggregator does:

   ```sh
   run-analysis --debug --aggregate analysis.py /tmp/results.json /tmp/pooled.json
   ```

4. Read `/tmp/pooled.json`.

With only one synthetic dataset, you can give the same result twice in step 2. That is what the check before submission does.

### Run the check before submission

Lake Admin runs `check-analysis` before it submits your study. Run it yourself first:

```sh
check-analysis --dataset <synthetic dataset folder> analysis.py
```

The command does these steps:

1. It makes sure that `site_analysis` is at the top level of the file, that the file is 262,144 bytes (256 KiB) or less, and that it is not the unchanged template.
2. It runs the hospitals' default code scan.
3. It runs `site_analysis` on the synthetic dataset.
4. If the file has `aggregate`, it runs `aggregate` on that result given once, then given twice.

Each run has a time limit: 5 minutes by default, set with `check-analysis --timeout <seconds>`.

| Output | Meaning |
|---|---|
| `analysis.py passed (dry run on <dataset>)` and `code_sha256 <hex>` | The code is ready to submit. |
| `no aggregate(): this code can only be used in a study with one hospital` | The file has no `aggregate`. |
| `aggregate() failed with one result: this code can only be used in a study with more than one hospital` | `aggregate` works with two results only. |
| `analysis.py passed (no dry run: ...)` | The synthetic data could not be used. This is a problem with the data, not with your code. |
| `the hospitals' code scan refuses this code: <rule> line <n>: ...` | Change the line that the rule names (see [What the hospitals do not allow](#what-the-hospitals-do-not-allow)). |
| Any other single line | The check failed. The line names the function and the line of `analysis.py`. |

## Submit your study

1. Make sure that the final code is in `analysis.py` in the task folder. If you work in a notebook, run `convert-notebook` again.
2. Run `check-analysis` and correct any problem.
3. In Lake Admin, ask to submit the study.
4. Lake Admin runs `check-analysis` in your SPE. If the check fails, Lake Admin shows the line and submits nothing.
5. If the check passes, Lake Admin sends `analysis.py` with its SHA-256 hash. If you change the file after the check, submit again.

The orchestrator can refuse a submission. Then no hospital receives anything:

| Message | What to do |
|---|---|
| A study with more than one hospital needs aggregate() | Add `aggregate(results)` to `analysis.py`. |
| The analysis file is too large | Make `analysis.py` 256 KiB or less. |
| The analysis file changed; submit it again | Submit again. |
| This data permit was not found / has expired / was revoked / has not started yet | Contact DAAMS about your permit. |
| This data permit does not cover this study's hospitals or datasets | Contact DAAMS. The study and the permit must name the same hospitals and datasets. |
| A version of this study is still running | Wait until it ends, or cancel it. |
| Try again later | The permit could not be checked, or the task could not be signed. Nothing was submitted. Try again later. |

## Follow your study

Lake Admin shows the state of your study version and the phase at each hospital.

**At each hospital:**

| Phase | What it means |
|---|---|
| `queued` | The hospital has not picked up the task yet. |
| `running` | The hospital checks and runs your code. |
| `waiting_for_output_approval` | The result waits for the hospital's reviewer. |
| `released` | The reviewer approved the result. It went to the aggregator, encrypted. |
| `rejected_by_input_checks` | The hospital refused the task before it ran. The error code says why. |
| `rejected_at_output_approval` | The reviewer rejected the result. The message is the reviewer's reason. |
| `failed` | The run failed. The error code says why. |
| `canceling`, then `canceled` | The study was stopped. The hospital closes the review and deletes the result. |

**For the whole study version:**

| Outcome | What it means |
|---|---|
| Running | Hospitals are still working. |
| `ready_for_aggregation` | Enough hospitals released. The results are being combined. |
| `result_ready` | The combined result is ready for the HDAB reviewer. |
| `incomplete` | Too few hospitals released a result, or the deadline passed first. There is no result. |
| `failed` | The results could not be combined. The error code says why. |
| `canceled` | The study was stopped: by you, by DAAMS's administrator, or because the permit was revoked or ended. |

An `incomplete` study is decided as soon as too few hospitals can still release. For example, in a study of three hospitals where two reject, the third is stopped.

You do not see how many people each hospital contributed. Only the HDAB reviewer sees this number, and a number below 10 is masked.

### Cancel a study version

1. In Lake Admin, open the study.
2. Cancel the running version.

The orchestrator stops the version at every hospital. A hospital that has not picked up the task drops it at once. A hospital that runs the task stops the run, closes the review and deletes the result. After a cancel, you can submit a new version at once.

## Read the result

The HDAB reviewer reviews the combined result in Lake Admin. If the reviewer approves it, the result goes to your SPE. If the reviewer rejects it, the decision is final.

The result is a JSON document. The important parts:

| Field | Contents |
|---|---|
| `result.value` | The dict that your `aggregate()` returned. In a study with one hospital, the dict that `site_analysis` returned. |
| `result.n` | The number of people. |
| `result.tables` | Your ACRO tables, combined. `cells` holds the values. A withheld cell is `null`. |
| `result.checks` | `minimum` (10), `withheldCells` (the number of withheld cells) and `valueChecked`, which is always `false`: the values in `result.value` had no automatic check. |
| `sites` | How many hospital results went in. It never says which hospitals. |
| `notes` | For a combined result: `duplicates_possible`. A person treated at more than one hospital can be counted more than once, because no person identifier crosses hospitals. |

To take the result out of your SPE, use the export process (see [Importing and Exporting Files](/en/lake-admin/spe/airlock)).

## If something goes wrong

No error message contains a value from the data. Messages name columns, line numbers, types and sizes.

- **At a hospital**, you see only the error code and a fixed message. You do not see the column, the line or the exception. To find the cause, run the same code with `run-analysis --debug` on the synthetic data.
- **In `aggregate()`**, a `code_error` gives the line of `analysis.py` that failed, for example `(analysis.py line 7)`. It does not give the exception.

| Code | Where | Cause | What to do |
|---|---|---|---|
| `unsafe_code` | Hospital, or aggregator | The code scan refused the code. At a hospital, the message names each rule and line. | Change the lines that the message names. Run `check-analysis` again. |
| `code_hash_mismatch` | Hospital | The file changed after its hash was taken. | Submit again. |
| `code_too_large` | Submission, or hospital | The file is larger than 256 KiB. | Make the file smaller. |
| `dataset_not_found`, `ambiguous_dataset`, `schema_not_found` | Hospital | The hospital does not have the dataset in the expected form. | Contact DAAMS. This is not a fault in your code. |
| `invalid_dataset`, `dataset_too_large`, `invalid_schema`, `schema_mismatch` | Hospital | The hospital's data or its `schema.json` is not correct. | Contact DAAMS. This is not a fault in your code. |
| `code_error` | Hospital, or aggregator | The file could not be imported, a function is missing, or a function raised an exception. | Run the code with `--debug` on the synthetic data. Look for values that the synthetic data does not have, for example empty groups or missing values. |
| `invalid_result` | Hospital, or aggregator | The return value is not a dict, cannot be saved as JSON, or has no valid `n`. Or an ACRO output cannot be combined. | Correct the return value. Use only the ACRO tables listed in [ACRO tables](#acro-tables). |
| `result_too_large` | Hospital, or aggregator | The result is larger than 61,440 bytes. | Return fewer values. |
| `timeout` | Hospital, or aggregator | The code ran longer than the time limit. | Make the code faster. |
| `out_of_memory` | Hospital, or aggregator | The code ran out of memory. | Use less memory, for example fewer copies of `df`. |
| `rejected_by_reviewer` | Hospital | The hospital's reviewer rejected the result. The message is the reason. | Read the reason. Change the code and submit a new version. |
| `small_numbers` | Aggregator | The released results contain fewer people in total than the minimum (10 by default). | The study cannot be combined. |
| `invalid_signature`, `image_not_approved`, `internal_error`, `run_failed`, `result_unreadable` | Any | A configuration or system fault. | Contact DAAMS. |

## Worked example

This example is the demo study `dev/federated/code/dm_control_admissions.py`. The question: among people with type 2 diabetes, are the people whose HbA1c is poorly controlled admitted to hospital for a complication more often?

Each hospital's dataset has one row per person, with columns such as `hba1c_last` (`number`), `hba1c_months_before` (`integer`), `admitted_12m` (`boolean`) and `admission_reason` (`string`).

`site_analysis` takes an ACRO session. It removes people without a recent HbA1c, puts each person in a band, makes one ACRO table and returns counts by band:

```python
def site_analysis(df, acro):
    # People without an HbA1c in the 12 months before the index date can't be placed in a band.
    df = df[df["hba1c_last"].notna() & (df["hba1c_months_before"] <= 12)].copy()
    df["hba1c_band"] = df["hba1c_last"].map(hba1c_band).astype(str)

    admitted = df[df["admitted_12m"]].copy()
    admitted["admission_reason"] = admitted["admission_reason"].astype(str)
    acro.pivot_table(admitted, index="admission_reason", values="age", aggfunc="count")

    bands = {}
    for label in HBA1C_BANDS:
        group = df[df["hba1c_band"] == label]
        bands[label] = {"people": int(len(group)), "admitted": int(group["admitted_12m"].sum())}
    return {"n": int(len(df)), "bands": bands}
```

Points to note:

- The code returns plain `int` values, not pandas numbers.
- The admissions by reason are an ACRO table, so the aggregator checks them for small numbers.
- The counts by band are in the dict. The HDAB reviewer checks them by hand.

`aggregate` adds up the counts and calculates the rates:

```python
def aggregate(results):
    bands = {}
    for label in HBA1C_BANDS:
        people = sum(r["bands"][label]["people"] for r in results)
        admitted = sum(r["bands"][label]["admitted"] for r in results)
        rate = round(100 * admitted / people, 1) if people else None
        bands[label] = {"people": people, "admitted": admitted, "admission_rate_pct": rate}
    ...
```

The rate is `None` when a band has no people. This prevents a division by zero.

In the demo, hospitals A and B approve their results and hospital C rejects its result. The study is combined from A and B: 2,399 people. The admission rates by band are 6.3%, 7.7%, 11.3% and 18.1%. The table of admissions by reason has 7 amputations, which is less than 10, so the cell is withheld. The smallest other reason (diabetic foot, 39) is withheld too, so the 7 cannot be calculated from the total.

## Related Documentation

- [Using your SPE](/en/lake-admin/spe/using-your-spe)
- [Importing and Exporting Files](/en/lake-admin/spe/airlock)
- [DAAMS](/en/lake-admin/daams)
- Repository: `runner/README.md` (the code contract and the commands), `docs/federated-tasks.md` (the complete flow and all error codes), `dev/federated/README.md` ("Code-scan rules")
