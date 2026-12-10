"""Diabetes control and admissions for its complications.

Question: among people with type 2 diabetes, are those whose HbA1c is poorly controlled admitted to hospital for a
diabetes complication more often in the following 12 months?

Each hospital returns, per HbA1c band, how many people it has and how many were admitted; the pooling step adds them up and
computes the admission rates, and how many times more often the poorly controlled (9% or more) are admitted than the
well controlled (below 7%). The ACRO table (admissions by reason) is pooled by the orchestrator, which withholds small
cells.
"""

HBA1C_BANDS = ["<7%", "7-8%", "8-9%", ">=9%"]


def hba1c_band(value):
    if value < 7.0:
        return "<7%"
    if value < 8.0:
        return "7-8%"
    if value < 9.0:
        return "8-9%"
    return ">=9%"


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


def aggregate(results):
    bands = {}
    for label in HBA1C_BANDS:
        people = sum(r["bands"][label]["people"] for r in results)
        admitted = sum(r["bands"][label]["admitted"] for r in results)
        rate = round(100 * admitted / people, 1) if people else None
        bands[label] = {"people": people, "admitted": admitted, "admission_rate_pct": rate}

    good, poor = bands["<7%"]["admission_rate_pct"], bands[">=9%"]["admission_rate_pct"]
    return {
        "n": sum(r["n"] for r in results),
        "bands": bands,
        "poor_vs_good_control": round(poor / good, 1) if good else None,
    }
