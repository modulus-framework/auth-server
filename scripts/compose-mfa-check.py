#!/usr/bin/env python3
"""Compose MFA checkpoint (FR-MFA-001/003/004, AS-MFA-04, AS-MFA-05): both MFA notices through the real stack.

The first owner, who must enrol an authenticator to sign in at all, signs in through the admin sign-in client, creates a second user and a machine client. The user accepts, enrols and signs in with a
recovery code. The owner then assigns a role, resets that user's MFA and rotates the machine client's secret, all through the real API: this script never writes to the database. It also checks that no
administrator can give another application the admin scope (FR-APP-008). Both mails are read from Mailpit, and PostgreSQL is read for roles, audit records and correlation ids. At the end every container log and the whole
database are searched for the run's secrets (FR-AUD-006, AS-AUD-08).

Needs the same .env values as the other Compose checks. COMPOSE="podman compose" for Podman, KEEP=1 to leave the stack running. Standard library only.
"""
import json, os, re, secrets, shlex, subprocess, sys, tempfile, time, urllib.parse, urllib.request
from pathlib import Path

from compose_owner import CALLBACK, OWNER, OWNER_PASSWORD, Browser, Failed, check, field, sign_in_owner, start_sign_in, totp

DIRECTORY = Path(__file__).resolve().parent.parent / "deploy" / "compose"
COMPOSE = shlex.split(os.environ.get("COMPOSE", "docker compose"))
CLI = COMPOSE[0]
MAILPIT_PORT = os.environ.get("MAILPIT_PORT", "18025")
USER_EMAIL, USER_PASSWORD = "grace@mail.example", "brand-new-password-9876"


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
    # By compose labels, never by part of a name: another project's containers must not be picked.
    return run(CLI, "ps", "--filter", "label=com.docker.compose.project=synvro", "--filter", "label=com.docker.compose.service=" + name, "--format", "{{.Names}}").stdout.split()[0]


def logs(name):
    result = run(CLI, "logs", container(name))
    return result.stdout + result.stderr


def sql(query):
    return run(CLI, "exec", "-i", container("postgres"), "psql", "-U", "synvro_migrator", "synvro", "-tA", "-v", "ON_ERROR_STOP=1", "-c", query).stdout.strip()


def second_step(browser, return_url, page, code, correlation=None):
    return browser.request("/auth/login/mfa", {"code": code, "return_url": return_url, "csrf": field(page, "csrf")}, headers={"X-Correlation-Id": correlation} if correlation else None)


