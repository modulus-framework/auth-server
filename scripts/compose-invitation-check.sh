#!/usr/bin/env bash
# Compose invitation checkpoint (FR-USR-001/002, FR-NTF-002, FR-PLT-002, T017): the whole invitation flow through the real stack and the real admin API. Runs first-run setup (the Platform
# Organization is provisioned through the outbox and the bootstrap admin client is printed once), takes a token for that client, creates a user with `sendInvitation`, finds the email in Mailpit
# (published on 127.0.0.1:${MAILPIT_PORT:-18025} by an override file created here), accepts the invitation on the public page and checks the invitation status. Needs NOTIFICATIONS_PAYLOAD_KEY,
# NOTIFICATIONS_RECIPIENT_SALT and APPLICATIONS_SECRET_PEPPER in the environment or .env. Tears the stack down unless KEEP=1.
set -euo pipefail
cd "$(dirname "$0")/../deploy/compose"
[ -f .env ] || cp .env.example .env
PORT=$(grep -E '^SYNVRO_WEB_PORT=' .env | cut -d= -f2); PORT=${PORT:-18080}
MP=${MAILPIT_PORT:-18025}
COMPOSE=${COMPOSE:-docker compose}
CLI=${COMPOSE%% *}
OVERRIDE=$(mktemp --suffix=.yaml)
printf 'services:\n  mailpit:\n    ports:\n      - "127.0.0.1:%s:8025"\n' "$MP" > "$OVERRIDE"
C="$COMPOSE -f compose.yaml -f $OVERRIDE"
cleanup() { [ "${KEEP:-0}" = "1" ] || $C down -v >/dev/null 2>&1 || true; rm -f "$OVERRIDE"; }
trap cleanup EXIT
fail() { echo "FAIL: $*"; exit 1; }
URL="http://127.0.0.1:$PORT"
HOST=platform.auth.localhost
PG() { $CLI exec -i "$($CLI ps --filter name=postgres --format '{{.Names}}' | head -1)" psql -U synvro_migrator synvro -tA "$@"; }
logs() { $CLI logs "$($CLI ps --filter name=web --format '{{.Names}}' | head -1)" 2>&1; }

$C up -d --build
for i in $(seq 1 90); do curl -s -m 3 "$URL/health/ready" | grep -q '"status":"up"' && break; sleep 2; [ "$i" = 90 ] && fail "stack not ready"; done

# 1. First-run setup.
for i in $(seq 1 30); do
  TOKEN=$(logs | sed -n 's/.*SETUP MODE: one-time setup token[^:]*: \([A-Za-z0-9_-]*\).*/\1/p' | tail -1); [ -n "$TOKEN" ] && break; sleep 2
done
[ -n "${TOKEN:-}" ] || fail "no setup token"
CODE=$(curl -s -o /dev/null -w '%{http_code}' -H 'Content-Type: application/json' -d "{\"setupToken\":\"$TOKEN\",\"email\":\"owner@example.com\",\"displayName\":\"Owner\",\"password\":\"correct-horse-battery\"}" "$URL/setup/owner")
[ "$CODE" = 201 ] || fail "setup answered $CODE"

# 2. The Platform Organization becomes Active through the outbox, and the bootstrap client is printed once.
for i in $(seq 1 60); do [ "$(PG -c "select status from organizations.organizations where slug='platform'")" = Active ] && break; sleep 1; [ "$i" = 60 ] && fail "platform organization did not become Active"; done
ORG=$(PG -c "select id from organizations.organizations where slug='platform'")
LINE=$(logs | grep 'BOOTSTRAP ADMIN CLIENT' | tail -1)
CID=$(echo "$LINE" | sed -n 's/.*client_id=\([^ ]*\).*/\1/p'); SEC=$(echo "$LINE" | sed -n 's/.*client_secret=\([^ ]*\).*/\1/p')
[ -n "$CID" ] && [ -n "$SEC" ] || fail "the bootstrap client was not printed"
[ "$(logs | grep -c 'BOOTSTRAP ADMIN CLIENT')" = 1 ] || fail "the bootstrap secret must be shown exactly once"

# 3. A token for it, at the Platform Organization's own host.
TOK=$(curl -s -m 10 -H "Host: $HOST" --data-urlencode grant_type=client_credentials --data-urlencode "client_id=$CID" --data-urlencode "client_secret=$SEC" --data-urlencode scope=admin "$URL/connect/token" | python3 -c "import sys,json;print(json.load(sys.stdin).get('access_token',''))")
[ -n "$TOK" ] || fail "no access token for the bootstrap client"
api() { curl -s -m 15 -H "Host: $HOST" -H "Authorization: Bearer $TOK" "$@"; }

