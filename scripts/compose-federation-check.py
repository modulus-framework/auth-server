#!/usr/bin/env python3
"""Compose check of sign-in with an external provider (module 014) against a real Keycloak over TLS, with the web host's outbound guard on.

A tenant is created; its owner registers Keycloak (discovery over TLS, the client secret kept in the stack's OpenBao) and a claim mapper. Then, through the real sign-in pages
and Keycloak's own login page, for an application of the tenant:
1. a provider on a private address is refused at registration (FR-FED-005);
2. a new person gets an account (policy `create`), with the mapped attribute, and the same account the next time (AS-FED-05 without default roles);
3. a person who has an account here with the same address is not signed in until they prove it with their password; after that the provider signs them in (AS-FED-04, BR-023);
4. a person with an authenticator is asked for it after the provider too (spec 014, decision 5);
5. an unverified address makes no account; a replayed return and a return in another browser are refused (AB-07);
6. an administrator sees linked accounts, cannot remove the only way in and can remove another (AS-FED-06);
7. after the provider rotates its signing key the next sign-in works (AS-FED-03);
8. with the provider stopped its button says so and the password form stays (AS-FED-09).
The audit chains hold, and neither the client secret nor an authorization code of the provider is in the web log or the provider table.

Needs the Console stack and the same .env values as the other Compose checks, and openssl. COMPOSE="podman compose" for Podman, KEEP=1 to leave the stack running.
Standard library only.
"""
import base64, hashlib, html, importlib.util, json, os, re, secrets, shutil, ssl, subprocess, sys, tempfile, time, urllib.parse, urllib.request
from pathlib import Path

import compose_owner
from compose_owner import CALLBACK, OWNER, OWNER_PASSWORD, Browser, Failed, check, field, totp

_here = Path(__file__).resolve().parent
_spec = importlib.util.spec_from_file_location("owner_recovery_check", _here / "compose-owner-recovery-check.py")
recovery = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(recovery)
console = recovery.console

KEYCLOAK_PORT = os.environ.get("KEYCLOAK_PORT", "18444")
IDP_HOST = "idp.example.test:8443"
ISSUER = f"https://{IDP_HOST}/realms/synvro-check"
KC_PASSWORD = secrets.token_urlsafe(18)  # the people of the throwaway realm; new on every run
SSO = console.SSO


class Keycloak:
    """The provider, reached on the published loopback port under its own name."""

    def __init__(self, admin_password):
        self.base = f"https://127.0.0.1:{KEYCLOAK_PORT}"
        self.admin_password = admin_password
        self.codes = []

    def call(self, path, body=None, form=None, method=None, token=None):
        headers = {"Host": IDP_HOST}
        if token:
            headers["Authorization"] = "Bearer " + token
        status, _, answer = Browser(self.base).request(path, form=form, body=body, headers=headers, method=method)
        return status, answer

    def admin(self):
        status, answer = self.call("/realms/master/protocol/openid-connect/token", form={"grant_type": "password", "client_id": "admin-cli", "username": "admin", "password": self.admin_password})
        check(status == 200, f"the Keycloak administrator sign-in answered {status}: {answer[:300]}")
        return json.loads(answer)["access_token"]

    def sign_in(self, authorize, username):
        """What a person does on the provider's page. Returns the address the provider sends the browser back to."""
        browser = Browser(self.base)
        parsed = urllib.parse.urlparse(authorize)
        check(parsed.netloc == IDP_HOST and parsed.scheme == "https", f"the browser must be sent to the provider, got {authorize.split('?')[0]}")
        status, _, page = browser.request(console.local(authorize), headers={"Host": IDP_HOST})
        action = re.search(r'action="([^"]*login-actions/authenticate[^"]*)"', page)
        check(status == 200 and action, f"Keycloak's login page answered {status}: {page[-500:]}")
        status, headers, page = browser.request(console.local(html.unescape(action.group(1))), {"username": username, "password": KC_PASSWORD}, headers={"Host": IDP_HOST})
        check(status == 302 and "/auth/federation/" in headers.get("Location", ""), f"Keycloak's sign-in of {username} answered {status}: {page[-500:]}")
        location = headers["Location"]
        self.codes.append(urllib.parse.parse_qs(urllib.parse.urlparse(location).query)["code"][0])
        return location


