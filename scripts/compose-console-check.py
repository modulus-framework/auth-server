#!/usr/bin/env python3
"""Compose Console checkpoint (FR-CON-001, AS-CON-01, AS-CON-08, FR-PLT-001): the Identity Console's backend-for-frontend against the real authorization server and admin API.

The stack runs with compose.console.yaml: the web image holds the built Console and serves HTTPS with a development certificate (scripts/dev-cert.sh). The first owner signs in through /bff/login (setting up the
authenticator that a platform administrator needs), reads and writes through /bff/api, and signs out. Checked along the way: no token reaches the browser, the logs or the database in clear; changes
need the antiforgery token; requests from elsewhere are refused; step-up asks for a new authentication. This script reads PostgreSQL and writes to it once: it makes the tenant owner's session older than the lifetime it sets.

Tenant administration (AS-CON-09, AS-APP-15, AS-APP-16, gap G-23): the owner creates a tenant; its owner accepts the invitation from the real mail, signs in on the tenant's own host (where
an authenticator is forced) and switches self-registration on through the API, then raises the password minimum, which a registering visitor and a new user must then meet (AS-USR-23). Sessions of one host do not work on the other. Then the tenant owner takes every built-in organization role
and tries what belongs to the platform or to another organization: all of it is refused (AS-PLT-07).

With --browser the same stack is driven by a real Chromium instead (web/e2e/console.e2e.mjs; needs `npm ci` in web/; CHROMIUM_PATH selects a browser, SCREENSHOTS a directory).

Needs the same .env values as the other Compose checks. COMPOSE="podman compose" for Podman, KEEP=1 to leave the stack running. Standard library only.
"""
import base64, datetime, hashlib, json, os, re, secrets, shlex, shutil, ssl, subprocess, sys, tempfile, time, urllib.parse, urllib.request
from pathlib import Path

import compose_owner
from compose_owner import OWNER, OWNER_PASSWORD, Browser, Failed, check, field, totp

DIRECTORY = Path(__file__).resolve().parent.parent / "deploy" / "compose"
PROXY = os.environ.get("PROXY", "")  # "haproxy" or "nginx": the same scenario through the reverse proxy of deploy/proxy (compose-proxy-check.py checks the proxy itself)
# SCALE=3 with PROXY=haproxy: the same scenario on three web instances (FR-OPS-005). The parts that read one instance's own counters are left out: each instance counts for itself.
SCALE = int(os.environ.get("SCALE", "1"))
assert SCALE == 1 or PROXY == "haproxy", "several instances need PROXY=haproxy"
COMPOSE = [*shlex.split(os.environ.get("COMPOSE", "docker compose")), "-f", "compose.yaml", "-f", "compose.console.yaml",
           *(["-f", "compose.account.yaml"] if "--browser" in sys.argv[1:] else []),  # the browser run also drives the tenant owner's Account Portal
           *(["-f", f"compose.{PROXY}.yaml"] if PROXY else []),
           *(["-f", "compose.scale.yaml"] if SCALE > 1 else [])]
CLI = COMPOSE[0]
SESSION, SSO = "__Host-synvro_console", "__Host-synvro_session"
MAILPIT_PORT = os.environ.get("MAILPIT_PORT", "18025")
TENANT_PASSWORD = "violet-harbour-lantern-47"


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


def containers(name):
    return run(CLI, "ps", "--filter", "label=com.docker.compose.project=synvro", "--filter", "label=com.docker.compose.service=" + name, "--format", "{{.Names}}").stdout.split()


def logs_of(name):
    """The logs of every instance of a service."""
    results = [run(CLI, "logs", each) for each in containers(name)]
    return "".join(r.stdout + r.stderr for r in results)


def remove(compose):
    # podman-compose cannot remove replicas that others depend on, and then keeps the volumes.
    if SCALE > 1 and "podman" in CLI:
        ids = subprocess.run([CLI, "ps", "-aq", "--filter", "label=com.docker.compose.project=synvro"], text=True, capture_output=True).stdout.split()
        if ids:
            subprocess.run([CLI, "rm", "-f", "--depend", *ids], capture_output=True)
    subprocess.run([*compose, "down", "-v", "--remove-orphans"], cwd=DIRECTORY, capture_output=True)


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
worker_metrics_port = ""
web_metrics_port = ""
tls_port = "18443"


def mails_to(address):
    # A plain opener: Mailpit is not the HTTPS stack.
    with urllib.request.urlopen(f"http://127.0.0.1:{MAILPIT_PORT}/api/v1/messages?limit=100", timeout=10) as response:
        listed = json.load(response)["messages"]
    found = []
    for item in listed:
        if any(t["Address"].lower() == address.lower() for t in item["To"]):
            with urllib.request.urlopen(f"http://127.0.0.1:{MAILPIT_PORT}/api/v1/message/{item['ID']}", timeout=10) as response:
                found.append(json.load(response))
    return found


def secret_at(path):
    """Read with the development root token, which no host holds."""
    token_line = next(line for line in (DIRECTORY / ".env").read_text().splitlines() if line.startswith("OPENBAO_DEV_TOKEN="))
    stored = run(CLI, "exec", container("openbao"), "wget", "-qO-", "--header", "X-Vault-Token: " + token_line.split("=", 1)[1], "http://127.0.0.1:8200/v1/secret/data/" + path).stdout
    return json.loads(stored)["data"]["data"]["client_secret"]


