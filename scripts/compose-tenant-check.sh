#!/usr/bin/env bash
# Compose tenant checkpoint (FR-RLM-001/002, FR-PLT-001/002, ADR-007): a tenant organization is created through the real admin API by the first owner and becomes Active, its Account Portal
# client exists, and the client secret is in OpenBao KV and in no log. Steps: first-run setup, token of the bootstrap client (creates a loopback PKCE client for the owner login), the owner signs
# in on the login page, enrols the authenticator it requires, and takes a code and a token (authorization code + PKCE, scope admin), POST /admin/v1/organizations, then PostgreSQL and OpenBao are read. Needs NOTIFICATIONS_PAYLOAD_KEY,
# NOTIFICATIONS_RECIPIENT_SALT, APPLICATIONS_SECRET_PEPPER and OPENBAO_DEV_TOKEN in the environment or .env. Tears the stack down unless KEEP=1.
set -euo pipefail
cd "$(dirname "$0")/../deploy/compose"
[ -f .env ] || cp .env.example .env
PORT=$(grep -E '^SYNVRO_WEB_PORT=' .env | cut -d= -f2); PORT=${PORT:-18080}
BAO_TOKEN=$(grep -E '^OPENBAO_DEV_TOKEN=' .env | cut -d= -f2)
COMPOSE=${COMPOSE:-docker compose}
CLI=${COMPOSE%% *}
MP=${MAILPIT_PORT:-18025}
OVERRIDE=$(mktemp --suffix=.yaml)
printf 'services:\n  mailpit:\n    ports:\n      - "127.0.0.1:%s:8025"\n' "$MP" > "$OVERRIDE"
COMPOSE="$COMPOSE -f compose.yaml -f $OVERRIDE"
cleanup() { [ "${KEEP:-0}" = "1" ] || $COMPOSE down -v >/dev/null 2>&1 || true; rm -f "$OVERRIDE"; }
trap cleanup EXIT
fail() { echo "FAIL: $*"; exit 1; }
URL="http://127.0.0.1:$PORT"
HOST=platform.auth.localhost
PASSWORD=correct-horse-battery
PG() { $CLI exec -i "$($CLI ps --filter name=postgres --format '{{.Names}}' | head -1)" psql -U synvro_migrator synvro -tA "$@"; }
logs() { $CLI logs "$($CLI ps --filter name=web --format '{{.Names}}' | head -1)" 2>&1; }
b64url() { openssl base64 -A | tr '+/' '-_' | tr -d '='; }

$COMPOSE up -d --build
for i in $(seq 1 90); do curl -s -m 3 "$URL/health/ready" | grep -q '"status":"up"' && break; sleep 2; [ "$i" = 90 ] && fail "stack not ready"; done

# 1. First-run setup, then the Platform Organization is Active and the bootstrap client is printed once.
for i in $(seq 1 30); do
  TOKEN=$(logs | sed -n 's/.*SETUP MODE: one-time setup token[^:]*: \([A-Za-z0-9_-]*\).*/\1/p' | tail -1); [ -n "$TOKEN" ] && break; sleep 2
done
[ -n "${TOKEN:-}" ] || fail "no setup token"
CODE=$(curl -s -o /dev/null -w '%{http_code}' -H 'Content-Type: application/json' -d "{\"setupToken\":\"$TOKEN\",\"email\":\"owner@example.com\",\"displayName\":\"Owner\",\"password\":\"$PASSWORD\"}" "$URL/setup/owner")
[ "$CODE" = 201 ] || fail "setup answered $CODE"
for i in $(seq 1 60); do [ "$(PG -c "select status from organizations.organizations where slug='platform'")" = Active ] && break; sleep 1; [ "$i" = 60 ] && fail "platform organization did not become Active"; done
ORG=$(PG -c "select id from organizations.organizations where slug='platform'")
LINE=$(logs | grep 'BOOTSTRAP ADMIN CLIENT' | tail -1)
CID=$(echo "$LINE" | sed -n 's/.*client_id=\([^ ]*\).*/\1/p'); SEC=$(echo "$LINE" | sed -n 's/.*client_secret=\([^ ]*\).*/\1/p')
[ -n "$CID" ] && [ -n "$SEC" ] || fail "the bootstrap client was not printed"
[ "$(PG -c "select count(*) from apps.applications where organization_id='$ORG'")" = 1 ] || fail "the platform organization must have only the bootstrap client (no portal client)"

