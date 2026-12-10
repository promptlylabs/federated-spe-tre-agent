#!/bin/sh
# Usage: dev/federated/data/demo/check.sh
# Runs the demo analysis (code/dm_control_admissions.py) on each demo dataset in the real runner image, locked down as at
# a hospital, and checks what the demo relies on: every dataset loads with the runner's schema check; in the main path
# (hospitals A and B pooled, C's reviewer blocks its result) the pooled amputations are 1 to 9, at least one at A and one
# at B, so the aggregator withholds them, every other pooled reason has 10 or more, and so does every HbA1c band's
# admissions; C's table shows 2 amputations; and the poorly controlled are admitted at least twice as often as the well
# controlled. Prints each dataset's numbers and the pooled A+B ones.
set -eu
cd "$(dirname "$0")"
. ../../../../images/versions.env
image=${FEDERATED_REGISTRY:-federated.local}/spms-datalake/federated-runner:$RUNNER_VERSION

tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
for dataset in hospital-a hospital-b hospital-c spe; do
  [ -f "$dataset/cohort.csv" ] && [ -f "$dataset/schema.json" ] || { echo "FAIL: $dataset has no cohort.csv and schema.json" >&2; exit 1; }
  mkdir -m 0777 "$tmp/$dataset"
  docker run --rm --platform linux/amd64 --network none --read-only --tmpfs /tmp \
    -v "$PWD/$dataset:/in/dataset:ro" -v "$PWD/../../code:/in/code:ro" -v "$tmp/$dataset:/outputs" "$image" \
    run-analysis /in/code/dm_control_admissions.py /in/dataset /outputs/result.json >"$tmp/$dataset.log" 2>&1 || true
done

python3 - "$tmp" <<'PY'
import json, pathlib, sys

tmp = pathlib.Path(sys.argv[1])
bands = ["<7%", "7-8%", "8-9%", ">=9%"]
found = {}
for dataset in ["hospital-a", "hospital-b", "hospital-c", "spe"]:
    path = tmp / dataset / "result.json"
    doc = json.loads(path.read_text()) if path.exists() else {}
    if not doc:
        # No result at all: the run itself failed (no image, Docker not reachable); show what it printed.
        output = (tmp / f"{dataset}.log").read_text().strip().splitlines()[-3:]
        sys.exit(f"FAIL: {dataset}: the runner wrote no result: " + " / ".join(output))
    if doc.get("status") != "ok":
        sys.exit(f"FAIL: {dataset}: the analysis did not run: {doc.get('code')} {doc.get('message')}")
    table = doc["acro"]["tables"][0]
    reasons = {row: sum(cells) for row, cells in zip(table["rows"], table["count"])}
    found[dataset] = (doc["result"], reasons)
    result = doc["result"]
    print(f"{dataset:10} people {result['n']:5}  admitted by band "
          + "  ".join(f"{b} {result['bands'][b]['admitted']}/{result['bands'][b]['people']}" for b in bands)
          + "  by reason " + "  ".join(f"{r} {c}" for r, c in sorted(reasons.items())))

(a, ra), (b, rb) = found["hospital-a"], found["hospital-b"]
pooled = {band: {k: a["bands"][band][k] + b["bands"][band][k] for k in ("people", "admitted")} for band in bands}
rates = {band: round(100 * p["admitted"] / p["people"], 1) for band, p in pooled.items()}
reasons = {r: ra.get(r, 0) + rb.get(r, 0) for r in set(ra) | set(rb)}
ratio = round(rates[">=9%"] / rates["<7%"], 1)
print(f"pooled A+B people {a['n'] + b['n']}  admission rate by band "
      + "  ".join(f"{band} {rate}%" for band, rate in rates.items())
      + f"  poor vs good control {ratio}x  by reason " + "  ".join(f"{r} {c}" for r, c in sorted(reasons.items())))

if not (ra.get("amputation", 0) >= 1 and rb.get("amputation", 0) >= 1 and reasons.get("amputation", 0) <= 9):
    sys.exit(f"FAIL: amputations at A+B must be 1 to 9 (at least 1 at each), not {reasons.get('amputation', 0)}")
for reason, count in reasons.items():
    if reason != "amputation" and count < 10:
        sys.exit(f"FAIL: {reason} must have 10 or more admissions at A+B, not {count}")
for band, p in pooled.items():
    if p["admitted"] < 10:
        sys.exit(f"FAIL: the {band} band must have 10 or more admissions at A+B, not {p['admitted']}")
if found["hospital-c"][1].get("amputation", 0) != 2:
    sys.exit("FAIL: hospital-c's table must show 2 amputations, the cell its reviewer won't release")
if ratio < 2:
    sys.exit(f"FAIL: the poorly controlled must be admitted at least twice as often as the well controlled, not {ratio}x")
print("demo data checks passed")
PY
