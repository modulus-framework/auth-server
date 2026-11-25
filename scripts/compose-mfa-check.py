#!/usr/bin/env python3
"""Compose MFA checkpoint (FR-MFA-001/003/004, AS-MFA-04, AS-MFA-05): both MFA notices through the real stack.

A second user is invited, accepts, enrols and signs in with a recovery code. The first owner, who must enrol an authenticator to sign in at all, then assigns a role, resets that user's MFA
and rotates the bootstrap client's secret, all through the real API: this script never writes to the database. Both mails are read from Mailpit, and PostgreSQL is read for roles, audit records and correlation ids.

Needs the same .env values as the other Compose checks. COMPOSE="podman compose" for Podman, KEEP=1 to leave the stack running. Standard library only.
"""
import base64, hashlib, hmac, html, json, os, re, secrets, shlex, struct, subprocess, sys, tempfile, time, urllib.error, urllib.parse, urllib.request
from pathlib import Path

DIRECTORY = Path(__file__).resolve().parent.parent / "deploy" / "compose"
COMPOSE = shlex.split(os.environ.get("COMPOSE", "docker compose"))
CLI = COMPOSE[0]
MAILPIT_PORT = os.environ.get("MAILPIT_PORT", "18025")
HOST = "platform.auth.localhost"
OWNER, OWNER_PASSWORD = "owner@example.com", "correct-horse-battery"
USER_EMAIL, USER_PASSWORD = "grace@mail.example", "brand-new-password-9876"
CALLBACK = "http://127.0.0.1:9/cb"


class Failed(Exception):
    pass


def check(condition, message):
    if not condition:
        raise Failed(message)


def wait(what, probe, seconds=90):
    for _ in range(seconds):
        try:
            value = probe()
        except (OSError, ValueError):
            value = None
        if value:
            return value
        time.sleep(1)
    raise Failed("timed out waiting for " + what)


def run(*arguments, **options):
    return subprocess.run(arguments, cwd=DIRECTORY, check=True, text=True, capture_output=True, **options)


def container(name):
    return run(CLI, "ps", "--filter", "name=" + name, "--format", "{{.Names}}").stdout.split()[0]


def logs(name):
    result = run(CLI, "logs", container(name))
    return result.stdout + result.stderr


def sql(query):
    return run(CLI, "exec", "-i", container("postgres"), "psql", "-U", "synvro_migrator", "synvro", "-tA", "-v", "ON_ERROR_STOP=1", "-c", query).stdout.strip()


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, *arguments, **options):
        return None


OPENER = urllib.request.build_opener(NoRedirect)


class Browser:
    """One cookie jar, no automatic redirects. The stack is plain HTTP here, so the Secure cookies are passed by hand."""

    def __init__(self, base):
        self.base, self.cookies = base, {}

    def request(self, path, form=None, body=None, headers=None, method=None):
        headers = {"Host": HOST, **(headers or {})}
        if self.cookies:
            headers["Cookie"] = "; ".join(f"{k}={v}" for k, v in self.cookies.items())
        data = None
        if form is not None:
            data = urllib.parse.urlencode(form).encode()
        elif body is not None:
            data = json.dumps(body).encode()
            headers["Content-Type"] = "application/json"
        try:
            response = OPENER.open(urllib.request.Request(self.base + path, data=data, headers=headers, method=method), timeout=20)
        except urllib.error.HTTPError as error:
            response = error
        for header in response.headers.get_all("Set-Cookie") or []:
            name, _, value = header.split(";")[0].partition("=")
            if value and "01 Jan 1970" not in header:
                self.cookies[name] = value
            else:
                self.cookies.pop(name, None)
        return response.status, response.headers, response.read().decode()


def field(page, name):
    match = re.search(f'name="{name}" value="([^"]*)"', page)
    check(match, f"the page has no field {name}: {page[-600:]}")
    return html.unescape(match.group(1))


