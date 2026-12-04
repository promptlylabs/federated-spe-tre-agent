#!/bin/sh
# Usage: images/sync-workbench.sh <images repo checkout>
# Writes the researcher's tools into the images repo's workbench folder, jupyter-acro-federated/federated/, replacing
# what is there: the run_analysis package, the three command wrappers, the library lister, the hospitals' default
# code-scan rules and the pinned Semgrep. This repo is their source: edit them here, never in the images repo.
# images/check-workbench-copy.sh checks the copy at the submodule's tag.
set -eu
checkout=${1:?usage: $0 <images repo checkout>}
[ -d "$checkout" ] || { echo "error: $checkout is not a directory" >&2; exit 1; }
cd "$(dirname "$0")/.."

dest="$checkout/jupyter-acro-federated/federated"
rm -rf "$dest"
mkdir -p "$dest/bin"
cp -R runner/src/run_analysis "$dest/run_analysis"
find "$dest/run_analysis" \( -name __pycache__ -o -name '*.pyc' \) -prune -exec rm -rf {} +
for command in run-analysis check-analysis convert-notebook; do
  cp "runner/bin/$command" "$dest/bin/$command"
done
cp runner/list-libraries.py "$dest/list-libraries.py"
cp Agent/Agent.Api/ScanRules/default.yaml "$dest/scan-rules.yaml"
cp Agent/Agent.Api/ScanRules/requirements.txt "$dest/semgrep-requirements.txt"
echo "wrote $dest"
