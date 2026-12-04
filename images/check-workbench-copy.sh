#!/bin/sh
# Usage: images/check-workbench-copy.sh
# The images repo builds the federated workbench from a copy of the researcher's tools
# (jupyter-acro-federated/federated/), made by images/sync-workbench.sh. This checks that the copy at the submodule's
# tag is exactly what the sync would write from this repo, so the SPE never runs other tools than the hospitals. It fails,
# with a diff, when they differ, and passes, saying so, while the submodule's tag has no workbench folder yet.
# WORKBENCH_COPY=<dir> checks another copy.
set -eu
cd "$(dirname "$0")/.."
. images/versions.env

copy=${WORKBENCH_COPY:-upstream/spms-spe-workbench-images/jupyter-acro-federated/federated}
if [ ! -d "$copy" ]; then
  echo "no workbench folder at tag $SPMS_TAG yet: nothing to compare"
  exit 0
fi

tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
images/sync-workbench.sh "$tmp" >/dev/null
if ! diff -r "$tmp/jupyter-acro-federated/federated" "$copy" >&2; then
  echo "FAIL: the workbench's copy of the researcher tools ($copy) differs from this repo's; run images/sync-workbench.sh" >&2
  echo "on the images repo, release it, and move the submodule to the new tag" >&2
  exit 1
fi
echo "the workbench's copy of the researcher tools matches this repo's"
