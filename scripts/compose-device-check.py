#!/usr/bin/env python3
"""Compose device lock check (FR-SES-005 to FR-SES-008, FR-SES-011, FR-AUT-009): the device page in a real Chromium against the real stack.

The first owner turns device lock to `monitor`, a user and the owner register their browsers, the owner approves them and turns it to `enforce` through the API. Then the approved browser signs in, a new
one is left waiting with no session, and a suspended one is refused. This script never writes to the database.

Needs the same .env values as the other Compose checks, `npm ci` in web/ and Playwright's Chromium (CHROMIUM_PATH selects another). COMPOSE="podman compose" for Podman, KEEP=1 to leave the stack running.
"""
import importlib, json, os, re, shutil, subprocess, sys, tempfile, time, urllib.parse
from pathlib import Path

from compose_owner import CALLBACK, HOST, OWNER, OWNER_PASSWORD, Browser, Failed, check, exchange, field, totp

mfa = importlib.import_module("compose-mfa-check")
WEB = Path(__file__).resolve().parent.parent / "web"
USER_EMAIL, USER_PASSWORD = "grace@mail.example", "brand-new-password-9876"
SPA = "Device check app"


def authorize_url(base, client, verifier_of):
    import base64, hashlib, secrets
    verifier = secrets.token_urlsafe(48)
    challenge = base64.urlsafe_b64encode(hashlib.sha256(verifier.encode()).digest()).decode().rstrip("=")
    verifier_of.append(verifier)
    port = base.rsplit(":", 1)[1]
    scope = "openid admin" if client == "synvro-admin-console" else "openid"
    query = urllib.parse.urlencode({"response_type": "code", "client_id": client, "redirect_uri": CALLBACK, "scope": scope, "state": "s1", "code_challenge": challenge, "code_challenge_method": "S256"})
    return f"http://{HOST}:{port}/connect/authorize?{query}"


def browse(profile, base, client, username, password, code=None, enroll_code=None):
    verifiers = []
    arguments = ["node", "e2e/device.e2e.mjs", str(profile), authorize_url(base, client, verifiers), username, password, *([code] if code else [])]
    result = subprocess.run(arguments, cwd=WEB, text=True, capture_output=True, timeout=180, env={**os.environ, "DEVICE_ENROLL_CODE": enroll_code or ""})
    check(result.returncode == 0, f"the browser run failed: {result.stderr[-2000:]}")
    answer = json.loads(result.stdout.strip().splitlines()[-1])
    check(not answer["problems"], f"the page raised errors: {answer['problems']}")
    check(not answer["violations"], f"the device page breaks WCAG rules: {answer['violations']}")
    return answer, verifiers[0]


def token_of(base, callback, verifier, client):
    code = urllib.parse.parse_qs(urllib.parse.urlparse(callback).query)["code"][0]
    status, _, body = Browser(base).request("/connect/token", {"grant_type": "authorization_code", "client_id": client, "code": code, "code_verifier": verifier, "redirect_uri": CALLBACK})
    check(status == 200, f"token exchange answered {status}: {body}")
    return json.loads(body)["access_token"]


def pause():
    """The sign-in pages take 10 posts a minute from one address (spec 009 section 9). Each part of the scenario stays under that; together they do not."""
    time.sleep(61)


