#!/usr/bin/env bash
# Compose mail checkpoint (FR-NTF-001/002, T017): password reset through the real stack. Seeds an organization and a user straight into PostgreSQL, drives the public
# forgot-password and reset pages with that organization's Host header, and reads the delivered mails from Mailpit (published on 127.0.0.1:${MAILPIT_PORT:-18025} by an override
# file created here). Needs NOTIFICATIONS_PAYLOAD_KEY and NOTIFICATIONS_RECIPIENT_SALT in the environment or .env. Tears the stack down unless KEEP=1.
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

$C up -d --build
for i in $(seq 1 90); do curl -s -m 3 "http://127.0.0.1:$PORT/health/ready" | grep -q '"status":"up"' && break; sleep 2; [ "$i" = 90 ] && fail "stack not ready"; done

HOST=acme.auth.localhost; MAIL=ada@mail.example
# By compose labels, never by part of a name: another project's containers must not be picked.
service() { $CLI ps --filter label=com.docker.compose.project=synvro --filter "label=com.docker.compose.service=$1" --format '{{.Names}}' | head -1; }
PG=$(service postgres); [ -n "$PG" ] || fail "postgres container not found"
# Ids come from PostgreSQL: /proc/sys/kernel/random/uuid does not exist in Git Bash on Windows.
new_id() { $CLI exec -i "$PG" psql -v ON_ERROR_STOP=1 -U synvro_migrator synvro -tAc 'select gen_random_uuid()' | tr -d '\r'; }
ORG=$(new_id); USR=$(new_id)
$CLI exec -i "$PG" psql -v ON_ERROR_STOP=1 -U synvro_migrator synvro >/dev/null <<SQL
INSERT INTO organizations.organizations (id, slug, name, status, primary_hostname, issuer, settings_jsonb) VALUES ('$ORG', 'acme-mail', 'Acme', 'Active', '$HOST', 'https://$HOST/', '{}'::jsonb);
INSERT INTO organizations.organization_domains (id, organization_id, hostname, kind, verified_at) VALUES (gen_random_uuid(), '$ORG', '$HOST', 'primary', now());
INSERT INTO users.users (id, organization_id, username, status, display_name, locale) VALUES ('$USR', '$ORG', 'ada', 'Active', 'Ada', 'en');
INSERT INTO users.user_emails (id, organization_id, user_id, email, email_normalized, is_primary, verified_at) VALUES (gen_random_uuid(), '$ORG', '$USR', '$MAIL', '$MAIL', true, now());
SQL

URL="http://127.0.0.1:$PORT"
# The CSRF cookie is Secure, so it is passed by hand (curl would not send it over http).
page() { curl -s -D - -H "Host: $HOST" "$URL/$1"; }
csrf_of() { sed -n 's/.*name="csrf" value="\([^"]*\)".*/\1/p' | head -1; }
cookie_of() { sed -n 's/^[Ss]et-[Cc]ookie: \(__Host-synvro_csrf=[^;]*\).*/\1/p' | head -1 | tr -d '\r'; }

R=$(page auth/forgot-password); T=$(echo "$R" | csrf_of); K=$(echo "$R" | cookie_of)
[ -n "$T" ] && [ -n "$K" ] || fail "forgot page gave no CSRF token"
CODE=$(curl -s -o /dev/null -w '%{http_code}' -H "Host: $HOST" -H "Cookie: $K" --data-urlencode "csrf=$T" --data-urlencode "email=$MAIL" "$URL/auth/forgot-password")
[ "$CODE" = 200 ] || fail "forgot POST answered $CODE"

mails() { curl -s "http://127.0.0.1:$MP/api/v1/messages"; }
for i in $(seq 1 60); do [ "$(mails | grep -o '"total":[0-9]*' | cut -d: -f2)" = 1 ] && break; sleep 1; [ "$i" = 60 ] && fail "no reset mail reached Mailpit"; done
ID=$(mails | sed -n 's/.*"ID":"\([^"]*\)".*/\1/p' | head -1)
BODY=$(curl -s "http://127.0.0.1:$MP/api/v1/message/$ID")
echo "$BODY" | grep -q "$MAIL" || fail "mail not addressed to $MAIL"
TOKEN=$(echo "$BODY" | grep -o 'auth/reset-password?token=[A-Za-z0-9_-]*' | head -1 | cut -d= -f2)
[ -n "$TOKEN" ] || fail "no reset link in the mail"

R=$(page "auth/reset-password?token=$TOKEN"); T=$(echo "$R" | csrf_of); K=$(echo "$R" | cookie_of)
CODE=$(curl -s -o /dev/null -w '%{http_code}' -H "Host: $HOST" -H "Cookie: $K" --data-urlencode "csrf=$T" --data-urlencode "token=$TOKEN" --data-urlencode "password=brand-new-password-9876" --data-urlencode "confirm=brand-new-password-9876" "$URL/auth/reset-password")
[ "$CODE" = 200 ] || fail "reset POST answered $CODE"
for i in $(seq 1 60); do [ "$(mails | grep -o '"total":[0-9]*' | cut -d: -f2)" = 2 ] && break; sleep 1; [ "$i" = 60 ] && fail "no security notice reached Mailpit"; done
NOTICE_ID=$(mails | grep -o '"ID":"[^"]*"' | cut -d'"' -f4 | grep -vx "$ID" | head -1)
NOTICE=$(curl -s "http://127.0.0.1:$MP/api/v1/message/$NOTICE_ID")
echo "$NOTICE" | grep -q 'The password was changed at [0-9]' || fail "the security notice must say in words that the password was changed"
if echo "$NOTICE" | grep -q 'password_changed'; then fail "the security notice shows an internal name"; fi

# The link is single use: posting the same token again is refused with the generic page (the GET page does not look at the token).
R=$(page "auth/reset-password?token=$TOKEN"); T=$(echo "$R" | csrf_of); K=$(echo "$R" | cookie_of)
OUT=$(curl -s -H "Host: $HOST" -H "Cookie: $K" --data-urlencode "csrf=$T" --data-urlencode "token=$TOKEN" --data-urlencode "password=another-new-password-5555" --data-urlencode "confirm=another-new-password-5555" "$URL/auth/reset-password")
echo "$OUT" | grep -q 'invalid or has expired' || fail "a used link must be refused with the generic invalid page"
echo "OK: reset mail and security notice delivered through the stack"
