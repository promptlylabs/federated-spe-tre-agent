#!/bin/sh
# Usage: deploy/single-server/unseal.sh, as root on the server, after every start of Vault (a reboot, a restart).
# Asks for two of the three unseal keys (from 1Password; not shown, not stored) and unseals Vault.
set -eu
here=$(cd "$(dirname "$0")" && pwd)
for i in 1 2; do
  printf 'Unseal key %s (not shown): ' "$i"
  stty -echo; read -r key; stty echo; echo
  printf '%s' "$key" | "$here/fed.sh" exec -T vault vault operator unseal -address=http://127.0.0.1:8200 - >/dev/null
done
"$here/fed.sh" exec -T vault vault status -address=http://127.0.0.1:8200 | grep -E '^(Initialized|Sealed)'
