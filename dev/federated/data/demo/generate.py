"""Writes the synthetic type 2 diabetes cohorts for the demo: one per hospital and one for the researcher's SPE.

Nothing here comes from real patients: every value is drawn from fixed distributions with a fixed seed per file, so
running this again writes the same files. Run it from anywhere: python3 dev/federated/data/demo/generate.py
"""

import json
import pathlib
import random

HERE = pathlib.Path(__file__).parent

SCHEMA = {"columns": [
    {"name": "age", "type": "integer"},
    {"name": "sex", "type": "string"},
    {"name": "t2d", "type": "boolean"},
    {"name": "hba1c", "type": "number"},
    {"name": "bmi", "type": "number"},
]}

# (folder, seed, people, diabetics aged 18-39). The young diabetics are placed exactly: in the main path (A and B
# pooled, C rejected) their pooled count must stay below the small-number minimum (10), so the band is withheld.
COHORTS = [("hospital-a", 1001, 1200, 4), ("hospital-b", 1002, 900, 3), ("hospital-c", 1003, 600, 2), ("spe", 1004, 300, 2)]

# Age bands with their share of people and the chance of type 2 diabetes after 40.
AGES = [((18, 39), 0.30, None), ((40, 59), 0.35, 0.10), ((60, 79), 0.27, 0.20), ((80, 95), 0.08, 0.22)]


def clip(value, low, high):
    return max(low, min(high, value))


def person(rng, age, diabetic):
    hba1c = clip(rng.gauss(7.6, 1.0), 6.5, 12.0) if diabetic else clip(rng.gauss(5.4, 0.35), 4.5, 6.4)
    bmi = clip(rng.gauss(31.0, 4.5) if diabetic else rng.gauss(26.0, 4.0), 17.0, 50.0)
    return [str(age), rng.choice("FM"), "true" if diabetic else "false", f"{hba1c:.1f}", f"{bmi:.1f}"]


def cohort(seed, people, young_diabetics):
    rng = random.Random(seed)
    rows = []
    for (low, high), share, chance in AGES:
        ages = [rng.randint(low, high) for _ in range(round(people * share))]
        if chance is None:
            diabetic = set(rng.sample(range(len(ages)), young_diabetics))
            rows += [person(rng, age, i in diabetic) for i, age in enumerate(ages)]
        else:
            rows += [person(rng, age, rng.random() < chance) for age in ages]
    rng.shuffle(rows)
    return rows


def main():
    for folder, seed, people, young in COHORTS:
        out = HERE / folder
        out.mkdir(exist_ok=True)
        lines = ["age,sex,t2d,hba1c,bmi"] + [",".join(row) for row in cohort(seed, people, young)]
        (out / "cohort.csv").write_text("\n".join(lines) + "\n")
        (out / "schema.json").write_text(json.dumps(SCHEMA, indent=2) + "\n")
        print(f"wrote {folder}: {len(lines) - 1} people")


if __name__ == "__main__":
    main()
