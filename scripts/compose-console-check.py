#!/usr/bin/env python3
"""Compose Console checkpoint (FR-CON-001, AS-CON-01, AS-CON-08, FR-PLT-001): the Identity Console's backend-for-frontend against the real authorization server and admin API.

The stack runs with compose.console.yaml: the web image holds the built Console and serves HTTPS with a development certificate (scripts/dev-cert.sh). The first owner signs in through /bff/login (setting up the
authenticator that a platform administrator needs), reads and writes through /bff/api, and signs out. Checked along the way: no token reaches the browser, the logs or the database in clear; changes
need the antiforgery token; requests from elsewhere are refused; step-up asks for a new authentication. This script reads PostgreSQL and never writes to it.

With --browser the same stack is driven by a real Chromium instead (web/e2e/console.e2e.mjs; needs `npm ci` in web/; CHROMIUM_PATH selects a browser, SCREENSHOTS a directory).

Needs the same .env values as the other Compose checks. COMPOSE="podman compose" for Podman, KEEP=1 to leave the stack running. Standard library only.
"""
import base64, hashlib, json, os, re, secrets, shlex, ssl, subprocess, sys, time, urllib.parse, urllib.request
from pathlib import Path

import compose_owner
from compose_owner import OWNER, OWNER_PASSWORD, Browser, Failed, check, field, totp

DIRECTORY = Path(__file__).resolve().parent.parent / "deploy" / "compose"
COMPOSE = [*shlex.split(os.environ.get("COMPOSE", "docker compose")), "-f", "compose.yaml", "-f", "compose.console.yaml"]
CLI = COMPOSE[0]
SESSION, SSO = "__Host-synvro_console", "__Host-synvro_session"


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
    return run(CLI, "ps", "--filter", "name=" + name, "--format", "{{.Names}}").stdout.split()[0]


def sql(query):
    return run(CLI, "exec", "-i", container("postgres"), "psql", "-U", "synvro_migrator", "synvro", "-tA", "-v", "ON_ERROR_STOP=1", "-c", query).stdout.strip()


class Recorder(Browser):
    """Keeps everything the browser was sent, to show afterwards that no token was in it."""

    def __init__(self, base):
        super().__init__(base)
        self.received = []

    def request(self, path, *arguments, **options):
        status, headers, body = super().request(path, *arguments, **options)
        self.received.append(str(headers) + body)
        return status, headers, body


def local(location):
    parsed = urllib.parse.urlparse(location)
    return parsed.path + ("?" + parsed.query if parsed.query else "")


def go(browser, path, expect=(302, 303), headers=None):
    status, answered, body = browser.request(path, headers=headers)
    check(status in expect, f"GET {path.split('?')[0]} answered {status}: {body[-600:]}")
    return answered.get("Location", ""), body


def login_page(browser, path="/bff/login?returnTo=/console/users"):
    location, _ = go(browser, path)
    check(location.startswith(browser_origin + "/connect/authorize?"), f"the BFF must send the browser to authorize, got {location}")
    location, _ = go(browser, local(location))
    check("auth/login" in location, f"authorize must ask for a sign-in, got {location}")
    _, page = go(browser, local(location), expect=(200,))
    return page


def finish(browser, return_url):
    """From the authorize address the login page returns to, through the BFF callback, to the Console."""
    location, _ = go(browser, return_url)
    check(location.startswith(browser_origin + "/bff/callback?"), f"authorize must return to the BFF callback, got {location.split('?')[0]}")
    location, _ = go(browser, local(location))
    check(SESSION in browser.cookies, "the callback must create the Console session")
    return location


def user_of(browser):
    status, _, body = browser.request("/bff/user")
    check(status == 200, f"/bff/user answered {status}: {body}")
    return json.loads(body)


def code_of(body):
    return json.loads(body).get("code")


browser_origin = ""


