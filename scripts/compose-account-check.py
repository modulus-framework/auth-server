#!/usr/bin/env python3
"""Compose Account Portal checkpoint (FR-ACC-001, FR-ACC-002, FR-USR-003; AS-ACC-02, AS-USR-46; spec 018 T-ACC5): the portal's backend-for-frontend against the real authorization server and account API.

The stack runs with compose.console.yaml and compose.account.yaml (HTTPS, a development certificate from scripts/dev-cert.sh). The platform owner creates a tenant; the tenant's owner accepts the invitation
and then, on the tenant's own host, uses the portal: the page is served under a strict policy, the sign-in goes through /account/bff/login with the tenant's own portal client (its secret read from
OpenBao by the web host), the person changes the password through /account/bff/api/password:change, and signs out. Checked along the way: the Platform Organization has no portal; the portal's cookie
and the Console's never open each other's sessions; a change needs the antiforgery token and a request from the portal itself; the password really changed and the session behind the change stays while
another one ends; the sign-in history and a third-party application is approved on the consent screen, listed and revoked as the person; no token or secret reaches the browser, the logs or the database in clear.

Needs the same .env values as the other Compose checks. COMPOSE="podman compose" for Podman, KEEP=1 to leave the stack running. Standard library only.
"""
import base64, hashlib, importlib.util, json, os, re, secrets, shlex, shutil, ssl, subprocess, sys, tempfile, urllib.parse, urllib.request, uuid
from pathlib import Path

import compose_owner
from compose_owner import OWNER, OWNER_PASSWORD, Browser, Failed, check, field, totp

# The Console's check holds the helpers for a platform owner and a tenant; this check reuses them.
_spec = importlib.util.spec_from_file_location("console_check", Path(__file__).with_name("compose-console-check.py"))
cc = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(cc)

DIRECTORY = cc.DIRECTORY
COMPOSE = [*shlex.split(os.environ.get("COMPOSE", "docker compose")), "-f", "compose.yaml", "-f", "compose.console.yaml", "-f", "compose.account.yaml"]
CLI = COMPOSE[0]
ACCOUNT, CONSOLE = "__Host-synvro_account", "__Host-synvro_console"
SSO = "__Host-synvro_session"
ACCEPTED, CHANGED, WRONG = "chosen-with-the-invitation-17", "changed-through-the-portal-28-violet", "not-the-current-password-99"
JWT = re.compile(r"eyJ[A-Za-z0-9_-]{20,}\.")


def portal_secret(tenant):
    """Read with the development root token, which no host holds."""
    token_line = next(line for line in (DIRECTORY / ".env").read_text().splitlines() if line.startswith("OPENBAO_DEV_TOKEN="))
    stored = cc.run(CLI, "exec", cc.container("openbao"), "wget", "-qO-", "--header", "X-Vault-Token: " + token_line.split("=", 1)[1], f"http://127.0.0.1:8200/v1/secret/data/organizations/{tenant}/account-portal-client").stdout
    return json.loads(stored)["data"]["data"]


def sign_in_platform_owner(base):
    """The first owner, through the Console's BFF (an authenticator is set up on the way). Returns the browser and its antiforgery token."""
    browser = cc.Recorder(base)
    cc.wait("the stack", lambda: '"status":"up"' in browser.request("/health/ready")[2], 180)
    setup = cc.wait("the setup token", lambda: cc.run(CLI, "exec", cc.container("web"), "dotnet", "Synvro.Host.Web.dll", "setup-token").stdout.strip(), 60)
    status, _, body = browser.request("/setup/owner", body={"setupToken": setup, "email": OWNER, "displayName": "Owner", "password": OWNER_PASSWORD})
    check(status == 201, f"setup answered {status}: {body}")
    cc.wait("an Active platform organization", lambda: cc.sql("select status from organizations.organizations where slug='platform'") == "Active")
    page = cc.login_page(browser)
    return_url = field(page, "return_url")
    status, _, page = browser.request("/auth/login", {"username": OWNER, "password": OWNER_PASSWORD, "return_url": return_url, "csrf": field(page, "csrf")})
    key = re.search(r"<strong>Key</strong><br><code>([A-Z2-7 ]+)</code>", page)
    check(status == 200 and key, f"the owner must be made to enrol ({status}): {page[-500:]}")
    status, _, answer = browser.request("/auth/login/enroll", {"code": totp(key.group(1).replace(" ", "")), "return_url": return_url, "csrf": field(page, "csrf")})
    check(status == 200 and SSO in browser.cookies, f"enrolment answered {status}: {answer[-500:]}")
    cc.finish(browser, return_url)
    return browser, cc.user_of(browser)["csrfToken"]


