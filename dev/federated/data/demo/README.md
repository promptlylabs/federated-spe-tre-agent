# Demo data: synthetic type 2 diabetes cohorts

**Synthetic: none of this comes from real patients.** Every value is drawn by `generate.py` from fixed distributions
with a fixed seed per file, so it needs no disclosure review. If data like this is ever made from real data, it does.

| Folder | People | For |
|---|---|---|
| `hospital-a/` | 1,200 | Hospital A's dataset (`t2d_hospital_a` on the dev stack) |
| `hospital-b/` | 900 | Hospital B's dataset (`t2d_hospital_b`) |
| `hospital-c/` | 600 | Hospital C's dataset (`t2d_hospital_c`) |
| `spe/` | 300 | The synthetic copy for the researcher's SPE, which SPMS places there |

Each folder has `cohort.csv` and the same `schema.json`: `age` (integer, 18–95), `sex` (`F` or `M`), `t2d` (type 2
diabetes, `true` or `false`), `hba1c` (%) and `bmi`. Diabetes becomes more common with age, and HbA1c and BMI are higher
with it.

The demo analysis is `dev/federated/code/t2d_by_age.py`: the number of diabetics and their mean age, and an ACRO table
of diabetics by age band. Each hospital's numbers, from `check.sh`:

| | Diabetics | Mean age | 18–39 | 40–59 | 60–79 | 80+ |
|---|---|---|---|---|---|---|
| Hospital A | 131 | 64.2 | 4 | 42 | 64 | 21 |
| Hospital B | 98 | 64.8 | 3 | 30 | 51 | 14 |
| Hospital C | 68 | 63.7 | 2 | 24 | 33 | 9 |
| SPE copy | 33 | 66.0 | 2 | 8 | 18 | 5 |
| **Pooled A + B** (the demo's main path: C's reviewer rejects) | **229** | **64.5** | **7** | 72 | 115 | 35 |

The pooled 18–39 band (7) is below the small-number minimum (10), so the aggregator withholds it, and with it the
smallest released band, 80+ (35), so the withheld one can't be worked out from the total (secondary suppression; see
"Small numbers in the pooled result" in `docs/federated-tasks.md`). The demo checks this result.

To make the files again (they don't change: the seeds are fixed) and check them in the runner:

```bash
python3 dev/federated/data/demo/generate.py
dev/federated/data/demo/check.sh   # needs the runner image (runner/test.sh image, or the dev stack)
```