def tenant_scenario(base, platform_browser, platform_token, platform_organization):
    """Leaves the platform's host and origin as they were."""
    global browser_origin
    platform_host, platform_origin = compose_owner.HOST, browser_origin
    slug = "adm" + secrets.token_hex(4)
    host, email = f"{slug}.auth.localhost", f"owner-{slug}@mail.example"
    status, _, body = platform_browser.request("/bff/api/organizations", body={"name": "Tenant Admins", "slug": slug, "primaryHostname": host, "ownerEmail": email}, method="POST",
                                               headers={"X-CSRF-Token": platform_token, "Origin": platform_origin, "Idempotency-Key": "adm-" + slug})
    check(status == 202, f"creating the tenant answered {status}: {body}")
    wait("an Active tenant", lambda: sql(f"select status from organizations.organizations where slug='{slug}'") == "Active")
    tenant = sql(f"select id from organizations.organizations where slug='{slug}'")
    check(sql(f"select concat_ws(' ', a.client_id, a.type, r.uri) from apps.applications a join apps.redirect_uris r on r.application_id = a.id where a.organization_id='{tenant}' and a.system_purpose='admin-sign-in'")
          == f"synvro-admin-console web https://{host}:{tls_port}/bff/callback", "the tenant needs its own confidential sign-in client on its own host")
    client_secret = secret_at(f"organizations/{tenant}/console-client")
    check(client_secret != secret_at("platform/console-client"), "every organization has its own secret")

    mail = wait("the owner invitation", lambda: mails_to(email))[0]
    link = re.search(rf"https://{re.escape(host)}(?::\d+)?/auth/accept-invitation\?token=([A-Za-z0-9_-]+)", (mail.get("Text") or "") + (mail.get("HTML") or ""))
    check(link, "no invitation link on the tenant's host")

    compose_owner.HOST, browser_origin = f"{host}:{tls_port}", f"https://{host}:{tls_port}"
    try:
        owner = Recorder(base)
        status, _, page = wait("the tenant's host", lambda: (lambda answer: answer if answer[0] == 200 else None)(owner.request("/auth/accept-invitation?token=" + link.group(1))))
        status, _, answer = owner.request("/auth/accept-invitation", {"csrf": field(page, "csrf"), "token": link.group(1), "password": TENANT_PASSWORD, "confirm": TENANT_PASSWORD})
        check("Account ready" in answer, f"accepting the invitation answered {status}: {answer[-400:]}")
        check(owner.request("/auth/register")[0] == 404, "registration is off for a new tenant")

        # The platform's session cookie means nothing on the tenant's host.
        intruder = Browser(base)
        intruder.cookies = dict(platform_browser.cookies)
        check(intruder.request("/bff/api/organizations")[0] == 401 and user_of(intruder) == {"authenticated": False}, "a platform session must not work on a tenant's host")

        # Sign in on the tenant's own host. The password alone gives no session: administering always needs a second factor.
        status, _, page = owner.request("/console/")
        check(status == 200 and '<div id="root">' in page, f"the tenant's Console answered {status}")
        page = login_page(owner)
        return_url = field(page, "return_url")
        status, _, page = owner.request("/auth/login", {"username": email, "password": TENANT_PASSWORD, "return_url": return_url, "csrf": field(page, "csrf")})
        key = re.search(r"<strong>Key</strong><br><code>([A-Z2-7 ]+)</code>", page)
        check(status == 200 and key and SSO not in owner.cookies, f"the tenant owner must be made to enrol ({status}): {page[-500:]}")
        status, _, answer = owner.request("/auth/login/enroll", {"code": totp(key.group(1).replace(" ", "")), "return_url": return_url, "csrf": field(page, "csrf")})
        check(status == 200 and SSO in owner.cookies, f"enrolment answered {status}: {answer[-500:]}")
        check(finish(owner, return_url) == "/console/users", "sign-in must return to the page asked for")
        me = user_of(owner)
        check(me["authenticated"] and me["organization"] == tenant, f"unexpected user: {me}")

        def call(path, body=None, method="GET", headers=None):
            own = {"X-CSRF-Token": me["csrfToken"], "Origin": browser_origin, "Sec-Fetch-Site": "same-origin"} if method != "GET" else {}
            return owner.request("/bff/api/" + path, body=body, headers={**own, **(headers or {})}, method=method)

        status, _, body = call("me/capabilities")
        capabilities = json.loads(body)
        check(status == 200 and capabilities["platform"] == [], f"a tenant owner is no platform caller: {body[:300]}")
        check("organization.settings.update" in capabilities["organizations"][0]["permissions"], "the owner may change the settings")
        check(call("organizations?limit=25")[0] == 403, "listing organizations is the platform's")
        for query, code in (("limit=201", "request.limit_invalid"), ("sort=username", "request.sort_unknown")):
            status, _, body = call(f"organizations/{tenant}/users?{query}")
            check(status == 422 and code in body, f"a list asked for {query} answered {status}: {body[:300]}")
        check(call(f"organizations/{platform_organization}/users")[0] == 404, "another organization must not be found")

        # The API description the code produces is served to a holder of api.read (FR-API-001), and to nobody without a sign-in.
        status, _, body = call("openapi.json")
        check(status == 200 and "/admin/v1/organizations/{organizationId}/reports" in json.loads(body)["paths"], f"the API description answered {status}: {body[:300]}")
        check(Browser(base).request("/admin/v1/openapi.json")[0] == 401, "the API description is not public")

        # An audit export (AS-AUD-05) and a report (AS-API-09) are built by the running hosts, not only in tests.
        now = datetime.datetime.now(datetime.timezone.utc)
        period = {name: (now + datetime.timedelta(days=days)).strftime("%Y-%m-%dT%H:%M:%SZ") for name, days in (("from", -1), ("to", 1))}
        for what, request_path, job_path, payload, expected in (
                ("the audit export", f"organizations/{tenant}/audit-events:export", f"organizations/{tenant}/audit-events/exports", {**period, "format": "csv"}, "organization."),
                ("the user list report", f"organizations/{tenant}/reports", f"organizations/{tenant}/reports", {"type": "user-list", "format": "csv"}, email)):
            status, _, body = call(request_path, body=payload, method="POST")
            check(status == 202, f"requesting {what} answered {status}: {body[:300]}")
            job = json.loads(body)
            job = f"{job_path}/{job.get('jobId') or job['id']}"
            wait(what, lambda: json.loads(call(job)[2])["status"] == "Completed")
            status, _, body = call(job + "/content")
            check(status == 200 and expected in body, f"downloading {what} answered {status}: {body[:300]}")
        status, _, body = call(job + "/content")  # the loop ends with the report, which gives its file once
        check(status == 404 and code_of(body) == "report.not_found", f"a second download of the report answered {status}: {body[:300]}")
        sql(f"update api.report_jobs set expires_at = now() - interval '1 minute' where organization_id = '{tenant}'")  # the Worker restarts further down and removes it

        # The point of it all (gap G-23): the tenant changes its own setting through the API.
        status, headers, body = call(f"organizations/{tenant}/settings")
        check(status == 200, f"reading the settings answered {status}: {body}")
        settings = json.loads(body)
        settings["registration"] = {**(settings.get("registration") or {}), "selfRegistration": True}
        status, _, body = call(f"organizations/{tenant}/settings", body=settings, method="PUT", headers={"If-Match": headers.get("ETag")})
        check(status == 200, f"changing the settings answered {status}: {body}")
        wait("registration to open", lambda: owner.request("/auth/register")[0] == 200)

        # The password minimum the tenant chooses is enforced (AS-USR-23): below the baseline it cannot be stored; a longer one applies to the next password anyone chooses.
        status, headers, body = call(f"organizations/{tenant}/settings")
        settings = json.loads(body)
        etag = headers.get("ETag")
        settings["password"] = {**settings["password"], "minLength": 11}
        status, _, body = call(f"organizations/{tenant}/settings", body=settings, method="PUT", headers={"If-Match": etag})
        check(status == 422 and "settings.below_platform_ceiling" in body, f"a minimum below the baseline answered {status}: {body}")
        settings["password"] = {**settings["password"], "minLength": 40}
        status, _, body = call(f"organizations/{tenant}/settings", body=settings, method="PUT", headers={"If-Match": etag})
        check(status == 200, f"raising the password minimum answered {status}: {body}")
        too_short, long_enough = "marigold-teapot-staircase-81", "marigold-teapot-staircase-81-orbit-walnut"
        status, _, body = call(f"organizations/{tenant}/users", body={"username": "short-password", "initialPassword": too_short}, method="POST", headers={"Idempotency-Key": "short-" + slug})
        check(status == 422 and code_of(body) == "user.password_too_short", f"an administrator's short initial password answered {status}: {body}")

        visitor, visitor_email = Browser(base), f"visitor-{slug}@mail.example"
        _, _, page = visitor.request("/auth/register")
        status, _, answer = visitor.request("/auth/register", {"csrf": field(page, "csrf"), "email": visitor_email, "display_name": "Visitor"})
        check(status == 200 and "Check your email" in answer, f"registering answered {status}: {answer[-400:]}")
        verification = wait("the verification mail", lambda: mails_to(visitor_email))[0]
        verify = re.search(rf"https://{re.escape(host)}(?::\d+)?/auth/verify-email\?token=([A-Za-z0-9_-]+)", (verification.get("Text") or "") + (verification.get("HTML") or ""))
        check(verify, "no verification link on the tenant's host")
        _, _, page = visitor.request("/auth/verify-email?token=" + verify.group(1))
        check("at least 40 characters" in page and 'minlength="40"' in page, "the page must state the organization's minimum")
        _, _, page = visitor.request("/auth/verify-email", {"csrf": field(page, "csrf"), "token": verify.group(1), "password": too_short, "confirm": too_short})
        check("must have at least 40 characters" in page, f"a short password answered: {page[-400:]}")
        status, _, answer = visitor.request("/auth/verify-email", {"csrf": field(page, "csrf"), "token": verify.group(1), "password": long_enough, "confirm": long_enough})
        check("Account ready" in answer, f"the same link with a long enough password answered {status}: {answer[-400:]}")

        # A signed-in person of the organization without api.read is refused the description (FR-API-001).
        page = login_page(visitor)
        return_url = field(page, "return_url")
        status, _, page = visitor.request("/auth/login", {"username": visitor_email, "password": long_enough, "return_url": return_url, "csrf": field(page, "csrf")})
        second_step = re.search(r"<strong>Key</strong><br><code>([A-Z2-7 ]+)</code>", page)
        check(status == 200 and second_step, f"the visitor must be made to enrol ({status}): {page[-500:]}")
        status, _, answer = visitor.request("/auth/login/enroll", {"code": totp(second_step.group(1).replace(" ", "")), "return_url": return_url, "csrf": field(page, "csrf")})
        check(status == 200, f"the visitor's enrolment answered {status}: {answer[-500:]}")
        finish(visitor, return_url)
        status, _, body = visitor.request("/bff/api/openapi.json")
        check(status == 403 and code_of(body) == "authz.denied", f"the API description without api.read answered {status}: {body[:300]}")
        location, _ = go(visitor, "/bff/logout", headers={"Sec-Fetch-Site": "same-origin"})  # the check ends by counting the Console sessions left
        go(visitor, local(location), expect=(200,))

        # Whatever organization roles its administrator takes, nothing of the platform or of another organization opens (AS-PLT-07).
        status, _, body = call(f"organizations/{tenant}/users?limit=25")
        user_id = next(u["id"] for u in json.loads(body)["items"] if u["username"] == email)
        roles = ["organization-owner", "organization-admin", "security-admin", "app-admin", "auditor"]
        status, _, body = call(f"organizations/{tenant}/role-assignments", body={"assignments": [{"subjectId": user_id, "roleId": role} for role in roles]}, method="PUT", headers={"If-Match": call(f"organizations/{tenant}/role-assignments?subjectType=user&subjectId={user_id}")[1].get("ETag")})
        check(status == 200, f"assigning organization roles answered {status}: {body}")
        check(set(roles) <= set(json.loads(call("me/capabilities")[2])["organizations"][0]["roles"]), "the roles must be held for the refusals to mean anything")
        status, _, body = call(f"organizations/{tenant}/role-assignments", body={"assignments": [{"subjectId": user_id, "roleId": r} for r in roles + ["platform-owner"]]}, method="PUT", headers={"If-Match": call(f"organizations/{tenant}/role-assignments?subjectType=user&subjectId={user_id}")[1].get("ETag")})
        check(status in (403, 422), f"a platform role answered {status}: {body}")
        # The unit administrator role is held in a unit, never across the organization (FR-ORG-001, AS-ORG-02).
        status, _, body = call(f"organizations/{tenant}/role-assignments", body={"assignments": [{"subjectId": user_id, "roleId": r} for r in roles + ["unit-admin"]]}, method="PUT", headers={"If-Match": call(f"organizations/{tenant}/role-assignments?subjectType=user&subjectId={user_id}")[1].get("ETag")})
        check(status == 422 and "role.not_assignable" in body, f"the unit administrator role across the organization answered {status}: {body}")
        reason = {"reason": "check"}
        attempts = [("GET", "platform/admins", None), ("POST", "platform/admins", {"email": "intruder@mail.example", "role": "platform-owner"}),
                    ("PATCH", f"platform/admins/{user_id}", {"status": "Disabled"}), ("GET", "organizations", None),
                    ("POST", "organizations", {"name": "X", "slug": "intruder-org", "primaryHostname": "intruder.auth.localhost", "ownerEmail": email}),
                    ("POST", "organizations:validate-hostname", {"hostname": "x.auth.localhost"}), ("POST", "organizations:import", {"document": {}, "dryRun": True}),
                    ("GET", "reserved-slugs", None), ("PUT", "reserved-slugs", []), ("GET", f"organizations/{platform_organization}", None),
                    ("GET", f"organizations/{platform_organization}/settings", None), ("PATCH", f"organizations/{platform_organization}", {"name": "Mine"}),
                    ("POST", f"organizations/{platform_organization}/users", {"username": "intruder", "email": "intruder@mail.example", "displayName": "I"}),
                    ("GET", f"organizations/{platform_organization}/applications", None), ("GET", f"organizations/{platform_organization}/keys", None),
                    ("POST", f"organizations/{platform_organization}:suspend", reason), ("POST", f"organizations/{tenant}:suspend", reason),
                    ("POST", f"organizations/{tenant}:delete", reason), ("POST", f"organizations/{platform_organization}/owner-invitation:resend", None),
                    ("PUT", f"organizations/{tenant}/owner-invitation", {"ownerEmail": "other@mail.example"})]
        allowed = []
        for index, (method, path, payload) in enumerate(attempts):
            status, _, body = call(path, body=payload, method=method, headers={"Idempotency-Key": f"intrude-{slug}-{index}", "If-Match": '"1"'})
            if status not in (403, 404):
                allowed.append(f"{method} {path} -> {status} {body[:160]}")
        check(not allowed, "a tenant reached what is not its own:\n" + "\n".join(allowed))
        for path in ("platform/admins", "organizations", "reserved-slugs"):  # real routes, so this is the permission check answering and not a wrong path
            status, _, body = call(path)
            check(status == 403 and code_of(body) == "authz.denied", f"GET {path} answered {status}: {body}")
        check(sql(f"select status from organizations.organizations where slug='{slug}'") == "Active" and sql("select count(*) from organizations.organizations where slug='intruder-org'") == "0", "a refused call changed something")

        # The refused changes are in the tenant's stored trail, with the reason, at most ten a minute for this caller (AS-AUD-10). Refused reads are not.
        denied = f"from audit.audit_events where scope_key = '{tenant}' and actor_id = '{user_id}' and outcome = 'denied'"
        refused = sql(f"select action || ' ' || (data_jsonb ->> 'failure') {denied} order by seq").splitlines()
        check("platform.admin.invite authz.denied" in refused and "organization.create authz.denied" in refused, f"the refused changes are not in the stored trail: {refused}")
        check(1 <= int(sql(f"select max(n) from (select count(*) n {denied} group by date_trunc('minute', occurred_at)) m")) <= 20, "more refusals were stored than the limit allows")
        check(not any("platform.admin.read" in r for r in refused), f"a refused read was recorded: {refused}")

        # The tenant reads its own trail and no other (FR-AUD-003, AS-AUD-09), through the real BFF.
        status, _, body = call(f"organizations/{tenant}/audit-events?outcome=denied&actor={user_id}&limit=1")
        check(status == 200, f"searching the audit trail answered {status}: {body}")
        found = json.loads(body)
        record = found["items"][0]
        check(record["outcome"] == "denied" and record["actorId"] == user_id and record.get("ip") and found["nextCursor"], f"unexpected search result: {body[:600]}")
        status, _, body = call(f"organizations/{tenant}/audit-events?outcome=denied&actor={user_id}&limit=1&cursor={found['nextCursor']}")
        check(status == 200 and json.loads(body)["items"][0]["id"] != record["id"], f"the second page answered {status}: {body[:600]}")
        check(call(f"organizations/{platform_organization}/audit-events")[0] == 404, "another organization's trail must not be found")

        # The sign-in client's second factor cannot be turned off (AS-APP-15).
        application = sql(f"select id from apps.applications where organization_id='{tenant}' and system_purpose='admin-sign-in'")
        status, _, body = call(f"organizations/{tenant}/applications/{application}/mfa-policy", body={"required": False}, method="PUT")
        check(status == 409 and code_of(body) == "application.system_managed", f"turning off the second factor answered {status}: {body}")

        check(not any(re.search(r'eyJ[A-Za-z0-9_-]{20,}\.', seen) or client_secret in seen for seen in owner.received), "a token or the secret reached the tenant's browser")
        for name in ("web", "worker"):
            check(client_secret not in logs_of(name), f"the tenant's client secret is in the {name} log")

        # An administrator lists a user's sessions and ends one (AS-SES-21, AS-SES-22): here the owner, signed in on a second browser, ends that browser's session.
        elsewhere = Recorder(base)
        page = login_page(elsewhere)
        return_url = field(page, "return_url")
        status, _, page = elsewhere.request("/auth/login", {"username": email, "password": TENANT_PASSWORD, "return_url": return_url, "csrf": field(page, "csrf")})
        check(status == 200 and "return_url" in page, f"the second step was expected ({status}): {page[-500:]}")
        time.sleep(31 - time.time() % 30)  # an authenticator code works once
        status, _, answer = elsewhere.request("/auth/login/mfa", {"code": totp(key.group(1).replace(" ", "")), "return_url": return_url, "csrf": field(page, "csrf")})
        check(status in (200, 302, 303), f"the second step answered {status}: {answer[-500:]}")
        finish(elsewhere, return_url)
        check(elsewhere.request("/auth/account/security")[0] == 200, "the second browser must be signed in")
        sessions = f"organizations/{tenant}/users/{user_id}/sessions"
        status, _, body = call(sessions)
        check(status == 200, f"listing sessions answered {status}: {body}")
        listed = json.loads(body)["items"]
        check(len(listed) >= 2 and all(set(i) == {"id", "createdAt", "lastSeenAt", "idleExpiresAt", "absoluteExpiresAt", "status", "current", "unusual"} for i in listed), f"unexpected sessions: {body}")
        status, _, body = call(f"{sessions}/{listed[0]['id']}", method="DELETE")  # the newest: the second browser's
        check(status == 204, f"ending a session answered {status}: {body}")
        check(elsewhere.request("/auth/account/security")[0] == 401, "the ended session must be over")
        check(elsewhere.request("/bff/api/me/capabilities")[0] == 401, "the Console session behind it must be over")
        check(owner.request("/auth/account/security")[0] == 200 and call("me/capabilities")[0] == 200, "the other session must stay")
        check(sql(f"select count(*) from audit.audit_events where scope_key = '{tenant}' and action = 'session.revoke' and actor_type = 'user' and actor_id = '{user_id}' and target_id = '{listed[0]['id']}'") == "1", "the act must be audited with its actor")

        # Signing out everyone (AS-SES-24, AS-SES-25): without a reason nothing happens; with one every session of the organization is over, this browser's too, and signing in works again.
        elsewhere = Recorder(base)
        page = login_page(elsewhere)
        return_url = field(page, "return_url")
        status, _, page = elsewhere.request("/auth/login", {"username": email, "password": TENANT_PASSWORD, "return_url": return_url, "csrf": field(page, "csrf")})
        time.sleep(31 - time.time() % 30)
        status, _, answer = elsewhere.request("/auth/login/mfa", {"code": totp(key.group(1).replace(" ", "")), "return_url": return_url, "csrf": field(page, "csrf")})
        finish(elsewhere, return_url)
        check(elsewhere.request("/auth/account/security")[0] == 200, "the second browser must be signed in")
        status, _, body = call(f"organizations/{tenant}/sessions:revoke-all", body={"reason": " "}, method="POST")
        check(status == 422 and code_of(body) == "session.reason_required" and owner.request("/auth/account/security")[0] == 200, f"signing out without a reason answered {status}: {body}")
        status, _, body = call(f"organizations/{platform_organization}/sessions:revoke-all", body={"reason": "check"}, method="POST")
        check(status == 404, f"another organization's sign-out answered {status}: {body}")
        families = f"select count(*) from protocol.oidc_authorizations where organization_id = '{tenant}' and session_id is not null and status = 'valid'"
        check(int(sql(families)) >= 1, "the people's token families must be valid before the sign-out")
        status, _, body = call(f"organizations/{tenant}/sessions:revoke-all", body={"reason": "check"}, method="POST")
        check(status == 200 and json.loads(body)["sessions"] >= 2, f"signing everyone out answered {status}: {body}")
        check(owner.request("/auth/account/security")[0] == 401 and elsewhere.request("/auth/account/security")[0] == 401, "every session must be over")
        wait("the Console sessions to end (the back-channel logouts are queued, AS-SES-28)", lambda: owner.request("/bff/api/me/capabilities")[0] == 401 and elsewhere.request("/bff/api/me/capabilities")[0] == 401)
        # The Worker's sweep ends the token families and their tokens (AS-SES-28); machine clients' and other organizations' are not touched.
        wait("the Worker to revoke the token families", lambda: sql(families) == "0")
        check(sql(f"select count(*) from protocol.oidc_tokens t join protocol.oidc_authorizations a on a.id = t.authorization_id where t.organization_id = '{tenant}' and a.session_id is not null and t.status is distinct from 'revoked'") == "0", "the tokens of the swept families must be revoked")
        check(sql(f"select count(*) from sessions.organization_sign_outs where organization_id = '{tenant}' and swept_through >= valid_from") == "1", "the sign-out must be marked swept")
        check(int(sql(f"select count(*) from protocol.oidc_authorizations where organization_id = '{platform_organization}' and session_id is not null and status = 'valid'")) >= 1, "the platform's token families must not be affected")
        check(sql(f"select count(*) from audit.audit_events where scope_key = '{tenant}' and action = 'session.revoke_organization' and outcome = 'success'") == "1", "one record of the sign-out")
        check(int(sql(f"select count(*) from sessions.sessions where organization_id = '{platform_organization}' and revoked_at is null")) >= 1, "the platform's sessions must not be affected")
        page = login_page(owner)
        return_url = field(page, "return_url")
        status, _, page = owner.request("/auth/login", {"username": email, "password": TENANT_PASSWORD, "return_url": return_url, "csrf": field(page, "csrf")})
        check(status == 200 and "return_url" in page, f"the second step was expected ({status}): {page[-500:]}")
        time.sleep(31 - time.time() % 30)
        status, _, answer = owner.request("/auth/login/mfa", {"code": totp(key.group(1).replace(" ", "")), "return_url": return_url, "csrf": field(page, "csrf")})
        finish(owner, return_url)
        me.update(user_of(owner))
        check(owner.request("/auth/account/security")[0] == 200 and call("me/capabilities")[0] == 200, "signing in again must work")

        # The tenant's session lifetime is in force, for the session already open too (AS-SES-18).
        check(owner.request("/auth/account/security")[0] == 200, "the tenant's sign-in session must be open")
        status, headers, body = call(f"organizations/{tenant}/settings")
        settings = json.loads(body)
        settings["session"] = {**settings["session"], "absoluteLifetimeMinutes": 5}
        status, _, body = call(f"organizations/{tenant}/settings", body=settings, method="PUT", headers={"If-Match": headers.get("ETag")})
        check(status == 200, f"shortening the session lifetime answered {status}: {body}")
        # 5 minutes is the floor. Instead of waiting for it, the open session is made 6 minutes older; before that it is still good.
        check(owner.request("/auth/account/security")[0] == 200, "a session younger than the new lifetime must stay")
        sql(f"update sessions.sessions set created_at = created_at - interval '6 minutes', auth_time = auth_time - interval '6 minutes' where organization_id = '{tenant}' and revoked_at is null")
        wait("the sign-in session to be past the tenant's lifetime", lambda: owner.request("/auth/account/security")[0] == 401)

        location, _ = go(owner, "/bff/logout", headers={"Sec-Fetch-Site": "same-origin"})
        check(location.startswith(browser_origin + "/connect/logout?"), "sign-out must end the tenant's sign-in session")
        go(owner, local(location), expect=(200,))
        check(SESSION not in owner.cookies and SSO not in owner.cookies, "both cookies must be gone")
    finally:
        compose_owner.HOST, browser_origin = platform_host, platform_origin