def scenario(base, profiles):
    browser = Browser(base)
    mfa.wait("the stack", lambda: '"status":"up"' in browser.request("/health/ready")[2], 180)

    def setup_token():
        try:
            return mfa.run(mfa.CLI, "exec", mfa.container("web"), "dotnet", "Synvro.Host.Web.dll", "setup-token").stdout.strip()
        except subprocess.CalledProcessError:
            return None

    status, _, body = browser.request("/setup/owner", body={"setupToken": mfa.wait("the setup token", setup_token, 60), "email": OWNER, "displayName": "Owner", "password": OWNER_PASSWORD})
    check(status == 201, f"setup answered {status}: {body}")
    mfa.wait("an Active platform organization", lambda: mfa.sql("select status from organizations.organizations where slug='platform'") == "Active")
    organization = mfa.sql("select id from organizations.organizations where slug='platform'")
    admin_api = f"/admin/v1/organizations/{organization}"

    # The owner sets up the authenticator; its key is kept for the sign-ins in the browser.
    owner, verifier, return_url, status, page = mfa.start_sign_in(base, OWNER, OWNER_PASSWORD)
    _, key = mfa.enrol_at_sign_in(owner, return_url, status, page)
    enrolled_step = int(time.time()) // 30
    token = {"Authorization": "Bearer " + exchange(owner, verifier, return_url)}

    def call(method, path, body=None, headers=None):
        status, answered, text = Browser(base).request(path, body=body, headers={**token, **(headers or {})}, method=method)
        return status, answered, text

    def create(path, body):
        status, _, text = call("POST", path, body, {"Idempotency-Key": "device-check-" + str(time.time_ns())})
        check(status == 201, f"create {path} answered {status}: {text}")
        return json.loads(text)

    def policy(mode):
        _, headers, _ = call("GET", admin_api + "/device-policy")
        status, _, text = call("PUT", admin_api + "/device-policy", {"mode": mode, "approvalMode": "admin", "maxDevicesPerUser": 3, "reason": "device check"}, {"If-Match": headers.get("ETag")})
        return status, text

    def devices(user):
        status, _, text = call("GET", f"{admin_api}/users/{user}/devices")
        check(status == 200, f"listing devices answered {status}: {text}")
        return json.loads(text)["items"]

    def decide(user, device, verb):
        status, _, text = call("POST", f"{admin_api}/users/{user}/devices/{device}:{verb}", {})
        check(status == 200, f"{verb} answered {status}: {text}")

    user = create(admin_api + "/users", {"username": "grace", "email": USER_EMAIL, "displayName": "Grace", "sendInvitation": True})["id"]
    mail = mfa.wait("the invitation mail", lambda: mfa.mails_to(USER_EMAIL, "accept-invitation?token="))[0]
    invitation = re.search(r"accept-invitation\?token=([A-Za-z0-9_-]+)", mail.get("Text") or mail["HTML"]).group(1)
    invited = Browser(base)
    _, _, page = invited.request("/auth/accept-invitation?token=" + invitation)
    _, _, page = invited.request("/auth/accept-invitation", {"csrf": field(page, "csrf"), "token": invitation, "password": USER_PASSWORD, "confirm": USER_PASSWORD})
    check("Account ready" in page, f"acceptance did not complete: {page}")
    client = create(admin_api + "/applications", {"name": SPA, "type": "spa", "firstParty": True, "scopes": ["openid"], "redirectUris": [CALLBACK]})["application"]["clientId"]

    status, text = policy("monitor")
    check(status == 200, f"monitor answered {status}: {text}")

    laptop = profiles / "grace-laptop"
    answer, _ = browse(laptop, base, client, "grace", USER_PASSWORD)
    check(answer["registered"] and answer["callback"], f"in monitor mode a new browser registers and goes on: {answer}")
    status, text = policy("enforce")
    check(status == 422 and "device.self_lockout" in text, f"an owner without an approved device must not be able to enforce, got {status}: {text}")

    def owner_code():
        while int(time.time()) // 30 <= enrolled_step:
            time.sleep(1)
        return totp(key)

    owners = profiles / "owner"
    answer, _ = browse(owners, base, "synvro-admin-console", OWNER, OWNER_PASSWORD, owner_code())
    enrolled_step = int(time.time()) // 30
    check(answer["registered"] and answer["callback"], f"the owner registers in monitor mode: {answer}")
    owner_id = mfa.sql("select user_ref from platform.platform_admins where role='platform-owner'")

    pause()
    # A second administrator approves the owner's device: an administrator cannot approve their own (FR-SES-009, decided 2026-12-26).
    second_email, second_password = "second@mail.example", "brisk-harbour-quilt-5544"
    second = create(admin_api + "/users", {"username": "second", "email": second_email, "displayName": "Second", "sendInvitation": True})["id"]
    mail2 = mfa.wait("the second invitation mail", lambda: mfa.mails_to(second_email, "accept-invitation?token="))[0]
    invitation2 = re.search(r"accept-invitation\?token=([A-Za-z0-9_-]+)", mail2.get("Text") or mail2["HTML"]).group(1)
    invited2 = Browser(base)
    _, _, page2 = invited2.request("/auth/accept-invitation?token=" + invitation2)
    _, _, page2 = invited2.request("/auth/accept-invitation", {"csrf": field(page2, "csrf"), "token": invitation2, "password": second_password, "confirm": second_password})
    check("Account ready" in page2, f"the second administrator's acceptance did not complete: {page2}")
    status, headers, text = call("GET", f"{admin_api}/role-assignments?subjectType=user&subjectId={second}")
    check(status == 200, f"reading role assignments answered {status}: {text}")
    status, _, text = call("PUT", f"{admin_api}/role-assignments?subjectType=user&subjectId={second}", {"assignments": [{"subjectType": "user", "subjectId": second, "roleId": "organization-admin", "scopeType": "organization"}]}, {"If-Match": headers.get("ETag")})
    check(status == 200, f"giving the second administrator the organization-admin role answered {status}: {text}")
    # The admin console always needs a second factor: the second administrator enrols an authenticator, then signs in with a code of the next window.
    second_session, _, second_return, second_status, second_page = mfa.start_sign_in(base, second_email, second_password)
    # Enrolment at sign-in leads on to the device step, not to a session: the browser below registers its device and signs in.
    match = re.search(r"<strong>Key</strong><br><code>([A-Z2-7 ]+)</code>", second_page)
    check(second_status == 200 and match, f"the second administrator must be asked to set up an authenticator ({second_status})")
    second_key = match.group(1).replace(" ", "")
    status, _, enrolled = second_session.request("/auth/login/enroll", {"code": totp(second_key), "return_url": second_return, "csrf": field(second_page, "csrf")})
    check(status == 200 and "<pre>" in enrolled, f"the second administrator's authenticator did not enrol ({status}): {enrolled[-400:]}")
    enrolled_second = int(time.time()) // 30
    while int(time.time()) // 30 <= enrolled_second:
        time.sleep(1)
    answer, verifier = browse(profiles / "second", base, "synvro-admin-console", "second", second_password, totp(second_key))
    check(answer["registered"] or answer["callback"], f"the second administrator's browser is recognised: {answer}")
    second_token = {"Authorization": "Bearer " + token_of(base, answer["callback"], verifier, "synvro-admin-console")} if answer["callback"] else None
    check(second_token is not None, f"the second administrator gets a token in monitor mode: {answer}")

    # Each person's new device is approved by someone else: the owner approves the others, the second administrator approves the owner.
    for person in (user, second):
        [device] = [d for d in devices(person) if d["state"] == "Pending"]
        decide(person, device["id"], "approve")
    [owner_device] = [d for d in devices(owner_id) if d["state"] == "Pending"]
    status, _, text = call("POST", f"{admin_api}/users/{owner_id}/devices/{owner_device['id']}:approve", {}, second_token)
    check(status == 200, f"the second administrator approves the owner's device, answered {status}: {text}")

    pause()
    status, text = policy("enforce")
    check(status == 200, f"enforce answered {status}: {text}")

    answer, verifier = browse(owners, base, "synvro-admin-console", OWNER, OWNER_PASSWORD, owner_code())
    check(answer["callback"] and not answer["registered"], f"the owner's approved browser signs in: {answer}")
    token["Authorization"] = "Bearer " + token_of(base, answer["callback"], verifier, "synvro-admin-console")

    answer, verifier = browse(laptop, base, client, "grace", USER_PASSWORD)
    check(answer["callback"] and not answer["registered"], f"the approved browser signs in without being asked anything: {answer}")
    token_of(base, answer["callback"], verifier, client)

    answer, _ = browse(profiles / "grace-other", base, client, "grace", USER_PASSWORD)
    check(answer["registered"] and not answer["callback"] and "waiting for approval" in answer["text"], f"a new browser under enforce is left waiting with no sign-in: {answer}")

    [approved] = [d for d in devices(user) if d["state"] == "Approved"]
    decide(user, approved["id"], "suspend")
    answer, _ = browse(laptop, base, client, "grace", USER_PASSWORD)
    check(not answer["callback"] and "device_not_authorized" in answer["text"], f"a suspended device is refused: {answer}")

    # A lost device under enforce: an administrator's code approves a new browser at once, and the code is no second time.
    code = create(admin_api + f"/users/{user}/device-enrollment-codes", {})["code"]
    answer, verifier = browse(profiles / "grace-phone", base, client, "grace", USER_PASSWORD, enroll_code=code)
    check(answer["registered"] and answer["callback"], f"the administrator's code approves a new browser under enforce: {answer}")
    token_of(base, answer["callback"], verifier, client)
    # The browser left waiting above would count toward the limit of three, which is checked before the code; it is rejected so that the code is what is tested.
    for waiting in [d for d in devices(user) if d["state"] == "Pending"]:
        decide(user, waiting["id"], "reject")
    answer, _ = browse(profiles / "grace-tablet", base, client, "grace", USER_PASSWORD, enroll_code=code)
    check(not answer["callback"] and "wrong, already used or expired" in answer["text"], f"a used code approves nothing: {answer}")

    status, text = policy("off")
    check(status == 200, f"off answered {status}: {text}")
    denied = int(mfa.sql(f"select count(*) from core.outbox_messages where organization_id='{organization}' and payload->>'action'='device.access_denied'"))
    check(denied >= 2, f"the refusals must be in the audit trail, found {denied}")


