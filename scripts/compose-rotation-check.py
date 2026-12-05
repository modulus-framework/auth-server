#!/usr/bin/env python3
"""Compose client secret replacement checkpoint (FR-APP-009, AS-APP-19; gaps G-07, G-21): do the real web host's backends-for-frontend go on signing people in after a secret is replaced?

The stack runs with compose.console.yaml and compose.account.yaml. People sign in to the Platform Organization's Console and to a tenant's Console and Account Portal, so the web host holds each secret
in memory. Then a platform owner replaces all three through the Console's own proxy. With the default overlap the old secret keeps working and sign-in goes on working; once the overlap ends (its end is moved to the past in PostgreSQL) the next sign-in still succeeds. With overlapHours 0 (a leak) every older
secret is refused at once and the next sign-in succeeds too: the web host, refused, reads the new secret from OpenBao and repeats it (AS-APP-21), without a restart. Sessions already open stay.

Needs the same .env values as the other Compose checks. COMPOSE="podman compose" for Podman, KEEP=1 to leave the stack running. Standard library only.
"""
import importlib.util, json, os, re, secrets, shutil, ssl, subprocess, sys, tempfile, time, urllib.request
from pathlib import Path

import compose_owner
from compose_owner import OWNER, OWNER_PASSWORD, Failed, check, field, totp

# The Account Portal's check holds the helpers for a platform owner, a tenant and the stack; this check reuses them.
_spec = importlib.util.spec_from_file_location("account_check", Path(__file__).with_name("compose-account-check.py"))
ac = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(ac)
cc = ac.cc

SSO = ac.SSO
_used_steps = {}


class Patient(cc.Recorder):
    """The sign-in pages are limited per address and this check signs in often: wait as told and ask again."""

    def request(self, path, *arguments, **options):
        for _ in range(3):
            status, headers, body = super().request(path, *arguments, **options)
            if status != 429:
                break
            time.sleep(int(headers.get("Retry-After", "10")) + 1)
        return status, headers, body


def code(key):
    """An authenticator code works once: wait for a time step this key has not used."""
    while _used_steps.get(key, -1) >= int(time.time()) // 30:
        time.sleep(1)
    _used_steps[key] = int(time.time()) // 30
    return totp(key)


class Site:
    """One backend-for-frontend of one organization."""

    def __init__(self, name, host, prefix, cookie, home):
        self.name, self.host, self.prefix, self.cookie, self.home = name, host, prefix, cookie, home
        self.callback = "/account/callback" if prefix == "/account/bff" else "/bff/callback"

    def enter(self):
        compose_owner.HOST, cc.browser_origin = self.host, "https://" + self.host
        return self

    def begin(self, browser):
        """To the authorization server's answer: either the login page or, with a sign-in session, the redirect to the callback."""
        location, _ = cc.go(browser, self.prefix + "/login?returnTo=" + self.home)
        check(location.startswith(cc.browser_origin + "/connect/authorize?"), f"{self.name}: must be sent to authorize, got {location}")
        location, _ = cc.go(browser, cc.local(location))
        return location

    def complete(self, browser, location):
        check(location.startswith(cc.browser_origin + self.callback + "?"), f"{self.name}: no callback, got {location.split('?')[0]}")
        status, headers, body = browser.request(cc.local(location))
        return status, body

    def sign_in(self, base, email, password, key=None):
        """A new browser up to the callback. Returns (browser, authenticator key, callback status, callback body)."""
        self.enter()
        browser = Patient(base)
        location = self.begin(browser)
        check("auth/login" in location, f"{self.name}: authorize must ask for a sign-in, got {location.split('?')[0]}")
        _, page = cc.go(browser, cc.local(location), expect=(200,))
        return_url = field(page, "return_url")
        status, _, answer = browser.request("/auth/login", {"username": email, "password": password, "return_url": return_url, "csrf": field(page, "csrf")})
        enrol = re.search(r"<strong>Key</strong><br><code>([A-Z2-7 ]+)</code>", answer)
        if enrol:
            key = enrol.group(1).replace(" ", "")
            status, _, answer = browser.request("/auth/login/enroll", {"code": code(key), "return_url": return_url, "csrf": field(answer, "csrf")})
        elif SSO not in browser.cookies:
            check(key and status == 200, f"{self.name}: signing in answered {status}: {answer[-400:]}")
            status, _, answer = browser.request("/auth/login/mfa", {"code": code(key), "return_url": return_url, "csrf": field(answer, "csrf")})
        check(SSO in browser.cookies, f"{self.name}: signing in answered {status}: {answer[-400:]}")
        location, _ = cc.go(browser, return_url)
        status, body = self.complete(browser, location)
        return browser, key, status, body

    def signed_in(self, browser):
        self.enter()
        return json.loads(browser.request(self.prefix + "/user")[2]).get("authenticated") is True