def wait_for_stack(ready):
    if SCALE > 1:
        wait("the stack", lambda: ready.request("/health/live")[0] == 200, 240)
    else:
        wait("the stack", lambda: '"status":"up"' in ready.request("/health/ready")[2], 180)


def setup_tokens():
    found = []
    for name in containers("web"):
        result = subprocess.run([CLI, "exec", name, "dotnet", "Synvro.Host.Web.dll", "setup-token"], cwd=DIRECTORY, text=True, capture_output=True)
        if result.returncode == 0 and result.stdout.strip():
            found.append(result.stdout.strip())
    return found


def complete_setup(browser):
    # With several instances each one that started replaced the token: only the last is valid.
    for token in wait("the setup token", setup_tokens, 60):
        status, _, body = browser.request("/setup/owner", body={"setupToken": token, "email": OWNER, "displayName": "Owner", "password": OWNER_PASSWORD})
        if status == 201:
            return token
    raise Failed(f"setup answered {status}: {body}")


def scenario(base):
    browser = Recorder(base)
    ready = Browser("http://127.0.0.1:18080") if PROXY and SCALE == 1 else browser  # the proxy does not publish /health/ready
    wait_for_stack(ready)
    setup = complete_setup(browser)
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
    # With every step passed, and not before, the browser is known: wrong passwords from elsewhere cannot lock it out (AS-USR-24). The real web host stores a hash only.
    check("__Host-synvro_browser" in browser.cookies and sql("select count(*) || ' ' || min(octet_length(token_hash)) from users.known_browsers") == "1 32", "the completed sign-in must make this browser known")
    check(finish(browser, return_url) == "/console/users", "sign-in must return to the page asked for")
    me = user_of(browser)
    check(me["authenticated"] and me["organization"] == organization and me["displayName"] == "Owner", f"unexpected user: {me}")
    token = me["csrfToken"]

    # With the sign-in session, a PKCE verifier of its own and a genuine code, whoever lacks the client's secret still gets no token.
    verifier = secrets.token_urlsafe(48)
    challenge = base64.urlsafe_b64encode(hashlib.sha256(verifier.encode()).digest()).decode().rstrip("=")
    query = urllib.parse.urlencode({"response_type": "code", "client_id": "synvro-admin-console", "redirect_uri": browser_origin + "/bff/callback", "scope": "openid admin", "state": "own", "code_challenge": challenge, "code_challenge_method": "S256"})
    location, _ = go(browser, "/connect/authorize?" + query)
    asked = dict(urllib.parse.parse_qsl(query))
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
        text = logs_of(name)
        check(setup not in text and not re.search(r'eyJ[A-Za-z0-9_-]{20,}\.eyJ', text), f"a secret is in the {name} log")

    # The client's secret is in OpenBao, and in no log, event or answer to the browser. (Read here with the development root token, which no host holds.)
    token_line = next(line for line in (DIRECTORY / ".env").read_text().splitlines() if line.startswith("OPENBAO_DEV_TOKEN="))
    stored = run(CLI, "exec", container("openbao"), "wget", "-qO-", "--header", "X-Vault-Token: " + token_line.split("=", 1)[1], "http://127.0.0.1:8200/v1/secret/data/platform/console-client").stdout
    client_secret = json.loads(stored)["data"]["data"]["client_secret"]
    check(len(client_secret) >= 32, "the client secret must be in OpenBao")
    check(not any(client_secret in seen for seen in browser.received), "the client secret reached the browser")
    check(sql(f"select count(*) from core.outbox_messages where position('{client_secret}' in payload::text) > 0") == "0", "the client secret is in an event")
    for name in ("web", "worker"):
        check(client_secret not in logs_of(name), f"the client secret is in the {name} log")

    # A token its client revokes is gone, and the real hosts record who revoked what, without the token (FR-AUD-001, AS-AUD-02).
    verifier = secrets.token_urlsafe(48)
    challenge = base64.urlsafe_b64encode(hashlib.sha256(verifier.encode()).digest()).decode().rstrip("=")
    location, _ = go(browser, "/connect/authorize?" + urllib.parse.urlencode({**asked, "code_challenge": challenge}))
    code = urllib.parse.parse_qs(urllib.parse.urlparse(location).query).get("code", [""])[0]
    credentials = {"client_id": "synvro-admin-console", "client_secret": client_secret}
    status, _, body = Browser(base).request("/connect/token", {**form, **credentials, "code": code, "code_verifier": verifier})
    check(status == 200, f"the client with its secret must get a token, got {status}")
    issued = json.loads(body)["access_token"]
    records = "select count(*) from audit.audit_events where action = 'token.access.revoke'"
    check(sql(records) == "0", "no token was revoked yet")
    for _ in range(2):  # the second time there is nothing left to revoke
        status, _, body = Browser(base).request("/connect/revoke", {**credentials, "token": issued})
        check(status == 200, f"revocation answered {status}: {body}")
    check(sql(records + " and actor_type = 'application' and target_type = 'user' and outcome = 'success'"
              " and actor_id = (select id from apps.applications where client_id = 'synvro-admin-console' and organization_id = audit_events.organization_id)") == "1", "expected one record naming the client and the user")
    check(sql(f"select count(*) from core.outbox_messages where position('{issued[-40:]}' in payload::text) > 0") == "0", "the revoked token is in an event")
    for name in ("web", "worker"):
        check(issued[-40:] not in logs_of(name), f"the revoked token is in the {name} log")

    # Tenant administration, while the platform owner's step-up is fresh.
    tenant_scenario(base, browser, user_of(browser)["csrfToken"], organization)

    # The integrity check through the real hosts (FR-AUD-002): the worker writes the day's anchors, the web host reads them. The worker exports as it starts, so restarting it
    # anchors the chains that appeared since.
    worker = container("worker")
    run(CLI, "stop", worker)
    run(CLI, "start", worker)  # not "restart": Podman refuses it while the one-shot services the worker depends on have exited
    wait("today's anchor of every platform organization record", lambda: sql(f"select count(*) from audit.anchors where scope_key in ('platform', '{organization}') and exported_at is not null") == "2")
    wait("the expired report to be removed by the Worker", lambda: sql("select concat_ws(' ', count(*) filter (where status = 'Expired' and content is null), count(*)) from api.report_jobs") == "1 1")
    check("Expired reports could not be removed" not in logs_of("worker"), "the Worker's report expiry failed")
    own = {"X-CSRF-Token": user_of(browser)["csrfToken"], "Origin": browser_origin, "Sec-Fetch-Site": "same-origin"}
    for query in ("", "?chain=platform"):
        status, _, body = browser.request("/bff/api/audit:verify" + query, headers=own, method="POST")
        check(status == 200, f"audit:verify{query} answered {status}: {body}")
        answer = json.loads(body)
        check(answer["verified"] and answer["anchorMatch"] and answer["eventsChecked"] > 0, f"audit:verify{query} must find a whole chain that matches its anchor: {body}")
    check(subprocess.run([CLI, "exec", container("web"), "sh", "-c", "touch /var/lib/synvro/anchors/x"], capture_output=True).returncode != 0, "the web host must not be able to write anchors")

    # The worker also checks every chain by itself, at start and hourly, and reports it where deploy/prometheus/audit-alerts.yml looks. Restarted once more, so that the run
    # sees the anchors written above.
    run(CLI, "stop", worker)
    run(CLI, "start", worker)
    healthy = {"synvro_audit_chains_failed": 0, "synvro_audit_chains_unchecked": 0, "synvro_audit_anchors_unavailable": 0}
    reported = healthy.keys() | {"synvro_audit_check_last_success_timestamp_seconds", "synvro_audit_anchor_export_last_success_timestamp_seconds",
                              "synvro_audit_address_retention_last_success_timestamp_seconds"}
    metrics = {}

    def scraped():
        with urllib.request.urlopen(f"http://127.0.0.1:{worker_metrics_port}/metrics", timeout=5) as answer:
            metrics.update(line.rsplit(" ", 1) for line in answer.read().decode().splitlines() if line.startswith("synvro_audit_"))
        return reported <= metrics.keys()

    wait("the worker's audit metrics", scraped)
    check(all(float(metrics[name]) == value for name, value in healthy.items()), f"the worker's check must pass with anchors: {metrics}")
    check(all(abs(time.time() - float(metrics[name])) < 300 for name in reported - healthy.keys()), f"the worker's timestamps must be recent: {metrics}")

    # 8. Signing out ends the Console session and the sign-in session.
    status, _, _ = browser.request("/bff/logout", headers={"Sec-Fetch-Site": "cross-site"})
    check(status == 403, f"sign-out from another site answered {status}")
    location, _ = go(browser, "/bff/logout", headers={"Sec-Fetch-Site": "same-origin"})
    check(location.startswith(browser_origin + "/connect/logout?"), "sign-out must end the sign-in session too")
    _, page = go(browser, local(location), expect=(200,))
    check("signed out" in page.lower(), f"unexpected sign-out page: {page}")
    check(SESSION not in browser.cookies and SSO not in browser.cookies, "both cookies must be gone")
    check(sql("select count(*) from bff.sessions") == "0", "the Console session must be removed")
    check("__Host-synvro_browser" in browser.cookies, "signing out must not make the browser a stranger")
    page = login_page(browser)  # a password is asked for again
    browser.request("/auth/login", {"username": "nobody-" + secrets.token_hex(4), "password": "wrong-" + secrets.token_hex(8), "return_url": field(page, "return_url"), "csrf": field(page, "csrf")})
    check(sql("select count(*) from audit.audit_events where action = 'user.sign_in' and outcome = 'failure' and data_jsonb ->> 'failure' = 'unknown_user'") == "1", "a failed sign-in is not in the stored trail")

    # 9. Everything above that was audited is in the stored trail, written by the real hosts under their own database role, and every chain holds (FR-AUD-001, FR-AUD-002).
    audited = "type in ('audit.recorded','audit.platform_scope_entered')"
    check(sql(f"select count(*) from core.outbox_messages o where {audited} and not exists (select 1 from audit.audit_events a where a.id = o.id)") == "0", "an audit record is not in the stored trail")
    check(sql("select count(*) from audit.audit_events") == sql(f"select count(*) from core.outbox_messages where {audited}") != "0", "the stored trail and the audit records differ in number")
    check(sql("select count(distinct scope_key) >= 3 from audit.chain_heads") == "t", "expected the platform's chain and one per organization that changed something")
    for action, outcome in (("user.sign_in", "success"), ("session.end", "success")):  # AS-AUD-02, as the real hosts write them
        check(sql(f"select count(*) > 0 from audit.audit_events where action = '{action}' and outcome = '{outcome}'") == "t", f"no {action} record in the stored trail")
    # Changes name what they were about (FR-AUD-001). Without a target: a platform-scope entry, a check of the platform chain, and a sign-in or second step that matched no account.
    untargeted = sql("select coalesce(string_agg(distinct action, ', '), '') from audit.audit_events where target_id is null and outcome <> 'denied' and action not in ('platform.scope.enter', 'audit.verify_platform') and not (action = 'user.sign_in' and outcome = 'failure')")
    check(untargeted == "", f"records without a target: {untargeted}")
    # Whatever a person did, or someone who tried to sign in, carries the client's address, and the outbox keeps none of it (FR-AUD-001).
    # One exception: as a web host starts, before any request, it opens platform scope to issue the setup token; those first platform records (one an instance) have no client.
    startup = f"(e.scope_key = 'platform' and e.seq <= {SCALE} and e.actor_type = 'anonymous' and e.action = 'platform.scope.enter' and e.data_jsonb ->> 'reason' = 'platform.setup.lock')"
    unaddressed = sql(f"select coalesce(string_agg(distinct action, ', '), '') from audit.audit_events e where actor_type in ('user', 'anonymous') and not {startup} and not exists (select 1 from audit.event_addresses a where a.event_id = e.id)")
    check(unaddressed == "", f"records of a person without a client address: {unaddressed}")
    check(sql("select count(*) from audit.event_addresses") != "0", "no client address was stored")
    check(sql("select count(*) from core.outbox_messages o join audit.event_addresses a on a.event_id = o.id where position(host(a.ip) in o.payload::text) > 0") == "0", "a client address is in the outbox")
    broken = sql("select string_agg(h.scope_key || ' ' || v.broken_seq || ' ' || v.problem, ', ') from audit.chain_heads h, lateral audit.verify_chain(h.scope_key) v")
    check(broken == "", f"a chain does not hold: {broken}")

    # 10. The worker deletes an address past its period (FR-AUD-001; 90 days unless set) as it starts, under the one role that may; the other addresses and the chains stay.
    check(run(CLI, "exec", container("web"), "sh", "-c", "env | grep -c synvro_retention || true").stdout.strip() == "0", "the web host must not hold the retention connection")
    kept = int(sql("select count(*) from audit.event_addresses"))
    aged = sql("select event_id from audit.event_addresses order by occurred_at limit 1")
    sql(f"update audit.event_addresses set occurred_at = now() - interval '91 days' where event_id = '{aged}'")
    run(CLI, "stop", worker)
    run(CLI, "start", worker)
    wait("the aged address to be deleted", lambda: sql(f"select count(*) from audit.event_addresses where event_id = '{aged}'") == "0")
    check(int(sql("select count(*) from audit.event_addresses")) >= kept - 1 > 0, "only the address past its period may be deleted")
    check(sql(f"select count(*) from audit.audit_events where id = '{aged}' and ip_digest is not null") == "1", "the record itself must stay")
    broken = sql("select string_agg(h.scope_key || ' ' || v.broken_seq || ' ' || v.problem, ', ') from audit.chain_heads h, lateral audit.verify_chain(h.scope_key) v")
    check(broken == "", f"a chain does not hold after the deletion: {broken}")

    if SCALE > 1:
        return
    # 11. The sign-in limits are counted in Valkey, where every instance sees them (ADR-009). Without Valkey the real web host counts alone and allows half: 5 a minute, never more.
    def web_log():
        return logs_of("web")

    def web_counter(name):
        with urllib.request.urlopen(f"http://127.0.0.1:{web_metrics_port}/metrics", timeout=5) as answer:
            lines = [line for line in answer.read().decode().splitlines() if line.startswith(name + " ")]
        check(len(lines) == 1, f"the web host must report {name}, where deploy/prometheus/rate-limit-alerts.yml looks: {lines}")
        return float(lines[0].split()[1])

    check(web_counter("synvro_rate_limit_fallback_total") == 0, "the fallback counter must be reported, as zero, while Valkey works")
    check(web_counter("synvro_client_authentication_refused_total") == 0, "the refusal counter must be reported, as zero, before anything was refused")
    # The real web host records refused changes (AS-AUD-10): without that, neither counter of refusal-audit-alerts.yml exists. Nothing has failed to be stored.
    check(web_counter("synvro_audit_refusals_failed_total") == 0, "a refused change could not be stored in the audit trail")
    web_counter("synvro_audit_refusals_limited_total")
    keys = run(CLI, "exec", container("valkey"), "valkey-cli", "--scan", "--pattern", "r:*:rl:auth-pages:*").stdout.split()
    check(keys, "the web host's counters must be in Valkey")
    check("shared rate limit counters cannot be used" not in web_log(), "the web host must not have counted by itself while Valkey ran")
    valkey = container("valkey")
    run(CLI, "stop", valkey)
    try:
        statuses = [Browser(base).request("/auth/forgot-password", {"email": "nobody@mail.example"})[0] for _ in range(7)]
        check(429 not in statuses[:5] and statuses[5:] == [429, 429], f"without Valkey the sixth submission of a minute must be refused: {statuses}")
        check("shared rate limit counters cannot be used" in web_log(), "the web host must say that it counts alone")
        check(web_counter("synvro_rate_limit_fallback_total") >= 7, "the requests counted alone must show in the counter the alert watches")
    finally:
        run(CLI, "start", valkey)

    # 12. Failed client authentication is limited and audited by the real hosts, through the proxy, and counted in Valkey again once it is back.
    guess = "guessed-" + secrets.token_hex(12)

    def authenticate(client):
        return Browser(base).request("/connect/token", {"grant_type": "client_credentials", "client_id": client, "client_secret": guess})

    def shared_again():
        authenticate("probe-" + secrets.token_hex(4))
        return "shared rate limit counters are in use again" in web_log()

    wait("the web host to use Valkey again", shared_again, 20)
    counted = "select count(*) from audit.audit_events where action = 'client.authentication' and outcome = 'failure'"
    before = int(sql(counted))
    answers = [authenticate("stack-check-guesser") for _ in range(11)]
    check([a[0] for a in answers] == [401] * 10 + [429], f"the eleventh failure of one client must be refused: {[a[0] for a in answers]}")
    check(int(answers[-1][1].get("Retry-After", "0")) >= 1 and json.loads(answers[-1][2]).get("error") == "temporarily_unavailable", f"unexpected refusal: {answers[-1][1]} {answers[-1][2]}")
    check(web_counter("synvro_client_authentication_refused_total") == 1, "the refused request must show in the counter the alert watches")
    check(int(sql(counted)) == before + 10, "each failure that was checked, and no refused one, must be in the stored trail")
    check(run(CLI, "exec", valkey, "valkey-cli", "--scan", "--pattern", "r:*:rl:client-auth:*").stdout.split(), "the failures must be counted in Valkey")
    check(sql(f"select count(*) from core.outbox_messages where position('{guess}' in payload::text) > 0") == "0", "the presented secret is in an event")
    for name in ("web", "worker"):
        check(guess not in logs_of(name), f"the presented secret is in the {name} log")

    # 13. The real hosts limit authorization requests from one address (AS-OID-17), and report the refusal under the name and labels deploy/prometheus/rate-limit-alerts.yml watches.
    #     Last, because it uses up this address's allowance. Earlier sign-ins may have used part of it.
    for _ in range(121):
        status, headers, _ = Browser(base).request("/connect/authorize?client_id=nobody&response_type=code")
        if status == 429:
            break
    check(status == 429 and int(headers.get("Retry-After", "0")) >= 1 and "Location" not in headers, f"the authorization limit must refuse within 121 requests: {status} {headers}")
    with urllib.request.urlopen(f"http://127.0.0.1:{web_metrics_port}/metrics", timeout=5) as answer:
        refused = [line for line in answer.read().decode().splitlines() if line.startswith("synvro_rate_limit_refused_total{")]
    check(any('limit="authorize"' in line and 'organization="' in line and float(line.rsplit(" ", 1)[1]) >= 1 for line in refused), f"the web host must report the refusal: {refused}")