# 2. The bootstrap client creates a loopback PKCE client for the owner login.
TOK=$(curl -s -m 10 -H "Host: $HOST" --data-urlencode grant_type=client_credentials --data-urlencode "client_id=$CID" --data-urlencode "client_secret=$SEC" --data-urlencode scope=admin "$URL/connect/token" | python3 -c "import sys,json;print(json.load(sys.stdin).get('access_token',''))")
[ -n "$TOK" ] || fail "no access token for the bootstrap client"
RESP=$(curl -s -m 15 -w '\n%{http_code}' -H "Host: $HOST" -H "Authorization: Bearer $TOK" -H 'Content-Type: application/json' -H "Idempotency-Key: spa-$$" \
  -d '{"name":"Check login","type":"spa","firstParty":true,"scopes":["openid","admin"],"redirectUris":["http://127.0.0.1:9/cb"]}' "$URL/admin/v1/organizations/$ORG/applications")
[ "$(echo "$RESP" | tail -1)" = 201 ] || fail "create client answered: $RESP"
SPA=$(echo "$RESP" | head -n -1 | python3 -c "import sys,json;print(json.load(sys.stdin)['application']['clientId'])")

# 3. The owner signs in (the pages are plain HTTP here, so the Secure cookies are passed by hand) and takes a code with PKCE.
VERIFIER=$(openssl rand -base64 48 | tr '+/' '-_' | tr -d '=\n'); CHALLENGE=$(printf '%s' "$VERIFIER" | openssl dgst -sha256 -binary | b64url)
AUTH="/connect/authorize?response_type=code&client_id=$SPA&redirect_uri=http%3A%2F%2F127.0.0.1%3A9%2Fcb&scope=openid%20admin&state=s1&code_challenge=$CHALLENGE&code_challenge_method=S256"
R=$(curl -s -D - -o /dev/null -H "Host: $HOST" "$URL$AUTH"); LOC=$(echo "$R" | sed -n 's/^[Ll]ocation: \(.*\)/\1/p' | tr -d '\r')
case "$LOC" in *auth/login*) ;; *) fail "authorize must redirect to the login page, got: $R";; esac
RETURN=$(python3 -c "import sys,urllib.parse as u;q=u.parse_qs(u.urlparse(sys.argv[1]).query);print(q['return_url'][0])" "$LOC" 2>/dev/null || true)
[ -n "$RETURN" ] || fail "no return_url in $LOC"
LOGIN=$(curl -s -D - -H "Host: $HOST" "$URL/auth/login?return_url=$(python3 -c "import sys,urllib.parse as u;print(u.quote(sys.argv[1],safe=''))" "$RETURN")")
T=$(echo "$LOGIN" | sed -n 's/.*name="csrf" value="\([^"]*\)".*/\1/p' | head -1); K=$(echo "$LOGIN" | sed -n 's/^[Ss]et-[Cc]ookie: \(__Host-synvro_csrf=[^;]*\).*/\1/p' | head -1 | tr -d '\r')
[ -n "$T" ] && [ -n "$K" ] || fail "login page gave no CSRF token"
POSTED=$(curl -s -D - -H "Host: $HOST" -H "Cookie: $K" --data-urlencode "csrf=$T" --data-urlencode "return_url=$RETURN" --data-urlencode "username=owner@example.com" --data-urlencode "password=$PASSWORD" "$URL/auth/login")
# A platform administrator must set up an authenticator before there is a session (AS-PLT-06): enrol with a code computed from the key on the page.
cookies_of() { echo "$1" | sed -n 's/^[Ss]et-[Cc]ookie: \([^;]*\).*/\1/p' | tr -d '\r' | grep -v '=$' | paste -sd';' | sed 's/;/; /g'; }
echo "$POSTED" | grep -q '__Host-synvro_session=' && fail "the password alone must not sign a platform administrator in"
KEY=$(echo "$POSTED" | sed -n 's/.*<strong>Key<\/strong><br><code>\([A-Z2-7 ]*\)<\/code>.*/\1/p' | head -1 | tr -d ' ')
T2=$(echo "$POSTED" | sed -n 's/.*name="csrf" value="\([^"]*\)".*/\1/p' | head -1)
[ -n "$KEY" ] && [ -n "$T2" ] || fail "no enrolment page after the password: $POSTED"
CODE6=$(python3 -c "import base64,hashlib,hmac,struct,sys,time;k=sys.argv[1];d=hmac.new(base64.b32decode(k+'='*(-len(k)%8)),struct.pack('>Q',int(time.time())//30),hashlib.sha1).digest();o=d[-1]&15;print('%06d'%((struct.unpack('>I',d[o:o+4])[0]&0x7fffffff)%1000000))" "$KEY")
ENROLLED=$(curl -s -D - -H "Host: $HOST" -H "Cookie: $(cookies_of "$POSTED")" --data-urlencode "csrf=$T2" --data-urlencode "return_url=$RETURN" --data-urlencode "code=$CODE6" "$URL/auth/login/enroll")
COOKIES=$(cookies_of "$ENROLLED")
echo "$COOKIES" | grep -q '__Host-synvro_session=' || fail "enrolment set no session cookie"
CB=$(curl -s -D - -o /dev/null -H "Host: $HOST" -H "Cookie: $COOKIES" "$URL$RETURN" | sed -n 's/^[Ll]ocation: \(.*\)/\1/p' | tr -d '\r')
case "$CB" in http://127.0.0.1:9/cb?*code=*) ;; *) fail "authorize after sign-in must return a code, got: $CB";; esac
AC=$(python3 -c "import sys,urllib.parse as u;print(u.parse_qs(u.urlparse(sys.argv[1]).query)['code'][0])" "$CB")
OWNER_TOK=$(curl -s -m 10 -H "Host: $HOST" --data-urlencode grant_type=authorization_code --data-urlencode "client_id=$SPA" --data-urlencode "code=$AC" --data-urlencode "code_verifier=$VERIFIER" --data-urlencode "redirect_uri=http://127.0.0.1:9/cb" "$URL/connect/token" | python3 -c "import sys,json;print(json.load(sys.stdin).get('access_token',''))")
[ -n "$OWNER_TOK" ] || fail "no access token for the owner"

