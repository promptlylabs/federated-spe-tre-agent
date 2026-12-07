#!/bin/sh
# Usage: deploy/single-server/init-vault.sh, as root on the server, once, after the first install.sh.
# Initialises Vault (3 unseal keys, 2 needed), shows the keys and the root token once for 1Password, unseals it, and sets up
# task signing with dev/federated/vault/setup.py: the Transit key task-signing, the AppRole for Submission's address, and
# the public key for the Agents. Then restarts Submission and the Agents so they read the new files.
set -eu
here=$(cd "$(dirname "$0")" && pwd)
repo=$(cd "$here/../.." && pwd)
vault() { "$here/fed.sh" exec -T vault vault "$@" -address=http://127.0.0.1:8200; }

if vault status -format=json 2>/dev/null | grep -q '"initialized": true'; then
  echo "Vault is already initialised. After a restart, run $here/unseal.sh." >&2
  exit 1
fi
echo "Vault's three unseal keys and its root token follow. Store all four in 1Password now:"
echo "they are shown once and are not written on this server."
vault operator init -key-shares=3 -key-threshold=2
printf 'Press Enter when they are in 1Password.'; read -r _
"$here/unseal.sh"

printf 'Root token (not shown): '
stty -echo; read -r VAULT_TOKEN; stty echo; echo
export VAULT_TOKEN
docker run --rm --network federated_orchestrator -e VAULT_ADDR=http://vault:8200 -e VAULT_TOKEN -e ORCHESTRATOR_CIDR=172.31.240.10/32 \
  -v "$repo/dev/federated/vault:/vault:ro" -v federated_signing-orchestrator:/orchestrator -v federated_signing-public:/public \
  python:3.12.7-alpine3.20 python3 /vault/setup.py
unset VAULT_TOKEN

# shellcheck disable=SC2046  # one service name per word
"$here/fed.sh" restart submission-api $("$here/fed.sh" ps --services | grep '^agent-')