def create_tenant(base, platform, token):
    slug = "acc" + secrets.token_hex(4)
    host, email = f"{slug}.auth.localhost", f"owner-{slug}@mail.example"
    origin = cc.browser_origin
    status, _, body = platform.request("/bff/api/organizations", body={"name": "Tenant Portal", "slug": slug, "primaryHostname": host, "ownerEmail": email}, method="POST",
                                       headers={"X-CSRF-Token": token, "Origin": origin, "Idempotency-Key": "acc-" + slug})
    check(status == 202, f"creating the tenant answered {status}: {body}")
    cc.wait("an Active tenant", lambda: cc.sql(f"select status from organizations.organizations where slug='{slug}'") == "Active")
    tenant = cc.sql(f"select id from organizations.organizations where slug='{slug}'")
    # The portal client is registered with the address the portal's backend uses, port included.
    check(cc.sql(f"select string_agg(uri, ',') from apps.redirect_uris r join apps.applications a on a.id = r.application_id where a.organization_id='{tenant}' and a.system_purpose='account-portal'")
          == f"https://{host}:{cc.tls_port}/account/callback", "the portal client must return to the portal backend's own address")
    mail = cc.wait("the owner invitation", lambda: cc.mails_to(email))[0]
    link = re.search(rf"https://{re.escape(host)}(?::\d+)?/auth/accept-invitation\?token=([A-Za-z0-9_-]+)", (mail.get("Text") or "") + (mail.get("HTML") or ""))
    check(link, "no invitation link on the tenant's host")
    return slug, host, email, tenant, link.group(1)


def go(browser, path, expect=(302, 303), headers=None):
    return cc.go(browser, path, expect, headers)


def sign_in_portal(browser, email, password, return_to="/account/", origin=None):
    """Through /account/bff/login, the authorization server and the callback. Returns where the browser lands."""
    location, _ = go(browser, "/account/bff/login?returnTo=" + return_to)
    check(location.startswith(origin + "/connect/authorize?"), f"the portal must send the browser to authorize, got {location}")
    location, _ = go(browser, cc.local(location))
    check("auth/login" in location, f"authorize must ask for a sign-in, got {location}")
    _, page = go(browser, cc.local(location), expect=(200,))
    return_url = field(page, "return_url")
    status, _, answer = browser.request("/auth/login", {"username": email, "password": password, "return_url": return_url, "csrf": field(page, "csrf")})
    check(status in (302, 303) and SSO in browser.cookies, f"signing in answered {status}: {answer[-500:]}")
    location, _ = go(browser, return_url)
    check(location.startswith(origin + "/account/callback?"), f"authorize must return to the portal's callback, got {location.split('?')[0]}")
    location, _ = go(browser, cc.local(location))
    check(ACCOUNT in browser.cookies, "the callback must create the portal's session")
    return location


def portal_user(browser):
    status, headers, body = browser.request("/account/bff/user")
    check(status == 200 and headers.get("Cache-Control") == "no-store", f"/account/bff/user answered {status}: {body}")
    return json.loads(body)