def totp(key, offset=0):
    secret = base64.b32decode(key + "=" * (-len(key) % 8))
    digest = hmac.new(secret, struct.pack(">Q", int(time.time()) // 30 + offset), hashlib.sha1).digest()
    start = digest[-1] & 0x0F
    return f"{(struct.unpack('>I', digest[start:start + 4])[0] & 0x7FFFFFFF) % 1_000_000:06d}"


def start_sign_in(base, client, username, password):
    """Authorization code with PKCE up to the answer to the password."""
    browser = Browser(base)
    verifier = secrets.token_urlsafe(48)
    challenge = base64.urlsafe_b64encode(hashlib.sha256(verifier.encode()).digest()).decode().rstrip("=")
    query = urllib.parse.urlencode({"response_type": "code", "client_id": client, "redirect_uri": CALLBACK, "scope": "openid admin", "state": "s1", "code_challenge": challenge, "code_challenge_method": "S256"})
    status, headers, page = browser.request("/connect/authorize?" + query)
    check(status in (302, 303) and "auth/login" in headers.get("Location", ""), f"authorize must redirect to the login page, got {status} {page}")
    location = urllib.parse.urlparse(headers["Location"])
    _, _, page = browser.request(location.path + "?" + location.query)
    return_url = field(page, "return_url")
    status, _, answer = browser.request("/auth/login", {"username": username, "password": password, "return_url": return_url, "csrf": field(page, "csrf")})
    return browser, verifier, return_url, status, answer


def second_step(browser, return_url, page, code, correlation=None):
    return browser.request("/auth/login/mfa", {"code": code, "return_url": return_url, "csrf": field(page, "csrf")}, headers={"X-Correlation-Id": correlation} if correlation else None)


def token(browser, client, verifier, return_url):
    status, headers, page = browser.request(return_url)
    location = headers.get("Location", "")
    check(location.startswith(CALLBACK) and "code=" in location, f"authorize after sign-in must return a code, got {status} {location}")
    code = urllib.parse.parse_qs(urllib.parse.urlparse(location).query)["code"][0]
    status, _, body = Browser(browser.base).request("/connect/token", {"grant_type": "authorization_code", "client_id": client, "code": code, "code_verifier": verifier, "redirect_uri": CALLBACK})
    check(status == 200, f"token exchange answered {status}: {body}")
    return json.loads(body)["access_token"]


def enrol(browser):
    """Sets up an authenticator on the account security page of a signed-in browser; returns the key and the recovery codes."""
    status, _, page = browser.request("/auth/account/security")
    check(status == 200, f"account security answered {status}: {page}")
    status, _, page = browser.request("/auth/account/security/enroll", {"csrf": field(page, "csrf")})
    match = re.search(r"<strong>Key</strong><br><code>([A-Z2-7 ]+)</code>", page)
    check(status == 200 and match, f"enrolment gave no key ({status}): {page[-600:]}")
    key = match.group(1).replace(" ", "")
    status, _, page = browser.request("/auth/account/security/confirm", {"csrf": field(page, "csrf"), "code": totp(key)})
    block = re.search(r"<pre>([^<]+)</pre>", page)
    check(status == 200 and block, f"confirmation gave no recovery codes ({status}): {page[-600:]}")
    codes = block.group(1).split()
    check(len(codes) == 10, f"expected 10 recovery codes, got {len(codes)}")
    return key, codes


def mails():
    with urllib.request.urlopen(f"http://127.0.0.1:{MAILPIT_PORT}/api/v1/messages?limit=100", timeout=10) as response:
        listed = json.load(response)["messages"]
    result = []
    for item in listed:
        with urllib.request.urlopen(f"http://127.0.0.1:{MAILPIT_PORT}/api/v1/message/{item['ID']}", timeout=10) as response:
            result.append(json.load(response))
    return result


def mails_to(address, containing):
    return [m for m in mails() if any(t["Address"] == address for t in m["To"]) and containing in (m.get("Text") or "") + (m.get("HTML") or "")]


def scenario(base):
    browser = Browser(base)
    wait("the stack", lambda: '"status":"up"' in browser.request("/health/ready")[2], 180)

    setup = wait("the setup token", lambda: re.findall(r"SETUP MODE: one-time setup token[^:]*: ([A-Za-z0-9_-]+)", logs("web")), 60)[-1]
    status, _, body = browser.request("/setup/owner", body={"setupToken": setup, "email": OWNER, "displayName": "Owner", "password": OWNER_PASSWORD})
    check(status == 201, f"setup answered {status}: {body}")
    wait("an Active platform organization", lambda: sql("select status from organizations.organizations where slug='platform'") == "Active")
    organization = sql("select id from organizations.organizations where slug='platform'")
    bootstrap = wait("the bootstrap client", lambda: re.findall(r"BOOTSTRAP ADMIN CLIENT.*client_id=(\S+) client_secret=(\S+)", logs("web")), 30)[-1]
    status, _, body = browser.request("/connect/token", {"grant_type": "client_credentials", "client_id": bootstrap[0], "client_secret": bootstrap[1], "scope": "admin"})
    check(status == 200, f"bootstrap token answered {status}: {body}")
    machine = {"Authorization": "Bearer " + json.loads(body)["access_token"]}
    admin_api = f"/admin/v1/organizations/{organization}"

    status, _, body = browser.request(admin_api + "/applications", body={"name": "Check login", "type": "spa", "firstParty": True, "scopes": ["openid", "admin"], "redirectUris": [CALLBACK]}, headers={**machine, "Idempotency-Key": "spa-" + secrets.token_hex(6)})
    check(status == 201, f"create client answered {status}: {body}")
    client = json.loads(body)["application"]["clientId"]

    # The second user: invited by the machine client, accepts on the public page.
    status, _, body = browser.request(admin_api + "/users", body={"username": "grace", "email": USER_EMAIL, "displayName": "Grace", "sendInvitation": True}, headers={**machine, "Idempotency-Key": "inv-" + secrets.token_hex(6)})
    check(status == 201, f"create user answered {status}: {body}")
    user = json.loads(body)["id"]
    invitation = wait("the invitation mail", lambda: mails_to(USER_EMAIL, "accept-invitation?token="))[0]
    token_value = re.search(r"accept-invitation\?token=([A-Za-z0-9_-]+)", invitation.get("Text") or invitation["HTML"]).group(1)
    page_browser = Browser(base)
    _, _, page = page_browser.request("/auth/accept-invitation?token=" + token_value)
    _, _, page = page_browser.request("/auth/accept-invitation", {"csrf": field(page, "csrf"), "token": token_value, "password": USER_PASSWORD, "confirm": USER_PASSWORD})
    check("Account ready" in page, f"acceptance did not complete: {page}")

    # She signs in with the password and sets up an authenticator.
    first, _, _, status, _ = start_sign_in(base, client, "grace", USER_PASSWORD)
    check(status in (302, 303), f"password sign-in of the user answered {status}")
    _, codes = enrol(first)

    # A recovery code signs her in once; that sends the first notice.
    recovery_correlation = "mfa-check-recovery-" + secrets.token_hex(8)
    again, _, return_url, status, page = start_sign_in(base, client, "grace", USER_PASSWORD)
    check(status == 200 and "__Host-synvro_session" not in again.cookies, "an enrolled user must not be signed in by the password alone")
    status, _, answer = second_step(again, return_url, page, codes[0], recovery_correlation)
    check(status in (302, 303) and "__Host-synvro_session" in again.cookies, f"the recovery code did not sign in ({status}): {answer[-600:]}")
    wait("the recovery-code notice", lambda: mails_to(USER_EMAIL, "A recovery code was used on your account"))

    reused, _, return_url, _, page = start_sign_in(base, client, "grace", USER_PASSWORD)
    second_step(reused, return_url, page, codes[0])
    check("__Host-synvro_session" not in reused.cookies, "a used recovery code must not work again")

    # Step-up: a token without a second factor cannot reset, even with the owner role.
    reset = f"{admin_api}/users/{user}/mfa:reset"
    status, _, body = browser.request(reset, body={}, headers=machine)
    check(status == 403 and "step" in body.lower(), f"a reset without a second factor must be refused for step-up, got {status}: {body}")

    # The first person is a platform administrator, so the password alone does not sign them in: they must set up an authenticator first (AS-PLT-06).
    owner, verifier, return_url, status, page = start_sign_in(base, client, OWNER, OWNER_PASSWORD)
    match = re.search(r"<strong>Key</strong><br><code>([A-Z2-7 ]+)</code>", page)
    check(status == 200 and match and "__Host-synvro_session" not in owner.cookies, f"the owner must be made to enrol before getting a session ({status}): {page[-600:]}")
    status, _, answer = owner.request("/auth/login/enroll", {"code": totp(match.group(1).replace(" ", "")), "return_url": return_url, "csrf": field(page, "csrf")})
    check(status == 200 and "__Host-synvro_session" in owner.cookies, f"enrolment at sign-in answered {status}: {answer[-600:]}")
    elevated = {"Authorization": "Bearer " + token(owner, client, verifier, return_url)}

    owner_id = sql("select user_ref from platform.platform_admins where role='platform-owner'")
    held = sql(f"select string_agg(subject_type || ':' || role_ref, ',' order by role_ref) from authz.role_assignments where organization_id='{organization}' and subject_id='{owner_id}'")
    check(held == "user:organization-owner", f"setup must have given the first owner organization-owner, found {held!r}")

    def call(path, headers, method="POST", body=None):
        status, _, answer = Browser(base).request(path, body={} if body is None else body, headers=headers, method=method)
        return status, answer

    # The service client cannot do what needs a person (AS-PLT-16).
    assignments = admin_api + "/role-assignments"
    grant = {"assignments": [{"subjectType": "user", "subjectId": user, "roleId": "auditor"}]}
    own_application = sql(f"select id from apps.applications where organization_id='{organization}' and client_id='{bootstrap[0]}'")
    credentials = f"{admin_api}/applications/{own_application}/credentials"
    for what, path, method, body in (("assign a role", assignments, "PUT", grant), ("rotate its own secret", credentials, "POST", {}), ("reset MFA", reset, "POST", {})):
        status, answer = call(path, machine, method, body)
        check(status == 403 and '"auth.step_up_required"' in answer, f"the bootstrap client must not {what}, got {status}: {answer}")

    # The owner can, through the ordinary API and ordinary authorization.
    status, answer = call(assignments, elevated, "PUT", grant)
    check(status == 200, f"the owner's role assignment answered {status}: {answer}")
    status, answer = call(assignments, elevated, "PUT", {"assignments": [{"subjectType": "user", "subjectId": owner_id, "roleId": "auditor"}]})
    check(status == 409 and '"owner.last_owner"' in answer, f"the only human owner must not be removable while a service client also owns the organization, got {status}: {answer}")

    reset_correlation = "mfa-check-reset-" + secrets.token_hex(8)
    status, _, body = browser.request(reset, body={}, headers={**elevated, "X-Correlation-Id": reset_correlation})
    check(status == 204, f"the reset answered {status}: {body}")
    wait("the reset notice", lambda: mails_to(USER_EMAIL, "An administrator reset your authenticator and recovery codes"))

    # The owner replaces the bootstrap secret with no overlap; the old one stops working at once.
    status, answer = call(credentials, elevated, "POST", {"overlapHours": 0})
    check(status == 201, f"rotating the bootstrap secret answered {status}")
    replacement = json.loads(answer)["secret"]

    def client_token(secret):
        return Browser(base).request("/connect/token", {"grant_type": "client_credentials", "client_id": bootstrap[0], "client_secret": secret, "scope": "admin"})[0]

    check(client_token(bootstrap[1]) in (400, 401), "the old bootstrap secret still authenticates")
    check(client_token(replacement) == 200, "the new bootstrap secret does not authenticate")

    # After the reset the password alone signs her in again.
    after, _, _, status, _ = start_sign_in(base, client, "grace", USER_PASSWORD)
    check(status in (302, 303) and "__Host-synvro_session" in after.cookies, f"after the reset the password should sign in, got {status}")

    time.sleep(5)  # a duplicate would arrive by now
    check(len(mails_to(USER_EMAIL, "A recovery code was used on your account")) == 1, "exactly one recovery-code notice is expected")
    check(len(mails_to(USER_EMAIL, "An administrator reset your authenticator")) == 1, "exactly one reset notice is expected")
    check(not mails_to(OWNER, "A recovery code was used") and not mails_to(OWNER, "An administrator reset"), "the notices go to the affected user only")
    everything = json.dumps(mails())
    check(not any(code in everything for code in codes), "a recovery code is in a mail")

    for action, correlation in (("user.mfa.recovery_code.use", recovery_correlation), ("user.mfa.reset", reset_correlation)):
        found = sql(f"select count(*) from core.outbox_messages where organization_id='{organization}' and payload->>'action'='{action}' and correlation_id='{correlation}'")
        check(found == "1", f"expected one audit record {action} with the request's correlation id, found {found}")
    for name in ("web", "worker"):
        text = logs(name)
        check(not any(code in text for code in codes), f"a recovery code is in the {name} log")


def main():
    environment = DIRECTORY / ".env"
    if not environment.exists():
        environment.write_text((DIRECTORY / ".env.example").read_text())
    port = dict(line.split("=", 1) for line in environment.read_text().splitlines() if "=" in line and not line.startswith("#")).get("SYNVRO_WEB_PORT", "18080")
    with tempfile.NamedTemporaryFile("w", suffix=".yaml", delete=False) as override:
        override.write(f'services:\n  mailpit:\n    ports:\n      - "127.0.0.1:{MAILPIT_PORT}:8025"\n')
    compose = [*COMPOSE, "-f", "compose.yaml", "-f", override.name]
    try:
        subprocess.run([*compose, "up", "-d", "--build"], cwd=DIRECTORY, check=True)
        scenario(f"http://127.0.0.1:{port}")
        print("OK: first owner administers through the real API (no database changes), bootstrap secret rotated, both MFA notices delivered")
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
