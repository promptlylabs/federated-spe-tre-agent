# Proposal: withhold small numbers when hospital results are pooled

| | |
|---|---|
| Status | First delivery built, with encryption to the aggregator and the audit trail; section 10 lists the next deliveries, among them the dominance and p% rules |
| Date | 2026-11-27 |
| Scope | Federated SPE: hospitals, orchestrator and aggregator |

## 1. Summary

A result that is based on very few patients can identify those patients. Today, only the reviewer at each hospital can stop such a result, by eye.

This proposal uses ACRO, the output-checking tool that the specification's statistical disclosure control item (Dev 09) adds to the SPE, in its **federated mode**, and applies the small-number rules **after** the hospital results are pooled:

1. At each hospital, the researcher's code builds its tables with ACRO. ACRO records the counts and totals behind each table. Nothing is withheld at the hospital.
2. The reviewer at each hospital approves or rejects the result in the Egress app, as today. The reviewer also sees the `aggregate()` function that will combine the result with the results of the other hospitals.
3. The aggregator adds the ACRO evidence of all hospitals together. Then it applies the small-number rules to the **pooled** tables and withholds each cell that fails.
4. Values that ACRO did not produce go to the researcher only after the export reviewer has reviewed them, marked "not checked for small numbers".

A cell of 3 patients at one hospital and 9 at another becomes a pooled cell of 12. The pooled cell is safe to release, so the researcher gets it. A rule at each hospital would withhold the 3, and the pooled figure would be wrong.

This design needs a base of trust between the hospitals and the aggregator, because the aggregator sees each hospital's counts before they are pooled. Section 6 gives the conditions of that trust.

## 2. The problem

The researcher's code runs at each hospital and returns a result. The result can contain any numbers that the code calculates. Some of these numbers can disclose a person:

- A count of 1 or 2 patients in a category, for example "2 patients in the south region with diagnosis X".
- A mean of a very small group. The mean age of 2 patients nearly gives their ages.
- A total that one person dominates. If one patient has 90% of the cost, the total discloses that patient's cost.

The usual protection in a Trusted Research Environment (TRE) is statistical disclosure control (SDC). SDC applies fixed rules to each output before it is released, and a trained person reviews the output.

## 3. ACRO

ACRO (Automatic Checking of Research Outputs) is a Python library from the SACRO project, funded by DARE UK. Dev 09 adds ACRO to the SPE image in a fixed version. The hospital runner image uses the same version. Under Dev 09, ACRO is optional for the researcher, and an output without ACRO follows the manual review. The research environment's `jupyter-acro` sets ACRO 1.1.0's thresholds in its `thresholds.yaml` (`safe_threshold` 10); the hospital runner is built on it, and the aggregator's minimum (`SmallNumberMinimum`, default 10) matches.

The researcher builds tables through ACRO, not directly through pandas. The functions have the same arguments as the pandas functions:

```python
table = acro.crosstab(df.region, df.sex)                                  # counts
means = acro.crosstab(df.region, df.sex, values=df.age, aggfunc="mean")   # a statistic per cell
```

Because ACRO calculates each table, it knows how many people are behind each cell. ACRO's rules, with its default values:

| Rule | Default | Applies to |
|---|---|---|
| Minimum threshold | at least 10 people in each cell | counts, and statistics per cell |
| Zeros | a zero count is disclosive | counts |
| Dominance (n, k) | the 2 largest values must be less than 90% of the cell total | sums and means |
| p% rule | the smaller values must be at least 10% of the largest value | sums and means |

ACRO has two modes:

- **Standalone mode** applies the rules where the data is. It can withhold the failing cells and recalculate the totals. It marks each table "pass", "review" or "fail" for the reviewer.
- **Federated mode** does not apply the rules where the data is. It writes the **evidence** for each table: the counts, sums and largest values per cell. A trusted aggregator then applies the rules to the evidence from all sites together.

ACRO 1.1.0 was run on test data to confirm this behavior. ACRO 1.1.0 writes the federated evidence, but it does not include the aggregator. The federated SPE's aggregator applies ACRO's rules itself, with the same thresholds.

