#!/bin/sh
# Usage: images/check-workbench.sh <workbench image>
# Checks a federated workbench image (built from the images repo's jupyter-acro-federated/) against the runner built
# from this repo (runner/test.sh image): the researcher has the hospitals' libraries, and the example analysis gives
# the same result.json, shape included, in both.
set -eu
workbench=${1:?usage: $0 <workbench image>}
cd "$(dirname "$0")/.."
. images/versions.env
runner=${FEDERATED_REGISTRY:-federated.local}/spms-datalake/federated-runner:$RUNNER_VERSION

fail() {
  echo "FAIL: $*" >&2
  exit 1
}

tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT

echo "1. the workbench's libraries, less the notebook parts, are the runner's"
grep -v '^#' upstream/spms-spe-workbench-images/jupyter-acro-runtime/removed-packages.txt | awk 'NF { print $1 "==x" }' \
  | images/normalize-libraries.sh | sed 's/==x$//' >"$tmp/notebook-parts.txt"
docker run --rm --platform linux/amd64 --network none --entrypoint "" "$workbench" cat /opt/app-root/share/federated/libraries.txt \
  | images/normalize-libraries.sh | awk -F'==' 'NR == FNR { parts[$1]; next } !($1 in parts)' "$tmp/notebook-parts.txt" - \
  >"$tmp/workbench.txt"
docker run --rm --platform linux/amd64 --network none "$runner" cat /opt/runner/libraries.txt | images/normalize-libraries.sh \
  >"$tmp/runner.txt"
diff "$tmp/runner.txt" "$tmp/workbench.txt" >&2 || fail "the workbench's libraries differ from the runner's ($runner)"

echo "2. the example analysis gives the same result.json in the workbench as at a hospital"
# The shape (every key, at every level, with its value's type), the status and the result; not timings.
for side in runner workbench; do
  if [ "$side" = runner ]; then image=$runner; else image=$workbench; fi
  mkdir -m 0777 "$tmp/$side"
  docker run --rm --platform linux/amd64 --network none --read-only --tmpfs /tmp --entrypoint "" \
    -v "$PWD/runner/examples:/in:ro" -v "$tmp/$side:/outputs" "$image" \
    run-analysis /in/analysis.py /in/cohort /outputs/result.json >/dev/null 2>&1 || true
  python3 - "$tmp/$side/result.json" >"$tmp/$side.summary" <<'PY' || fail "no result.json from $image"
import json, sys
def shape(v):
    if isinstance(v, dict):
        return {k: shape(x) for k, x in sorted(v.items())}
    if isinstance(v, list):
        return [shape(x) for x in v[:1]]
    return type(v).__name__
d = json.load(open(sys.argv[1]))
print(json.dumps({"shape": shape(d), "status": d.get("status"), "result": d.get("result")}, sort_keys=True))
PY
done
cmp -s "$tmp/runner.summary" "$tmp/workbench.summary" \
  || fail "the results differ: runner $(cat "$tmp/runner.summary"), workbench $(cat "$tmp/workbench.summary")"
grep -q '"status": "ok"' "$tmp/workbench.summary" || fail "the example did not run: $(cat "$tmp/workbench.summary")"

echo "workbench checks passed"
