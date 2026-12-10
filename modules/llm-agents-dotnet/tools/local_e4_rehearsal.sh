#!/usr/bin/env bash
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../../.." && pwd)"
cd "$ROOT"
export DOTNET_ROOT="${DOTNET_ROOT:-$HOME/.dotnet}"
export PATH="$DOTNET_ROOT:$PATH"
export LD_LIBRARY_PATH="$HOME/.local/lib${LD_LIBRARY_PATH:+:$LD_LIBRARY_PATH}"
DB="${TMPDIR:-/tmp}/copiumcore-e4-$$.db"
STORAGE_LOG="${TMPDIR:-/tmp}/copiumcore-storage-$$.log"
API_LOG="${TMPDIR:-/tmp}/copium-api-$$.log"
cleanup() {
  [[ -n "${API_PID:-}" ]] && kill "$API_PID" 2>/dev/null || true
  [[ -n "${STORAGE_PID:-}" ]] && kill "$STORAGE_PID" 2>/dev/null || true
  rm -f "$DB" "$DB-shm" "$DB-wal" "$STORAGE_LOG" "$API_LOG"
}
trap cleanup EXIT

AGENT_MODE="${COPIUMCORE_E4_AGENT_MODE:-fixture}"
API_CHECK=/ready
API_AGENT_OPTIONS=(--CopiumCore:UseLocalFixtureAgent=true)
CONSOLE_OPTIONS=()
case "$AGENT_MODE" in
  fixture) ;;
  ollama)
    OLLAMA_URL="${COPIUMCORE_E4_OLLAMA_URL:-http://127.0.0.1:11434}"
    OLLAMA_MODEL="${COPIUMCORE_E4_OLLAMA_MODEL:-qwen3:4b-instruct}"
    curl -fsS "$OLLAMA_URL/api/version"
    echo
    API_CHECK=/health
    API_AGENT_OPTIONS=(--CopiumCore:UseLocalModel=true "--Ollama:Url=$OLLAMA_URL" "--Ollama:Model=$OLLAMA_MODEL")
    CONSOLE_OPTIONS=(--input 'Проверь заявку Atom#101. Прочитай её и связанное решение Atom#202 через getObject и предложи изменить поле groupCode по одобренному решению комиссии.')
    ;;
  *) echo 'COPIUMCORE_E4_AGENT_MODE must be fixture or ollama.' >&2; exit 1 ;;
esac

API_URL="${COPIUMCORE_E4_API_URL:-}"
STORAGE_URL="${COPIUMCORE_E4_STORAGE_URL:-}"

if [[ -z "$API_URL" && -z "$STORAGE_URL" ]]; then
  API_URL=http://127.0.0.1:5000
  STORAGE_URL=http://127.0.0.1:5080
  dotnet run -c Release --no-build --project modules/llm-agents-dotnet/src/CopiumCore.StorageFixture -- --urls "$STORAGE_URL" >"$STORAGE_LOG" 2>&1 &
  STORAGE_PID=$!
  for _ in $(seq 1 100); do curl -fsS "$STORAGE_URL/health" >/dev/null 2>&1 && break; sleep .1; done

  dotnet run -c Release --no-build --project modules/llm-agents-dotnet/src/CopiumCore.Api -- --urls "$API_URL" --CopiumCore:Demo=true --CopiumCore:UseSqlite=true "${API_AGENT_OPTIONS[@]}" --CopiumCore:SqlitePath="$DB" --Metagraph:BaseUrl="$STORAGE_URL" >"$API_LOG" 2>&1 &
  API_PID=$!
  for _ in $(seq 1 100); do curl -fsS "$API_URL/health" >/dev/null 2>&1 && break; sleep .1; done
elif [[ -z "$API_URL" || -z "$STORAGE_URL" ]]; then
  echo 'Set both COPIUMCORE_E4_API_URL and COPIUMCORE_E4_STORAGE_URL.' >&2
  exit 1
fi

curl -fsS "$STORAGE_URL/health" | python3 -c 'import json,sys; assert json.load(sys.stdin)["engine"] == "CopiumCore.LocalFixture", "Expected the isolated local fixture"'
curl -fsS -X POST "$STORAGE_URL/__fixture/reset" -o /dev/null
curl -fsS "$STORAGE_URL/health"
echo
curl -fsS "$API_URL$API_CHECK"
echo