def vault(path):
    token_line = next(line for line in (cc.DIRECTORY / ".env").read_text().splitlines() if line.startswith("OPENBAO_DEV_TOKEN="))
    stored = cc.run(ac.CLI, "exec", cc.container("openbao"), "wget", "-qO-", "--header", "X-Vault-Token: " + token_line.split("=", 1)[1], "http://127.0.0.1:8200/v1/secret/data/" + path).stdout
    return json.loads(stored)["data"]["data"]


def accepted(base, site, stored, secret):
    """
    Whether the server authenticates the client with this secret. Asked at the revocation endpoint with a made-up token, so nothing changes. Not at the token endpoint: that one refuses an
    invented code before it looks at the secret.
    """
    site.enter()
    status, _, body = Patient(base).request("/connect/revoke", {"client_id": stored["client_id"], "client_secret": secret, "token": secrets.token_urlsafe(32)})
    check(status == 200 or (status == 401 and json.loads(body).get("error") == "invalid_client"), f"{site.name}: the revocation endpoint answered {status}: {body}")
    return status == 200


def scenario(base):
    # Set up here and not with ac.sign_in_platform_owner: the later sign-ins need the authenticator key.
    platform_host, platform_origin = compose_owner.HOST, cc.browser_origin
    probe = Patient(base)
    cc.wait("the stack", lambda: '"status":"up"' in probe.request("/health/ready")[2], 180)
    setup = cc.wait("the setup token", lambda: cc.run(ac.CLI, "exec", cc.container("web"), "dotnet", "Synvro.Host.Web.dll", "setup-token").stdout.strip(), 60)
    status, _, body = probe.request("/setup/owner", body={"setupToken": setup, "email": OWNER, "displayName": "Owner", "password": OWNER_PASSWORD})
    check(status == 201, f"setup answered {status}: {body}")
    cc.wait("an Active platform organization", lambda: cc.sql("select status from organizations.organizations where slug='platform'") == "Active")
    platform_id = cc.sql("select id from organizations.organizations where slug='platform'")

    console = Site("the platform's Console", platform_host, "/bff", ac.CONSOLE, "/console/")
    owner, owner_key, status, body = console.sign_in(base, OWNER, OWNER_PASSWORD)
    check(status in (302, 303) and console.signed_in(owner), f"the platform owner's sign-in answered {status}: {body}")
    token = cc.user_of(owner)["csrfToken"]

    slug, host, email, tenant, invitation = ac.create_tenant(base, owner, token)
    portal = Site("the tenant's Account Portal", f"{host}:{cc.tls_port}", "/account/bff", ac.ACCOUNT, "/account/")
    administration = Site("the tenant's Console", f"{host}:{cc.tls_port}", "/bff", ac.CONSOLE, "/console/")
    portal.enter()
    person = Patient(base)
    _, _, page = cc.wait("the tenant's host", lambda: (lambda answer: answer if answer[0] == 200 else None)(person.request("/auth/accept-invitation?token=" + invitation)))
    status, _, answer = person.request("/auth/accept-invitation", {"csrf": field(page, "csrf"), "token": invitation, "password": ac.ACCEPTED, "confirm": ac.ACCEPTED})
    check("Account ready" in answer, f"accepting the invitation answered {status}: {answer[-400:]}")

    # Everyone signs in once, so that the web host holds all three secrets. The portal first: the Console then makes the owner enrol, and every later sign-in asks for a code.
    in_portal, _, status, body = portal.sign_in(base, email, ac.ACCEPTED)
    check(status in (302, 303) and portal.signed_in(in_portal), f"the portal sign-in answered {status}: {body}")
    in_tenant, tenant_key, status, body = administration.sign_in(base, email, ac.ACCEPTED)
    check(status in (302, 303) and administration.signed_in(in_tenant), f"the tenant Console sign-in answered {status}: {body}")

    clients = [  # site, organization, name in the request, vault path, who signs in
        (console, platform_id, "console", "platform/console-client", (OWNER, OWNER_PASSWORD, owner_key)),
        (portal, tenant, "account-portal", f"organizations/{tenant}/account-portal-client", (email, ac.ACCEPTED, tenant_key)),
        (administration, tenant, "console", f"organizations/{tenant}/console-client", (email, ac.ACCEPTED, tenant_key)),
    ]

    def replace(organization, client, body):
        console.enter()
        status, _, answer = owner.request(f"/bff/api/organizations/{organization}/system-clients/{client}:rotate-secret", body=body, method="POST",
                                          headers={"X-CSRF-Token": token, "Origin": cc.browser_origin, "Sec-Fetch-Site": "same-origin"})
        check(status == 200, f"replacing the {client} secret answered {status}: {answer}")
        return json.loads(answer), answer

    answers, history = [], {}
    # 1. A routine replacement: all three, with the default overlap.
    for site, organization, client, path, _ in clients:
        before = vault(path)
        result, raw = replace(organization, client, {})
        after = vault(path)
        answers.append(raw)
        history[path] = [before["client_secret"], after["client_secret"]]
        check(after["client_id"] == before["client_id"] and after["client_secret"] != before["client_secret"], f"{site.name}: the vault must hold a new secret for the same client")
        check(result.get("previousExpiresAt"), f"{site.name}: the answer must say until when the old secret works: {raw}")
    for site, _, _, path, (username, password, key) in clients:
        stored = vault(path)
        check(all(accepted(base, site, stored, secret) for secret in history[path]), f"{site.name}: during the overlap the old and the new secret must both work")
        check(not accepted(base, site, stored, "made-up-" + secrets.token_hex(16)), f"{site.name}: a made-up secret must be refused, or this check proves nothing")
        browser, _, status, body = site.sign_in(base, username, password, key)
        check(status in (302, 303) and site.signed_in(browser), f"{site.name}: sign-in during the overlap must work at the first attempt, got {status}: {body}")
        print(f"{site.name}: replaced with an overlap; sign-in works")

    # 2. The overlap ends. The web host still holds the secret from the start.
    cc.sql("update apps.application_credentials set expires_at = now() - interval '1 minute' where state = 'Expiring'")
    for site, _, _, path, (username, password, key) in clients:
        stored = vault(path)
        original, newer = history[path]
        check(accepted(base, site, stored, newer) and not accepted(base, site, stored, original), f"{site.name}: after the overlap only the new secret may work")
        browser, _, status, body = site.sign_in(base, username, password, key)
        check(status in (302, 303) and site.signed_in(browser), f"{site.name}: the first sign-in after the overlap must work, got {status}: {body}")
        print(f"{site.name}: the overlap ended; sign-in works at the first attempt")

    # 3. A leak: stop every older secret at once. A new sign-in for the platform owner, so that the step-up is fresh.
    owner, _, status, body = console.sign_in(base, OWNER, OWNER_PASSWORD, owner_key)
    check(status in (302, 303) and console.signed_in(owner), f"the platform owner's sign-in answered {status}: {body}")
    token = cc.user_of(owner)["csrfToken"]
    for site, organization, client, path, _ in clients:
        result, raw = replace(organization, client, {"overlapHours": 0})
        answers.append(raw)
        history[path].append(vault(path)["client_secret"])
        check(not result.get("previousExpiresAt"), f"{site.name}: nothing older may keep working: {raw}")
    for site, _, _, path, (username, password, key) in clients:
        stored = vault(path)
        original, intermediate, newest = history[path]
        check(accepted(base, site, stored, newest), f"{site.name}: the newest secret must work")
        check(not accepted(base, site, stored, original) and not accepted(base, site, stored, intermediate), f"{site.name}: every older secret must be refused at once")
        browser, _, status, body = site.sign_in(base, username, password, key)
        check(status in (302, 303) and site.signed_in(browser), f"{site.name}: the first sign-in after a hard cut must work, without a restart, got {status}: {body}")
        print(f"{site.name}: old secrets stopped at once; sign-in works at the first attempt")

    check(console.signed_in(owner) and administration.signed_in(in_tenant) and portal.signed_in(in_portal), "sessions already open must stay")

    # 4. Recorded, and shown to nobody.
    records = "select count(*) from audit.audit_events where action = 'application.system_client.secret.rotate' and outcome = 'success' and organization_id = "
    cc.wait("the audit records", lambda: cc.sql(records + f"'{platform_id}'") == "2" and cc.sql(records + f"'{tenant}'") == "4")
    values = [value for entries in history.values() for value in entries]
    logs = ""
    for name in ("web", "worker"):
        result = cc.run(ac.CLI, "logs", cc.container(name))
        logs += result.stdout + result.stderr
    check(not any(value in logs for value in values), "a client secret is in a log")
    check(not any(value in raw for value in values for raw in answers), "a client secret is in an answer")
    for value in values:
        check(cc.sql(f"select count(*) from core.outbox_messages where position('{value}' in payload::text) > 0") == "0", "a client secret is in an event")
    compose_owner.HOST, cc.browser_origin = platform_host, platform_origin


