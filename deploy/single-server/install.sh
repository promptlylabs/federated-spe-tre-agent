#!/bin/sh
# Usage: deploy/single-server/install.sh, as root on the server, from the checkout in REPO_DIR.
# Installs or updates the deployment: adds missing secrets, renders the files into /opt/federated/run, gets the runner
# (pulled from Harbor when site.env sets RUNNER_IMAGE, built from the submodule otherwise), builds the other images and
# starts everything. Safe to run again: existing secrets, volumes and realms stay as they are. The first run prints the
# new secrets once: store them in 1Password before you go on.
set -eu
here=$(cd "$(dirname "$0")" && pwd)
repo=$(cd "$here/../.." && pwd)
[ "$(id -u)" = 0 ] || { echo "Run install.sh as root." >&2; exit 1; }
[ -f /opt/federated/site.env ] || { echo "Write /opt/federated/site.env first (see $here/site.env.example)." >&2; exit 1; }

python3 "$here/make_secrets.py" --hospitals "$here/hospitals.txt" --secrets-dir /opt/federated/secrets
python3 "$here/render.py" --site /opt/federated/site.env --hospitals "$here/hospitals.txt" \
  --secrets /opt/federated/secrets/secrets.env --out /opt/federated/run >/dev/null

runner_image=$(sed -n 's/^RUNNER_IMAGE=//p' /opt/federated/site.env)
if [ -n "$runner_image" ]; then
  registry=${runner_image%%/*}
  robot=$(sed -n 's/^HARBOR_ROBOT_NAME=//p' /opt/federated/secrets/secrets.env)
  [ -n "$robot" ] || { echo "Set HARBOR_ROBOT_NAME and HARBOR_ROBOT_SECRET in /opt/federated/secrets/secrets.env." >&2; exit 1; }
  sed -n 's/^HARBOR_ROBOT_SECRET=//p' /opt/federated/secrets/secrets.env | docker login "$registry" -u "$robot" --password-stdin >/dev/null
  docker pull "$runner_image"
  docker logout "$registry" >/dev/null  # the robot's secret stays only in secrets.env
else
  "$repo/images/check-source.sh"
  "$here/fed.sh" --profile build build
fi
"$here/fed.sh" build

# The placeholder Caddy that got the certificates holds ports 80 and 443: remove it. Its store stays in /opt/federated/caddy.
for name in $(docker ps -a --filter ancestor=caddy:2.8.4 --format '{{.Names}} {{.Label "com.docker.compose.project"}}' |
              awk '$2 != "federated" { print $1 }'); do
  echo "Removing the placeholder Caddy container $name"
  docker rm -f "$name" >/dev/null
done

"$here/fed.sh" up -d --remove-orphans
git -C "$repo" rev-parse HEAD > /opt/federated/DEPLOYED_COMMIT
echo "Deployed $(cat /opt/federated/DEPLOYED_COMMIT). If Vault is new, run $here/init-vault.sh; after a reboot, $here/unseal.sh."
