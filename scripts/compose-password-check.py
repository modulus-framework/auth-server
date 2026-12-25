#!/usr/bin/env python3
"""Compose password change checkpoint (FR-USR-003, FR-APP-008; AS-USR-35, 36, 39 to 41, 43, 46, AS-APP-17; spec 004 T-PWC7) through the real stack.

In the Platform Organization: a user created with an initial password sets up an authenticator and must then choose a new password before any session exists; the first owner requires another change with a
step-up token, which ends the user's session, and the second step again comes first. At a tenant: its invited owner signs in through the Account Portal client (the secret read from OpenBao with the
development root token, because no portal backend exists yet), changes the password through `/account/v1/password:change` and through the account security page, receives the notice by real mail, and
is made to replace an expired password.

TWO DIRECT DATABASE WRITES: the tenant's `settings.password.expiryDays` is set and one password's `changed_at` is aged with SQL. This stack runs without the Console, so a tenant has no admin sign-in
client here; saving the setting through the API is checked by the integration tests. Everything else goes through the real endpoints.

Needs the same .env values as the other Compose checks. COMPOSE="podman compose" for Podman, KEEP=1 to leave the stack running. Standard library only.
"""
import base64, hashlib, json, os, re, secrets, shlex, subprocess, sys, tempfile, time, urllib.parse, urllib.request
from pathlib import Path

import compose_owner
from compose_owner import CALLBACK, CLIENT, OWNER, OWNER_PASSWORD, Browser, Failed, check, field, sign_in_owner, start_sign_in, totp

DIRECTORY = Path(__file__).resolve().parent.parent / "deploy" / "compose"
COMPOSE = shlex.split(os.environ.get("COMPOSE", "docker compose"))
CLI = COMPOSE[0]
MAILPIT_PORT = os.environ.get("MAILPIT_PORT", "18025")
PLATFORM_HOST = "platform.auth.localhost"
# Never printed. The last check searches every log and event for each of them.
INITIAL, FIRST_CHOICE, SECOND_CHOICE = "set-by-an-administrator-41", "chosen-at-the-first-sign-in-52", "chosen-after-it-was-required-63"
ACCEPTED, BY_API, BY_PAGE, AFTER_EXPIRY = "chosen-with-the-invitation-17", "changed-through-the-account-api-28", "changed-on-the-security-page-39", "chosen-because-it-expired-74"
SESSION, STEP = "__Host-synvro_session", "__Host-synvro_password"
FORCED_TITLE = "Choose a new password"


def wait(what, probe, seconds=90):
    for _ in range(seconds):
        try:
            value = probe()
        except (OSError, ValueError, subprocess.CalledProcessError):
            value = None
        if value:
            return value
        time.sleep(1)
    raise Failed("timed out waiting for " + what)


def run(*arguments):
    return subprocess.run(arguments, cwd=DIRECTORY, check=True, text=True, capture_output=True)


def container(name):
    # By compose labels, never by part of a name: another project's containers must not be picked.
    return run(CLI, "ps", "--filter", "label=com.docker.compose.project=synvro", "--filter", "label=com.docker.compose.service=" + name, "--format", "{{.Names}}").stdout.split()[0]


def sql(query):
    return run(CLI, "exec", "-i", container("postgres"), "psql", "-U", "synvro_migrator", "synvro", "-tA", "-v", "ON_ERROR_STOP=1", "-c", query).stdout.strip()


def mails_to(address, containing):
    with urllib.request.urlopen(f"http://127.0.0.1:{MAILPIT_PORT}/api/v1/messages?limit=100", timeout=10) as response:
        listed = json.load(response)["messages"]
    result = []
    for item in listed:
        if any(t["Address"].lower() == address.lower() for t in item["To"]):
            with urllib.request.urlopen(f"http://127.0.0.1:{MAILPIT_PORT}/api/v1/message/{item['ID']}", timeout=10) as response:
                mail = json.load(response)
            if containing in (mail.get("Text") or "") + (mail.get("HTML") or ""):
                result.append(mail)
    return result


def authorize_query(client, redirect, scope):
    """An authorization request with PKCE; returns the path and the verifier."""
    verifier = secrets.token_urlsafe(48)
    challenge = base64.urlsafe_b64encode(hashlib.sha256(verifier.encode()).digest()).decode().rstrip("=")
    query = urllib.parse.urlencode({"response_type": "code", "client_id": client, "redirect_uri": redirect, "scope": scope, "state": "s1", "nonce": "n1", "code_challenge": challenge, "code_challenge_method": "S256"})
    return "/connect/authorize?" + query, verifier


