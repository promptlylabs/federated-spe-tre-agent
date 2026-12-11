#!/usr/bin/env bash
# The federated SPE demo on the local dev stack, with three hospitals (start them with --profile demo):
#
#   1. Main path: are people with type 2 diabetes whose HbA1c is poorly controlled admitted to hospital for a
#      complication more often? Asked of hospital-a, hospital-b and hospital-c, each on its own linked extract. The
#      reviewers at A and B approve; the reviewer at C blocks its result, whose ACRO table has a cell of 2 amputations.
#      One pooled result is stored from A and B, with the small amputation count withheld, and the study's audit shows
#      C's rejection.
#   2. R1: code that opens a network connection is refused at every hospital's input checks; nothing runs.
#
#   ./demo.sh                 live: pauses between scenes, opens each hospital's review page, waits for each decision
#   ./demo.sh --unattended    no pauses; decides through each hospital's Egress API; exits 1 if anything ends unexpectedly
#
# The study is submitted through the TES API as DAAMS's client, as Lake Admin will. See dev/federated/README.md
# ("Three hospitals" and "Demo") for starting the stack and the checklist before recording.
set -uo pipefail

. "$(dirname "$0")/lib.sh"
HERE=$(cd "$(dirname "$0")" && pwd)

MODE=live
[ "${1:-}" = "--unattended" ] && MODE=unattended

# --- look -------------------------------------------------------------------------------------------------------------
B=$'\033[1m'; DIM=$'\033[2m'; G=$'\033[32m'; R=$'\033[31m'; A=$'\033[33m'; C=$'\033[36m'; X=$'\033[0m'
PICKUP_TIMEOUT=150   # seconds for a hospital's Agent to pick its part up (it polls once a minute)
RUN_TIMEOUT=600      # seconds for the code to run and its result to wait for review (MaxRunMinutes is 5 here)
OUTCOME_TIMEOUT=300  # seconds for the study to be pooled once the decisions are in (sweep and aggregator polls)
REVIEW_TIMEOUT=$(( ${DEMO_REVIEW_MINUTES:-15} * 60 ))   # live: how long to wait for the reviewers

# The pooled result of the main path, from data/demo/check.sh (hospitals A and B; see data/demo/README.md): 2,399
# people; admission rates 6.3%, 7.7%, 11.3% and 18.1% by HbA1c band, so the poorly controlled are admitted 2.9 times as
# often; by reason, amputations (7) are withheld, and with them the smallest released reason (diabetic foot, 39).
EXPECTED_N=2399
EXPECTED_RATES='{"<7%": 6.3, "7-8%": 7.7, "8-9%": 11.3, ">=9%": 18.1}'
EXPECTED_RATIO=2.9
EXPECTED_REASONS='{"amputation": null, "cardiovascular": 90, "diabetic_foot": null, "hyperglycaemia": 46, "hypoglycaemia": 44}'

FAILURES=0
SUMMARY=()

heading() { printf '\n%s━━ %s ━━%s\n' "$B" "$1" "$X"; }
say()     { printf '%s\n' "$1"; }
ok()      { printf '\r\033[K%s✓%s %s %s%s%s\n' "$G" "$X" "$1" "$DIM" "${2:-}" "$X"; }
fail()    { printf '\r\033[K%s■%s %s %s%s%s\n' "$R" "$X" "$1" "$DIM" "${2:-}" "$X"; FAILURES=$((FAILURES + 1)); }
waiting() { printf '\r\033[K%s⏳%s %s %s%s%s' "$A" "$X" "$1" "$DIM" "${2:-}" "$X"; }
pause()   { [ "$MODE" = live ] && { printf '\n%sPress Enter %s…%s' "$DIM" "$1" "$X"; read -r _; }; return 0; }

# --- DAAMS's side: submit and follow through the TES API --------------------------------------------------------------
daams_token() {
  local file=$TOKEN_CACHE/daams
  if [ -s "$file" ] && [ "$(head -n 1 "$file")" -gt "$(date +%s)" ]; then tail -n 1 "$file"; return 0; fi
  curl -sf "$KEYCLOAK/protocol/openid-connect/token" -d grant_type=client_credentials -d client_id=daams \
    --data-urlencode "client_secret=$DAAMS_CLIENT_SECRET" |
    python3 -c 'import sys, json, time; t = json.load(sys.stdin); print(int(time.time()) + int(t.get("expires_in", 60)) - 30); print(t["access_token"])' \
    > "$file" || return 1
  tail -n 1 "$file"
}

