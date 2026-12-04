#!/bin/sh
# Usage: images/check-workbench.sh <workbench image>
# Checks a federated workbench image (built from the images repo's jupyter-acro-federated/) against the runner built
# from this repo (runner/test.sh image): the researcher has the hospitals' libraries, and the example analysis gives
# the same result in both.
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
# Names compared as pip does: lowercase, with '-', '_' and '.' the same.
normalize() { sed -E 's/^([^=]+)==/\1 /' | awk '{ n = tolower($1); gsub(/[-_.]+/, "-", n); print n "==" $2 }'; }
grep -v '^#' images/spe-runtime-jupyter-acro/removed-packages.txt | awk 'NF { print $1 "==x" }' | normalize \
  | sed 's/==x$//' >"$tmp/notebook-parts.txt"
docker run --rm --platform linux/amd64 --network none --entrypoint "" "$workbench" cat /opt/app-root/share/federated/libraries.txt \
  | normalize | awk -F'==' 'NR == FNR { parts[$1]; next } !($1 in parts)' "$tmp/notebook-parts.txt" - >"$tmp/workbench.txt"
docker run --rm --platform linux/amd64 --network none "$runner" cat /opt/runner/libraries.txt | normalize >"$tmp/runner.txt"
diff "$tmp/runner.txt" "$tmp/workbench.txt" >&2 || fail "the workbench's libraries differ from the runner's ($runner)"

echo "2. the example analysis gives the same result in the workbench as at a hospital"
for image in "$runner" "$workbench"; do
  out="$tmp/out-$(echo "$image" | tr '/:' '__')"
  mkdir -m 0777 "$out"
  docker run --rm --platform linux/amd64 --network none --read-only --tmpfs /tmp --entrypoint "" \
    -v "$PWD/runner/examples:/in:ro" -v "$out:/outputs" "$image" \
    run-analysis /in/analysis.py /in/cohort /outputs/result.json >/dev/null 2>&1 || true
  python3 -c 'import json, sys; d = json.load(open(sys.argv[1])); print(json.dumps({"status": d.get("status"), "result": d.get("result")}, sort_keys=True))' \
    "$out/result.json" >"$out.summary" || fail "no result.json from $image"
done
cmp -s "$tmp"/out-*runner*.summary "$tmp/out-$(echo "$workbench" | tr '/:' '__').summary" \
  || fail "the results differ: $(cat "$tmp"/out-*.summary)"
grep -q '"status": "ok"' "$tmp/out-$(echo "$workbench" | tr '/:' '__').summary" || fail "the example did not run: $(cat "$tmp"/out-*.summary)"

echo "workbench checks passed"
