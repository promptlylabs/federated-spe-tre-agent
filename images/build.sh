#!/bin/sh
# Usage: images/build.sh
# Builds jupyter-acro and then its runtime image (jupyter-acro-runtime) from the submodule at its pinned tag, then checks
# the runtime image. The registry part of both names is FEDERATED_REGISTRY (default federated.local).
set -eu
cd "$(dirname "$0")/.."

. images/versions.env
REGISTRY=${FEDERATED_REGISTRY:-federated.local}
WORKBENCH=$REGISTRY/spms-datalake/spe-workbench-jupyter-acro:$SPMS_TAG
RUNTIME=$REGISTRY/spms-datalake/spe-runtime-jupyter-acro:$SPMS_TAG
SOURCE=upstream/spms-spe-workbench-images

images/check-source.sh
docker build --platform linux/amd64 -t "$WORKBENCH" "$SOURCE/jupyter-acro"
docker build --platform linux/amd64 --build-arg "BASE_IMAGE=$WORKBENCH" -t "$RUNTIME" "$SOURCE/jupyter-acro-runtime"
images/check-runtime.sh "$RUNTIME"
