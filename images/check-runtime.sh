#!/bin/sh
# Usage: images/check-runtime.sh <image>
# Checks that <image> is a runtime image: the research environment's Python, data-science libraries and ACRO with its
# thresholds, and none
# of the researcher-facing parts (Jupyter server, JupyterLab, notebook, kernels).
set -eu
image=${1:?usage: $0 <image>}

fail() {
  echo "FAIL: $*" >&2
  exit 1
}

run() {
  docker run --rm --platform linux/amd64 --network none --entrypoint "" "$image" "$@"
}

echo "1. Python is 3.12"
run python3 -c 'import sys; assert sys.version_info[:2] == (3, 12), sys.version' || fail "Python is not 3.12"

echo "2. the data-science libraries and ACRO import"
run python3 -c 'import pandas, numpy, scipy, statsmodels, matplotlib, pyarrow, acro' || fail "a library does not import"

echo "3. ACRO uses SPMS's thresholds: its default.yaml has SPMS_THRESHOLDS_SHA256 (images/versions.env)"
. "$(dirname "$0")/versions.env"
sum=$(run sh -c 'cat "$(python3 -c "import acro, os; print(os.path.dirname(acro.__file__))")/default.yaml"' 2>/dev/null \
  | shasum -a 256 | cut -d' ' -f1)
[ "$sum" = "$SPMS_THRESHOLDS_SHA256" ] || fail "ACRO's default.yaml has SHA-256 $sum, not SPMS_THRESHOLDS_SHA256"

echo "4. no researcher-facing parts"
for module in jupyter_server jupyterlab notebook ipykernel jupyter_server_terminals terminado elyra; do
  if run python3 -c "import $module" >/dev/null 2>&1; then
    fail "$module is in the image"
  fi
done
for command in jupyter-lab jupyter-server jupyter-notebook jupyter-labextension jupyter-labhub jupyter-elyra \
  start-notebook.sh pylsp nbdime gitpuller debugpy; do
  if run sh -c "command -v $command" >/dev/null 2>&1; then
    fail "$command is in the image"
  fi
done
for leftover in /opt/app-root/share/jupyter/kernels /opt/app-root/share/jupyter/lab /opt/app-root/share/jupyter/labextensions \
  /opt/app-root/etc/jupyter/jupyter_server_config.py /opt/app-root/bin/utils; do
  if run test -e "$leftover"; then
    fail "$leftover is still in the image"
  fi
done

echo "runtime checks passed"