class Visit:
    """One person at an application of the tenant: a new browser, the sign-in page, and what follows."""

    def __init__(self, base, host, client, keycloak):
        self.base, self.host, self.client, self.keycloak = base, host, client, keycloak
        compose_owner.HOST = host
        self.browser = Browser(base)
        self.verifier = secrets.token_urlsafe(48)
        challenge = base64.urlsafe_b64encode(hashlib.sha256(self.verifier.encode()).digest()).decode().rstrip("=")
        query = urllib.parse.urlencode({"response_type": "code", "client_id": client, "redirect_uri": CALLBACK, "scope": "openid", "state": "s", "code_challenge": challenge,
                                        "code_challenge_method": "S256"})
        location, _ = console.go(self.browser, "/connect/authorize?" + query)
        check("auth/login" in location, f"authorize must ask for a sign-in, got {location}")
        _, self.page = console.go(self.browser, console.local(location), expect=(200,))
        self.return_url = field(self.page, "return_url")

    def request(self, *arguments, **options):
        compose_owner.HOST = self.host
        return self.browser.request(*arguments, **options)

    def press(self):
        """The provider's button on the sign-in page."""
        link = re.search(r'href="(/auth/federation/keycloak/start\?[^"]*)"', self.page)
        check(link, f"the sign-in page has no provider button: {self.page[-600:]}")
        return recovery.limited(lambda: self.request(html.unescape(link.group(1))))

    def leave(self, username):
        status, headers, answer = self.press()
        check(status == 302, f"the provider button answered {status}: {answer[-500:]}")
        query = urllib.parse.parse_qs(urllib.parse.urlparse(headers["Location"]).query)
        check(query["code_challenge_method"] == ["S256"] and query["state"] and query["nonce"], "the request to the provider must carry PKCE, state and nonce")
        returned = self.keycloak.sign_in(headers["Location"], username)
        check(urllib.parse.urlparse(returned).netloc.split(":")[0] == self.host.split(":")[0], f"the provider returned to another host: {returned.split('?')[0]}")
        return returned

    def through_provider(self, username):
        self.callback = console.local(self.leave(username))
        self.binder = dict(self.browser.cookies)
        return recovery.limited(lambda: self.request(self.callback))

    def password(self, username, page):
        form = {"username": username, "password": recovery.PASSWORD, "csrf": field(page, "csrf"), "return_url": field(page, "return_url"), "link": field(page, "link")}
        return recovery.limited(lambda: self.request("/auth/login", form))

    def code(self, key, page):
        time.sleep(31 - time.time() % 30)  # an authenticator code works once
        form = {"code": totp(key), "csrf": field(page, "csrf"), "return_url": field(page, "return_url")}
        return recovery.limited(lambda: self.request("/auth/login/mfa", form))

    def claims(self, status, headers, answer):
        """The sign-in must be complete: follow it to the application and read the ID token."""
        check(status in (302, 303) and SSO in self.browser.cookies, f"there must be a session ({status}): {answer[-600:]}")
        location, _ = console.go(self.browser, console.local(headers["Location"]))
        code = urllib.parse.parse_qs(urllib.parse.urlparse(location).query).get("code")
        check(code, f"no code after sign-in: {location}")
        compose_owner.HOST = self.host
        status, _, body = Browser(self.base).request("/connect/token", {"grant_type": "authorization_code", "client_id": self.client, "code": code[0],
                                                                        "code_verifier": self.verifier, "redirect_uri": CALLBACK})
        check(status == 200, f"the code exchange answered {status}: {body}")
        payload = json.loads(body)["id_token"].split(".")[1]
        return json.loads(base64.urlsafe_b64decode(payload + "=" * (-len(payload) % 4)))


