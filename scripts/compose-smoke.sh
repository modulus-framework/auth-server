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
    # The web container must say so itself: a health check that cannot run stays red and hides a real failure.
    WEB=$(${COMPOSE%% *} ps -q --filter label=com.docker.compose.project=synvro --filter label=com.docker.compose.service=web)
    for i in $(seq 1 30); do
      HEALTH=$(${COMPOSE%% *} inspect --format '{{.State.Health.Status}}' "$WEB")
      [ "$HEALTH" = healthy ] && break
      sleep 2
    done
    [ "$HEALTH" = healthy ] || { echo "the web container must be healthy, it is: $HEALTH"; exit 1; }
    # /metrics is served only on the internal listener (9464, published on loopback only): 404 publicly, 200 on the loopback listener.
    [ "$(curl -s -o /dev/null -w '%{http_code}' "http://127.0.0.1:$PORT/metrics")" = "404" ] || { echo "/metrics must not be public"; exit 1; }
    # The Host header is the caller's to choose: naming the internal port there must open nothing.
    [ "$(curl -s -o /dev/null -w '%{http_code}' -H 'Host: platform.auth.localhost:9464' "http://127.0.0.1:$PORT/metrics")" = "404" ] || { echo "/metrics must not be public under a forged Host header"; exit 1; }
    # Read whole, then searched: with pipefail, grep -q leaving a pipe early can fail curl and so the pipeline.
    METRICS=$(curl -s -m 3 -w '\nstatus %{http_code}, %{size_download} bytes' "http://127.0.0.1:${METRICS_PORT:-19464}/metrics" || true)
    case "$METRICS" in *synvro_http_requests_total*) ;; *) echo "/metrics missing on internal listener: $(printf '%s' "$METRICS" | tail -n1)"; exit 1;; esac
    # Organization resolution (FR-RLM-004): an unknown Host is refused with 421 and never served by a default organization; health stays host-agnostic.
    [ "$(curl -s -o /dev/null -w '%{http_code}' -H 'Host: nobody.example' "http://127.0.0.1:$PORT/anything")" = "421" ] || { echo "unknown host must get 421"; exit 1; }
    # First-run setup (FR-PLT-001, AS-PLT-17): the token waits in a 0600 file in a 0700 directory, an operator command prints it once and removes the file, and it is in no log. A wrong
    # token is 401 and a valid token creates the first owner (module 004 is installed). /setup/owner is the only path served before an organization exists.
    for i in $(seq 1 15); do
      MODES=$($COMPOSE exec -T web sh -c 'stat -c %a /tmp/synvro-setup /tmp/synvro-setup/setup-token' 2>/dev/null | tr -d '\r' | tr '\n' ' ') && break
      sleep 2
    done
    [ "${MODES:-}" = "700 600 " ] || { echo "the setup token file must be 0600 in a 0700 directory, got: ${MODES:-no file}"; exit 1; }
    TOKEN=$($COMPOSE exec -T web dotnet Synvro.Host.Web.dll setup-token 2>/dev/null | tr -d '\r')
    [ -n "$TOKEN" ] || { echo "the retrieval command returned no setup token"; exit 1; }
    if $COMPOSE exec -T web dotnet Synvro.Host.Web.dll setup-token >/dev/null 2>&1; then echo "the setup token must be retrievable only once"; exit 1; fi
    [ "$($COMPOSE exec -T web sh -c 'ls -A /tmp/synvro-setup | wc -l' | tr -d '\r ')" = 0 ] || { echo "the retrieval must leave no file"; exit 1; }
    BODY='{"setupToken":"%s","email":"owner@example.com","displayName":"Owner","password":"correct-horse-battery"}'
    [ "$(curl -s -o /dev/null -w '%{http_code}' -H 'Content-Type: application/json' -d "$(printf "$BODY" wrong)" "http://127.0.0.1:$PORT/setup/owner")" = "401" ] || { echo "wrong setup token must get 401"; exit 1; }
    CODE=$(curl -s -o /dev/null -w '%{http_code}' -H 'Content-Type: application/json' -d "$(printf "$BODY" "$TOKEN")" "http://127.0.0.1:$PORT/setup/owner")
    case "$CODE" in 200|201|204) ;; *) echo "setup with the valid token must succeed, got $CODE"; exit 1;; esac
    # The same token must not work twice.
    [ "$(curl -s -o /dev/null -w '%{http_code}' -H 'Content-Type: application/json' -d "$(printf "$BODY" "$TOKEN")" "http://127.0.0.1:$PORT/setup/owner")" != "$CODE" ] || { echo "setup token must be single use"; exit 1; }
    if $COMPOSE logs 2>&1 | grep -qF -- "$TOKEN"; then echo "the setup token is in a log"; exit 1; fi
    [ "$($COMPOSE exec -T postgres psql -U synvro_migrator synvro -tAc "select count(*) from core.outbox_messages where position('$TOKEN' in payload::text) > 0" | tr -d '\r')" = 0 ] || { echo "the setup token is in an event"; exit 1; }
    echo "OK: all components up; the setup token was delivered by file and is in no log or event"
    exit 0
  fi
  sleep 2
done
echo "Timed out. Last body: ${body:-<none>}"
$COMPOSE ps || true
$COMPOSE logs --tail=40 || true
exit 1