# The study as DAAMS sends it: the code inline, one dataset input per hospital (its name is the hospital), the command
# naming /data. study_body <code.py> <hospital>...
study_body() {
  local path=$1 h pairs=()
  shift
  for h in "$@"; do pairs+=("$h=$(dataset_of "$h")"); done
  python3 - "$RUNNER_IMAGE" "$DAAMS_PERMIT_ID" "$path" "${pairs[@]}" <<'PY'
import hashlib, json, sys, uuid
image, permit, path = sys.argv[1:4]
datasets = [pair.split("=", 1) for pair in sys.argv[4:]]
hospitals = [h for h, _ in datasets]
raw = open(path, "rb").read()
print(json.dumps({
    "name": "Diabetes control and complication admissions",
    "executors": [{"image": image,
                   "command": ["run-analysis", "/code/analysis.py", "/data", "/outputs/result.json"]}],
    "inputs": [{"path": "/code/analysis.py", "type": "FILE", "content": raw.decode("utf-8")}]
              + [{"name": h, "url": f"dataset://{d}", "path": f"/data/{d}", "type": "DIRECTORY"} for h, d in datasets],
    "outputs": [{"path": "/outputs/result.json", "url": "result://", "type": "FILE"}],
    "tags": {"fed.sites": "|".join(hospitals), "fed.study_id": f"demo-{uuid.uuid4().hex[:8]}",
             "fed.code_sha256": hashlib.sha256(raw).hexdigest(), "fed.permit_id": permit,
             "fed.requested_by": "researcher"},
}))
PY
}

# submit <code.py>: submits the study to the three hospitals; prints its version ID.
submit() {
  local body response code
  body=$(study_body "$1" $DEMO_HOSPITALS) || return 1
  response=$(curl -s -w '\n%{http_code}' -X POST "${DAAMS_SUBMISSION:-$SUBMISSION}/v1/tasks" -H "Authorization: Bearer $(daams_token)" \
    -H 'Content-Type: application/json' -d "$body")
  code=${response##*$'\n'}; response=${response%$'\n'*}
  [ "$code" = 200 ] || { echo "the study was refused (HTTP $code): $response" >&2; return 1; }
  python3 -c 'import sys, json; print(json.load(sys.stdin)["id"])' <<<"$response"
}

# meta <version-id> <key>: one value of the study's TES metadata (empty when absent).
meta() {
  curl -sf "${DAAMS_SUBMISSION:-$SUBMISSION}/v1/tasks/$1?view=BASIC" -H "Authorization: Bearer $(daams_token)" |
    python3 -c 'import sys, json; print((json.load(sys.stdin).get("logs") or [{}])[0].get("metadata", {}).get(sys.argv[1], ""))' "$2" 2>/dev/null
}

# A part's phases that never change again.
FINAL_PHASES="released rejected_by_input_checks rejected_at_output_approval failed canceled"

# wait_parts <version-id> <limit seconds> <label> <phase>...: waits until every hospital's part is in one of the phases.
# Returns 1 at once, naming the hospital, when a part ends in another phase; on timeout names each hospital still waiting.
wait_parts() {
  local version=$1 limit=$2 label=$3 start=$SECONDS h phase late
  shift 3
  while :; do
    late=""
    for h in $DEMO_HOSPITALS; do
      phase=$(meta "$version" "hospital.$h.phase")
      case " $* " in
        *" $phase "*) ;;
        *) case " $FINAL_PHASES " in
             *" $phase "*) printf '\r\033[K'
                           echo "$h ended $phase: $(task_json "$(meta "$version" "hospital.$h.task_id")" | python3 -c '
import json, sys
m = (json.load(sys.stdin).get("logs") or [{}])[0].get("metadata", {})
print(m.get("error_code", ""), m.get("error_message", ""))' 2>/dev/null)"
                           return 1 ;;
           esac
           late="$late $h ($phase)" ;;
      esac
    done
    [ -z "$late" ] && { printf '\r\033[K'; return 0; }
    if [ $((SECONDS - start)) -ge "$limit" ]; then
      printf '\r\033[K'; echo "after ${limit}s, still waiting for:$late"; return 1
    fi
    waiting "$label" "$((SECONDS - start))s ·$late"
    sleep 3
  done
}