def asks_to_link(status, answer):
    return status == 200 and 'name="link"' in answer and "To connect your Keycloak account" in answer


def scenario(base, keycloak, compose):
    sql, wait = console.sql, console.wait
    platform_host = compose_owner.HOST
    port = platform_host.rsplit(":", 1)[1]
    probe = Browser(base)
    wait("the stack", lambda: '"status":"up"' in probe.request("/health/ready")[2], 180)
    wait("Keycloak", lambda: keycloak.call("/realms/master/.well-known/openid-configuration")[0] == 200, 240)
    setup = wait("the setup token", lambda: console.run(console.CLI, "exec", console.container("web"), "dotnet", "Synvro.Host.Web.dll", "setup-token").stdout.strip(), 60)
    status, _, body = probe.request("/setup/owner", body={"setupToken": setup, "email": OWNER, "displayName": "Owner", "password": OWNER_PASSWORD})
    check(status == 201, f"setup answered {status}: {body}")
    wait("an Active platform organization", lambda: sql("select status from organizations.organizations where slug='platform'") == "Active")
    platform = recovery.Person(base, platform_host).sign_in(OWNER, OWNER_PASSWORD)

    slug = "fed" + secrets.token_hex(4)
    host, email = f"{slug}.auth.localhost:{port}", f"owner-{slug}@mail.example"
    status, body = platform.call("organizations", {"name": "Federated", "slug": slug, "primaryHostname": host.split(":")[0], "ownerEmail": email}, "POST", "create-" + slug)
    check(status == 202, f"creating the tenant answered {status}: {body}")
    wait("an Active tenant", lambda: sql(f"select status from organizations.organizations where slug='{slug}'") == "Active")
    tenant = sql(f"select id from organizations.organizations where slug='{slug}'")

    def join(address):
        person = recovery.Person(base, host)
        invitation = recovery.new_mail(address, set(), "accept-invitation?token=")
        wait("the tenant's host", lambda: person.request("/health/live")[0] != 421)
        recovery.accept_invitation(person, recovery.token_in(invitation, host, "accept-invitation"))
        return person

    owner = join(email).sign_in(email, recovery.PASSWORD)
    organization = f"organizations/{tenant}"

    def expect(person, wanted, path, body=None, method="GET", key=None, if_match=None):
        status, answer = person.call(path, body, method, key, if_match)
        check(status == wanted, f"{method} {path} answered {status}, not {wanted}: {answer[:400]}")
        return json.loads(answer) if answer else None

    bob_address = f"bob-{slug}@mail.example"
    bob = expect(owner, 201, f"{organization}/users", {"username": bob_address, "email": bob_address, "displayName": "Bob", "sendInvitation": True}, "POST", "bob-" + slug)
    bob_id = bob.get("id") or bob.get("userId")
    join(bob_address)
    application = expect(owner, 201, f"{organization}/applications", {"name": "Intranet", "type": "spa", "scopes": ["openid"], "redirectUris": [CALLBACK], "firstParty": True},
                         "POST", "app-" + slug)
    client = application["application"]["clientId"]

    # The provider: a realm with one confidential client that accepts the organization's callback and nothing else, and people with and without a verified address.
    secret = secrets.token_urlsafe(32)
    callback = "/auth/federation/keycloak/callback"
    addresses = {"alice": f"alice-{slug}@mail.example", "bob": bob_address, "carol": email, "dave": f"dave-{slug}@mail.example"}  # carol holds the owner's address
    realm = {
        "realm": "synvro-check", "enabled": True, "sslRequired": "all",
        "clients": [{"clientId": "synvro", "secret": secret, "enabled": True, "publicClient": False, "standardFlowEnabled": True, "attributes": {"pkce.code.challenge.method": "S256"},
                     "redirectUris": [f"https://{host}{callback}", f"https://{host.split(':')[0]}{callback}"]}],
        "users": [{"username": name, "enabled": True, "email": address, "emailVerified": name != "dave", "firstName": name.title(), "lastName": "Example",
                   "credentials": [{"type": "password", "value": KC_PASSWORD, "temporary": False}]} for name, address in addresses.items()],
    }
    status, answer = keycloak.call("/admin/realms", body=realm, token=keycloak.admin())
    check(status == 201, f"creating the realm answered {status}: {answer[:400]}")

    owner.sign_in_again()
    providers = f"{organization}/identity-providers"
    registration = {"alias": "keycloak", "displayName": "Keycloak", "type": "oidc", "issuer": ISSUER, "clientId": "synvro", "clientSecret": secret, "firstLoginPolicy": "create"}
    # 1. A name that resolves to the stack's own private network: the guard refuses it, with the same answer as any other failure.
    refused = expect(owner, 422, providers, {**registration, "alias": "inside", "issuer": "https://web:8443"}, "POST", "inside-" + slug)
    check(refused.get("code") == "idp.discovery_failed", f"unexpected refusal of a private address: {refused}")
    registered = expect(owner, 201, providers, registration, "POST", "idp-" + slug)
    check(registered["secretRef"] and secret not in json.dumps(registered), f"the secret must be kept by reference only: {registered}")
    check(sql(f"select count(*) from federation.identity_providers p where p::text like '%{secret}%'") == "0", "the client secret is in the database")
    expect(owner, 200, f"{providers}/keycloak/mappers", {"mappers": [{"sourceClaim": "preferred_username", "targetAttribute": "kc_login", "mode": "sync-on-login"}]}, "PUT")

    def visit():
        return Visit(base, host, client, keycloak)

    def user_of_address(address):
        return sql(f"select coalesce(string_agg(id::text, ','), '') from users.users where organization_id='{tenant}' and username='{address}'")

    # 2. A new person.
    alice = visit()
    claims = alice.claims(*alice.through_provider("alice"))
    alice_id = user_of_address(addresses["alice"])
    check(claims["sub"] == alice_id and "fed" in claims["amr"], f"the new account must be the one signed in, by the provider: {claims}")
    check(sql(f"select status || ':' || (attributes_jsonb->>'kc_login') from users.users where id='{alice_id}'") == "Active:alice", "the new account must be Active with the mapped attribute")
    # 5. The same return again, and a return carried to another browser: refused, no session.
    for browser_cookies, what in ((alice.binder, "a replayed return"), ({}, "a return in another browser")):
        replay = visit()
        replay.browser.cookies.update(browser_cookies)
        status, _, answer = recovery.limited(lambda: replay.request(alice.callback))
        check(status == 200 and SSO not in replay.browser.cookies, f"{what} must not sign anyone in ({status}): {answer[-300:]}")
    again = visit()
    check(again.claims(*again.through_provider("alice"))["sub"] == alice_id and user_of_address(addresses["alice"]) == alice_id, "the second sign-in must be the same account")

    # 3. The same address as an account that exists: no sign-in and no link until the password proves who it is.
    linking = visit()
    status, _, answer = linking.through_provider("bob")
    check(asks_to_link(status, answer) and SSO not in linking.browser.cookies, f"an address that is held must not sign in ({status}): {answer[-500:]}")
    check(expect(owner, 200, f"{organization}/users/{bob_id}/linked-accounts")["items"] == [], "nothing may be linked before the password")
    claims = linking.claims(*linking.password(bob_address, answer))
    check(claims["sub"] == bob_id and user_of_address(bob_address) == bob_id, f"the password must sign in the account that exists: {claims}")
    linked = visit()
    claims = linked.claims(*linked.through_provider("bob"))
    check(claims["sub"] == bob_id and "fed" in claims["amr"], f"after linking the provider must sign bob in: {claims}")

    # 4. The owner has an authenticator: it is asked for when linking and at every sign-in through the provider.
    owner_id = user_of_address(email)
    linking = visit()
    status, _, answer = linking.through_provider("carol")
    check(asks_to_link(status, answer), f"the owner's address is held, so a link must be asked for ({status}): {answer[-300:]}")
    status, _, page = linking.password(email, answer)
    check(status == 200 and 'action="/auth/login/mfa"' in page and SSO not in linking.browser.cookies, f"the password alone must not sign the owner in ({status})")
    check(linking.claims(*linking.code(owner.key, page))["sub"] == owner_id, "linking must end signed in as the owner")
    second = visit()
    status, _, page = second.through_provider("carol")
    check(status == 200 and 'action="/auth/login/mfa"' in page and SSO not in second.browser.cookies, f"the provider alone must not sign in a person with an authenticator ({status}): {page[-400:]}")
    claims = second.claims(*second.code(owner.key, page))
    check(claims["sub"] == owner_id and {"fed", "mfa"} <= set(claims["amr"]), f"the session must record both steps: {claims}")

    # 5. An address the provider has not verified makes no account.
    unverified = visit()
    status, _, answer = unverified.through_provider("dave")
    check(asks_to_link(status, answer) and SSO not in unverified.browser.cookies and user_of_address(addresses["dave"]) == "", f"an unverified address must make no account ({status})")

    # The person leaves and cancels at the provider: refused and recorded, no session.
    cancelled = visit()
    status, headers, answer = cancelled.press()
    check(status == 302, f"the provider button answered {status}")
    state = urllib.parse.parse_qs(urllib.parse.urlparse(headers["Location"]).query)["state"][0]
    status, _, answer = recovery.limited(lambda: cancelled.request(callback + "?" + urllib.parse.urlencode({"error": "access_denied", "state": state})))
    check(status == 200 and SSO not in cancelled.browser.cookies and 'name="password"' in answer, f"a cancelled sign-in must come back to the sign-in page ({status})")

    # 6. Linked accounts for an administrator.
    owner.sign_in_again()
    items = expect(owner, 200, f"{organization}/users/{alice_id}/linked-accounts")["items"]
    check([i["alias"] for i in items] == ["keycloak"], f"alice must have one linked account: {items}")
    expect(owner, 409, f"{organization}/users/{alice_id}/linked-accounts/{items[0]['id']}", method="DELETE")
    link = expect(owner, 200, f"{organization}/users/{bob_id}/linked-accounts")["items"][0]
    expect(owner, 204, f"{organization}/users/{bob_id}/linked-accounts/{link['id']}", method="DELETE")
    removed = visit()
    status, _, answer = removed.through_provider("bob")
    check(asks_to_link(status, answer) and SSO not in removed.browser.cookies, f"after the link is removed the provider must not sign bob in ({status})")

    # 7. The provider rotates its signing key: the keys are read once more.
    component = {"name": "rotated", "providerId": "rsa-generated", "providerType": "org.keycloak.keys.KeyProvider", "config": {"priority": ["200"], "keySize": ["2048"], "algorithm": ["RS256"]}}
    status, answer = keycloak.call("/admin/realms/synvro-check/components", body=component, token=keycloak.admin())
    check(status == 201, f"rotating the provider's key answered {status}: {answer[:300]}")
    rotated = visit()
    check(rotated.claims(*rotated.through_provider("alice"))["sub"] == alice_id, "after the key rotation the sign-in must work")

    log = console.logs_of("web")
    check(secret not in log, "the client secret is in the web log")
    check(not any(code in log for code in keycloak.codes), "an authorization code of the provider is in the web log")
    actions = sql(f"select string_agg(distinct action, ',') from audit.audit_events where organization_id='{tenant}' and (action like 'federation.%' or action like 'idp.%')")
    for action in ("idp.create", "idp.mappers", "federation.user_created", "federation.account_linked", "federation.sign_in_refused"):
        check(action in actions, f"no {action} record in the audit trail: {actions}")
    check(not sql("select string_agg(h.scope_key, ',') from audit.chain_heads h, lateral audit.verify_chain(h.scope_key) v"), "an audit chain does not hold")

    # 8. The provider is down.
    subprocess.run([*compose, "stop", "keycloak"], cwd=console.DIRECTORY, check=True, capture_output=True)
    down = visit()
    status, headers, answer = down.press()
    check(status == 200 and "Keycloak is not available right now" in answer and 'name="password"' in answer, f"a stopped provider must be said on the sign-in page, got {status} {headers.get('Location', '').split('?')[0]}")