def to_login(browser, path):
    status, headers, page = browser.request(path)
    check(status in (302, 303) and "auth/login" in headers.get("Location", ""), f"authorize must lead to the login page, got {status} {headers.get('Location')} {page[-300:]}")
    location = urllib.parse.urlparse(headers["Location"])
    _, _, page = browser.request(location.path + "?" + location.query)
    return page


def post_login(browser, page, username, password):
    return_url = field(page, "return_url")
    status, _, answer = browser.request("/auth/login", {"username": username, "password": password, "return_url": return_url, "csrf": field(page, "csrf")})
    return status, answer, return_url


def choose(browser, page, password, repeat=None):
    return browser.request("/auth/login/password", {"csrf": field(page, "csrf"), "return_url": field(page, "return_url"), "password": password, "confirm": repeat or password})


def platform_scenario(base, admin):
    organization = sql("select id from organizations.organizations where slug='platform'")
    users = f"/admin/v1/organizations/{organization}/users"
    status, _, body = Browser(base).request(users, body={"username": "pat", "email": "pat@mail.example", "displayName": "Pat", "initialPassword": INITIAL},
                                            headers={**admin, "Idempotency-Key": "pwc-" + secrets.token_hex(6)}, method="POST")
    check(status == 201, f"creating a user with an initial password answered {status}: {body}")
    user = json.loads(body)["id"]

    def marked():
        status, _, body = Browser(base).request(f"{users}/{user}", headers=admin)
        check(status == 200, f"reading the user answered {status}: {body}")
        return json.loads(body)["mustChangePassword"]

    sessions = lambda: sql(f"select count(*) from sessions.sessions where user_id = '{user}'")
    check(marked() is True, "an initial password set by an administrator must be marked")

    # AS-USR-40: the admin sign-in client needs a second factor, so enrolment comes first and gives no session while the password is marked.
    browser, _, return_url, status, page = start_sign_in(base, "pat", INITIAL)
    key = re.search(r"<strong>Key</strong><br><code>([A-Z2-7 ]+)</code>", page)
    check(status == 200 and key and SESSION not in browser.cookies and STEP not in browser.cookies, f"the first sign-in must start with enrolment ({status}): {page[-600:]}")
    status, _, page = browser.request("/auth/login/enroll", {"code": totp(key.group(1).replace(" ", "")), "return_url": return_url, "csrf": field(page, "csrf")})
    codes = re.search(r"<pre>([^<]+)</pre>", page)
    check(status == 200 and codes and SESSION not in browser.cookies and STEP in browser.cookies, f"after enrolment there must be codes, the change step and no session ({status}): {page[-600:]}")
    recovery = codes.group(1).split()
    check(sessions() == "0", "no session may exist before the new password")
    to_login(browser, return_url)  # no code either: authorization still asks for a sign-in

    status, _, page = browser.request("/auth/login/password?return_url=" + urllib.parse.quote(return_url, safe=""))
    check(status == 200 and FORCED_TITLE in page, f"the change step answered {status}: {page[-600:]}")
    status, _, page = choose(browser, page, INITIAL)  # AS-USR-36: the password to be replaced cannot be chosen again
    check(status == 200 and "used this password recently" in page and SESSION not in browser.cookies, f"the marked password must be refused ({status}): {page[-600:]}")
    status, _, page = choose(browser, page, FIRST_CHOICE)
    check(status in (302, 303) and SESSION in browser.cookies and STEP not in browser.cookies, f"choosing a new password must complete the sign-in ({status}): {page[-600:]}")
    status, headers, _ = browser.request(return_url)
    check(headers.get("Location", "").startswith(CALLBACK) and "code=" in headers.get("Location", ""), f"the sign-in must now give a code, got {status} {headers.get('Location')}")
    check(marked() is False and sessions() == "1", "the mark must be gone and one session open")
    check(browser.request("/auth/account/security")[0] == 200, "the new session must work")

    # AS-USR-41: an administrator requires a change. The session ends at once.
    require = f"{users}/{user}:require-password-change"
    check(Browser(base).request(require, body={}, method="POST")[0] == 401, "without a token the operation must be refused")
    status, _, body = Browser(base).request(require, body={}, headers=admin, method="POST")
    check(status == 204, f"requiring a change answered {status}: {body}")
    check(marked() is True, "the user must show the mark")
    check(browser.request("/auth/account/security")[0] == 401, "the open session must have ended")
    _, _, _, _, page = start_sign_in(base, "pat", INITIAL)
    check(FORCED_TITLE not in page, "the replaced password must not reach the change step")

    # AS-USR-40: the password alone leads to the second step, not to the change; after it comes the change and still no session.
    again, _, return_url, status, page = start_sign_in(base, "pat", FIRST_CHOICE)
    check(status == 200 and FORCED_TITLE not in page and STEP not in again.cookies and SESSION not in again.cookies, f"the second step must come first ({status}): {page[-600:]}")
    status, _, page = again.request("/auth/login/mfa", {"code": recovery[0], "return_url": return_url, "csrf": field(page, "csrf")})
    check(status == 200 and FORCED_TITLE in page and SESSION not in again.cookies, f"after the second step the change must be asked for ({status}): {page[-600:]}")
    status, _, page = choose(again, page, SECOND_CHOICE)
    check(status in (302, 303) and SESSION in again.cookies and marked() is False, f"the second change did not complete ({status}): {page[-600:]}")

    records = f"select string_agg(action, ',' order by seq) from audit.audit_events where organization_id = '{organization}' and target_id = '{user}' and action like 'user.password.%'"
    check(sql(records) == "user.password.change,user.password.require_change,user.password.change", f"unexpected audit records: {sql(records)}")