def browser_scenario(base):
    probe = Browser(base)
    ready = Browser("http://127.0.0.1:18080") if PROXY and SCALE == 1 else probe
    wait_for_stack(ready)
    setup = wait("the setup token", lambda: run(CLI, "exec", container("web"), "dotnet", "Synvro.Host.Web.dll", "setup-token").stdout.strip(), 60)
    web = Path(__file__).resolve().parent.parent / "web"
    result = subprocess.run(["node", str(web / "e2e" / "console.e2e.mjs")], cwd=web, env={**os.environ, "CONSOLE_ORIGIN": browser_origin, "SETUP_TOKEN": setup, "MAILPIT_URL": f"http://127.0.0.1:{MAILPIT_PORT}"})
    check(result.returncode == 0, "the browser check failed")


def main():
    global browser_origin, tls_port, worker_metrics_port, web_metrics_port
    # Through bash, found on PATH: Windows cannot start a script itself, and its own bash.exe is WSL.
    subprocess.run([shutil.which("bash") or "bash", (Path(__file__).resolve().parent / "dev-cert.sh").as_posix()], check=True)
    # The certificate is trusted for these requests and the host name verified against it.
    context = ssl.create_default_context(cafile=str(DIRECTORY / "certs" / "dev.crt"))
    compose_owner.OPENER = urllib.request.build_opener(compose_owner.NoRedirect, urllib.request.HTTPSHandler(context=context))
    environment = DIRECTORY / ".env"
    if not environment.exists():
        environment.write_text((DIRECTORY / ".env.example").read_text())
    settings = dict(line.split("=", 1) for line in environment.read_text().splitlines() if "=" in line and not line.startswith("#"))
    port = settings.get("SYNVRO_TLS_PORT", "18443")
    worker_metrics_port = settings.get("SYNVRO_WORKER_METRICS_PORT", "19465")
    web_metrics_port = settings.get("SYNVRO_METRICS_PORT", "19464")
    tls_port = port
    compose_owner.HOST = f"platform.auth.localhost:{port}"
    browser_origin = f"https://platform.auth.localhost:{port}"
    with tempfile.NamedTemporaryFile("w", suffix=".yaml", delete=False) as override:
        override.write(f'services:\n  mailpit:\n    ports:\n      - "127.0.0.1:{MAILPIT_PORT}:8025"\n')
    compose = [*COMPOSE, "-f", override.name]
    try:
        if SCALE > 1:
            remove(compose)  # setup runs once on a database: start on new volumes
        subprocess.run([*compose, "up", "-d", "--build", *(["--scale", f"web={SCALE}"] if SCALE > 1 else [])], cwd=DIRECTORY, check=True)
        if "--browser" in sys.argv[1:]:
            browser_scenario(f"https://127.0.0.1:{port}")
            return 0
        scenario(f"https://127.0.0.1:{port}")
        print("OK: the Console is served, the owner signs in through the BFF, reads and writes through it, steps up and signs out; a tenant owner does the same on the tenant's host with forced MFA and changes a setting through the API; no token reaches the browser, the logs or the database in clear")
        return 0
    except Failed as failure:
        print("FAIL:", failure)
        return 1
    finally:
        if os.environ.get("KEEP") != "1":
            remove(compose)
        os.unlink(override.name)


if __name__ == "__main__":
    sys.exit(main())
