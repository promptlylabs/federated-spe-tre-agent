#!/bin/sh
# Usage: deploy/single-server/unseal.sh, as root on the server, after every start of Vault (a reboot, a restart).
# Asks for two of the three unseal keys (from your password manager; not shown, not stored) and unseals Vault.
set -eu
here=$(cd "$(dirname "$0")" && pwd)
for i in 1 2; do
  printf 'Unseal key %s (not shown): ' "$i"
  stty -echo; read -r key; stty echo; echo
  # Through stdin (key=-), so the key never appears in a process's arguments. ("vault operator unseal -" takes "-" as the key.)
  printf '%s' "$key" | "$here/fed.sh" exec -T vault vault write -address=http://127.0.0.1:8200 sys/unseal key=- >/dev/null
done
"$here/fed.sh" exec -T vault vault status -address=http://127.0.0.1:8200 | grep -E '^(Initialized|Sealed)'