def tenant_scenario(base, admin, bao_token):
    slug = "pwc" + secrets.token_hex(4)
    host = f"{slug}.auth.localhost"
    owner = f"owner-{slug}@mail.example"
    compose_owner.HOST = PLATFORM_HOST
    status, _, body = Browser(base).request("/admin/v1/organizations", body={"name": "Passwords", "slug": slug, "primaryHostname": host, "ownerEmail": owner},
                                            headers={**admin, "Idempotency-Key": "pwc-" + slug}, method="POST")
    check(status == 202, f"creating the tenant answered {status}: {body}")
    wait("an Active tenant", lambda: sql(f"select status from organizations.organizations where slug='{slug}'") == "Active")
    tenant = sql(f"select id from organizations.organizations where slug='{slug}'")
    compose_owner.HOST = host

    invitation = wait("the owner invitation", lambda: mails_to(owner, "accept-invitation?token="))[0]
    token = re.search(r"accept-invitation\?token=([A-Za-z0-9_-]+)", invitation.get("Text") or invitation["HTML"]).group(1)
    visitor = Browser(base)
    _, _, page = visitor.request("/auth/accept-invitation?token=" + token)
    _, _, page = visitor.request("/auth/accept-invitation", {"csrf": field(page, "csrf"), "token": token, "password": ACCEPTED, "confirm": ACCEPTED})
    check("Account ready" in page, f"acceptance did not complete: {page[-600:]}")
    user = sql(f"select id from users.users where organization_id = '{tenant}'")
    check(sql(f"select must_change from users.password_credentials where user_id = '{user}'") == "f", "a password chosen with an invitation is not marked (AS-USR-42)")

    secret = json.loads(run(CLI, "exec", container("openbao"), "wget", "-qO-", "--header", "X-Vault-Token: " + bao_token,
                            f"http://127.0.0.1:8200/v1/secret/data/organizations/{tenant}/account-portal-client").stdout)["data"]["data"]
    portal, redirect = secret["client_id"], f"https://{host}/account/callback"

    def sign_in(password, scope="openid account"):
        """A sign-in through the Account Portal client, as its backend will do it. Returns the browser and the access token."""
        browser = Browser(base)
        path, verifier = authorize_query(portal, redirect, scope)
        page = to_login(browser, path)
        status, answer, return_url = post_login(browser, page, owner, password)
        check(status in (302, 303) and SESSION in browser.cookies, f"signing in answered {status}: {answer[-600:]}")
        return browser, exchange(browser, return_url, verifier)

    def exchange(browser, return_url, verifier):
        status, headers, page = browser.request(return_url)
        location = headers.get("Location", "")
        check(location.startswith(redirect) and "code=" in location, f"no code for the portal client: {status} {location}")
        code = urllib.parse.parse_qs(urllib.parse.urlparse(location).query)["code"][0]
        status, _, body = Browser(base).request("/connect/token", {"grant_type": "authorization_code", "client_id": portal, "client_secret": secret["client_secret"], "code": code,
                                                                  "code_verifier": verifier, "redirect_uri": redirect})
        check(status == 200, f"the token exchange answered {status}")
        return json.loads(body)["access_token"]

    def change(access, current, new):
        headers = {} if access is None else {"Authorization": "Bearer " + access}
        status, _, body = Browser(base).request("/account/v1/password:change", body={"currentPassword": current, "newPassword": new}, headers=headers, method="POST")
        check(current not in body and new not in body, "the account API repeated a password")
        return status, body

    signs_in = lambda browser: browser.request("/auth/account/security")[0] == 200
    stored = lambda: sql(f"select hash || ' ' || changed_at from users.password_credentials where user_id = '{user}'")

    mine, access = sign_in(ACCEPTED)
    elsewhere, without_scope = sign_in(ACCEPTED, "openid")

    # AS-APP-17: the portal client does not get the scope for itself.
    status, _, body = Browser(base).request("/connect/token", {"grant_type": "client_credentials", "client_id": portal, "client_secret": secret["client_secret"], "scope": "account"})
    check(status == 400 and '"invalid_scope"' in body and "access_token" not in body, f"the portal client must not get the account scope for itself, got {status}: {body}")

    # AS-USR-46 and 36: every refusal changes nothing.
    before = stored()
    check(change(None, ACCEPTED, BY_API)[0] == 401, "without a token the account API must answer 401")
    check(change("not-a-token", ACCEPTED, BY_API)[0] == 401, "an unusable token must be answered 401")
    status, body = change(without_scope, ACCEPTED, BY_API)
    check(status == 403 and '"account.forbidden"' in body, f"a token without the scope must be refused, got {status}: {body}")
    status, body = change(access, "not-the-current-password", BY_API)
    check(status == 422 and '"user.current_password_wrong"' in body, f"a wrong current password answered {status}: {body}")
    status, body = change(access, ACCEPTED, ACCEPTED)
    check(status == 422 and '"user.password_reused"' in body, f"the current password as the new one answered {status}: {body}")
    check(stored() == before and signs_in(mine) and signs_in(elsewhere), "a refusal must change nothing and end no session")
    check(not mails_to(owner, "The password was changed"), "a refusal must send no notice")

    # The change: the session behind the token stays, the other one ends, and the notice arrives by real mail.
    status, body = change(access, ACCEPTED, BY_API)
    check(status == 204, f"the change through the account API answered {status}: {body}")
    check(signs_in(mine) and not signs_in(elsewhere), "only the session behind the token may stay")
    wait("the password notice", lambda: mails_to(owner, "The password was changed"))

    # AS-USR-35: the account security page. The old password no longer signs in; the page's session continues under a new cookie value.
    refused = Browser(base)
    path, _ = authorize_query(portal, redirect, "openid account")
    status, _, _ = post_login(refused, to_login(refused, path), owner, ACCEPTED)
    check(SESSION not in refused.cookies, "the old password must not sign in")
    other, _ = sign_in(BY_API)
    status, _, page = mine.request("/auth/account/security")
    old_cookie = mine.cookies[SESSION]
    status, _, page = mine.request("/auth/account/security/password", {"csrf": field(page, "csrf"), "current": BY_API, "password": BY_PAGE, "confirm": BY_PAGE})
    check(status == 200 and "Your password was changed. You are signed out everywhere else." in page, f"the page answered {status}: {page[-600:]}")
    check(mine.cookies[SESSION] != old_cookie and signs_in(mine) and not signs_in(other), "the page's session must continue under a new value, alone")
    copy = Browser(base)
    copy.cookies[SESSION] = old_cookie
    check(not signs_in(copy), "the old cookie value must be worth nothing")
    wait("the second notice", lambda: len(mails_to(owner, "The password was changed")) == 2)

    # AS-USR-43: expiry (the two direct writes). The open session goes on; the next password sign-in asks for a new password.
    sql("update organizations.organizations set settings_jsonb = jsonb_set(settings_jsonb, '{password}', coalesce(settings_jsonb->'password', '{}'::jsonb) || '{\"expiryDays\": 90}'::jsonb, true) "
        f"where id = '{tenant}'")
    sql(f"update users.password_credentials set changed_at = now() - interval '89 days' where user_id = '{user}'")
    sign_in(BY_PAGE)
    sql(f"update users.password_credentials set changed_at = now() - interval '91 days' where user_id = '{user}'")
    check(signs_in(mine), "expiry must not end an open session")
    late = Browser(base)
    path, verifier = authorize_query(portal, redirect, "openid account")
    status, answer, return_url = post_login(late, to_login(late, path), owner, BY_PAGE)
    check(status == 200 and FORCED_TITLE in answer and SESSION not in late.cookies, f"an expired password must be replaced first ({status}): {answer[-600:]}")
    status, _, page = choose(late, answer, AFTER_EXPIRY)
    check(status in (302, 303) and SESSION in late.cookies, f"replacing the expired password did not sign in ({status}): {page[-600:]}")
    exchange(late, return_url, verifier)
    sign_in(AFTER_EXPIRY)
    notices = wait("the third notice", lambda: len(mails_to(owner, "The password was changed")) == 3 and mails_to(owner, "The password was changed"))
    at_sign_in = [m for m in notices if "during a sign-in that required one" in (m.get("Text") or "")]
    check(len(at_sign_in) == 1 and "sessions were ended" not in at_sign_in[0]["Text"], "one notice must be the sign-in one, which says nothing of ended sessions")

    check(sql(f"select count(*) from audit.audit_events where organization_id = '{tenant}' and action = 'user.password.change' and target_id = '{user}'") == "3", "three changes, three records")
    return [secret["client_secret"], access, token]