## 4. Security of a result, from start to end

### At the hospital

1. **Checks before the code runs.** The hospital scans the code with its own rules. The code runs in an isolated container with no network. (These controls exist today.)
2. **ACRO in federated mode.** The researcher builds tables with ACRO. ACRO records the evidence behind each table. Nothing is withheld at the hospital, because pooling can make a small cell safe.
3. **The hospital reviewer decides in the Egress app.** The reviewer sees:
   - the result, which contains ACRO's evidence;
   - the `aggregate()` function that will combine the result, under its own heading;
   - a statement that the pooled result is checked for small numbers before the researcher gets it.

   The reviewer can reject a result for any reason. Examples: the result contains patient-level data instead of statistics, or `aggregate()` releases one hospital's values unchanged.

   The aggregator runs only the code that the hospital saw. It compares the SHA-256 of the code with the value recorded when the study was submitted, and it runs nothing if they differ.

### Between the hospital and the aggregator

4. **A base of trust.** The hospitals accept that their approved results can contain small counts, and that these go to the aggregator, under the conditions in section 6.

### At the aggregator

5. **Pooling of the ACRO tables.** The aggregator adds the evidence of the hospitals together and builds each pooled table again. The researcher's code has no part in this step.
6. **Small-number rules on the pooled tables.** The aggregator withholds each pooled cell that is less than the minimum, and each zero cell. If a table then has exactly one withheld cell, the aggregator also withholds the smallest released cell, because the released `n` minus the other cells would give away the withheld one. It recalculates the totals without the withheld cells. It puts the labels of each table in a fixed order, so the order does not show which hospital had a category.
7. **A pooled `n` that is less than the minimum.** The pooled `n` is the sum of the hospitals' `n`. If it is less than the minimum, the aggregator releases no pooled result, and the study version ends with its own outcome code.
8. **A record of what was withheld.** The pooled result lists each withheld cell and the minimum that was used.

The orchestrator does not check small numbers. It only masks each hospital's `n` below the minimum in what DAAMS reads.

### Before the researcher

9. **The export reviewer.** The export reviewer reviews the pooled result in Lake Admin before the researcher gets it. The researcher gets only the pooled result, never the result of one hospital in a study with several.

### A study with one hospital

A study can name a single hospital. Its result is then released on its own, after the same steps 5 to 9: the aggregator builds the tables from that hospital's ACRO evidence and withholds the small cells, refuses an `n` less than the minimum, marks the other values as not checked, and the export reviewer reviews the result. The researcher's `aggregate()` is optional in such a study. The hospital's reviewer is told on the review page that the result is not combined with other hospitals' results. A study that names several hospitals still needs at least 2 released results, so a result that a reviewer approved to be combined is never released alone.

## 5. Values that ACRO did not produce

A researcher does not have to use ACRO. This agrees with Dev 09: an output without ACRO is not rejected for that reason, and it follows the manual review.

| Values | How they are pooled | Check before the researcher |
|---|---|---|
| ACRO tables | The aggregator pools them from the evidence | The small-number rules (section 4, steps 6 to 8), then the export reviewer |
| Other values | The researcher's `aggregate()` | The export reviewer only. The pooled result marks them "not checked for small numbers". |

So the export reviewer knows which part of the pooled result needs the most attention. Researchers who use ACRO get automatic checks against accidental disclosure. ACRO cannot pool medians, standard deviations, percentiles or models. Those values go through `aggregate()`.

## 6. Trust model

### What each party sees

| Party | Sees | Does not see |
|---|---|---|
| Hospital reviewer | The hospital's own result, its ACRO evidence and the `aggregate()` function, before the result leaves the hospital | Other hospitals' results |
| Aggregator | Each approved hospital result, including small counts | Patient-level data |
| Orchestrator | Each hospital result, encrypted to the aggregator, so it can't read it; each hospital's `n`, which the aggregator reports | Patient-level data, any hospital's result in the clear |
| Export reviewer | The pooled result, with the withheld cells and the values marked "not checked" | Any single hospital's result, any withheld cell |
| Researcher | The pooled result, after the export reviewer approves it | Any single hospital's result, any withheld cell |