# 4. The owner creates a tenant organization; it becomes Active through the outbox. Without an owner address it is refused.
SLUG=acme$$
TENANT_OWNER=tenant-owner$$@mail.example
RESP=$(curl -s -m 15 -w '\n%{http_code}' -H "Host: $HOST" -H "Authorization: Bearer $OWNER_TOK" -H 'Content-Type: application/json' -d "{\"name\":\"Acme\",\"slug\":\"$SLUG\",\"primaryHostname\":\"$SLUG.auth.localhost\"}" "$URL/admin/v1/organizations")
[ "$(echo "$RESP" | tail -1)" = 422 ] || fail "create without ownerEmail answered: $RESP"
RESP=$(curl -s -m 15 -w '\n%{http_code}' -H "Host: $HOST" -H "Authorization: Bearer $OWNER_TOK" -H 'Content-Type: application/json' -H "Idempotency-Key: org-$$" -d "{\"name\":\"Acme\",\"slug\":\"$SLUG\",\"primaryHostname\":\"$SLUG.auth.localhost\",\"ownerEmail\":\"$TENANT_OWNER\"}" "$URL/admin/v1/organizations")
[ "$(echo "$RESP" | tail -1)" = 202 ] || fail "create organization answered: $RESP"
for i in $(seq 1 90); do [ "$(PG -c "select status from organizations.organizations where slug='$SLUG'")" = Active ] && break; sleep 1; [ "$i" = 90 ] && fail "tenant organization did not become Active: $(PG -c "select step, completed_at from organizations.provisioning_steps ps join organizations.organizations o on o.id=ps.organization_id where o.slug='$SLUG'" 2>&1 | tr '\n' ' ')"; done
TID=$(PG -c "select id from organizations.organizations where slug='$SLUG'")