# --- each hospital's reviewer -----------------------------------------------------------------------------------------
# decide_at <hospital> <version-id> <1 approve | 2 reject> [reason]: as that hospital's reviewer, through its Egress API.
decide_at() {
  local h=$1 task
  task=$(meta "$2" "hospital.$h.task_id")
  EGRESS=$(egress_api_url "$h") EGRESS_REVIEWER=$(reviewer_of "$h") EGRESS_KEYCLOAK=$(reviewer_realm "$h") \
    EGRESS_SECRET=$(reviewer_secret "$h") EGRESS_PASSWORD=$(reviewer_password "$h") decide "$task" "$3" "${4:-}"
}

# --- scenes -----------------------------------------------------------------------------------------------------------
main_path() {
  local failures_before=$FAILURES
  heading "1 · Diabetes control and admissions for its complications, across three hospitals"
  say "Are people with type 2 diabetes whose HbA1c is poorly controlled admitted to hospital for a complication more often?"
  say "Each hospital links its own primary care and hospital records; the researcher's analysis"
  say "(code/dm_control_admissions.py) runs at each hospital on that extract. Only the result leaves, after the"
  say "hospital's reviewer approves it; then the results are pooled."
  pause "to submit the study"

  local version outcome
  version=$(submit "$HERE/code/dm_control_admissions.py") || { fail "The study was not accepted"; return; }
  ok "Submitted through the TES API as DAAMS" "version $version"

  if ! problem=$(wait_parts "$version" $((PICKUP_TIMEOUT + RUN_TIMEOUT)) "Each hospital checks and runs the code…" \
      waiting_for_output_approval); then
    fail "Not every hospital reached its review" "$problem"; return
  fi
  ok "Each hospital ran the code on its own data; the results wait for each hospital's reviewer"

  if [ "$MODE" = live ]; then
    say "Review pages (open each in its own browser profile or private window):"
    for h in $DEMO_HOSPITALS; do
      say "   $h: ${C}$(egress_ui_url "$h")${X}  ($(reviewer_of "$h") / $(reviewer_password_hint "$h"))"
      open "$(egress_ui_url "$h")" >/dev/null 2>&1 || true
    done
    say "Approve at hospital-a and hospital-b. At hospital-c, reject: its ACRO table has a cell of 2 amputations."
  else
    decide_at hospital-a "$version" 1 && decide_at hospital-b "$version" 1 &&
      decide_at hospital-c "$version" 2 "The ACRO table has a cell of 2 amputations: we don't release cells under 10" ||
      { fail "A decision could not be sent"; return; }
  fi
  if ! problem=$(wait_parts "$version" "$REVIEW_TIMEOUT" "Waiting for the three reviewers…" released rejected_at_output_approval); then
    fail "Not every hospital decided" "$problem"; return
  fi
  for h in $DEMO_HOSPITALS; do
    phase=$(meta "$version" "hospital.$h.phase")
    [ "$phase" = released ] && ok "$h released its result" || say "${R}■${X} $h refused its result ${DIM}($phase)${X}"
  done

  local start=$SECONDS
  while outcome=$(meta "$version" outcome); [ -z "$outcome" ] || [ "$outcome" = ready_for_aggregation ]; do
    [ $((SECONDS - start)) -ge "$OUTCOME_TIMEOUT" ] && { fail "The study was not pooled after ${OUTCOME_TIMEOUT}s" "${outcome:-open}"; return; }
    waiting "Pooling the released results…" "$((SECONDS - start))s"
    sleep 3
  done
  [ "$outcome" = result_ready ] || { fail "The study ended $outcome" "$(meta "$version" outcome_message)"; return; }

  printf '\r\033[K'
  local pooled
  pooled=$(curl -sf "${DAAMS_SUBMISSION:-$SUBMISSION}/api/FederatedTask/GetStudyResult?id=$version" -H "Authorization: Bearer $(daams_token)") ||
    { fail "The pooled result could not be read"; return; }
  if python3 - "$pooled" "$EXPECTED_N" "$EXPECTED_RATES" "$EXPECTED_RATIO" "$EXPECTED_REASONS" <<'PY'
import json, sys
doc, n, rates, ratio, reasons = json.loads(sys.argv[1]), int(sys.argv[2]), json.loads(sys.argv[3]), float(sys.argv[4]), json.loads(sys.argv[5])
result, value = doc["result"], doc["result"]["value"]
table = result["tables"][0]
got = {row: cells[0] for row, cells in zip(table["rows"], table["cells"])}
got_rates = {band: b["admission_rate_pct"] for band, b in value["bands"].items()}
print(f"   pooled from {doc['sites']} hospitals: {value['n']} people with type 2 diabetes")
print("   admitted for a complication within 12 months, by HbA1c: "
      + "  ".join(f"{band} {b['admission_rate_pct']}% ({b['admitted']}/{b['people']})" for band, b in value["bands"].items()))
print(f"   HbA1c 9% or more vs below 7%: admitted {value['poor_vs_good_control']} times as often")
print("   admissions by reason: " + "  ".join(f"{r} {'withheld' if c is None else c}" for r, c in got.items()))
sys.exit(0 if (value["n"], got_rates, value["poor_vs_good_control"], got) == (n, rates, ratio, reasons) else 1)
PY
  then
    ok "One pooled result from A and B, the small amputation count withheld"
  else
    fail "The pooled result is not the expected one" "see data/demo/README.md"
  fi

  local audit
  audit=$(curl -sf "$SUBMISSION/api/FederatedTask/GetStudyAudit?id=$version" -H "Authorization: Bearer $(token)")
  if python3 -c '
import json, sys
a = json.loads(sys.argv[1])
c = [h for h in a["hospitals"] if h["tre"] == "hospital-c"][0]
last = c["phases"][-1]
sys.exit(0 if last["phase"] == "rejected_at_output_approval" and last.get("error_code") == "rejected_by_reviewer" else 1)' "$audit"
  then
    ok "The study's audit records hospital-c's rejection by its reviewer"
  else
    fail "The audit does not show hospital-c's rejection"
  fi
  [ "$FAILURES" = "$failures_before" ] && SUMMARY+=("main path: pooled from A and B, the small amputation count withheld, C's rejection audited")
}