def scenario(base):
    browser = Recorder(base)
    wait("the stack", lambda: '"status":"up"' in browser.request("/health/ready")[2], 180)
    setup = wait("the setup token", lambda: run(CLI, "exec", container("web"), "dotnet", "Synvro.Host.Web.dll", "setup-token").stdout.strip(), 60)
    status, _, body = browser.request("/setup/owner", body={"setupToken": setup, "email": OWNER, "displayName": "Owner", "password": OWNER_PASSWORD})
    check(status == 201, f"setup answered {status}: {body}")
    wait("an Active platform organization", lambda: sql("select status from organizations.organizations where slug='platform'") == "Active")
    organization = sql("select id from organizations.organizations where slug='platform'")

    # The sign-in client is confidential (AS-PLT-21).
    check(sql(f"select type || ' ' || array_to_string(grant_types, ',') from apps.applications where organization_id='{organization}' and client_id='synvro-admin-console'") == "web authorization_code", "the sign-in client must be confidential, authorization code only")

    # 1. The Console's files, under a policy without inline script; no session yet.
    status, headers, page = browser.request("/console/")
    check(status == 200 and '<div id="root">' in page, f"/console/ answered {status}")
    policy = headers.get("Content-Security-Policy", "")
    check("script-src 'self'" in policy and "unsafe" not in policy, f"unexpected policy: {policy}")
    script = re.search(r'src="(/console/assets/[^"]+\.js)"', page)
    check(script and browser.request(script.group(1))[0] == 200, "the Console's script must be served")
    check(browser.request("/console/mockServiceWorker.js")[0] == 404, "the development mock worker must not be shipped")
    check(user_of(browser) == {"authenticated": False}, "no session before sign-in")
    check(browser.request("/bff/api/organizations")[0] == 401, "the proxy needs a session")

    # 2. Sign in through the BFF; a platform administrator must set up an authenticator first.
    page = login_page(browser)
    return_url = field(page, "return_url")
    status, _, page = browser.request("/auth/login", {"username": OWNER, "password": OWNER_PASSWORD, "return_url": return_url, "csrf": field(page, "csrf")})
    key = re.search(r"<strong>Key</strong><br><code>([A-Z2-7 ]+)</code>", page)
    check(status == 200 and key, f"the owner must be made to enrol ({status}): {page[-500:]}")
    key = key.group(1).replace(" ", "")
    status, _, answer = browser.request("/auth/login/enroll", {"code": totp(key), "return_url": return_url, "csrf": field(page, "csrf")})
    check(status == 200 and SSO in browser.cookies, f"enrolment answered {status}: {answer[-500:]}")
    check(finish(browser, return_url) == "/console/users", "sign-in must return to the page asked for")
    me = user_of(browser)
    check(me["authenticated"] and me["organization"] == organization and me["displayName"] == "Owner", f"unexpected user: {me}")
    token = me["csrfToken"]

    # With the sign-in session, a PKCE verifier of its own and a genuine code, whoever lacks the client's secret still gets no token.
    verifier = secrets.token_urlsafe(48)
    challenge = base64.urlsafe_b64encode(hashlib.sha256(verifier.encode()).digest()).decode().rstrip("=")
    query = urllib.parse.urlencode({"response_type": "code", "client_id": "synvro-admin-console", "redirect_uri": browser_origin + "/bff/callback", "scope": "openid admin", "state": "own", "code_challenge": challenge, "code_challenge_method": "S256"})
    location, _ = go(browser, "/connect/authorize?" + query)
    code = urllib.parse.parse_qs(urllib.parse.urlparse(location).query).get("code", [""])[0]
    check(code, f"authorize must give a code to the signed-in browser, got {location.split('?')[0]}")
    form = {"grant_type": "authorization_code", "client_id": "synvro-admin-console", "code": code, "code_verifier": verifier, "redirect_uri": browser_origin + "/bff/callback"}
    for wrong in ({}, {"client_secret": "not-the-secret"}):
        status, _, body = Browser(base).request("/connect/token", {**form, **wrong})
        check(status in (400, 401) and json.loads(body).get("error") == "invalid_client" and "access_token" not in body, f"a token request {'with a wrong' if wrong else 'without a'} secret answered {status}: {body}")

    # 3. Reads through the proxy: what the Console needs to draw itself and its two lists.
    def read(path):
        status, headers, body = browser.request("/bff/api/" + path)
        check(status == 200, f"GET /bff/api/{path} answered {status}: {body}")
        check(headers.get("Cache-Control") == "no-store", "proxied answers must not be cached")
        return json.loads(body)

    capabilities = read("me/capabilities")
    check("organization.read" in capabilities["platform"], "the owner must have platform capabilities")
    check(read(f"organizations/{organization}")["name"], "the banner needs the organization name")
    check(any(o["id"] == organization for o in read("organizations?limit=25")["items"]), "the organization list must hold the platform organization")
    users = read(f"organizations/{organization}/users?limit=25")["items"]
    check(any(u["username"] == OWNER for u in users), f"the user list must hold the owner: {users}")

    # 4. A change needs this session's antiforgery token and a request from the Console itself; the browser's cookie alone opens nothing on the admin API.
    new_user = {"username": "grace", "email": "grace@mail.example", "displayName": "Grace"}
    for headers in ({}, {"X-CSRF-Token": "wrong"}, {"X-CSRF-Token": token, "Origin": "https://evil.example"}, {"X-CSRF-Token": token, "Sec-Fetch-Site": "cross-site"}):
        status, _, body = browser.request(f"/bff/api/organizations/{organization}/users", body=new_user, headers={**headers, "Idempotency-Key": "console-check-user"}, method="POST")
        check(status == 403 and code_of(body) == "csrf.invalid", f"a change with {sorted(headers)} answered {status}: {body}")
    check(sql("select count(*) from users.users where username='grace'") == "0", "a refused change must change nothing")
    own = {"X-CSRF-Token": token, "Origin": browser_origin, "Sec-Fetch-Site": "same-origin", "Idempotency-Key": "console-check-user"}
    status, _, body = browser.request(f"/bff/api/organizations/{organization}/users", body=new_user, headers=own, method="POST")
    check(status == 201, f"creating a user through the proxy answered {status}: {body}")
    check(browser.request(f"/admin/v1/organizations/{organization}/users")[0] == 401, "the session cookie must not work on the admin API itself")
    status, _, body = browser.request(f"/bff/api/organizations/{organization}:suspend", body={"reason": "check"}, headers=own, method="POST")
    check(status == 409 and code_of(body) == "organization.platform_protected", f"suspending the Platform Organization answered {status}: {body}")

    # 5. Another host of the installation serves no Console.
    other = Browser(base)
    other.cookies = dict(browser.cookies)
    status, _, _ = other.request("/bff/user", headers={"Host": "nobody.example"})
    check(status == 421, f"an unknown host answered {status}")

    # 6. Step-up asks for a new authentication although the sign-in session is alive; signing in again changes the antiforgery token.
    old_session = browser.cookies[SESSION]
    page = login_page(browser, "/bff/login?returnTo=/console/&reauthenticate=true")
    return_url = field(page, "return_url")
    status, _, page = browser.request("/auth/login", {"username": OWNER, "password": OWNER_PASSWORD, "return_url": return_url, "csrf": field(page, "csrf")})
    check(status == 200 and "return_url" in page, f"the second step was expected ({status}): {page[-500:]}")
    time.sleep(31 - time.time() % 30)  # an authenticator code works once: wait for the next one
    status, _, answer = browser.request("/auth/login/mfa", {"code": totp(key), "return_url": return_url, "csrf": field(page, "csrf")})
    check(status in (200, 302, 303), f"the second step answered {status}: {answer[-500:]}")
    check(finish(browser, return_url) == "/console/", "step-up must return to the Console")
    check(user_of(browser)["csrfToken"] != token and browser.cookies[SESSION] != old_session, "a new sign-in must give a new session and token")
    stale = Browser(base)
    stale.cookies = {SESSION: old_session}
    check(stale.request("/bff/api/organizations")[0] == 401, "the previous session must be over")

    # 7. No token reached the browser, the logs or the database in clear.
    check(not any(re.search(r'eyJ[A-Za-z0-9_-]{20,}\.', seen) or '"access_token"' in seen for seen in browser.received if "id_token_hint=" not in seen), "a token reached the browser")
    check(sql("select count(*) from bff.sessions") == "1", "one Console session must remain")
    check(sql("select count(*) from bff.sessions where position('\\x65794a'::bytea in payload) > 0") == "0", "a token is stored in clear")
    for name in ("web", "worker"):
        result = run(CLI, "logs", container(name))
        text = result.stdout + result.stderr
        check(setup not in text and not re.search(r'eyJ[A-Za-z0-9_-]{20,}\.eyJ', text), f"a secret is in the {name} log")

    # The client's secret is in OpenBao, and in no log, event or answer to the browser. (Read here with the development root token, which no host holds.)
    token_line = next(line for line in (DIRECTORY / ".env").read_text().splitlines() if line.startswith("OPENBAO_DEV_TOKEN="))
    stored = run(CLI, "exec", container("openbao"), "wget", "-qO-", "--header", "X-Vault-Token: " + token_line.split("=", 1)[1], "http://127.0.0.1:8200/v1/secret/data/platform/console-client").stdout
    client_secret = json.loads(stored)["data"]["data"]["client_secret"]
    check(len(client_secret) >= 32, "the client secret must be in OpenBao")
    check(not any(client_secret in seen for seen in browser.received), "the client secret reached the browser")
    check(sql(f"select count(*) from core.outbox_messages where position('{client_secret}' in payload::text) > 0") == "0", "the client secret is in an event")
    for name in ("web", "worker"):
        result = run(CLI, "logs", container(name))
        check(client_secret not in result.stdout + result.stderr, f"the client secret is in the {name} log")

    # 8. Signing out ends the Console session and the sign-in session.
    status, _, _ = browser.request("/bff/logout", headers={"Sec-Fetch-Site": "cross-site"})
    check(status == 403, f"sign-out from another site answered {status}")
    location, _ = go(browser, "/bff/logout", headers={"Sec-Fetch-Site": "same-origin"})
    check(location.startswith(browser_origin + "/connect/logout?"), "sign-out must end the sign-in session too")
    _, page = go(browser, local(location), expect=(200,))
    check("signed out" in page.lower(), f"unexpected sign-out page: {page}")
    check(SESSION not in browser.cookies and SSO not in browser.cookies, "both cookies must be gone")
    check(sql("select count(*) from bff.sessions") == "0", "the Console session must be removed")
    login_page(browser)  # a password is asked for again