CONSOLE_OUTPUT="$(dotnet run -c Release --no-build --project modules/llm-agents-dotnet/src/CopiumCore.Console -- --settings modules/llm-agents-dotnet/src/CopiumCore.Console/settings.example.json --base-url "$API_URL" --idempotency-key "e4-$(date +%s)-$$" "${CONSOLE_OPTIONS[@]}")"
printf '%s\n' "$CONSOLE_OUTPUT"
PROPOSAL_ID="$(printf '%s\n' "$CONSOLE_OUTPUT" | awk '/^  [[:xdigit:]]+: pendingReview/{sub(":", "", $1); print $1; exit}')"
if [[ -z "$PROPOSAL_ID" ]]; then echo "Expected a pending proposal from the selected agent." >&2; exit 1; fi
PROPOSAL_URL="$API_URL/api/llm/v1/proposals/$PROPOSAL_ID"
DECISION_KEY="e4-approve-$PROPOSAL_ID"
REMOTE_ID="$(curl -fsS "$PROPOSAL_URL" -H 'X-User-Id: demo-user' -H 'X-Role: operator' |
  python3 -c 'import json,sys; print(json.load(sys.stdin)["remoteProposalId"])')"
for endpoint in '' /audit /staleness; do
  hidden="$(curl -sS -o /dev/null -w '%{http_code}' "$PROPOSAL_URL$endpoint" \
    -H 'X-User-Id: other-operator' -H 'X-Role: operator')"
  [[ "$hidden" == 404 ]] || { echo "Foreign operator received HTTP $hidden for proposal$endpoint; expected 404." >&2; exit 1; }
done
curl -fsS "$STORAGE_URL/api/v1/revisions/head" |
  python3 -c 'import json,sys; assert json.load(sys.stdin)["revision"] == 42'
DENIED="$(curl -sS -o /dev/null -w '%{http_code}' -X POST "$PROPOSAL_URL/approve" \
  -H 'If-Match: 1' -H "Idempotency-Key: e4-denied-$PROPOSAL_ID" -H 'X-User-Id: demo-user' -H 'X-Role: operator')"
[[ "$DENIED" == 403 ]]
approve() {
  curl -fsS -X POST "$PROPOSAL_URL/approve" -H 'If-Match: 1' -H "Idempotency-Key: $DECISION_KEY" \
    -H 'X-User-Id: local-reviewer' -H 'X-Role: reviewer'
}
PROPOSAL="$(approve)"
printf 'Decision: %s\n' "$PROPOSAL"
for repeat in $(seq 1 20); do
  approve | python3 -c 'import json,sys; response=json.load(sys.stdin); assert response["decision"]["status"]=="approved"'
done
echo 'Foreign proposal hidden; operator decision denied; 20 reviewer retries returned the stored decision.'
EVENTS="$(curl -fsS "$STORAGE_URL/api/v1/events/stream?sinceRevision=42")"
printf 'Storage events: %s\n' "$EVENTS"
OLD="$(curl -fsS "$STORAGE_URL/api/v1/elements/Atom%23101?revision=42&includeChildren=false&includeLinks=false")"
NEW="$(curl -fsS "$STORAGE_URL/api/v1/elements/Atom%23101?revision=43&includeChildren=false&includeLinks=false")"
python3 - "$OLD" "$NEW" "$REMOTE_ID" "$PROPOSAL" "$EVENTS" <<'PY'
import json,sys
old,new=json.loads(sys.argv[1]),json.loads(sys.argv[2])
proposal,events=json.loads(sys.argv[4]),json.loads(sys.argv[5])
assert proposal['proposalId']==sys.argv[3] and proposal['status']=='Approved' and proposal['committedRevision']==43, proposal
assert sum(event['eventType']=='ProposalCommitted' and event['subjectId']==sys.argv[3] and event['revision']==43 for event in events)==1, events
assert old['attributes']['groupCode']['value'] is None, old
assert new['attributes']['groupCode']['value']=='ИУ5-31Б', new
print('Historical revision 42: unchanged; committed revision 43: ИУ5-31Б')
PY