# 4. Create a user with sendInvitation through the admin API.
EMAIL=grace@mail.example; USERNAME=grace$$
RESP=$(api -w '\n%{http_code}' -H 'Content-Type: application/json' -H "Idempotency-Key: inv-$$" -d "{\"username\":\"$USERNAME\",\"email\":\"$EMAIL\",\"displayName\":\"Grace\",\"sendInvitation\":true}" "$URL/admin/v1/organizations/$ORG/users")
[ "$(echo "$RESP" | tail -1)" = 201 ] || fail "create user answered: $RESP"
BODY=$(echo "$RESP" | head -n -1)
UID_=$(echo "$BODY" | python3 -c "import sys,json;print(json.load(sys.stdin)['id'])")
echo "$BODY" | python3 -c "import sys,json;i=json.load(sys.stdin)['invitation'];assert i['status']=='pending' and i['notificationQueued'] is True, i" || fail "invitation not pending and queued: $BODY"

# 5. The email reaches Mailpit; its link points at the organization's own host.
mails() { curl -s "http://127.0.0.1:$MP/api/v1/messages"; }
for i in $(seq 1 90); do [ "$(mails | grep -o '"total":[0-9]*' | cut -d: -f2)" -ge 1 ] && break; sleep 1; [ "$i" = 90 ] && fail "no invitation mail reached Mailpit"; done
ID=$(mails | sed -n 's/.*"ID":"\([^"]*\)".*/\1/p' | head -1)
MAILBODY=$(curl -s "http://127.0.0.1:$MP/api/v1/message/$ID")
echo "$MAILBODY" | grep -q "$EMAIL" || fail "mail not addressed to $EMAIL"
LINK=$(echo "$MAILBODY" | grep -o 'https://[^"< ]*accept-invitation?token=[A-Za-z0-9_-]*' | head -1)
echo "$LINK" | grep -q "^https://$HOST/" || fail "the link must use the organization host, got: $LINK"
TOKEN_I=${LINK##*token=}

# 6. Accept it on the public page (the page is plain HTTP here, so the Secure CSRF cookie is passed by hand).
page() { curl -s -D - -H "Host: $HOST" "$URL/$1"; }
R=$(page "auth/accept-invitation?token=$TOKEN_I")
T=$(echo "$R" | sed -n 's/.*name="csrf" value="\([^"]*\)".*/\1/p' | head -1); K=$(echo "$R" | sed -n 's/^[Ss]et-[Cc]ookie: \(__Host-synvro_csrf=[^;]*\).*/\1/p' | head -1 | tr -d '\r')
[ -n "$T" ] && [ -n "$K" ] || fail "accept page gave no CSRF token"
OUT=$(curl -s -H "Host: $HOST" -H "Cookie: $K" --data-urlencode "csrf=$T" --data-urlencode "token=$TOKEN_I" --data-urlencode "password=brand-new-password-9876" --data-urlencode "confirm=brand-new-password-9876" "$URL/auth/accept-invitation")
echo "$OUT" | grep -q 'Account ready' || fail "acceptance did not complete: $OUT"

# 7. The invitation is accepted, the user is Active with a verified address, and the link is single use.
STATUS=$(api "$URL/admin/v1/organizations/$ORG/users/$UID_/invitation" | python3 -c "import sys,json;print(json.load(sys.stdin)['status'])")
[ "$STATUS" = accepted ] || fail "invitation status is $STATUS, expected accepted"
[ "$(PG -c "select status from users.users where id='$UID_'")" = Active ] || fail "user is not Active"
[ "$(PG -c "select count(*) from users.user_emails where user_id='$UID_' and verified_at is not null")" = 1 ] || fail "address not verified"
OUT=$(curl -s -H "Host: $HOST" -H "Cookie: $K" --data-urlencode "csrf=$T" --data-urlencode "token=$TOKEN_I" --data-urlencode "password=another-new-password-5555" --data-urlencode "confirm=another-new-password-5555" "$URL/auth/accept-invitation")
echo "$OUT" | grep -q 'invalid or has expired' || fail "a used invitation must be refused"
echo "OK: invitation sent, delivered to Mailpit and accepted through the stack"
