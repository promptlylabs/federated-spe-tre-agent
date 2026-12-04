#!/bin/sh
# Usage: runner/test.sh [unit [pytest args] | image]
# With no argument, checks the workbench's copy of the tools (images/check-workbench-copy.sh), then runs the unit
# tests and the image checks.
set -eu
cd "$(dirname "$0")"

. ../images/versions.env
REGISTRY=${FEDERATED_REGISTRY:-federated.local}
WORKBENCH=$REGISTRY/spms-datalake/spe-workbench-jupyter-acro:$SPMS_TAG
RUNTIME=$REGISTRY/spms-datalake/spe-runtime-jupyter-acro:$SPMS_TAG
IMAGE=$REGISTRY/spms-datalake/federated-runner:$RUNNER_VERSION

# The runner's base: SPMS's jupyter-acro, then the runtime image without its researcher-facing parts.
base() {
  ../images/build.sh
}

unit() {
  base
  docker build --platform linux/amd64 --build-arg "BASE_IMAGE=$RUNTIME" --build-context scanrules=../Agent/Agent.Api/ScanRules \
    --target test -t federated-runner:test .
  docker run --rm --platform linux/amd64 --network none federated-runner:test \
    python3 -m pytest -q -p no:cacheprovider tests "$@"
}

fail() {
  echo "FAIL: $*" >&2
  exit 1
}

# Runs the image locked down the way the pod will run it: no network, read-only root file system, the dataset
# read-only at /in, /outputs writable, and a scratch /tmp (an emptyDir in the pod).
# $1 = directory mounted read-only at /in, $2 = directory mounted at /outputs.
run_locked() {
  in=$1 outputs=$2
  shift 2
  docker run --rm --platform linux/amd64 --network none --read-only --tmpfs /tmp \
    -v "$in:/in:ro" -v "$outputs:/outputs" "$IMAGE" "$@"
}

