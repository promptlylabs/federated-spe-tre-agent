# Demo data: synthetic diabetes extracts

**Synthetic: none of this comes from real patients.** Every value is drawn by `generate.py` from fixed distributions
with a fixed seed per file, so it needs no disclosure review. If data like this is ever made from real data, it does.

The demo's question: among people with type 2 diabetes, are those whose HbA1c is poorly controlled admitted to hospital
for a diabetes complication more often in the following 12 months? The research environment already computes HbA1c control centrally, but
not this: it links each person's primary care HbA1c to their hospital admissions, and only the ULS that holds both can
make that link. So the analysis runs where the data is.

Each folder holds one ULS's extract, as its data team would hand it over: one row per person with type 2 diabetes
followed in its primary care (ICPC-2 T90), already linked to its own hospital admissions. The index date is 1 Jan 2025.

| Folder | People | For |
|---|---|---|
| `hospital-a/` | 1,500 | Hospital A's extract (`t2d_hospital_a` on the dev stack): urban, best controlled |
| `hospital-b/` | 1,100 | Hospital B's extract (`t2d_hospital_b`) |
| `hospital-c/` | 700 | Hospital C's extract (`t2d_hospital_c`): rural, worst controlled |
| `spe/` | 300 | The synthetic copy for the researcher's SPE, which the research environment places there |

Each folder has `cohort.csv` and the same `schema.json`:

| Column | Type | Meaning |
|---|---|---|
| `patient_ref` | string | Pseudonymised ID, local to the ULS |
| `age` | integer | Age at the index date |
| `sex` | string | `F` or `M` |
| `diabetes_years` | integer | Years since diagnosis |
| `hba1c_last` | number | Last HbA1c before the index date, %; empty when there is none |
| `hba1c_months_before` | integer | Months between that test and the index date |
| `bmi` | number | Last BMI |
| `on_insulin` | boolean | Insulin prescribed |
| `on_sglt2_glp1` | boolean | SGLT2 inhibitor or GLP-1 agonist prescribed |
| `admitted_12m` | boolean | Admitted for a diabetes complication within 12 months |
| `admission_reason` | string | `cardiovascular`, `hyperglycaemia`, `hypoglycaemia`, `diabetic_foot` or `amputation`; empty when not admitted |
| `admission_icd10` | string | Main diagnosis of that admission (ICD-10-CM), for example `E11.649` or `I21.4` |
| `days_in_hospital` | integer | Length of that stay; 0 when not admitted |

The demo analysis is `dev/federated/code/dm_control_admissions.py`. It leaves out people without an HbA1c in the 12
months before the index date. Per HbA1c band (below 7%, 7–8%, 8–9%, 9% or more) it returns how many people there are and
how many were admitted, and `aggregate()` computes the admission rates and how many times more often the poorly
controlled (9% or more) are admitted than the well controlled (below 7%). It also makes one ACRO table: admissions by
reason. Each hospital's numbers, from `check.sh`:

| | People | Admitted, <7% | 7–8% | 8–9% | ≥9% | Amputations | Diabetic foot | Hypoglycaemia | Hyperglycaemia | Cardiovascular |
|---|---|---|---|---|---|---|---|---|---|---|
| Hospital A | 1,388 | 42/623 | 21/348 | 18/207 | 32/210 | 4 | 22 | 23 | 26 | 38 |
| Hospital B | 1,011 | 22/399 | 25/250 | 23/157 | 43/205 | 3 | 17 | 21 | 20 | 52 |
| Hospital C | 644 | 23/213 | 14/151 | 12/96 | 37/184 | 2 | 13 | 20 | 25 | 26 |
| SPE copy | 273 | 3/111 | 7/65 | 5/43 | 9/54 | 1 | 3 | 4 | 4 | 12 |
| **Pooled A + B** (the demo's main path) | **2,399** | **6.3%** | **7.7%** | **11.3%** | **18.1%** | **7** | 39 | 44 | 46 | 90 |

Pooled, the poorly controlled are admitted 2.9 times as often as the well controlled. The amputations are placed
exactly. Pooled from A and B there are 7, below the small-number minimum (10), so the aggregator withholds them, and with
them the smallest released reason, diabetic foot (39), so the withheld count can't be worked out from the total
(secondary suppression; see "Small numbers in the pooled result" in `docs/federated-tasks.md`). Hospital C's table shows
2 amputations: its reviewer blocks the result, because C's own rule is not to release a cell under 10, stricter than the
pooling rule. A and B have small amputation counts too (4 and 3), highlighted on their review pages as well; their
reviewers approve, knowing that small cells are withheld after pooling, before the researcher sees anything. The demo
checks this result.

To make the files again (they don't change: the seeds are fixed) and check them in the runner:

```bash
python3 dev/federated/data/demo/generate.py
dev/federated/data/demo/check.sh   # needs the runner image (runner/test.sh image, or the dev stack)
```
