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

dotnet run -c Release --no-build --project modules/llm-agents-dotnet/src/CopiumCore.StorageFixture -- --urls http://127.0.0.1:5080 >"$STORAGE_LOG" 2>&1 &
STORAGE_PID=$!
for _ in $(seq 1 100); do curl -fsS http://127.0.0.1:5080/health >/dev/null 2>&1 && break; sleep .1; done
curl -fsS -X POST http://127.0.0.1:5080/__fixture/reset -o /dev/null
curl -fsS http://127.0.0.1:5080/health
echo
dotnet run -c Release --no-build --project modules/llm-agents-dotnet/src/CopiumCore.Api -- --urls http://127.0.0.1:5000 --CopiumCore:Demo=true --CopiumCore:UseSqlite=true --CopiumCore:UseLocalFixtureAgent=true --CopiumCore:SqlitePath="$DB" --Metagraph:BaseUrl=http://127.0.0.1:5080 >"$API_LOG" 2>&1 &
API_PID=$!
for _ in $(seq 1 100); do curl -fsS http://127.0.0.1:5000/health >/dev/null 2>&1 && break; sleep .1; done
curl -fsS http://127.0.0.1:5000/health
echo

CONSOLE_OUTPUT="$(dotnet run -c Release --no-build --project modules/llm-agents-dotnet/src/CopiumCore.Console -- --settings modules/llm-agents-dotnet/src/CopiumCore.Console/settings.example.json --base-url http://127.0.0.1:5000 --idempotency-key "e4-$(date +%s)")"
printf '%s\n' "$CONSOLE_OUTPUT"
PROPOSAL_ID="$(printf '%s\n' "$CONSOLE_OUTPUT" | awk '/^  [[:xdigit:]]+: pendingReview/{sub(":", "", $1); print $1; exit}')"
if [[ -z "$PROPOSAL_ID" ]]; then echo "Expected a pending proposal from the local fixture agent." >&2; exit 1; fi
REMOTE_ID="$(curl -fsS "http://127.0.0.1:5000/api/llm/v1/proposals/$PROPOSAL_ID" | python3 -c 'import json,sys; print(json.load(sys.stdin)["remoteProposalId"])')"
PROPOSAL="$(curl -fsS -X POST "http://127.0.0.1:5000/api/llm/v1/proposals/$PROPOSAL_ID/approve" -H 'If-Match: 1' -H 'Idempotency-Key: e4-approve' -H 'X-User-Id: local-reviewer' -H 'X-Role: reviewer')"
printf 'Decision: %s\n' "$PROPOSAL"
EVENTS="$(curl -fsS 'http://127.0.0.1:5080/api/v1/events/stream?sinceRevision=42')"
printf 'Storage events: %s\n' "$EVENTS"
OLD="$(curl -fsS 'http://127.0.0.1:5080/api/v1/elements/Atom%23101?revision=42&includeChildren=false&includeLinks=false')"
NEW="$(curl -fsS 'http://127.0.0.1:5080/api/v1/elements/Atom%23101?revision=43&includeChildren=false&includeLinks=false')"
python3 - "$OLD" "$NEW" "$REMOTE_ID" <<'PY'
import json,sys
old,new=json.loads(sys.argv[1]),json.loads(sys.argv[2])
assert old['attributes']['groupCode']['value'] is None, old
assert new['attributes']['groupCode']['value']=='ИУ5-31Б', new
print('Historical revision 42: unchanged; committed revision 43: ИУ5-31Б')
PY
