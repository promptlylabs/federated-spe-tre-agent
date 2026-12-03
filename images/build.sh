#!/bin/sh
# Usage: images/build.sh
# Builds SPMS's jupyter-acro from the submodule at its pinned tag, then the runtime image from it, then checks the runtime
# image. The registry part of both names is FEDERATED_REGISTRY (default federated.local).
set -eu
cd "$(dirname "$0")/.."

. images/versions.env
REGISTRY=${FEDERATED_REGISTRY:-federated.local}
WORKBENCH=$REGISTRY/spms-datalake/spe-workbench-jupyter-acro:$SPMS_TAG
RUNTIME=$REGISTRY/spms-datalake/spe-runtime-jupyter-acro:$SPMS_TAG
SOURCE=upstream/spms-spe-workbench-images

if [ ! -f "$SOURCE/jupyter-acro/Dockerfile" ]; then
  echo "error: $SOURCE is not checked out. Run: git submodule update --init" >&2
  exit 1
fi
at=$(git -C "$SOURCE" describe --tags --exact-match 2>/dev/null || echo "an untagged commit")
if [ "$at" != "$SPMS_TAG" ]; then
  echo "error: $SOURCE is at $at, not tag $SPMS_TAG. Run: git submodule update --init" >&2
  exit 1
fi

docker build --platform linux/amd64 -t "$WORKBENCH" "$SOURCE/jupyter-acro"
docker build --platform linux/amd64 --build-arg "BASE_IMAGE=$WORKBENCH" -t "$RUNTIME" images/spe-runtime-jupyter-acro
images/check-runtime.sh "$RUNTIME"
