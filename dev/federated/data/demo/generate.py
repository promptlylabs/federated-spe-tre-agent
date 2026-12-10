"""Writes the synthetic diabetes extracts for the demo: one per hospital (ULS) and one for the researcher's SPE.

Each extract is what a ULS's data team would hand over for the study: one row per person with type 2 diabetes followed
in its primary care (ICPC-2 T90), linked by the ULS to its own hospital admissions. The index date is 1 Jan 2025, and
admissions are counted over the following 12 months.

Nothing here comes from real patients: every value is drawn from fixed distributions with a fixed seed per file, so
running this again writes the same files. Run it from anywhere: python3 dev/federated/data/demo/generate.py
"""

import json
import pathlib
import random

HERE = pathlib.Path(__file__).parent

COLUMNS = [
    ("patient_ref", "string"),          # pseudonymised, local to the ULS
    ("age", "integer"),                 # at the index date
    ("sex", "string"),                  # F or M
    ("diabetes_years", "integer"),      # since diagnosis
    ("hba1c_last", "number"),           # last HbA1c before the index date, %; empty when none
    ("hba1c_months_before", "integer"), # months between that test and the index date; empty when none
    ("bmi", "number"),
    ("on_insulin", "boolean"),
    ("on_sglt2_glp1", "boolean"),       # SGLT2 inhibitor or GLP-1 agonist
    ("admitted_12m", "boolean"),        # admitted for a diabetes complication within 12 months
    ("admission_reason", "string"),     # empty when not admitted
    ("admission_icd10", "string"),      # main diagnosis of that admission (ICD-10-CM)
    ("days_in_hospital", "integer"),    # length of that stay, 0 when not admitted
]
SCHEMA = {"columns": [{"name": name, "type": kind} for name, kind in COLUMNS]}

# HbA1c bands, with the range each value is drawn from.
BANDS = [("<7%", 5.8, 6.9), ("7-8%", 7.0, 7.9), ("8-9%", 8.0, 8.9), (">=9%", 9.0, 13.0)]
INSULIN = [0.05, 0.12, 0.25, 0.40]
SGLT2_GLP1 = [0.20, 0.30, 0.35, 0.35]

# Admissions other than amputations, with their share, main diagnoses and length of stay (mean days).
REASONS = [
    ("cardiovascular", 0.42, ["I21.4", "I63.9", "I50.9"], 9),
    ("hyperglycaemia", 0.22, ["E11.65", "E11.10", "E11.00"], 6),
    ("hypoglycaemia", 0.18, ["E11.649", "E16.0"], 3),
    ("diabetic_foot", 0.18, ["E11.621", "E11.51"], 14),
]

# (folder, seed, people, share per HbA1c band, admission rate per band, amputations). The amputations are placed
# exactly: in the main path (A and B pooled, C's reviewer blocks its result) the pooled count must be below the
# small-number minimum (10), so the aggregator withholds it; C's table shows 2, which its reviewer won't release.
COHORTS = [
    ("hospital-a", 2001, 1500, [0.45, 0.25, 0.15, 0.15], [0.05, 0.07, 0.10, 0.15], 4),
    ("hospital-b", 2002, 1100, [0.40, 0.25, 0.15, 0.20], [0.06, 0.08, 0.11, 0.17], 3),
    ("hospital-c", 2003, 700, [0.33, 0.24, 0.15, 0.28], [0.07, 0.09, 0.12, 0.20], 2),
    ("spe", 2004, 300, [0.40, 0.25, 0.15, 0.20], [0.06, 0.08, 0.11, 0.17], 1),
]


def clip(value, low, high):
    return max(low, min(high, value))


def person(rng, band_index, admit_rate):
    label, low, high = BANDS[band_index]
    poor = band_index == 3
    age = int(clip(rng.gauss(62 if poor else 67, 11), 25, 95))
    if rng.random() < 0.05:
        hba1c, months = "", ""                             # no HbA1c on record
    else:
        value = low + (high - low) * (rng.random() ** (2 if poor else 1))
        hba1c, months = f"{value:.1f}", str(rng.randint(13, 24) if rng.random() < 0.03 else rng.randint(1, 11))
    row = {
        "patient_ref": f"{rng.getrandbits(48):012X}",
        "age": str(age),
        "sex": "F" if rng.random() < 0.45 else "M",
        "diabetes_years": str(int(clip(rng.gauss(9 + 2 * band_index, 5), 0, 40))),
        "hba1c_last": hba1c,
        "hba1c_months_before": months,
        "bmi": f"{clip(rng.gauss(29.5 + band_index, 5), 18.0, 50.0):.1f}",
        "on_insulin": "true" if rng.random() < INSULIN[band_index] else "false",
        "on_sglt2_glp1": "true" if rng.random() < SGLT2_GLP1[band_index] else "false",
        "admitted_12m": "false", "admission_reason": "", "admission_icd10": "", "days_in_hospital": "0",
    }
    if rng.random() < admit_rate:
        pick, total = rng.random(), 0.0
        for reason, share, codes, days in REASONS:
            total += share
            if pick < total or reason == REASONS[-1][0]:
                admit(rng, row, reason, rng.choice(codes), days)
                break
    return row


def admit(rng, row, reason, code, days):
    row.update(admitted_12m="true", admission_reason=reason, admission_icd10=code,
               days_in_hospital=str(max(1, int(rng.gauss(days, days / 3)))))


def counted(row):
    """In the analysis: an HbA1c on record, at most 12 months before the index date."""
    return row["hba1c_last"] != "" and int(row["hba1c_months_before"]) <= 12


def cohort(seed, people, shares, rates, amputations):
    rng = random.Random(seed)
    rows = []
    for index, share in enumerate(shares):
        rows += [person(rng, index, rates[index]) for _ in range(round(people * share))]
    # Amputations: people with poor control, in the analysis and not already admitted, so the other counts stay as drawn.
    candidates = [r for r in rows if counted(r) and r["admitted_12m"] == "false" and float(r["hba1c_last"]) >= 8.0]
    for row in rng.sample(candidates, amputations):
        admit(rng, row, "amputation", "E11.52", 30)
    rng.shuffle(rows)
    return rows


def main():
    for folder, seed, people, shares, rates, amputations in COHORTS:
        out = HERE / folder
        out.mkdir(exist_ok=True)
        rows = cohort(seed, people, shares, rates, amputations)
        names = [name for name, _ in COLUMNS]
        lines = [",".join(names)] + [",".join(row[name] for name in names) for row in rows]
        (out / "cohort.csv").write_text("\n".join(lines) + "\n")
        (out / "schema.json").write_text(json.dumps(SCHEMA, indent=2) + "\n")
        print(f"wrote {folder}: {len(rows)} people")


if __name__ == "__main__":
    main()