refusal_r1() {
  local failures_before=$FAILURES
  heading "2 · R1: code that tries to send the data out"
  say "code/open_socket.py opens a network connection. Each hospital scans the code before it reads any data."
  pause "to submit it"

  local version h view
  version=$(submit "$HERE/code/open_socket.py") || { fail "The study was not accepted"; return; }
  ok "Submitted" "version $version"
  if ! problem=$(wait_parts "$version" "$PICKUP_TIMEOUT" "Each hospital checks the code…" rejected_by_input_checks); then
    fail "Not every hospital refused it" "$problem"; return
  fi
  for h in $DEMO_HOSPITALS; do
    view=$(task_json "$(meta "$version" "hospital.$h.task_id")" | python3 -c '
import json, sys
m = (json.load(sys.stdin).get("logs") or [{}])[0].get("metadata", {})
print(m.get("error_code", ""), "·", m.get("error_message", ""))')
    case $view in
      "unsafe_code "*) ok "$h refused it before reading any data" "${view#unsafe_code · }" ;;
      *) fail "$h refused it for another reason" "$view" ;;
    esac
  done
  [ "$FAILURES" = "$failures_before" ] && SUMMARY+=("R1: refused at every hospital's input checks")
}

# --- run --------------------------------------------------------------------------------------------------------------
if ! problem=$(demo_preflight 2>&1); then
  echo "${R}The demo hospitals are not ready:${X} $problem" >&2
  echo "Start them with: docker compose -f dev/federated/docker-compose.yml --profile demo up -d --build" >&2
  exit 1
fi

# my-tre's Agent and Egress app are not in the demo; they are stopped while it runs to free memory, and always started again.
if [ -n "$DEV_TRE_SERVICES" ]; then
  compose stop $DEV_TRE_SERVICES >/dev/null 2>&1
  trap 'compose start $DEV_TRE_SERVICES >/dev/null 2>&1; rm -rf "$TOKEN_CACHE"' EXIT
fi

heading "Federated SPE demo · three hospitals"
say "Each hospital keeps its data, runs the researcher's code itself, and decides what leaves."
main_path
refusal_r1

heading "Summary"
for line in ${SUMMARY[@]+"${SUMMARY[@]}"}; do say "  ✓ $line"; done
if [ "$FAILURES" -gt 0 ]; then
  echo "${R}$FAILURES step(s) ended unexpectedly${X}"
  [ "$MODE" = unattended ] && exit 1
fi
exit 0
