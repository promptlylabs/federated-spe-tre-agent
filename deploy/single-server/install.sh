#!/bin/sh
# Usage: deploy/single-server/install.sh, as root on the server, from the checkout in REPO_DIR.
# Installs or updates the deployment: adds missing secrets, renders the files into /opt/federated/run, gets the runner
# (pulled from the image registry when site.env sets RUNNER_IMAGE, built from the submodule otherwise), builds the other images and
# starts everything. Safe to run again: existing secrets, volumes and realms stay as they are. The first run prints the
# new secrets once: store them in your password manager before you go on.
set -eu
here=$(cd "$(dirname "$0")" && pwd)
repo=$(cd "$here/../.." && pwd)
[ "$(id -u)" = 0 ] || { echo "Run install.sh as root." >&2; exit 1; }
[ -f /opt/federated/site.env ] || { echo "Write /opt/federated/site.env first (see $here/site.env.example)." >&2; exit 1; }

# After a reboot, Docker must not start Caddy before the Tailscale IP exists: Caddy's tailnet ports are bound to it, and a
# container whose bind fails at boot is not retried. So Docker waits for Tailscale (up to a minute), and the kernel lets
# Caddy bind that address even if it is still missing, so the public sites start in any case.
mkdir -p /etc/systemd/system/docker.service.d
cat > /etc/systemd/system/docker.service.d/10-after-tailscale.conf <<'UNIT'
[Unit]
After=tailscaled.service
Wants=tailscaled.service

[Service]
ExecStartPre=/bin/sh -c 'for i in $(seq 60); do tailscale ip -4 >/dev/null 2>&1 && exit 0; sleep 1; done; exit 0'
UNIT
echo 'net.ipv4.ip_nonlocal_bind = 1' > /etc/sysctl.d/90-federated.conf
sysctl -q -p /etc/sysctl.d/90-federated.conf
systemctl daemon-reload

# A value from an env file, without the quotes Compose also strips (a robot name has a $, so it is written in '…').
value() { sed -n "s/^$1=//p" "$2" | sed "s/^'\(.*\)'\$/\1/; s/^\"\(.*\)\"\$/\1/"; }
hospitals=$(value HOSPITALS_FILE /opt/federated/site.env)
case $hospitals in
  "") hospitals="$here/hospitals.txt" ;;
  /*) ;;
  *) hospitals="$here/$hospitals" ;;
esac
mode=$(value ORCHESTRATOR /opt/federated/site.env)

python3 "$here/make_secrets.py" --hospitals "$hospitals" --site /opt/federated/site.env --secrets-dir /opt/federated/secrets
python3 "$here/render.py" --site /opt/federated/site.env --hospitals "$hospitals" \
  --secrets /opt/federated/secrets/secrets.env --out /opt/federated/run >/dev/null
runner_image=$(value RUNNER_IMAGE /opt/federated/site.env)
if [ -n "$runner_image" ]; then
  registry=${runner_image%%/*}
  robot=$(value HARBOR_ROBOT_NAME /opt/federated/secrets/secrets.env)
  [ -n "$robot" ] || { echo "Set HARBOR_ROBOT_NAME and HARBOR_ROBOT_SECRET in /opt/federated/secrets/secrets.env." >&2; exit 1; }
  value HARBOR_ROBOT_SECRET /opt/federated/secrets/secrets.env | docker login "$registry" -u "$robot" --password-stdin >/dev/null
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
if [ "$mode" = external ]; then
  echo "Deployed $(cat /opt/federated/DEPLOYED_COMMIT) (external orchestrator). Send /opt/federated/run/node-keys/node-keys.json to the orchestrator's operator to register (RUNBOOK.md, \"External orchestrator\")."
else
  echo "Deployed $(cat /opt/federated/DEPLOYED_COMMIT). If Vault is new, run $here/init-vault.sh; after a reboot, $here/unseal.sh."
fi