def enrol_at_sign_in(browser, return_url, status, page):
    """The admin sign-in client always needs a second factor (AS-APP-15): someone without an authenticator sets one up before any session exists. Returns the recovery codes."""
    match = re.search(r"<strong>Key</strong><br><code>([A-Z2-7 ]+)</code>", page)
    check(status == 200 and match and "__Host-synvro_session" not in browser.cookies, f"without an authenticator the password alone must lead to enrolment and no session ({status}): {page[-600:]}")
    status, _, page = browser.request("/auth/login/enroll", {"code": totp(match.group(1).replace(" ", "")), "return_url": return_url, "csrf": field(page, "csrf")})
    block = re.search(r"<pre>([^<]+)</pre>", page)
    check(status == 200 and block and "__Host-synvro_session" in browser.cookies, f"enrolment at sign-in gave no session or no recovery codes ({status}): {page[-600:]}")
    codes = block.group(1).split()
    check(len(codes) == 10, f"expected 10 recovery codes, got {len(codes)}")
    return codes, match.group(1).replace(" ", "")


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

    def retrieve_setup_token():
        try:
            return run(CLI, "exec", container("web"), "dotnet", "Synvro.Host.Web.dll", "setup-token").stdout.strip()
        except subprocess.CalledProcessError:
            return None  # not there yet

    setup = wait("the setup token", retrieve_setup_token, 60)
    status, _, body = browser.request("/setup/owner", body={"setupToken": setup, "email": OWNER, "displayName": "Owner", "password": OWNER_PASSWORD})
    check(status == 201, f"setup answered {status}: {body}")
    wait("an Active platform organization", lambda: sql("select status from organizations.organizations where slug='platform'") == "Active")
    organization = sql("select id from organizations.organizations where slug='platform'")
    check("BOOTSTRAP ADMIN CLIENT" not in logs("web"), "there must be no bootstrap client")
    admin_api = f"/admin/v1/organizations/{organization}"

    def call(path, headers, method="POST", body=None):
        status, _, answer = Browser(base).request(path, body={} if body is None else body, headers=headers, method=method)
        return status, answer

    def etag_of(path, headers):
        return Browser(base).request(path, headers=headers, method="GET")[1].get("ETag")

    def assign(headers, body):
        """A role save names the version read (G-41)."""
        subject = body["assignments"][0]
        read = f"{admin_api}/role-assignments?subjectType={subject['subjectType']}&subjectId={subject['subjectId']}"
        etag = Browser(base).request(read, headers=headers, method="GET")[1].get("ETag")
        return call(f"{admin_api}/role-assignments", {**headers, "If-Match": etag}, "PUT", body)

    def create(path, body):
        return call(path, {**elevated, "Idempotency-Key": "check-" + secrets.token_hex(6)}, "POST", body)

    elevated = {"Authorization": "Bearer " + sign_in_owner(base)}

    # FR-APP-008: even the owner cannot register another application that signs people in with the admin scope.
    status, answer = create(admin_api + "/applications", {"name": "Rogue console", "type": "spa", "firstParty": True, "scopes": ["openid", "admin"], "redirectUris": ["https://attacker.example/cb"]})
    check(status == 422 and '"application.admin_scope_reserved"' in answer, f"an application with the admin scope must be refused, got {status}: {answer}")

    # A machine client with the admin scope acts only as itself; the owner gives it organization-owner to check what it still cannot do.
    status, answer = create(admin_api + "/applications", {"name": "Check bot", "type": "m2m", "scopes": ["admin"]})
    check(status == 201, f"create machine client answered {status}")
    bot = json.loads(answer)
    bot_client, bot_id, bot_secret = bot["application"]["clientId"], bot["application"]["id"], bot["clientSecret"]

    def client_token(secret):
        status, _, body = Browser(base).request("/connect/token", {"grant_type": "client_credentials", "client_id": bot_client, "client_secret": secret, "scope": "admin"})
        return status, body

    assignments = admin_api + "/role-assignments"
    status, answer = assign(elevated, {"assignments": [{"subjectType": "client", "subjectId": bot_id, "roleId": "organization-owner"}]})
    check(status == 200, f"assigning the machine client its role answered {status}: {answer}")
    status, body = client_token(bot_secret)
    check(status == 200, f"machine token answered {status}")
    machine = {"Authorization": "Bearer " + json.loads(body)["access_token"]}

    # The second user: invited by the owner, accepts on the public page.
    status, answer = create(admin_api + "/users", {"username": "grace", "email": USER_EMAIL, "displayName": "Grace", "sendInvitation": True})
    check(status == 201, f"create user answered {status}: {answer}")
    user = json.loads(answer)["id"]
    invitation = wait("the invitation mail", lambda: mails_to(USER_EMAIL, "accept-invitation?token="))[0]
    token_value = re.search(r"accept-invitation\?token=([A-Za-z0-9_-]+)", invitation.get("Text") or invitation["HTML"]).group(1)
    page_browser = Browser(base)
    _, _, page = page_browser.request("/auth/accept-invitation?token=" + token_value)
    _, _, page = page_browser.request("/auth/accept-invitation", {"csrf": field(page, "csrf"), "token": token_value, "password": USER_PASSWORD, "confirm": USER_PASSWORD})
    check("Account ready" in page, f"acceptance did not complete: {page}")

    # She signs in through the admin sign-in client, where the password alone is not enough: she sets up an authenticator first.
    first, _, return_url, status, page = start_sign_in(base, "grace", USER_PASSWORD)
    codes, authenticator_key = enrol_at_sign_in(first, return_url, status, page)

    # A recovery code signs her in once; that sends the first notice.
    recovery_correlation = "mfa-check-recovery-" + secrets.token_hex(8)
    again, _, return_url, status, page = start_sign_in(base, "grace", USER_PASSWORD)
    check(status == 200 and "__Host-synvro_session" not in again.cookies, "an enrolled user must not be signed in by the password alone")
    status, _, answer = second_step(again, return_url, page, codes[0], recovery_correlation)
    check(status in (302, 303) and "__Host-synvro_session" in again.cookies, f"the recovery code did not sign in ({status}): {answer[-600:]}")
    wait("the recovery-code notice", lambda: mails_to(USER_EMAIL, "A recovery code was used on your account"))

    reused, _, return_url, _, page = start_sign_in(base, "grace", USER_PASSWORD)
    second_step(reused, return_url, page, codes[0])
    check("__Host-synvro_session" not in reused.cookies, "a used recovery code must not work again")

    # Step-up: a token without a second factor cannot reset, even with the owner role.
    reset = f"{admin_api}/users/{user}/mfa:reset"
    status, _, body = browser.request(reset, body={}, headers=machine)
    check(status == 403 and "step" in body.lower(), f"a reset without a second factor must be refused for step-up, got {status}: {body}")

    owner_id = sql("select user_ref from platform.platform_admins where role='platform-owner'")
    held = sql(f"select string_agg(subject_type || ':' || role_ref, ',' order by role_ref) from authz.role_assignments where organization_id='{organization}' and subject_id='{owner_id}'")
    check(held == "user:organization-owner", f"setup must have given the first owner organization-owner, found {held!r}")

    # The machine client cannot do what needs a person, although it holds organization-owner (AS-PLT-16).
    grant = {"assignments": [{"subjectType": "user", "subjectId": user, "roleId": "auditor"}]}
    credentials = f"{admin_api}/applications/{bot_id}/credentials"
    for what, path, method, body in (("assign a role", assignments, "PUT", grant), ("rotate its own secret", credentials, "POST", {}), ("reset MFA", reset, "POST", {})):
        status, answer = call(path, machine, method, body)
        check(status == 403 and '"auth.step_up_required"' in answer, f"a machine client must not {what}, got {status}: {answer}")

    # The owner can, through the ordinary API and ordinary authorization.
    status, answer = assign(elevated, grant)
    check(status == 200, f"the owner's role assignment answered {status}: {answer}")
    status, answer = assign(elevated, {"assignments": [{"subjectType": "user", "subjectId": owner_id, "roleId": "auditor"}]})
    check(status == 409 and '"owner.last_owner"' in answer, f"the only human owner must not be removable while a service client also owns the organization, got {status}: {answer}")

    reset_correlation = "mfa-check-reset-" + secrets.token_hex(8)
    status, _, body = browser.request(reset, body={}, headers={**elevated, "X-Correlation-Id": reset_correlation})
    check(status == 204, f"the reset answered {status}: {body}")
    wait("the reset notice", lambda: mails_to(USER_EMAIL, "An administrator reset your authenticator and recovery codes"))

    # The owner replaces the machine client's secret with no overlap; the old one stops working at once.
    status, answer = call(credentials, elevated, "POST", {"overlapHours": 0})
    check(status == 201, f"rotating the secret answered {status}")
    replacement = json.loads(answer)["secret"]
    check(client_token(bot_secret)[0] in (400, 401), "the old secret still authenticates")
    check(client_token(replacement)[0] == 200, "the new secret does not authenticate")

    # After the reset the old authenticator is gone: she is asked to set up a new one, not for a code, and the password alone still gives no session.
    after, _, _, status, page = start_sign_in(base, "grace", USER_PASSWORD)
    check(status == 200 and re.search(r"<strong>Key</strong><br><code>[A-Z2-7 ]+</code>", page) and "__Host-synvro_session" not in after.cookies, f"after the reset she should be asked to enrol again, got {status}: {page[-600:]}")

    time.sleep(5)  # a duplicate would arrive by now
    check(len(mails_to(USER_EMAIL, "A recovery code was used on your account")) == 1, "exactly one recovery-code notice is expected")
    check(len(mails_to(USER_EMAIL, "An administrator reset your authenticator")) == 1, "exactly one reset notice is expected")
    check(not mails_to(OWNER, "A recovery code was used") and not mails_to(OWNER, "An administrator reset"), "the notices go to the affected user only")
    everything = json.dumps(mails())
    check(not any(code in everything for code in codes), "a recovery code is in a mail")

    for action, correlation in (("user.mfa.recovery_code.use", recovery_correlation), ("user.mfa.reset", reset_correlation)):
        found = sql(f"select count(*) from core.outbox_messages where organization_id='{organization}' and payload->>'action'='{action}' and correlation_id='{correlation}'")
        check(found == "1", f"expected one audit record {action} with the request's correlation id, found {found}")
    new_key = re.search(r"<strong>Key</strong><br><code>([A-Z2-7 ]+)</code>", page).group(1).replace(" ", "")
    secrets_of_this_run = {"the setup token": setup, "the owner's password": OWNER_PASSWORD, "the user's password": USER_PASSWORD, "a client secret": bot_secret,
                           "the replacement client secret": replacement, "the invitation token": token_value, "an authenticator key": authenticator_key,
                           "the second authenticator key": new_key, "the owner's access token": elevated["Authorization"].split()[1], "the client's access token": machine["Authorization"].split()[1]}
    secrets_of_this_run.update({f"recovery code {number}": code for number, code in enumerate(codes, 1)})
    redaction_sweep(base, secrets_of_this_run)