def certificates(directory):
    """The provider's own self-signed certificate, and the bundle the web host trusts: that one and the development certificate."""
    certs = directory / "certs"
    subprocess.run([shutil.which("openssl") or "openssl", "req", "-x509", "-newkey", "ec", "-pkeyopt", "ec_paramgen_curve:prime256v1", "-nodes", "-days", "30", "-keyout", str(certs / "idp.key"),
                    "-out", str(certs / "idp.crt"), "-subj", "/CN=idp.example.test", "-addext", "subjectAltName=DNS:idp.example.test,IP:127.0.0.1", "-addext",
                    "basicConstraints=critical,CA:TRUE", "-addext", "extendedKeyUsage=serverAuth"], check=True, capture_output=True, env={**os.environ, "MSYS2_ARG_CONV_EXCL": "/CN="})
    for name in ("idp.key", "idp.crt"):
        os.chmod(certs / name, 0o644)  # the containers run as unprivileged users; development only
    (certs / "federation-bundle.crt").write_bytes((certs / "dev.crt").read_bytes() + (certs / "idp.crt").read_bytes())


def main():
    subprocess.run([shutil.which("bash") or "bash", (_here / "dev-cert.sh").as_posix()], check=True)
    directory = console.DIRECTORY
    certificates(directory)
    context = ssl.create_default_context(cafile=str(directory / "certs" / "dev.crt"))
    context.load_verify_locations(cafile=str(directory / "certs" / "idp.crt"))
    compose_owner.OPENER = urllib.request.build_opener(compose_owner.NoRedirect, urllib.request.HTTPSHandler(context=context))
    environment = directory / ".env"
    if not environment.exists():
        environment.write_text((directory / ".env.example").read_text())
    settings = dict(line.split("=", 1) for line in environment.read_text().splitlines() if "=" in line and not line.startswith("#"))
    port = settings.get("SYNVRO_TLS_PORT", "18443")
    console.tls_port = port
    compose_owner.HOST = f"platform.auth.localhost:{port}"
    console.browser_origin = f"https://platform.auth.localhost:{port}"
    os.environ["KEYCLOAK_ADMIN_PASSWORD"] = secrets.token_urlsafe(24)
    with tempfile.NamedTemporaryFile("w", suffix=".yaml", delete=False) as override:
        override.write(f'services:\n  mailpit:\n    ports:\n      - "127.0.0.1:{console.MAILPIT_PORT}:8025"\n')
    compose = [*console.COMPOSE, "-f", "compose.federation.yaml", "-f", override.name]
    try:
        subprocess.run([*compose, "up", "-d", "--build"], cwd=directory, check=True)
        scenario(f"https://127.0.0.1:{port}", Keycloak(os.environ["KEYCLOAK_ADMIN_PASSWORD"]), compose)
        print("OK: sign-in with a real Keycloak over TLS: registration with the guard on, account creation and mapping, linking only after the password, the second step after the provider, "
              "no account for an unverified address, replayed and carried returns refused, linked accounts, key rotation, a stopped provider, the audit trail and no secret in the log")
        return 0
    except Failed as failure:
        print("FAIL:", failure)
        return 1
    finally:
        if os.environ.get("KEEP") != "1":
            subprocess.run([*compose, "down", "-v"], cwd=directory, capture_output=True)
        os.unlink(override.name)


if __name__ == "__main__":
    sys.exit(main())
