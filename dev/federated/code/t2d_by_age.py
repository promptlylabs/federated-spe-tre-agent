"""Demo analysis: people with type 2 diabetes, their mean age, and an ACRO table of them by age band.

Each hospital returns its number of diabetics and their mean age; aggregate() pools them into the total and the mean
age weighted by each hospital's number. The table is pooled by the aggregator, which withholds a band below its
minimum.
"""

import pandas as pd

BANDS = [(18, 39, "18-39"), (40, 59, "40-59"), (60, 79, "60-79"), (80, 200, "80+")]


def age_band(age):
    for low, high, label in BANDS:
        if low <= age <= high:
            return label
    return "other"


def site_analysis(df, acro):
    diabetics = df[df["t2d"]].copy()
    diabetics["age_band"] = diabetics["age"].map(age_band).astype(str)
    acro.pivot_table(diabetics, index="age_band", values="age", aggfunc="count")
    return {"n": int(len(diabetics)), "mean_age": float(diabetics["age"].mean()) if len(diabetics) else 0.0}


def aggregate(results):
    n = sum(r["n"] for r in results)
    mean_age = sum(r["n"] * r["mean_age"] for r in results) / n if n else 0.0
    return {"n": n, "mean_age": round(mean_age, 1)}