def main():
    environment = mfa.DIRECTORY / ".env"
    if not environment.exists():
        environment.write_text((mfa.DIRECTORY / ".env.example").read_text())
    port = dict(line.split("=", 1) for line in environment.read_text().splitlines() if "=" in line and not line.startswith("#")).get("SYNVRO_WEB_PORT", "18080")
    with tempfile.NamedTemporaryFile("w", suffix=".yaml", delete=False) as override:
        override.write(f'services:\n  mailpit:\n    ports:\n      - "127.0.0.1:{mfa.MAILPIT_PORT}:8025"\n')
    compose = [*mfa.COMPOSE, "-f", "compose.yaml", "-f", override.name]
    profiles = Path(tempfile.mkdtemp(prefix="synvro-device-"))
    os.environ["ADMIN_SIGN_IN_REDIRECT_URI"] = CALLBACK
    try:
        subprocess.run([*compose, "up", "-d", "--build"], cwd=mfa.DIRECTORY, check=True)
        scenario(f"http://127.0.0.1:{port}", profiles)
        print("OK: browsers register and are approved, enforce needs the owner's own device, an approved browser signs in, a new one waits, a suspended one is refused, and an administrator's enrollment code approves a new browser once")
        return 0
    except Failed as failure:
        print("FAIL:", failure)
        return 1
    finally:
        shutil.rmtree(profiles, ignore_errors=True)
        if os.environ.get("KEEP") != "1":
            subprocess.run([*compose, "down", "-v"], cwd=mfa.DIRECTORY, capture_output=True)
        os.unlink(override.name)


if __name__ == "__main__":
    sys.exit(main())