image() {
  base
  docker build --platform linux/amd64 --build-arg "BASE_IMAGE=$RUNTIME" --build-arg "RUNNER_VERSION=$RUNNER_VERSION" -t "$IMAGE" .
  tmp=$(mktemp -d)
  trap 'rm -rf "$tmp"' EXIT
  examples=$(pwd)/examples

  echo "1. the example runs locked down and writes an ok result"
  mkdir -m 0777 "$tmp/1"
  run_locked "$examples" "$tmp/1" run-analysis /in/analysis.py /in/cohort /outputs/result.json \
    || fail "run-analysis exited non-zero"
  grep -q '"status":"ok"' "$tmp/1/result.json" || fail "result is not ok: $(cat "$tmp/1/result.json")"

  echo "2. pip, ensurepip and every other installer are gone"
  for cmd in "pip --version" "pip3 --version" "pip3.12 --version" "python3 -m pip --version" "python3 -m ensurepip" \
    "/usr/bin/python3.12 -m pip --version" "/usr/bin/python3.12 -m ensurepip" "/usr/bin/python3.9 -m ensurepip" \
    "micropipenv --version" "python3 -m micropipenv --version" "uv --version" "uvx --version" "python3 -m uv --version" \
    "virtualenv --version" "python3 -m virtualenv --version"; do
    if docker run --rm --platform linux/amd64 --network none "$IMAGE" sh -c "$cmd" >/dev/null 2>&1; then
      fail "'$cmd' works in the image"
    fi
  done

  echo "3. runs as user 1001 by default, and as a random user in group 0 (OpenShift)"
  uid=$(docker run --rm --platform linux/amd64 "$IMAGE" id -u)
  [ "$uid" = 1001 ] || fail "runs as user $uid"
  docker run --rm --platform linux/amd64 --network none --user 1000740000:0 \
    -v "$examples:/in:ro" "$IMAGE" \
    sh -c 'run-analysis /in/analysis.py /in/cohort /outputs/result.json && cat /outputs/result.json' \
    | grep -q '"status":"ok"' || fail "a random user in group 0 cannot run the example into /outputs"

  echo "4. Python is 3.12, and ACRO's default.yaml is SPMS's thresholds.yaml, byte for byte"
  docker run --rm --platform linux/amd64 "$IMAGE" python3 -c 'import sys; assert sys.version_info[:2] == (3, 12)' \
    || fail "Python is not 3.12"
  docker run --rm --platform linux/amd64 -e MPLCONFIGDIR=/tmp "$IMAGE" sh -c \
    'cat "$(python3 -c "import acro, os; print(os.path.dirname(acro.__file__))")/default.yaml"' \
    | cmp -s - ../upstream/spms-spe-workbench-images/jupyter-acro/thresholds.yaml \
    || fail "ACRO's default.yaml is not SPMS's thresholds.yaml"

  echo "5. code cannot open a network connection"
  mkdir -m 0777 "$tmp/5" "$tmp/5in"
  cp -r "$examples/cohort" "$tmp/5in/cohort"
  cat >"$tmp/5in/analysis.py" <<'EOF'
import socket


def site_analysis(df):
    socket.create_connection(("1.1.1.1", 53), timeout=2)
    return {"n": len(df)}
EOF
  run_locked "$tmp/5in" "$tmp/5" run-analysis /in/analysis.py /in/cohort /outputs/result.json
  grep -q '"code":"code_error"' "$tmp/5/result.json" || fail "network: $(cat "$tmp/5/result.json")"

  echo "6. code cannot change the dataset"
  mkdir -m 0777 "$tmp/6" "$tmp/6in"
  cp -r "$examples/cohort" "$tmp/6in/cohort"
  cat >"$tmp/6in/analysis.py" <<'EOF'
def site_analysis(df):
    with open("/in/cohort/cohort.csv", "w") as f:
        f.write("age,sex\n")
    return {"n": len(df)}
EOF
  run_locked "$tmp/6in" "$tmp/6" run-analysis /in/analysis.py /in/cohort /outputs/result.json
  grep -q '"code":"code_error"' "$tmp/6/result.json" || fail "dataset write: $(cat "$tmp/6/result.json")"
  cmp -s "$examples/cohort/cohort.csv" "$tmp/6in/cohort/cohort.csv" || fail "the dataset was changed"

  echo "7. the advertised libraries import under a read-only root file system"
  mkdir -m 0777 "$tmp/7" "$tmp/7in"
  cp -r "$examples/cohort" "$tmp/7in/cohort"
  cat >"$tmp/7in/analysis.py" <<'EOF'
import matplotlib.pyplot as plt
import numpy
import scipy.stats
import sklearn.linear_model


def site_analysis(df):
    plt.figure()
    return {"n": len(df)}
EOF
  run_locked "$tmp/7in" "$tmp/7" run-analysis /in/analysis.py /in/cohort /outputs/result.json
  grep -q '"status":"ok"' "$tmp/7/result.json" || fail "libraries: $(cat "$tmp/7/result.json")"

  echo "8. site_analysis(df, acro) runs locked down and writes ACRO's evidence"
  mkdir -m 0777 "$tmp/8" "$tmp/8in"
  cp -r "$examples/cohort" "$tmp/8in/cohort"
  cat >"$tmp/8in/analysis.py" <<'EOF'
def site_analysis(df, acro):
    acro.pivot_table(df, index="sex", values="age", aggfunc="count")
    return {"n": len(df)}
EOF
  run_locked "$tmp/8in" "$tmp/8" run-analysis /in/analysis.py /in/cohort /outputs/result.json
  grep -q '"acro":{"tables":\[{"method":"pivot_table"' "$tmp/8/result.json" || fail "ACRO evidence: $(cat "$tmp/8/result.json")"

  echo "9. the runner has SPMS's jupyter-acro libraries, less the removed researcher-facing parts and the installers"
  # Names compared as pip does: lowercase, with '-', '_' and '.' the same.
  normalize() { sed -E 's/^([^=]+)==/\1 /' | awk '{ n = tolower($1); gsub(/[-_.]+/, "-", n); print n "==" $2 }'; }
  { grep -v '^#' ../images/spe-runtime-jupyter-acro/removed-packages.txt | awk 'NF { print $1 "==x" }'
    printf '%s\n' pip==x uv==x micropipenv==x virtualenv==x; } | normalize | sed 's/==x$//' >"$tmp/removed.txt"
  docker run --rm -i --platform linux/amd64 --network none --entrypoint "" "$WORKBENCH" python3 - <list-libraries.py \
    | normalize | awk -F'==' 'NR == FNR { removed[$1]; next } !($1 in removed)' "$tmp/removed.txt" - >"$tmp/expected-libraries.txt"
  docker run --rm --platform linux/amd64 --network none "$IMAGE" cat /opt/runner/libraries.txt | normalize >"$tmp/runner-libraries.txt"
  diff "$tmp/expected-libraries.txt" "$tmp/runner-libraries.txt" >&2 || fail "the runner's libraries differ from jupyter-acro's less the removed ones"

  echo "image checks passed"
}

case "${1:-all}" in
  unit) shift; unit "$@" ;;
  image) image ;;
  all) ../images/check-workbench-copy.sh && unit && image ;;
  *) echo "usage: $0 [unit [pytest args] | image]" >&2; exit 2 ;;
esac