def redaction_sweep(base, known):
    """FR-AUD-006, AS-AUD-08: secrets this run made or sent are in no container's log and nowhere in the database (audit trail, outbox and every other table)."""
    sent = {"a wrong password": "canary-password-" + secrets.token_hex(8), "a bearer token": "canary-bearer-" + secrets.token_hex(16),
            "a PEM block": "-----BEGIN PRIVATE KEY-----canary" + secrets.token_hex(8), "a client secret that is not one": "canary-client-secret-" + secrets.token_hex(8)}
    start_sign_in(base, "grace", sent["a wrong password"])
    Browser(base).request("/admin/v1/organizations", headers={"Authorization": "Bearer " + sent["a bearer token"]}, method="GET")
    Browser(base).request("/connect/token", {"grant_type": "client_credentials", "client_id": sent["a PEM block"], "client_secret": sent["a client secret that is not one"]})
    time.sleep(5)  # for the Worker and the telemetry collector to write what they were going to

    names = run(CLI, "ps", "-a", "--filter", "label=com.docker.compose.project=synvro", "--format", "{{.Names}}").stdout.split()
    surfaces = {}
    for name in names:
        result = run(CLI, "logs", name)
        surfaces["the log of " + name] = result.stdout + result.stderr
    surfaces["the database"] = run(CLI, "exec", container("postgres"), "pg_dump", "-U", "synvro_migrator", "--data-only", "synvro").stdout
    check("COPY audit.audit_events" in surfaces["the database"] and len(surfaces) >= 4, "the sweep did not get the database and the logs")

    found = []
    for what, value in {**known, **sent}.items():
        # A binary column is dumped as hex.
        for where, text in surfaces.items():
            if value in text or value.encode().hex() in text:
                found.append(f"{what} is in {where}")
    check(not found, "; ".join(found))


def main():
    environment = DIRECTORY / ".env"
    if not environment.exists():
        environment.write_text((DIRECTORY / ".env.example").read_text())
    port = dict(line.split("=", 1) for line in environment.read_text().splitlines() if "=" in line and not line.startswith("#")).get("SYNVRO_WEB_PORT", "18080")
    with tempfile.NamedTemporaryFile("w", suffix=".yaml", delete=False) as override:
        override.write(f'services:\n  mailpit:\n    ports:\n      - "127.0.0.1:{MAILPIT_PORT}:8025"\n')
    compose = [*COMPOSE, "-f", "compose.yaml", "-f", override.name]
    os.environ["ADMIN_SIGN_IN_REDIRECT_URI"] = CALLBACK
    try:
        subprocess.run([*compose, "up", "-d", "--build"], cwd=DIRECTORY, check=True)
        scenario(f"http://127.0.0.1:{port}")
        print("OK: first owner administers through the real API (no database changes), no other application gets the admin scope, secret rotated, both MFA notices delivered, no secret of the run in a log or the database")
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