### Conditions of the trust

The orchestrator and the aggregator must meet these conditions before production use:

1. **Only the aggregator reads hospital results.** Each hospital encrypts its released result with crypt4gh to the aggregator's public key. The orchestrator stores and passes on ciphertext only, and the aggregator decrypts it to pool it. An administrator of the orchestrator can download a hospital's result file (`GetTaskResult`), but can't read it; the pooled result is readable.
2. **Hospital results are deleted after pooling.** The orchestrator keeps the pooled result and the audit trail, not the hospital results.
3. **Every read is audited.** The study's audit trail records each time a hospital result is read.
4. **The data-sharing agreement states the trust.** Each hospital's agreement with the orchestrator's operator says that approved results can contain small counts and that only the aggregator processes them.

### What each hospital still controls

- **The release.** Nothing leaves the hospital without the approval of its own reviewer.
- **The code that runs.** The hospital scans the researcher's code with its own rules before it runs.
- **The method of combination.** The reviewer sees `aggregate()` before approving, and the aggregator runs only that code.

At the hospital, the main risk is not a small count. The main risk is patient-level data inside a result, for example a list of every patient's age. The hospital reviewer is the protection against this risk.

## 7. What is withheld

The aggregator applies the minimum threshold and the zero rule to each pooled table. The minimum (`SmallNumberMinimum`) is a setting of the aggregator; the orchestrator has a setting of the same name, with which it masks each hospital's `n`. The default is 10, the `safe_threshold` that the research environment's `jupyter-acro` sets.

| Case | Result |
|---|---|
| A pooled cell is 10 or more | Released |
| A pooled cell is less than 10 (for example 2 + 1 + 3 = 6), or 0 | Withheld. A mean or sum in that cell is withheld too. The totals are recalculated without it. |
| A table has exactly one withheld cell | The smallest released cell is withheld too, so the withheld cell cannot be calculated from the pooled `n`. |
| The pooled `n` of the study is less than the minimum | No pooled result. The study version ends with its own outcome code. |
| Nothing fails | Released unchanged |

### Example

| Region × sex | Hospital A | Hospital B | Hospital C | Pooled | Released |
|---|---|---|---|---|---|
| east, F | 0 | 11 | 0 | 11 | 11 |
| east, M | 0 | 2 | 0 | 2 | withheld |
| north, F | 14 | 9 | 7 | 30 | 30 |
| north, M | 11 | 12 | 5 | 28 | 28 |
| south, F | 3 | 4 | 5 | 12 | 12 |
| south, M | 2 | 1 | 3 | 6 | withheld |

Each hospital releases its small cells to the aggregator. The researcher gets "south, F = 12", although that cell is small at every hospital, and no value for "south, M" or "east, M". Two cells are withheld, so the pooled `n` does not give either of them away. The totals count the released cells only.

## 8. Change to the specification

The federated SPE specification (section 4.7, "Controlo de saídas") has three layers of output control:

1. An automatic gate at each node. A node result with a cell below the threshold does not leave the node, and the researcher sees "resultado suprimido" for that node (RF-OUT-01, test TC-13).
2. An automatic assessment with ACRO at the coordinator, on the combined result (RF-OUT-04).
3. A human decision before any output leaves the coordinator (RF-OUT-05).

This proposal changes layer 1. It keeps layers 2 and 3.

**What changes.** A node does not withhold small cells automatically. The reviewer at the node approves or rejects the result, with the result, ACRO's evidence and the `aggregate()` function in front of them. The small-number rules apply to the pooled result at the aggregator.

**Why.**

- **The researcher never gets a node result.** In this system the researcher gets only the pooled result. (Scenario A of the specification shows the node results to the researcher. This system does not.) So a small cell at one node does not reach the researcher, and a gate at the node gives no additional protection to patients.
- **A gate at the node makes the pooled result wrong.** If a node withholds a cell of 3, the pooled cell loses those 3 patients. If the other nodes have 9, the correct pooled cell is 12 and safe to release, but the researcher gets 9 or nothing.
- **The node keeps its control.** The node reviewer still decides each release, and now sees how the result will be combined.