def scenario(base):
    platform, platform_token = sign_in_platform_owner(base)
    slug, host, email, tenant, invitation = create_tenant(base, platform, platform_token)
    origin = f"https://{host}:{cc.tls_port}"
    secret = portal_secret(tenant)

    # The Platform Organization has no portal (spec 018 section 7: it has a Console, no people's account pages).
    check(platform.request("/account/")[0] == 404 and platform.request("/account/bff/login")[0] == 404 and platform.request("/account/bff/user")[0] == 404, "the Platform Organization must have no Account Portal")

    platform_host, platform_origin = compose_owner.HOST, cc.browser_origin
    compose_owner.HOST, cc.browser_origin = f"{host}:{cc.tls_port}", origin
    try:
        person = cc.Recorder(base)
        _, _, page = cc.wait("the tenant's host", lambda: (lambda answer: answer if answer[0] == 200 else None)(person.request("/auth/accept-invitation?token=" + invitation)))
        status, _, answer = person.request("/auth/accept-invitation", {"csrf": field(page, "csrf"), "token": invitation, "password": ACCEPTED, "confirm": ACCEPTED})
        check("Account ready" in answer, f"accepting the invitation answered {status}: {answer[-400:]}")
        user = cc.sql(f"select id from users.users where organization_id = '{tenant}'")
        stored = lambda: cc.sql(f"select hash from users.password_credentials where user_id = '{user}'")

        # 1. The page: its files under the Console's policy, no session yet, nothing reachable without one.
        status, headers, page = person.request("/account/")
        check(status == 200 and '<div id="root">' in page, f"/account/ answered {status}")
        policy = headers.get("Content-Security-Policy", "")
        check("script-src 'self'" in policy and "default-src 'none'" in policy and "frame-ancestors 'none'" in policy and "unsafe" not in policy, f"unexpected policy: {policy}")
        script = re.search(r'src="(/account/assets/[^"]+\.js)"', page)
        check(script and person.request(script.group(1))[0] == 200, "the portal's script must be served")
        check(person.request("/account/mockServiceWorker.js")[0] == 404, "the development mock worker must not be shipped")
        check(portal_user(person) == {"authenticated": False}, "no session before sign-in")
        check(person.request("/account/bff/api/password:change", body={"currentPassword": ACCEPTED, "newPassword": CHANGED}, method="POST",
                             headers={"Origin": origin, "Sec-Fetch-Site": "same-origin"})[0] == 401, "a change without a session is refused")
        check(person.request("/account/v1/password:change", body={"currentPassword": ACCEPTED, "newPassword": CHANGED}, method="POST")[0] == 401, "the account API itself needs a bearer token, not a cookie")

        # 2. Sign in through the portal's backend; the return address stays inside the portal.
        landing = sign_in_portal(person, email, ACCEPTED, "/account/", origin)
        check(landing == "/account/", f"sign-in must return to the page asked for, got {landing}")
        me = portal_user(person)
        check(me["authenticated"] and me["organization"] == tenant and me["csrfToken"], f"unexpected user: {me}")
        token = me["csrfToken"]
        check(CONSOLE not in person.cookies, "the portal must not create a Console session")
        check(cc.sql(f"select string_agg(distinct profile, ',') from bff.sessions where organization_id = '{tenant}'") == "account", "the stored session must be the portal's")

        # 3. The two cookies never open each other's sessions.
        crossed = Browser(base)
        crossed.cookies[CONSOLE] = person.cookies[ACCOUNT]
        check(json.loads(crossed.request("/bff/user")[2]) == {"authenticated": False} and crossed.request("/bff/api/organizations")[0] == 401, "the portal's cookie must not open the Console")
        elsewhere_host = Browser(base)
        elsewhere_host.cookies[ACCOUNT] = person.cookies[ACCOUNT]
        compose_owner.HOST = platform_host
        check(elsewhere_host.request("/account/bff/user")[0] == 404, "the platform's host serves no portal")
        compose_owner.HOST = f"{host}:{cc.tls_port}"

        # 4. A change needs this session's antiforgery token and a request from the portal itself. Every refusal changes nothing.
        own = {"X-CSRF-Token": token, "Origin": origin, "Sec-Fetch-Site": "same-origin"}
        before = stored()
        for headers in ({"Origin": origin}, {"X-CSRF-Token": "wrong", "Origin": origin}, {"X-CSRF-Token": token, "Origin": "https://evil.example"}, {"X-CSRF-Token": token, "Sec-Fetch-Site": "cross-site"}):
            status, _, body = person.request("/account/bff/api/password:change", body={"currentPassword": ACCEPTED, "newPassword": CHANGED}, headers=headers, method="POST")
            check(status == 403 and cc.code_of(body) == "csrf.invalid", f"a change with {sorted(headers)} answered {status}: {body}")
        status, _, body = person.request("/account/bff/api/password:change", body={"currentPassword": WRONG, "newPassword": CHANGED}, headers=own, method="POST")
        check(status == 422 and cc.code_of(body) == "user.current_password_wrong" and WRONG not in body, f"a wrong current password answered {status}: {body}")
        status, _, body = person.request("/account/bff/api/password:change", body={"currentPassword": ACCEPTED, "newPassword": ACCEPTED}, headers=own, method="POST")
        check(status == 422 and cc.code_of(body) == "user.password_reused", f"the current password as the new one answered {status}: {body}")
        check(stored() == before, "a refusal must change nothing")
        # Nothing but the account API: an unknown account path is the API's 404, the bare prefix and a doubled slash reach nothing, and no admin answer comes back (the server itself folds "..").
        unknown, bare, doubled = (person.request(path)[0] for path in ("/account/bff/api/users", "/account/bff/api", "/account/bff/api//users"))
        check((unknown, bare, doubled) == (404, 404, 404), f"the portal must reach nothing but the account API (unknown path {unknown}, bare prefix {bare}, doubled slash {doubled})")
        check(person.request("/admin/v1/users")[0] == 401, "the portal's cookie must open nothing on the admin API")

        # 5. A second session of the same person; the change ends it and keeps the one behind the portal.
        second = cc.Recorder(base)
        sign_in_portal(second, email, ACCEPTED, "/account/", origin)
        check(portal_user(second)["authenticated"], "the second session must work")
        # The person's own sessions through the portal (FR-SES-003): both are listed, the one behind the cookie is marked, and the antiforgery and the current-session rules hold.
        status, _, body = person.request("/account/bff/api/sessions")
        listed = json.loads(body).get("items", []) if status == 200 else []
        check(status == 200 and len(listed) == 2 and sum(1 for i in listed if i.get("current")) == 1, f"the sessions list answered {status}: {body}")
        mine = next(i["id"] for i in listed if i.get("current"))
        status, _, body = person.request(f"/account/bff/api/sessions/{mine}", headers={"Origin": origin}, method="DELETE")
        check(status == 403 and cc.code_of(body) == "csrf.invalid", f"ending a session without the antiforgery token answered {status}: {body}")
        status, _, body = person.request(f"/account/bff/api/sessions/{mine}", headers=own, method="DELETE")
        check(status == 422 and cc.code_of(body) == "session.current", f"ending the current session answered {status}: {body}")
        # The person's own profile (FR-ACC-001): read, edit three fields with the antiforgery token, refuse the rest; the audit record names the person as the actor (the real host's middleware).
        status, _, body = person.request("/account/bff/api/profile")
        check(status == 200 and json.loads(body).get("username") == email.lower(), f"the profile answered {status}: {body}")
        status, _, body = person.request("/account/bff/api/profile", body={"displayName": "Portal Person", "timezone": "Europe/Berlin"}, headers={"Origin": origin}, method="PATCH")
        check(status == 403 and cc.code_of(body) == "csrf.invalid", f"editing the profile without the antiforgery token answered {status}: {body}")
        status, _, body = person.request("/account/bff/api/profile", body={"displayName": "Portal Person", "timezone": "Europe/Berlin"}, headers=own, method="PATCH")
        check(status == 200 and json.loads(body).get("displayName") == "Portal Person", f"editing the profile answered {status}: {body}")
        status, _, body = person.request("/account/bff/api/profile", body={"email": "other@example.com"}, headers=own, method="PATCH")
        check(status == 422 and cc.code_of(body) == "user.field_unsupported", f"changing the email answered {status}: {body}")
        check(cc.sql(f"select count(*) from audit.audit_events where organization_id = '{tenant}' and action = 'user.profile.update' and actor_type = 'user' and actor_id = target_id::uuid") == "1", "the profile edit must be audited with the person as the actor")
        # The person's own authenticator (FR-MFA-001): none yet; setting one up shows the key once and does not turn it on before a code is confirmed.
        status, _, body = person.request("/account/bff/api/mfa")
        check(status == 200 and json.loads(body).get("totpEnabled") is False, f"the MFA status answered {status}: {body}")
        status, _, body = person.request("/account/bff/api/mfa/totp:begin", headers=own, method="POST")
        check(status == 200 and json.loads(body).get("secretUri", "").startswith("otpauth://totp/"), f"beginning the enrolment answered {status}")
        status, _, body = person.request("/account/bff/api/mfa/totp:activate", body={"code": "000000"}, headers=own, method="POST")
        check(status == 422 and cc.code_of(body) == "mfa.code_invalid", f"a wrong code answered {status}: {body}")
        check(json.loads(person.request("/account/bff/api/mfa")[2]).get("totpEnabled") is False, "a wrong code must not turn the authenticator on")
        status, _, body = person.request("/account/bff/api/password:change", body={"currentPassword": ACCEPTED, "newPassword": CHANGED}, headers=own, method="POST")
        check(status == 204, f"the change answered {status}: {body}")
        check(stored() != before, "the stored password must have changed")
        check(cc.wait("the security email", lambda: cc.mails_to(email) and any("password was changed" in ((m.get("Text") or "") + (m.get("HTML") or "")).lower() for m in cc.mails_to(email))), "no security email")
        status, _, body = person.request("/account/bff/api/password:change", body={"currentPassword": CHANGED, "newPassword": ACCEPTED}, headers=own, method="POST")
        check(status == 422 and cc.code_of(body) == "user.password_reused", f"the session behind the change must still work, and the old password is in the history: {status} {body}")
        status, _, body = second.request("/account/bff/api/password:change", body={"currentPassword": CHANGED, "newPassword": "another-valid-password-55"}, headers={"X-CSRF-Token": portal_user(second)["csrfToken"], "Origin": origin, "Sec-Fetch-Site": "same-origin"}, method="POST")
        check(status == 401, f"the other session must have ended, got {status}: {body}")
        check(portal_user(second) == {"authenticated": False}, "a portal session whose token is refused is over")

        # 6. The old password no longer signs in; the new one does.
        old = Browser(base)
        location, _ = go(old, "/account/bff/login?returnTo=/account/")
        location, _ = go(old, cc.local(location))
        _, page = go(old, cc.local(location), expect=(200,))
        status, _, answer = old.request("/auth/login", {"username": email, "password": ACCEPTED, "return_url": field(page, "return_url"), "csrf": field(page, "csrf")})
        check(SSO not in old.cookies, f"the old password must not sign in ({status})")
        fresh = cc.Recorder(base)
        sign_in_portal(fresh, email, CHANGED, "/account/", origin)
        check(portal_user(fresh)["authenticated"], "the new password must sign in through the portal")

        # 7. The person's own sign-in history (FR-ACC-001): the sign-ins and the attempt just refused, with no address and no device.
        def history():
            status, _, body = fresh.request("/account/bff/api/login-history")
            check(status == 200, f"the sign-in history answered {status}: {body}")
            items = json.loads(body).get("items", [])
            return items if {"success", "failure"} <= {i.get("outcome") for i in items} else None
        records = cc.wait("a success and a refusal in the sign-in history", history)
        check(all(set(i) <= {"at", "outcome", "methods", "failure"} for i in records), f"the history gives more than the contract says: {records}")

        # 8. Consent (FR-CNS-001, FR-CNS-003, AS-CNS-04): a third-party application gets a code only after the screen; the person lists the consent and revoking it ends the application's refresh
        # token. The application is written here; someone else's consent is seeded and must survive.
        application, theirs, other = (str(uuid.uuid4()) for _ in range(3))
        client, redirect = "consented-" + slug, "https://app.example/cb"
        cc.sql(f"insert into apps.applications (id, organization_id, client_id, name, type, status, grant_types) values ('{application}', '{tenant}', '{client}', 'Consented App', 'spa', 'Active', array['authorization_code','refresh_token'])")
        cc.sql(f"insert into apps.redirect_uris (id, organization_id, application_id, uri) values (gen_random_uuid(), '{tenant}', '{application}', '{redirect}')")
        for scope in ("openid", "profile", "offline_access"):
            cc.sql(f"insert into apps.application_scopes (application_id, organization_id, scope_name) values ('{application}', '{tenant}', '{scope}')")
        cc.sql(f"insert into consent.user_consents (id, organization_id, user_id, application_id, granted_scopes, granted_at) values ('{theirs}', '{tenant}', '{other}', '{application}', array['openid'], now())")
        verifier = secrets.token_urlsafe(48)
        challenge = base64.urlsafe_b64encode(hashlib.sha256(verifier.encode()).digest()).decode().rstrip("=")
        authorize = "/connect/authorize?" + urllib.parse.urlencode({"client_id": client, "redirect_uri": redirect, "response_type": "code", "scope": "openid profile offline_access", "state": "s", "code_challenge": challenge, "code_challenge_method": "S256"})
        location, _ = go(fresh, authorize)
        check("/auth/consent?return_url=" in location, f"a third-party application must show the consent screen, got {location.split('?')[0]}")
        _, page = go(fresh, cc.local(location), expect=(200,))
        check("Consented App" in page, "the screen must name the application")
        status, headers, body = fresh.request("/auth/consent", [("csrf", field(page, "csrf")), ("return_url", field(page, "return_url")), ("decision", "allow"), ("scopes", "openid"), ("scopes", "offline_access")])
        check(status == 302, f"the decision answered {status}: {body[-300:]}")
        location, _ = go(fresh, cc.local(headers["Location"]))
        check(location.startswith(redirect + "?") and "code=" in location, f"after consent there must be a code, got {location.split('?')[0]}")
        code = urllib.parse.parse_qs(urllib.parse.urlsplit(location).query)["code"][0]
        # The application's own side: no cookie, and not the browser that is checked for tokens.
        third_party = Browser(base)
        status, _, body = third_party.request("/connect/token", {"grant_type": "authorization_code", "code": code, "code_verifier": verifier, "client_id": client, "redirect_uri": redirect})
        check(status == 200, f"the code exchange answered {status}: {body}")
        refresh = json.loads(body)["refresh_token"]
        mine = cc.sql(f"select id from consent.user_consents where organization_id = '{tenant}' and user_id = '{user}' and application_id = '{application}' and revoked_at is null")
        status, _, body = fresh.request("/account/bff/api/consents")
        listed = json.loads(body).get("items", []) if status == 200 else []
        check(status == 200 and [(i["id"], i["applicationName"], i["grantedScopes"]) for i in listed] == [(mine, "Consented App", ["offline_access", "openid"])], f"the consents answered {status}: {body}")
        status, _, body = fresh.request(f"/account/bff/api/consents/{application}", headers={"Origin": origin}, method="DELETE")
        check(status == 403 and cc.code_of(body) == "csrf.invalid", f"revoking without the antiforgery token answered {status}: {body}")
        revoking = {"X-CSRF-Token": portal_user(fresh)["csrfToken"], "Origin": origin, "Sec-Fetch-Site": "same-origin"}
        status, _, body = fresh.request(f"/account/bff/api/consents/{application}", headers=revoking, method="DELETE")
        check(status == 204, f"revoking the consent answered {status}: {body}")
        status, _, body = fresh.request(f"/account/bff/api/consents/{application}", headers=revoking, method="DELETE")
        check(status == 404 and cc.code_of(body) == "consent.not_found", f"revoking again answered {status}: {body}")
        check(json.loads(fresh.request("/account/bff/api/consents")[2]).get("items") == [], "the revoked consent must not be listed")
        check(cc.sql(f"select string_agg(id::text, ',') from consent.user_consents where organization_id = '{tenant}' and revoked_at is null") == theirs, "only the caller's consent may be revoked")
        status, _, body = third_party.request("/connect/token", {"grant_type": "refresh_token", "refresh_token": refresh, "client_id": client})
        check(status == 400, f"the application's refresh token must end with the consent, got {status}")
        cc.wait("the revocation's audit record", lambda: cc.sql(f"select count(*) from audit.audit_events where organization_id = '{tenant}' and action = 'consent.revoke' and actor_id = '{user}'") == "1")

        # 8b. A scope that requires consent (FR-APP-005, AS-APP-09, AS-CNS-06): a first-party application that otherwise shows no screen asks for it once, and the token carries it.
        payroll, silent, silent_client = "payroll." + slug, str(uuid.uuid4()), "first-party-" + slug
        cc.sql(f"insert into apps.scopes (id, organization_id, name, display_name, consent_required) values (gen_random_uuid(), '{tenant}', '{payroll}', 'Read your payslips', true)")
        cc.sql(f"insert into apps.applications (id, organization_id, client_id, name, type, status, grant_types, first_party, consent_mode) values ('{silent}', '{tenant}', '{silent_client}', 'First Party App', 'spa', 'Active', array['authorization_code'], true, 'implicit')")
        cc.sql(f"insert into apps.redirect_uris (id, organization_id, application_id, uri) values (gen_random_uuid(), '{tenant}', '{silent}', '{redirect}')")
        for scope in ("openid", payroll):
            cc.sql(f"insert into apps.application_scopes (application_id, organization_id, scope_name) values ('{silent}', '{tenant}', '{scope}')")
        asked = {"client_id": silent_client, "redirect_uri": redirect, "response_type": "code", "scope": "openid " + payroll, "state": "s", "code_challenge": challenge, "code_challenge_method": "S256"}
        location, _ = go(fresh, "/connect/authorize?" + urllib.parse.urlencode({**asked, "prompt": "none"}))
        check("error=consent_required" in location, f"a flagged scope must not be given silently, got {location.split('?')[0]}")
        location, _ = go(fresh, "/connect/authorize?" + urllib.parse.urlencode(asked))
        check("/auth/consent?return_url=" in location, f"a flagged scope must show the consent screen, got {location.split('?')[0]}")
        _, page = go(fresh, cc.local(location), expect=(200,))
        check("Read your payslips" in page and 'value="openid"' not in page, "the screen must ask about the flagged scope only, with its title")
        status, headers, body = fresh.request("/auth/consent", [("csrf", field(page, "csrf")), ("return_url", field(page, "return_url")), ("decision", "allow"), ("scopes", payroll)])
        check(status == 302, f"the decision answered {status}: {body[-300:]}")
        location, _ = go(fresh, cc.local(headers["Location"]))
        code = urllib.parse.parse_qs(urllib.parse.urlsplit(location).query)["code"][0]
        status, _, body = Browser(base).request("/connect/token", {"grant_type": "authorization_code", "code": code, "code_verifier": verifier, "client_id": silent_client, "redirect_uri": redirect})
        check(status == 200, f"the code exchange answered {status}: {body}")
        claims = json.loads(base64.urlsafe_b64decode(json.loads(body)["access_token"].split(".")[1] + "=="))
        check(set(claims["scope"].split()) == {"openid", payroll}, f"the token must carry the approved scope, got {claims['scope']!r}")
        granted = cc.sql(f"select array_to_string(approved_scopes, ' ') from consent.user_consents where organization_id = '{tenant}' and user_id = '{user}' and application_id = '{silent}' and revoked_at is null")
        check(granted == payroll, f"the approval must be on record, got {granted!r}")
        location, _ = go(fresh, "/connect/authorize?" + urllib.parse.urlencode({**asked, "prompt": "none"}))
        check("code=" in location, f"an approved scope is not asked again, got {location.split('?')[0]}")

        # 9. Sign out: only the portal itself can ask; the session and the sign-in session end.
        status, _, _ = person.request("/account/bff/logout", headers={"Sec-Fetch-Site": "cross-site"})
        check(status == 403 and portal_user(person)["authenticated"], "a sign-out from elsewhere must be refused")
        location, _ = go(person, "/account/bff/logout", headers={"Sec-Fetch-Site": "same-origin"})
        check(location.startswith(origin + "/connect/logout?") and "id_token_hint=" in location, "sign-out must end the sign-in session too")
        go(person, cc.local(location), expect=(200, 302, 303))
        check(portal_user(person) == {"authenticated": False} and ACCOUNT not in person.cookies, "the portal's session must be gone")
        check(cc.sql(f"select count(*) from bff.sessions where organization_id = '{tenant}' and profile = 'account'") == "1", "only the fresh session is left")

        # 10. Data export and account deletion (FR-USR-009, AS-USR-47, AS-USR-50, AS-USR-51), through the portal's backend and the Worker.
        status, _, body = fresh.request("/account/bff/api/data-export")
        check(status == 202, f"asking for an export answered {status}: {body}")
        status, headers, body = fresh.request(f"/account/bff/api/data-export/{json.loads(body)['jobId']}")
        document = json.loads(body) if status == 200 else {}
        check(status == 200 and email in json.dumps(document.get("emails")) and document.get("activity"), f"the download answered {status}: {body[:400]}")
        check(cc.sql(f"select hash from users.password_credentials where user_id = '{user}'") not in body, "the export must hold no password hash")
        deleting = {"X-CSRF-Token": portal_user(fresh)["csrfToken"], "Origin": origin, "Sec-Fetch-Site": "same-origin"}
        def ask():
            return fresh.request("/account/bff/api/deletion-request", body={"confirm": True, "currentPassword": CHANGED}, headers=deleting, method="POST")
        status, _, body = ask()
        check(status == 409 and cc.code_of(body) == "owner.last_owner", f"the only owner must not delete their account, got {status}: {body}")
        heir = str(uuid.uuid4())
        cc.sql(f"insert into users.users (id, organization_id, username, status) values ('{heir}', '{tenant}', 'heir-{slug}', 'Active')")
        cc.sql(f"insert into authz.role_assignments (id, organization_id, subject_type, subject_id, role_ref, assigned_by) values (gen_random_uuid(), '{tenant}', 'user', '{heir}', 'organization-owner', '{heir}')")
        status, _, body = ask()
        check(status == 202, f"asking for deletion answered {status}: {body}")
        check(cc.sql(f"select status from users.users where id = '{user}'") == "Active", "nothing is removed during the 14 days")
        # The 14 days are not waited for; the Worker looks at start and hourly, so it is restarted.
        cc.sql(f"update users.deletion_requests set scheduled_for = now() - interval '1 minute' where user_id = '{user}'")
        # AS-USR-54: the portal's session is alive on the day of deletion, so its application is told. The Worker notes it and the web host signs the logout token; the address does not exist.
        cc.sql(f"update apps.applications set backchannel_logout_uri = 'https://rp.invalid/logout' where organization_id = '{tenant}' and system_purpose = 'account-portal'")
        queued = f"select count(*) from protocol.backchannel_logout_deliveries where organization_id = '{tenant}' and endpoint = 'https://rp.invalid/logout'"
        check(cc.sql(queued) == "0", "no logout may be queued before the deletion")
        worker = cc.container("worker")
        cc.run(CLI, "stop", worker)
        cc.run(CLI, "start", worker)  # not "restart": Podman refuses it while the one-shot services the worker depends on have exited
        cc.wait("the account to be deleted", lambda: cc.sql(f"select status from users.users where id = '{user}'") == "Deleted", 90)
        check(cc.sql(f"select count(*) from users.user_emails where user_id = '{user}' and email = '{email}'") == "0", "the address must be gone")
        check(cc.sql(f"select count(*) from consent.user_consents where user_id = '{user}'") == "0", "the consents must be gone")
        cc.wait("the deleted person's logout notice to be signed", lambda: cc.sql(queued) == "1", 90)
        check(cc.sql(f"select count(*) from protocol.pending_logouts where organization_id = '{tenant}'") == "0", "a signed notice is no longer pending")
        cc.wait("the deletion's audit record", lambda: cc.sql(f"select count(*) from audit.audit_events where organization_id = '{tenant}' and action = 'user.delete' and target_id = '{user}'") == "1")

        # 11. Nothing secret is in clear in the browser, the logs, the events or the database.
        for name, browser in (("the person's", person), ("the second", second), ("the fresh", fresh)):
            # The sign-out redirect carries the ID token as the logout hint, as OpenID Connect says; no other token may be there.
            received = [re.sub(r"id_token_hint=[^&\s\"]+", "id_token_hint=", seen) for seen in browser.received]
            check(not any(JWT.search(seen) or secret["client_secret"] in seen or CHANGED in seen for seen in received), f"a token, the client secret or a password reached {name} browser")
        for name in ("web", "worker"):
            result = cc.run(CLI, "logs", cc.container(name))
            for value in (secret["client_secret"], ACCEPTED, CHANGED):
                check(value not in result.stdout + result.stderr, f"a secret or a password is in the {name} log")
        for value in (secret["client_secret"], CHANGED):
            check(cc.sql(f"select count(*) from core.outbox_messages where position('{value}' in payload::text) > 0") == "0", "a secret or a password is in an event")
        check(cc.sql(f"select count(*) from bff.sessions where position('{secret['client_secret']}'::bytea in payload) > 0") == "0", "a secret is in a stored session")
    finally:
        compose_owner.HOST, cc.browser_origin = platform_host, platform_origin


