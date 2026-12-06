#!/bin/sh
# Usage: dev/federated/data/demo/check.sh
# Runs the demo analysis (code/t2d_by_age.py) on each demo dataset in the real runner image, locked down as at a
# hospital, and checks what the demo relies on: every dataset loads with the runner's schema check; in the main path
# (hospitals A and B pooled, C rejected) the 18-39 band has 1 to 9 diabetics, at least one at A and one at B, so the
# aggregator withholds it, and every other band has 10 or more. Prints each dataset's numbers and the pooled A+B ones.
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
    run-analysis /in/code/t2d_by_age.py /in/dataset /outputs/result.json >"$tmp/$dataset.log" 2>&1 || true
done

python3 - "$tmp" <<'PY'
import json, pathlib, sys

tmp = pathlib.Path(sys.argv[1])
bands = ["18-39", "40-59", "60-79", "80+"]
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
    counts = {row: sum(cells) for row, cells in zip(table["rows"], table["count"])}
    found[dataset] = (doc["result"]["n"], doc["result"]["mean_age"], counts)
    print(f"{dataset:10} diabetics {doc['result']['n']:4}  mean age {doc['result']['mean_age']:5.1f}  by band "
          + "  ".join(f"{b} {counts.get(b, 0)}" for b in bands))

a, b = found["hospital-a"], found["hospital-b"]
n = a[0] + b[0]
print(f"pooled A+B diabetics {n}  mean age {(a[0] * a[1] + b[0] * b[1]) / n:.1f}  by band "
      + "  ".join(f"{band} {a[2].get(band, 0) + b[2].get(band, 0)}" for band in bands))
small = a[2].get("18-39", 0) + b[2].get("18-39", 0)
if not (a[2].get("18-39", 0) >= 1 and b[2].get("18-39", 0) >= 1 and small <= 9):
    sys.exit(f"FAIL: the 18-39 band must have 1 to 9 diabetics at A+B (at least 1 at each), not {small}")
for band in bands[1:]:
    if a[2].get(band, 0) + b[2].get(band, 0) < 10:
        sys.exit(f"FAIL: the {band} band must have 10 or more diabetics at A+B")
print("demo data checks passed")
PY