**What the node gives in return.** The node trusts the aggregator with small counts, under the conditions in section 6.

## 9. What researchers do

- Build each table that must be pooled and checked with ACRO: `acro.crosstab` or `acro.pivot_table`, with counts, sums or means. The runner gives `site_analysis` an ACRO session as its second argument: `def site_analysis(df, acro):`.
- Return other values in the dict, as today, and combine them in `aggregate()`. These values are released only after the export reviewer approves them, marked "not checked for small numbers".
- In the SPE, the researcher can use ACRO in standalone mode to see ACRO's verdicts on the synthetic data. Before submission, the dry run gives the same code a federated session, as the hospital does.

## 10. Delivery

### First delivery

1. ACRO 1.1.0 in the hospital runner image, in federated mode, in a read-only folder.
2. The runner gives `site_analysis` an ACRO session, and adds ACRO's evidence (counts and sums per cell) to the hospital result.
3. The hospital result and the job of the aggregator carry the evidence.
4. The aggregator pools the ACRO tables, applies the minimum threshold and the zero rule, withholds the failing cells and recalculates the totals.
5. The pooled result contains the pooled tables, the withheld cells, the minimum, and the values of `aggregate()` marked "not checked for small numbers". A pooled `n` that is less than the minimum gives no pooled result and its own outcome code.
6. The Egress app shows `aggregate()` under its own heading, with the statement about the pooled checks.

### Next deliveries

- The dominance and p% rules on pooled sums and means.
- Deleting hospital results after pooling (the other trust conditions in section 6 are built: only the aggregator reads hospital results, and every read is audited).
- An automatic check that `aggregate()` does not release one hospital's values unchanged.
- The history of the queries of a study and a limit on runs per study, against differencing (specification RF-OUT-02 and RF-OUT-03).
- The SPE templates (`analysis.py` and the notebook) show how to use ACRO. The dry run before submission already gives the code a federated session, as the hospital does.

## 11. Limits

The proposal does not protect against all disclosure. These risks stay with the human reviewers:

- **Differencing between study versions.** A researcher can submit two versions that differ by one patient and compare the pooled results. The next deliveries add a query history and a limit on runs.
- **Disclosure from other outputs.** The aggregator recalculates the totals of a table, but it cannot compare one table with another table.
- **Values outside ACRO.** The code can return the counts of an ACRO table also as ordinary values. These values go through `aggregate()` and are marked "not checked". The export reviewer must check them.
- **ACRO runs in the researcher's process.** The ACRO check protects against accidental disclosure, not against a researcher who wants to defeat it. The code can change the evidence, or give ACRO padded data (for example, the real rows plus invented ones) so that every pooled cell reaches the minimum, and then remove the padding from the released numbers. The researcher's code also states each hospital's `n`. Only a person who reads the code catches this: the hospital reviewer, who sees the code, and the export reviewer.
- **One engine.** The specification asks for one risk engine, shared with the SPE's own output checks (Dev 09). The rules of this proposal run in the aggregator. Connecting them to the risk module of Lake Admin is not in this proposal.

## 12. Open decisions

For the research environment and the hospitals:

1. **The trust model.** Do the hospitals accept that their approved results can contain small counts that go to the aggregator, under the conditions in section 6? This replaces the gate at the node in the specification's RF-OUT-01 (section 8).
2. **The thresholds.** The research environment's `jupyter-acro` sets `safe_threshold` 10, and the aggregator's minimum is the same 10. If the research environment changes its thresholds, `SmallNumberMinimum` changes with them (`runner/README.md`, "Base image").
3. **Retention.** When does the orchestrator delete hospital results: immediately after pooling, or after a fixed period for audit?
4. **The aggregator of ACRO.** If SACRO publishes code that pools the federated evidence of several sites, a later delivery can use it.