# 5. The Account Portal client exists, and its secret is in OpenBao and in no log.
[ "$(PG -c "select count(*) from apps.applications where organization_id='$TID' and name='Account Portal' and first_party")" = 1 ] || fail "no Account Portal client"
KV=$($CLI exec "$($CLI ps --filter name=openbao --format '{{.Names}}' | head -1)" wget -qO- --header "X-Vault-Token: $BAO_TOKEN" "http://127.0.0.1:8200/v1/secret/data/organizations/$TID/account-portal-client")
PSEC=$(echo "$KV" | python3 -c "import sys,json;print(json.load(sys.stdin)['data']['data']['client_secret'])") || fail "secret not in OpenBao: $KV"
[ -n "$PSEC" ] || fail "empty secret in OpenBao"
logs | grep -qF "$PSEC" && fail "the portal client secret is in the web log"

# 6. The owner invitation reaches Mailpit with a link to the tenant's own host; nobody holds a role yet.
THOST="$SLUG.auth.localhost"
[ "$(PG -c "select count(*) from authz.role_assignments where organization_id='$TID' and subject_type='user'")" = 0 ] || fail "a user holds a role before anyone accepted"
mail_id() { curl -s "http://127.0.0.1:$MP/api/v1/messages" | python3 -c "import sys,json;print(next((m['ID'] for m in json.load(sys.stdin)['messages'] if any(t['Address']==sys.argv[1] for t in m['To'])),''))" "$TENANT_OWNER" | tr -d '\r'; }
for i in $(seq 1 90); do ID=$(mail_id); [ -n "$ID" ] && break; sleep 1; [ "$i" = 90 ] && fail "no owner invitation reached Mailpit"; done
LINK=$(curl -s "http://127.0.0.1:$MP/api/v1/message/$ID" | grep -o 'https://[^"< ]*accept-invitation?token=[A-Za-z0-9_-]*' | head -1)
echo "$LINK" | grep -q "^https://$THOST/" || fail "the link must use the tenant host, got: $LINK"

# 7. Accepting makes that person, and nobody else, organization-owner of this organization only.
ITOKEN=${LINK##*token=}
R=$(curl -s -D - -H "Host: $THOST" "$URL/auth/accept-invitation?token=$ITOKEN")
T=$(echo "$R" | sed -n 's/.*name="csrf" value="\([^"]*\)".*/\1/p' | head -1); K=$(echo "$R" | sed -n 's/^[Ss]et-[Cc]ookie: \(__Host-synvro_csrf=[^;]*\).*/\1/p' | head -1 | tr -d '\r')
[ -n "$T" ] && [ -n "$K" ] || fail "accept page gave no CSRF token"
OUT=$(curl -s -H "Host: $THOST" -H "Cookie: $K" --data-urlencode "csrf=$T" --data-urlencode "token=$ITOKEN" --data-urlencode "password=tenant-owner-password-9876" --data-urlencode "confirm=tenant-owner-password-9876" "$URL/auth/accept-invitation")
echo "$OUT" | grep -q 'Account ready' || fail "acceptance did not complete: $OUT"
[ "$(PG -c "select string_agg(u.username || ':' || a.role_ref, ',') from authz.role_assignments a join users.users u on u.id = a.subject_id where a.organization_id='$TID' and a.subject_type='user'")" = "$TENANT_OWNER:organization-owner" ] || fail "the owner role is not as expected"
[ "$(PG -c "select count(*) from authz.role_assignments a join users.users u on u.id = a.subject_id where u.username='$TENANT_OWNER'")" = 1 ] || fail "the tenant owner holds roles elsewhere"
RESP=$(curl -s -m 15 -w '\n%{http_code}' -X POST -H "Host: $HOST" -H "Authorization: Bearer $OWNER_TOK" "$URL/admin/v1/organizations/$TID/owner-invitation:resend")
[ "$(echo "$RESP" | tail -1)" = 409 ] || fail "resend after acceptance answered: $RESP"
[ "$(PG -c "select count(*) from core.outbox_messages where payload::text ilike '%$TENANT_OWNER%'")" = 0 ] || fail "the owner address is in an event or audit record"
logs | grep -qF "$TENANT_OWNER" && fail "the owner address is in the web log"
echo "OK: tenant $SLUG is Active, its portal secret is in OpenBao only, and its invited owner accepted and is the only organization-owner"
