#!/bin/sh
# Usage: deploy/single-server/check-public.sh <public-ip> <tailnet-host>, from a machine OUTSIDE the tailnet.
# Checks what the internet sees: only ports 80 and 443 open (22 too while ALLOW_SSH=1), only DAAMS's routes and
# Orchestrator's token routes answer, and the tailnet sites give nothing. Asks for the daams client secret (not shown).
# With MODE=external (site ORCHESTRATOR=external: the orchestrator runs elsewhere), no port may be open (22 only while
# ALLOW_SSH=1) and there are no public routes to check.
# Needs python3 and curl. Prints one line per check and exits 1 if any fails.
set -u
ip=$1 tailnet=$2
orch=https://${ORCHESTRATOR_HOST:-}
auth=https://${AUTH_HOST:-}
failures=0
check() { if [ "$2" = "$3" ]; then echo "ok    $1"; else echo "FAIL  $1: got $2, expected $3"; failures=$((failures + 1)); fi; }
status() { curl -s -o /dev/null -w '%{http_code}' --max-time 20 "$@"; }

# Every TCP port, with Python's standard library only (nothing to install): a port is open when a connection is accepted.
# The firewall drops the rest, so each waits for the timeout; 500 at a time takes a few minutes.
open_ports=$(python3 - "$ip" <<'PY'
import socket, sys
from concurrent.futures import ThreadPoolExecutor

def is_open(port):
    with socket.socket() as s:
        s.settimeout(1.5)
        return port if s.connect_ex((sys.argv[1], port)) == 0 else None

with ThreadPoolExecutor(500) as pool:
    print(" ".join(str(p) for p in pool.map(is_open, range(1, 65536)) if p) + " ")
PY
)
mode=${MODE:-local}
if [ "$mode" = external ]; then
  check "open ports" "$open_ports" "$([ "${ALLOW_SSH:-0}" = 1 ] && echo '22 ' || echo ' ')"
else
  check "open ports" "$open_ports" "$([ "${ALLOW_SSH:-0}" = 1 ] && echo '22 80 443 ' || echo '80 443 ')"
fi

if [ "$mode" != external ]; then
[ -n "${ORCHESTRATOR_HOST:-}" ] && [ -n "${AUTH_HOST:-}" ] || {
  echo "Set ORCHESTRATOR_HOST and AUTH_HOST to the public hostnames (site.env PUBLIC_ORCHESTRATOR_HOST, PUBLIC_AUTH_HOST)." >&2; exit 2; }

check "service-info answers" "$(status "$orch/v1/service-info")" 200
for path in /swagger /api/FederatedTask/Enqueue /api/FederatedTask/GetStudyAudit /hangfire; do
  check "$orch$path is closed" "$(status "$orch$path")" 404
done
for path in /admin/ /realms/master/ /realms/hospital-a-egress/.well-known/openid-configuration; do
  check "$auth$path is closed" "$(status "$auth$path")" 404
done
check "Orchestrator discovery answers" "$(status "$auth/realms/Orchestrator/.well-known/openid-configuration")" 200

printf 'daams client secret (not shown): '
stty -echo; read -r secret; stty echo; echo
check "daams gets a token" "$(printf 'client_secret=%s' "$secret" | status -X POST "$auth/realms/Orchestrator/protocol/openid-connect/token" \
  -d grant_type=client_credentials -d client_id=daams --data @-)" 200
fi

# With the tailnet name on the public IP, no tailnet site may answer: Caddy matches no site and replies with an empty
# 200, or the TLS handshake fails. Any content (Keycloak's console, a login page) would mean a tailnet site leaks.
for path in /admin/ /realms/hospital-a-egress/.well-known/openid-configuration /; do
  size=$(curl -s -o /dev/null -w '%{size_download}' --max-time 20 --resolve "$tailnet:443:$ip" "https://$tailnet$path")
  check "the tailnet name gets nothing on the public IP ($path)" "${size:-0} bytes" "0 bytes"
done
for port in 8440 8450; do
  check "port $port is closed from outside" "$(status --connect-timeout 5 "https://$ip:$port/" -k)" 000
done

if [ "$failures" != 0 ]; then
  echo "$failures check(s) failed."
  exit 1
fi
echo "All checks passed."