def main():
    subprocess.run([shutil.which("bash") or "bash", (Path(__file__).resolve().parent / "dev-cert.sh").as_posix()], check=True)
    context = ssl.create_default_context(cafile=str(DIRECTORY / "certs" / "dev.crt"))
    compose_owner.OPENER = urllib.request.build_opener(compose_owner.NoRedirect, urllib.request.HTTPSHandler(context=context))
    environment = DIRECTORY / ".env"
    if not environment.exists():
        environment.write_text((DIRECTORY / ".env.example").read_text())
    settings = dict(line.split("=", 1) for line in environment.read_text().splitlines() if "=" in line and not line.startswith("#"))
    port = settings.get("SYNVRO_TLS_PORT", "18443")
    cc.tls_port = port
    cc.worker_metrics_port = settings.get("SYNVRO_WORKER_METRICS_PORT", "19465")
    cc.web_metrics_port = settings.get("SYNVRO_METRICS_PORT", "19464")
    compose_owner.HOST = f"platform.auth.localhost:{port}"
    cc.browser_origin = f"https://platform.auth.localhost:{port}"
    with tempfile.NamedTemporaryFile("w", suffix=".yaml", delete=False) as override:
        override.write(f'services:\n  mailpit:\n    ports:\n      - "127.0.0.1:{cc.MAILPIT_PORT}:8025"\n')
    compose = [*COMPOSE, "-f", override.name]
    try:
        subprocess.run([*compose, "up", "-d", "--build"], cwd=DIRECTORY, check=True)
        scenario(f"https://127.0.0.1:{port}")
        print("OK: a tenant's owner signs in through the Account Portal's backend with the tenant's own client, changes the password through it with the antiforgery token, another session ends and the portal's stays, sees the sign-in history, approves a third-party application on the consent screen and revokes that consent, which ends its refresh token; "
              "the Platform Organization has no portal; the portal's and the Console's sessions never cross; no token or secret reaches the browser, the logs or the database in clear")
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
