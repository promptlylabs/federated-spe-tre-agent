#!/bin/sh
# Usage: images/check-workbench-copy.sh
# The images repo builds the federated workbench from a copy of the researcher's tools
# (jupyter-acro-federated/federated/), made by images/sync-workbench.sh. This checks that the copy at the submodule's
# tag is exactly what the sync would write from this repo, so the SPE never runs other tools than the hospitals. It fails,
# with a diff, when they differ. The submodule must be checked out at SPMS_TAG with no local changes
# (images/check-source.sh), so a missing folder means the tag has none. WORKBENCH_COPY=<dir> checks another copy.
set -eu
cd "$(dirname "$0")/.."
. images/versions.env

if [ -n "${WORKBENCH_COPY:-}" ]; then
  copy=$WORKBENCH_COPY
  [ -d "$copy" ] || { echo "FAIL: WORKBENCH_COPY $copy is not a directory" >&2; exit 1; }
else
  images/check-source.sh
  copy=upstream/spms-spe-workbench-images/jupyter-acro-federated/federated
  if [ ! -d "$copy" ]; then
    echo "FAIL: tag $SPMS_TAG of the images repo has no workbench folder (jupyter-acro-federated/federated)" >&2
    exit 1
  fi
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