def scenario(base, bao_token):
    platform = Browser(base)
    wait("the stack", lambda: '"status":"up"' in platform.request("/health/ready")[2], 180)
    setup = wait("the setup token", lambda: run(CLI, "exec", container("web"), "dotnet", "Synvro.Host.Web.dll", "setup-token").stdout.strip(), 60)
    status, _, body = platform.request("/setup/owner", body={"setupToken": setup, "email": OWNER, "displayName": "Owner", "password": OWNER_PASSWORD})
    check(status == 201, f"setup answered {status}: {body}")
    wait("an Active platform organization", lambda: sql("select status from organizations.organizations where slug='platform'") == "Active")
    admin = {"Authorization": "Bearer " + sign_in_owner(base)}

    # AS-APP-17: the admin sign-in client asking for the account scope in a user sign-in is refused before any sign-in.
    path, _ = authorize_query(CLIENT, CALLBACK, "openid account")
    status, headers, body = Browser(base).request(path)
    # The client and its address are accepted, so the refusal goes back to that address (RFC 6749 4.1.2.1), with no code.
    target = headers.get("Location", "")
    check(status == 302 and target.startswith(CALLBACK + "?") and "error=invalid_scope" in target and "code=" not in target, f"another client must be refused the account scope, got {status} {target}: {body[-300:]}")

    platform_scenario(base, admin)
    secrets_used = tenant_scenario(base, admin, bao_token)

    # No password, client secret or token is in an event, an audit record or a log.
    logged = "".join(result.stdout + result.stderr for result in (run(CLI, "logs", container(name)) for name in ("web", "worker")))
    for number, value in enumerate([INITIAL, FIRST_CHOICE, SECOND_CHOICE, ACCEPTED, BY_API, BY_PAGE, AFTER_EXPIRY, *secrets_used]):
        check(value not in logged, f"secret value {number} is in a log")
        check(sql(f"select (select count(*) from core.outbox_messages where position('{value}' in payload::text) > 0) + (select count(*) from audit.audit_events e where position('{value}' in to_jsonb(e)::text) > 0)") == "0",
              f"secret value {number} is in an event or an audit record")
    check(sql("select count(*) from audit.audit_events where action = 'user.password.change'") == "5", "five changes in all")


