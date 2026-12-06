#!/bin/sh
# Usage: images/check-source.sh
# Checks the submodule upstream/spms-spe-workbench-images before an image is built from it: checked out, at SPMS_TAG,
# with no local changes, and with the thresholds file images/versions.env names. A tag alone is not enough: git
# describe ignores uncommitted edits, which would then be built into the image under the tag's name.
set -eu
cd "$(dirname "$0")/.."

. images/versions.env
SOURCE=upstream/spms-spe-workbench-images
THRESHOLDS=$SOURCE/jupyter-acro/thresholds.yaml

fail() {
  echo "error: $*" >&2
  exit 1
}

[ -f "$SOURCE/jupyter-acro/Dockerfile" ] || fail "$SOURCE is not checked out. Run: git submodule update --init"
at=$(git -C "$SOURCE" describe --tags --exact-match 2>/dev/null || echo "an untagged commit")
[ "$at" = "$SPMS_TAG" ] || fail "$SOURCE is at $at, not tag $SPMS_TAG. Run: git submodule update --init"
[ -z "$(git -C "$SOURCE" status --porcelain)" ] || fail "$SOURCE has local changes: $(git -C "$SOURCE" status --porcelain | tr '\n' ' ')"

sum=$(git -C "$SOURCE" show "$SPMS_TAG:jupyter-acro/thresholds.yaml" | shasum -a 256 | cut -d' ' -f1)
[ "$sum" = "$SPMS_THRESHOLDS_SHA256" ] \
  || fail "thresholds.yaml at $SPMS_TAG has SHA-256 $sum, not SPMS_THRESHOLDS_SHA256 in images/versions.env"
safe=$(sed -n 's/^safe_threshold:[[:space:]]*\([0-9][0-9]*\).*/\1/p' "$THRESHOLDS")
[ "$safe" = "$SPMS_SAFE_THRESHOLD" ] \
  || fail "thresholds.yaml has safe_threshold ${safe:-none}, not SPMS_SAFE_THRESHOLD $SPMS_SAFE_THRESHOLD in images/versions.env"
