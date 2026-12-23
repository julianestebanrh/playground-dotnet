#!/usr/bin/env bash
# End-to-end smoke test: starts the server in an isolated PG_HOME, checks the security gate,
# creates a project from a template, runs it and verifies that metrics events come back.
# Needs: dotnet SDK, curl, Python 3.   Usage: scripts/smoke.sh [template]   (default: hello)
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
tpl="${1:-hello}"; port="${PORT:-5077}"; home="$(mktemp -d)"; log="$home/server.log"; jar="$home/cj.txt"
# Wait for the server to exit before deleting its folder: Windows cannot remove files that are still open.
cleanup() { [ -n "${pid:-}" ] && { kill "$pid" 2>/dev/null; wait "$pid" 2>/dev/null; } || true; rm -rf "$home" || true; }
trap cleanup EXIT
fail() { echo "✘ $*"; echo "--- server log"; cat "$log"; exit 1; }
ok() { echo "✔ $*"; }
# Windows runners call it "python"; "python3" there may be a stub that does not run.
py="$(python3 -c '' 2>/dev/null && echo python3 || echo python)"

dotnet build "$root/src/Playground.App" -nologo -v q >/dev/null
# Starts the server on the given port and sets pid, token and base.
start() {
  PG_HOME="$home" PG_WWWROOT="$root/src/Playground.App/wwwroot" \
    dotnet "$root/src/Playground.App/bin/Debug/net10.0/PlaygroundDotNet.dll" --browser --no-open --port "$1" >"$log" 2>&1 &
  pid=$!
  for _ in $(seq 1 120); do grep -q "t=" "$log" 2>/dev/null && break; sleep 0.25; done
  token="$(grep -o 't=.*' "$log" | head -1 | cut -d= -f2 | tr -d '\r')"; [ -n "$token" ] || fail "server did not start"
  base="http://127.0.0.1:$1"
}
start "$port"

code() { curl -s -o /dev/null -w '%{http_code}' "$@"; }
[ "$(code "$base/api/state")" = 401 ] && ok "no cookie → 401" || fail "unauthenticated request was not rejected"
[ "$(code -H 'Host: evil.example' "$base/api/state")" = 403 ] && ok "foreign Host → 403" || fail "foreign Host accepted"
[ "$(code -c "$jar" "$base/?t=$token")" = 302 ] && ok "token → cookie" || fail "token exchange failed"
[ "$(code -b "$jar" "$base/api/state")" = 200 ] && ok "cookie → 200" || fail "cookie rejected"
[ "$(code -b "$jar" -X POST -H 'Origin: http://evil.example' -H 'Content-Type: application/json' -d '{}' "$base/api/projects/x/stop")" = 403 ] \
  && ok "foreign Origin POST → 403" || fail "foreign Origin accepted"

api() { curl -s -b "$jar" -H 'Content-Type: application/json' -H "Origin: $base" "$@"; }
api -X POST "$base/api/projects" -d "{\"name\":\"smoke\",\"template\":\"$tpl\"}" | grep -q '"name":"smoke"' && ok "project created from '$tpl'" || fail "create failed"
events="$(api -N -X POST "$base/api/projects/smoke/run" -d '{}')"
echo "$events" | grep -q '"t":"done","ok":true' && ok "build + run succeeded" || fail "run failed: $(echo "$events" | tail -3)"
echo "$events" | grep -q '"k":"proc"' && ok "process metrics received" || fail "no process metrics"
echo "$events" | grep -q '"k":"bench"\|"k":"time"' && ok "benchmark metrics received" || fail "no benchmark metrics"
# Roslyn language services: completion (BCL + Kit), a semantic error, hover and signature help.
text=$'var xs = new List<int>();\nxs.Ad'
mk() { "$py" -c 'import json,sys; t=sys.argv[1]; print(json.dumps({"path":"Program.cs","text":t,"offset":len(t)}))' "$1"; }
api -X POST "$base/api/projects/smoke/code/open" >/dev/null
for _ in $(seq 1 90); do
  r="$(api -X POST "$base/api/projects/smoke/code/complete" -d "$(mk "$text")")"
  echo "$r" | grep -q '"ready":true' && break; sleep 1
done
echo "$r" | grep -q '"label":"Add"' && ok "completion: List<int>.Add offered" || fail "completion missing Add: ${r:0:200}"
r="$(api -X POST "$base/api/projects/smoke/code/complete" -d "$(mk $'Pg.')")"
echo "$r" | grep -q '"label":"Bench"' && ok "completion: Pg kit visible" || fail "Pg.Bench missing: ${r:0:200}"
r="$(api -X POST "$base/api/projects/smoke/code/diagnostics" -d "$(mk $'int x = \"s\";')")"
echo "$r" | grep -q 'CS0029' && ok "diagnostics: type error reported" || fail "no CS0029: ${r:0:200}"
r="$(api -X POST "$base/api/projects/smoke/code/signature" -d "$(mk $'Math.Max(1, ')")"
echo "$r" | grep -q '"activeParam":1' && ok "signature help: second parameter active" || fail "bad signature help: ${r:0:200}"
# Preferences outlive the process, although the next launch listens elsewhere (and so has another origin).
api -X PUT "$base/api/prefs" -d '{"pg.theme":"light","pg.last":"smoke"}' >/dev/null
kill "$pid"; wait "$pid" 2>/dev/null || true
start "$((port + 1))"
[ "$(code -c "$jar" "$base/?t=$token")" = 302 ] || fail "token exchange failed after restart"
curl -s -b "$jar" "$base/" | grep -q '"pg.theme":"light"' && ok "preferences survive a restart" || fail "preferences lost after restart"
echo "All smoke checks passed."