def main():
    subprocess.run([shutil.which("bash") or "bash", (Path(__file__).resolve().parent / "dev-cert.sh").as_posix()], check=True)
    context = ssl.create_default_context(cafile=str(cc.DIRECTORY / "certs" / "dev.crt"))
    compose_owner.OPENER = urllib.request.build_opener(compose_owner.NoRedirect, urllib.request.HTTPSHandler(context=context))
    environment = cc.DIRECTORY / ".env"
    if not environment.exists():
        environment.write_text((cc.DIRECTORY / ".env.example").read_text())
    settings = dict(line.split("=", 1) for line in environment.read_text().splitlines() if "=" in line and not line.startswith("#"))
    port = settings.get("SYNVRO_TLS_PORT", "18443")
    cc.tls_port = port
    compose_owner.HOST = f"platform.auth.localhost:{port}"
    cc.browser_origin = f"https://platform.auth.localhost:{port}"
    with tempfile.NamedTemporaryFile("w", suffix=".yaml", delete=False) as override:
        override.write(f'services:\n  mailpit:\n    ports:\n      - "127.0.0.1:{cc.MAILPIT_PORT}:8025"\n')
    compose = [*ac.COMPOSE, "-f", override.name]
    try:
        subprocess.run([*compose, "up", "-d", "--build"], cwd=cc.DIRECTORY, check=True)
        scenario(f"https://127.0.0.1:{port}")
        print("OK: the Console and Account Portal client secrets are replaced through the real stack; sign-in succeeds at the first attempt during the overlap, after it and when older secrets are stopped at once; open sessions stay; no secret is in a log, event or answer")
        return 0
    except Failed as failure:
        print("FAIL:", failure)
        return 1
    finally:
        if os.environ.get("KEEP") != "1":
            subprocess.run([*compose, "down", "-v"], cwd=cc.DIRECTORY, capture_output=True)
        os.unlink(override.name)


if __name__ == "__main__":
    sys.exit(main())
