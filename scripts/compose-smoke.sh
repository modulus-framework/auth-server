#!/usr/bin/env bash
# Compose checkpoint (AS-FND-10, quickstart step): brings the stack up on a clean volume set, waits for readiness
# and checks that PostgreSQL, Valkey, OpenBao and migrations are all reported up. Tears the stack down afterwards
# unless KEEP=1. Works with docker compose and podman compose.
set -euo pipefail
cd "$(dirname "$0")/../deploy/compose"
[ -f .env ] || cp .env.example .env
PORT=$(grep -E '^SYNVRO_WEB_PORT=' .env | cut -d= -f2)
PORT=${PORT:-18080}
COMPOSE=${COMPOSE:-docker compose}
cleanup() { [ "${KEEP:-0}" = "1" ] || $COMPOSE down -v >/dev/null 2>&1 || true; }
trap cleanup EXIT

$COMPOSE up -d --build
echo "Waiting for /health/ready on port $PORT ..."
for i in $(seq 1 90); do
  body=$(curl -s -m 3 "http://127.0.0.1:$PORT/health/ready" || true)
  if echo "$body" | grep -q '"status":"up"'; then
    echo "$body"
    for c in postgres valkey openbao migrations; do
      echo "$body" | grep -q "\"name\":\"$c\",\"status\":\"up\"" || { echo "component $c is not up"; exit 1; }
    done
    # /metrics is served only on the internal listener (9464, published on loopback only): 404 publicly, 200 on the loopback listener.
    [ "$(curl -s -o /dev/null -w '%{http_code}' "http://127.0.0.1:$PORT/metrics")" = "404" ] || { echo "/metrics must not be public"; exit 1; }
    curl -s -m 3 "http://127.0.0.1:${METRICS_PORT:-19464}/metrics" | grep -q 'synvro_http_requests_total' || { echo "/metrics missing on internal listener"; exit 1; }
    # Organization resolution (FR-RLM-004): an unknown Host is refused with 421 and never served by a default organization; health stays host-agnostic.
    [ "$(curl -s -o /dev/null -w '%{http_code}' -H 'Host: nobody.example' "http://127.0.0.1:$PORT/anything")" = "421" ] || { echo "unknown host must get 421"; exit 1; }
    # First-run setup (FR-PLT-001): the token is printed once on the web container's console, a wrong token is 401, and a valid token creates the first owner
    # (module 004 is installed). /setup/owner is the only path served before an organization exists.
    for i in $(seq 1 15); do
      TOKEN=$($COMPOSE logs web 2>&1 | sed -n 's/.*SETUP MODE: one-time setup token[^:]*: \([A-Za-z0-9_-]*\).*/\1/p' | tail -1)
      [ -n "$TOKEN" ] && break
      sleep 2
    done
    [ -n "${TOKEN:-}" ] || { echo "setup token was not printed"; exit 1; }
    BODY='{"setupToken":"%s","email":"owner@example.com","displayName":"Owner","password":"correct-horse-battery"}'
    [ "$(curl -s -o /dev/null -w '%{http_code}' -H 'Content-Type: application/json' -d "$(printf "$BODY" wrong)" "http://127.0.0.1:$PORT/setup/owner")" = "401" ] || { echo "wrong setup token must get 401"; exit 1; }
    CODE=$(curl -s -o /dev/null -w '%{http_code}' -H 'Content-Type: application/json' -d "$(printf "$BODY" "$TOKEN")" "http://127.0.0.1:$PORT/setup/owner")
    case "$CODE" in 200|201|204) ;; *) echo "setup with the valid token must succeed, got $CODE"; exit 1;; esac
    # The same token must not work twice.
    [ "$(curl -s -o /dev/null -w '%{http_code}' -H 'Content-Type: application/json' -d "$(printf "$BODY" "$TOKEN")" "http://127.0.0.1:$PORT/setup/owner")" != "$CODE" ] || { echo "setup token must be single use"; exit 1; }
    echo "OK: all components up"
    exit 0
  fi
  sleep 2
done
echo "Timed out. Last body: ${body:-<none>}"
$COMPOSE ps || true
$COMPOSE logs --tail=40 || true
exit 1
