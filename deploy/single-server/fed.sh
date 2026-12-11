#!/bin/sh
# Usage: deploy/single-server/fed.sh <docker compose arguments>, as root on the server.
# Docker Compose for the deployment: project "federated", the file render.py wrote, the secrets, the site file and the
# image versions. For example: fed.sh ps, fed.sh logs -f agent-hospital-a, fed.sh restart submission-api.
set -eu
repo=$(cd "$(dirname "$0")/../.." && pwd)
exec docker compose -p federated \
  --env-file /opt/federated/secrets/secrets.env --env-file /opt/federated/site.env --env-file "$repo/images/versions.env" \
  -f /opt/federated/run/compose.json "$@"
