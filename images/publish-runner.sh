#!/bin/sh
# Usage: images/publish-runner.sh [--check] [<registry>/<repository>]
# Publishes the runner image built on this machine (federated.local/spms-datalake/federated-runner:<RUNNER_VERSION>, from
# images/build.sh or the dev stack) to the project's image registry, and prints its name with its digest: the value for a site's
# approved image (the trial server's RUNNER_IMAGE). A published version is never replaced: the script refuses to push a
# version that is already there. Log in first, with the robot account from your password manager (the single quotes keep the $):
#   docker login <registry> -u 'robot$<name>'
# The registry accepts pushes only from GitHub's runners, so the push runs in .github/workflows/release-runner.yml.
# --check only checks that the version is not published yet (the workflow runs it before the long build).
set -eu
check_only=0
if [ "${1:-}" = --check ]; then check_only=1; shift; fi
cd "$(dirname "$0")/.."
. images/versions.env

target=${1:-registry.promptly.health/promptly/federated-runner}:$RUNNER_VERSION
local_image=federated.local/spms-datalake/federated-runner:$RUNNER_VERSION

# Logged in to the registry? Without a login the registry answers "no such manifest" for everything in a private project, so the
# check below could not tell a new version from one it may not see.
registry=${target%%/*}
python3 - "$registry" <<'PY' || { echo "Log in to $registry first: docker login $registry -u 'robot\$<name>'" >&2; exit 1; }
import json, os, sys
config = os.path.join(os.environ.get("DOCKER_CONFIG", os.path.expanduser("~/.docker")), "config.json")
auths = json.load(open(config)).get("auths", {}) if os.path.exists(config) else {}
sys.exit(0 if any(sys.argv[1] in key for key in auths) else 1)
PY

# Is the version there already? Only "not found" lets the push go ahead; any other error (network) stops it.
if answer=$(docker manifest inspect "$target" 2>&1); then
  echo "$target is already published; a version is never replaced. Set a new RUNNER_VERSION in images/versions.env." >&2
  exit 1
fi
case $answer in
  *"no such manifest"*|*"not found"*|*"NOT_FOUND"*|*"MANIFEST_UNKNOWN"*) ;;
  *) echo "Could not check whether $target exists: $answer" >&2; exit 1 ;;
esac

if [ "$check_only" = 1 ]; then
  echo "$target is not published yet."
  exit 0
fi

docker image inspect "$local_image" >/dev/null 2>&1 \
  || { echo "$local_image is not on this machine: build it with runner/test.sh image." >&2; exit 1; }
docker tag "$local_image" "$target"
docker push "$target" || { docker rmi "$target" >/dev/null; echo "The push was refused: does this account have push rights on ${target%/*}?" >&2; exit 1; }
digest=$(docker image inspect --format '{{range .RepoDigests}}{{println .}}{{end}}' "$target" | grep "^${target%:*}@" | head -n 1)
echo
echo "Published: $target"
echo "Approve it by digest: ${target}@${digest#*@}"