def browser_scenario(base):
    probe = Browser(base)
    wait("the stack", lambda: '"status":"up"' in probe.request("/health/ready")[2], 180)
    setup = wait("the setup token", lambda: run(CLI, "exec", container("web"), "dotnet", "Synvro.Host.Web.dll", "setup-token").stdout.strip(), 60)
    web = Path(__file__).resolve().parent.parent / "web"
    result = subprocess.run(["node", str(web / "e2e" / "console.e2e.mjs")], cwd=web, env={**os.environ, "CONSOLE_ORIGIN": browser_origin, "SETUP_TOKEN": setup})
    check(result.returncode == 0, "the browser check failed")


def main():
    global browser_origin
    subprocess.run([str(Path(__file__).resolve().parent / "dev-cert.sh")], check=True)
    # The certificate is trusted for these requests and the host name verified against it.
    context = ssl.create_default_context(cafile=str(DIRECTORY / "certs" / "dev.crt"))
    compose_owner.OPENER = urllib.request.build_opener(compose_owner.NoRedirect, urllib.request.HTTPSHandler(context=context))
    environment = DIRECTORY / ".env"
    if not environment.exists():
        environment.write_text((DIRECTORY / ".env.example").read_text())
    port = dict(line.split("=", 1) for line in environment.read_text().splitlines() if "=" in line and not line.startswith("#")).get("SYNVRO_TLS_PORT", "18443")
    compose_owner.HOST = f"platform.auth.localhost:{port}"
    browser_origin = f"https://platform.auth.localhost:{port}"
    try:
        subprocess.run([*COMPOSE, "up", "-d", "--build"], cwd=DIRECTORY, check=True)
        if "--browser" in sys.argv[1:]:
            browser_scenario(f"https://127.0.0.1:{port}")
            return 0
        scenario(f"https://127.0.0.1:{port}")
        print("OK: the Console is served, the owner signs in through the BFF, reads and writes through it, steps up and signs out; no token reaches the browser, the logs or the database in clear")
        return 0
    except Failed as failure:
        print("FAIL:", failure)
        return 1
    finally:
        if os.environ.get("KEEP") != "1":
            subprocess.run([*COMPOSE, "down", "-v"], cwd=DIRECTORY, capture_output=True)


if __name__ == "__main__":
    sys.exit(main())
