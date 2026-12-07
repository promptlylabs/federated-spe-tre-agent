#!/bin/sh
# Usage: deploy/single-server/check-public.sh <public-ip> <tailnet-host>, from a machine OUTSIDE the tailnet.
# Checks what the internet sees: only ports 80 and 443 open (22 too while ALLOW_SSH=1), only DAAMS's routes and
# Dare-Control's token routes answer, and the tailnet sites do not. Asks for the daams client secret (not shown).
# Needs nmap and curl. Prints one line per check and exits 1 if any fails.
set -u
ip=$1 tailnet=$2
orch=https://${ORCHESTRATOR_HOST:-orchestrator.spe-lab.promptlyhealth.ai}
auth=https://${AUTH_HOST:-auth.spe-lab.promptlyhealth.ai}
failures=0
check() { if [ "$2" = "$3" ]; then echo "ok    $1"; else echo "FAIL  $1: got $2, expected $3"; failures=$((failures + 1)); fi; }
status() { curl -s -o /dev/null -w '%{http_code}' --max-time 20 "$@"; }

open_ports=$(nmap -Pn -T4 -p- --open -oG - "$ip" | sed -n 's/.*Ports: //p' | tr ',' '\n' | sed -n 's#^ *\([0-9]*\)/open.*#\1#p' | sort -n | tr '\n' ' ')
check "open ports" "$open_ports" "$([ "${ALLOW_SSH:-0}" = 1 ] && echo '22 80 443 ' || echo '80 443 ')"

check "service-info answers" "$(status "$orch/v1/service-info")" 200
for path in /swagger /api/FederatedTask/Enqueue /api/FederatedTask/GetStudyAudit /hangfire; do
  check "$orch$path is closed" "$(status "$orch$path")" 404
done
for path in /admin/ /realms/master/ /realms/hospital-a-egress/.well-known/openid-configuration; do
  check "$auth$path is closed" "$(status "$auth$path")" 404
done
check "Dare-Control discovery answers" "$(status "$auth/realms/Dare-Control/.well-known/openid-configuration")" 200

printf 'daams client secret (not shown): '
stty -echo; read -r secret; stty echo; echo
check "daams gets a token" "$(printf 'client_secret=%s' "$secret" | status -X POST "$auth/realms/Dare-Control/protocol/openid-connect/token" \
  -d grant_type=client_credentials -d client_id=daams --data @-)" 200

tailnet_status=$(status --resolve "$tailnet:443:$ip" "https://$tailnet/")
if [ "$tailnet_status" = 200 ]; then
  check "the tailnet name does not answer on the public IP" 200 "not 200"
else
  check "the tailnet name does not answer on the public IP" ok ok
fi
for port in 8440 8450; do
  check "port $port is closed from outside" "$(status --connect-timeout 5 "https://$ip:$port/" -k)" 000
done

if [ "$failures" != 0 ]; then
  echo "$failures check(s) failed."
  exit 1
fi
echo "All checks passed."
