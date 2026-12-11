#!/bin/sh
# Usage: deploy/single-server/setup-signing.sh, as root on the server, with Vault unsealed.
# Sets up task signing with dev/federated/vault/setup.py: the Transit key task-signing, the AppRole for Submission's
# address, and the public keys for the Agents. Safe to run again (init-vault.sh runs it once; run it after a failed
# attempt, or after rotating the key, so the Agents get every key version). Asks for Vault's root token (not shown),
# then restarts Submission and the Agents so they read the new files.
set -eu
here=$(cd "$(dirname "$0")" && pwd)
repo=$(cd "$here/../.." && pwd)

printf 'Root token (not shown): '
trap 'stty echo' EXIT INT
stty -echo; read -r VAULT_TOKEN; stty echo; echo
VAULT_TOKEN=$(printf '%s' "$VAULT_TOKEN" | tr -d '[:space:]')
case $VAULT_TOKEN in
  hvs.*) ;;
  *) echo "That is not a root token: it starts with hvs. (an unseal key does not)." >&2; exit 1 ;;
esac
export VAULT_TOKEN
docker run --rm --network federated_orchestrator -e VAULT_ADDR=http://vault:8200 -e VAULT_TOKEN -e ORCHESTRATOR_CIDR=172.31.240.10/32 \
  -v "$repo/dev/federated/vault:/vault:ro" -v federated_signing-orchestrator:/orchestrator -v federated_signing-public:/public \
  python:3.12.7-alpine3.20 python3 /vault/setup.py
unset VAULT_TOKEN

# shellcheck disable=SC2046  # one service name per word
"$here/fed.sh" restart submission-api $("$here/fed.sh" ps --services | grep '^agent-')
