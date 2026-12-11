#!/bin/sh
# Usage: deploy/single-server/init-vault.sh, as root on the server, once, after the first install.sh.
# Initialises Vault (3 unseal keys, 2 needed), shows the keys and the root token once for your password manager, unseals it, and sets up
# task signing (setup-signing.sh, which can be run again on its own if that step fails).
set -eu
here=$(cd "$(dirname "$0")" && pwd)
vault() { "$here/fed.sh" exec -T vault vault "$@" -address=http://127.0.0.1:8200; }

if vault status -format=json 2>/dev/null | grep -q '"initialized": true'; then
  echo "Vault is already initialised. After a restart, run $here/unseal.sh." >&2
  exit 1
fi
echo "Vault's three unseal keys and its root token follow. Store all four in your password manager now:"
echo "they are shown once and are not written on this server."
vault operator init -key-shares=3 -key-threshold=2
printf 'Press Enter when they are in your password manager.'; read -r _
"$here/unseal.sh"

"$here/setup-signing.sh"