def main():
    environment = DIRECTORY / ".env"
    if not environment.exists():
        environment.write_text((DIRECTORY / ".env.example").read_text())
    settings = dict(line.split("=", 1) for line in environment.read_text().splitlines() if "=" in line and not line.startswith("#"))
    port = settings.get("SYNVRO_WEB_PORT", "18080")
    with tempfile.NamedTemporaryFile("w", suffix=".yaml", delete=False) as override:
        override.write(f'services:\n  mailpit:\n    ports:\n      - "127.0.0.1:{MAILPIT_PORT}:8025"\n')
    compose = [*COMPOSE, "-f", "compose.yaml", "-f", override.name]
    os.environ["ADMIN_SIGN_IN_REDIRECT_URI"] = CALLBACK
    try:
        subprocess.run([*compose, "up", "-d", "--build"], cwd=DIRECTORY, check=True)
        scenario(f"http://127.0.0.1:{port}", settings["OPENBAO_DEV_TOKEN"])
        print("OK: an initial password and an administrator's request each forced a new password after the second step; a tenant owner changed theirs through the account API and the security page, got the notices by "
              "real mail and replaced an expired password; refusals changed nothing (expiry and one password's age written directly here)")
        return 0
    except Failed as failure:
        print("FAIL:", failure)
        return 1
    finally:
        if os.environ.get("KEEP") != "1":
            subprocess.run([*compose, "down", "-v"], cwd=DIRECTORY, capture_output=True)
        os.unlink(override.name)


if __name__ == "__main__":
    sys.exit(main())
