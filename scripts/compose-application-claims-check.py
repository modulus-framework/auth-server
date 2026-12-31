#!/usr/bin/env python3
"""Compose check of what an application sees, on the real stack (FR-AZ-001, FR-OID-004, FR-AUT-002, FR-AUT-003, FR-APP-001, FR-APP-005).

A tenant is created; its owner accepts the invitation by mail and signs in on the tenant's Console. The owner registers an application permission, a custom role that holds it and a
group that holds the role, puts a second person in the group and registers a public application. Then:
1. `login_hint` fills the username of the sign-in page (AS-AUT-14);
2. the person signs in with a password: access token, ID token and userinfo carry `roles`, `permissions` and `groups` (AS-AZ-18), the claims the `hr.directory` scope maps from a user
   attribute and a fixed value, with their types (AS-APP-34), and `acr` says one factor (AS-AUT-16);
3. a request for two factors is `login_required` with `prompt=none`, and otherwise the password leads to setting up an authenticator (AS-AUT-15, AS-AUT-17);
4. the person is taken out of the group: the next refresh carries none of the three claims;
5. the application is not deleted while active, is deleted when disabled, is then gone, its client id stays taken and it can no longer be used (AS-APP-28 to 30).

Needs the Console stack and the same .env values as the other Compose checks. COMPOSE="podman compose" for Podman, KEEP=1 to leave the stack running. Standard library only.
"""
import base64, importlib.util, json, os, re, secrets, shutil, ssl, subprocess, sys, tempfile, urllib.parse, urllib.request
from pathlib import Path

import compose_owner
from compose_owner import CALLBACK, OWNER, OWNER_PASSWORD, Browser, Failed, check, field

_here = Path(__file__).resolve().parent
_spec = importlib.util.spec_from_file_location("units_check", _here / "compose-units-check.py")
units = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(units)
recovery, console = units.recovery, units.console

SCOPE = "openid offline_access roles permissions groups hr.directory"
MAPPED = {"department": "Finance", "grade": 7, "tier": "gold"}


class Application(units.PasswordOnly):
    def authorize(self, extra=""):
        # The later parameter wins over the scope the parent asks for only if the parent's is replaced, so it is replaced.
        original = urllib.parse.urlencode

        def with_scope(query, *rest, **options):
            return original({**query, "scope": SCOPE}, *rest, **options)

        urllib.parse.urlencode = with_scope
        try:
            return super().authorize(extra)
        finally:
            urllib.parse.urlencode = original


def claims(token):
    body = token.split(".")[1]
    return json.loads(base64.urlsafe_b64decode(body + "=" * (-len(body) % 4)))


def scenario(base):
    sql, wait = console.sql, console.wait
    platform_host = compose_owner.HOST
    port = platform_host.rsplit(":", 1)[1]
    probe = Browser(base)
    wait("the stack", lambda: '"status":"up"' in probe.request("/health/ready")[2], 180)
    setup = wait("the setup token", lambda: console.run(console.CLI, "exec", console.container("web"), "dotnet", "Synvro.Host.Web.dll", "setup-token").stdout.strip(), 60)
    status, _, body = probe.request("/setup/owner", body={"setupToken": setup, "email": OWNER, "displayName": "Owner", "password": OWNER_PASSWORD})
    check(status == 201, f"setup answered {status}: {body}")
    wait("an Active platform organization", lambda: sql("select status from organizations.organizations where slug='platform'") == "Active")
    platform = recovery.Person(base, platform_host).sign_in(OWNER, OWNER_PASSWORD)

    slug = "claims" + secrets.token_hex(4)
    host, email = f"{slug}.auth.localhost:{port}", f"owner-{slug}@mail.example"
    status, body = platform.call("organizations", {"name": "Claimed", "slug": slug, "primaryHostname": host.split(":")[0], "ownerEmail": email}, "POST", "create-" + slug)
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

    def expect(wanted, path, body=None, method="GET", key=None, if_match=None):
        status, answer = owner.call(path, body, method, key, if_match)
        check(status == wanted, f"{method} {path} answered {status}, not {wanted}: {answer[:400]}")
        return json.loads(answer) if answer else None

    address = f"dana-{slug}@mail.example"
    dana = expect(201, f"{organization}/users", {"username": address, "email": address, "displayName": "Dana", "sendInvitation": True, "attributes": {"department": "Finance", "grade": 7}}, "POST", "dana-" + slug)
    dana_id = dana.get("id") or dana.get("userId")
    join(address)

    owner.sign_in_again()
    expect(201, f"{organization}/permissions", {"key": "invoice.approve", "description": "Approve an invoice"}, "POST", "permission-" + slug)
    role = expect(201, f"{organization}/roles", {"name": "Approver", "permissions": ["invoice.approve"]}, "POST", "role-" + slug)["id"]
    group = expect(201, f"{organization}/groups", {"name": "Finance"}, "POST", "group-" + slug)["id"]
    expect(201, f"{organization}/groups/{group}/members", {"userId": dana_id}, "POST", "member-" + slug)
    roles = f"{organization}/groups/{group}/role-assignments"
    expect(200, roles, {"ids": [role]}, "PUT", if_match=owner.etag(roles))
    mappings = [{"claim": "department", "kind": "attribute", "attribute": "department"}, {"claim": "grade", "kind": "attribute", "attribute": "grade"},
                {"claim": "tier", "kind": "constant", "value": "gold"}]
    expect(201, f"{organization}/scopes", {"name": "hr.directory", "claims": mappings}, "POST", "scope-" + slug)
    refused = expect(422, f"{organization}/scopes", {"name": "hr.forged", "claims": [{"claim": "roles", "kind": "constant", "value": "owner"}]}, "POST", "forged-" + slug)
    check(refused.get("code") == "scope.claim_reserved", f"unexpected refusal: {refused}")
    client_id = "claims-" + slug
    registration = {"name": "Invoices", "type": "spa", "clientId": client_id, "scopes": SCOPE.split(), "redirectUris": [CALLBACK], "firstParty": True}
    application = expect(201, f"{organization}/applications", registration, "POST", "app-" + slug)["application"]["id"]

    app = Application(base, host, client_id)
    status, headers, page = app.browser.request("/connect/authorize?" + urllib.parse.urlencode(
        {"response_type": "code", "client_id": client_id, "redirect_uri": CALLBACK, "scope": SCOPE, "state": "s", "code_challenge": "a" * 43, "code_challenge_method": "S256", "login_hint": address}))
    check(status in (302, 303), f"authorize answered {status}: {page[-400:]}")
    location = urllib.parse.urlparse(headers["Location"])
    _, _, page = app.browser.request(location.path + "?" + location.query)
    shown = re.search(r'id="username"[^>]* value="([^"]*)"', page)
    check(shown and shown.group(1).replace("&#64;", "@") == address, f"the hint must fill the username: {shown and shown.group(1)}")
    print("login_hint fills the sign-in page: ok")

    status, answer, return_url = app.password(app.authorize(), address)
    check(status in (302, 303), f"the password must sign in ({status}): {answer[-400:]}")
    _, headers, _ = app.browser.request(return_url)
    code = urllib.parse.parse_qs(urllib.parse.urlparse(headers.get("Location", "")).query).get("code")
    check(code, f"no code after sign-in: {headers.get('Location')}")
    status, tokens = app.token({"grant_type": "authorization_code", "code": code[0], "code_verifier": app.verifier, "redirect_uri": CALLBACK})
    check(status == 200, f"the code exchange answered {status}: {tokens}")
    wanted = {"roles": ["Approver"], "permissions": ["invoice.approve"], "groups": ["Finance"]}
    for name in ("access_token", "id_token"):
        read = claims(tokens[name])
        check({k: read.get(k) for k in wanted} == wanted, f"{name} has {read}")
        check({k: read.get(k) for k in MAPPED} == MAPPED, f"{name} has {read}")
        check(read.get("acr") == "urn:synvro:acr:sf", f"{name} has acr {read.get('acr')}")
    compose_owner.HOST = host
    status, _, body = Browser(base).request("/connect/userinfo", headers={"Authorization": "Bearer " + tokens["access_token"]}, method="GET")
    check(status == 200 and {k: json.loads(body).get(k) for k in wanted} == wanted, f"userinfo answered {status}: {body}")
    check({k: json.loads(body).get(k) for k in MAPPED} == MAPPED, f"userinfo answered {body}")
    trail = lambda: sql(f"select data_jsonb->>'claims' from audit.audit_events where organization_id='{tenant}' and action='scope.create' and outcome='success'")
    wait("the scope in the audit trail", trail)
    check(json.loads(trail()) == ["department=attribute:department", "grade=attribute:grade", "tier=constant"], f"the trail has {trail()}")
    print("roles, permissions, groups, mapped claims and acr in the tokens and userinfo: ok")

    more = "&acr_values=" + urllib.parse.quote("urn:synvro:acr:mfa")
    silent = app.authorize(more + "&prompt=none")
    check("error=login_required" in silent, f"prompt=none answered {silent}")
    status, page, _ = app.password(app.authorize(more), address)
    check(status == 200 and re.search(r"<strong>Key</strong>", page), f"asking for two factors must set up an authenticator ({status}): {page[-400:]}")
    print("acr_values asks for the second factor: ok")

    expect(204, f"{organization}/groups/{group}/members?userId={dana_id}", method="DELETE")
    status, tokens = app.token({"grant_type": "refresh_token", "refresh_token": tokens["refresh_token"]})
    check(status == 200, f"the refresh answered {status}: {tokens}")
    read = claims(tokens["access_token"])
    check(not set(wanted) & set(read), f"a person out of the group still has {read}")
    print("the next refresh drops the claims: ok")

    owner.sign_in_again()
    one = f"{organization}/applications/{application}"
    check(expect(409, one, method="DELETE").get("code") == "application.active", "an active application must not be deleted")
    expect(200, one + ":deactivate", None, "POST")
    expect(204, one, method="DELETE")
    expect(404, one)
    check(application not in json.dumps(expect(200, f"{organization}/applications?limit=200")), "a deleted application must not be listed")
    taken = expect(409, f"{organization}/applications", registration, "POST", "again-" + slug)
    check(taken.get("code") == "application.client_id_taken", f"unexpected refusal: {taken}")
    status, tokens = app.token({"grant_type": "refresh_token", "refresh_token": tokens["refresh_token"]})
    check(status in (400, 401), f"a deleted application's refresh token answered {status}: {tokens}")
    check(sql(f"select count(*) from audit.audit_events where organization_id='{tenant}' and action='application.delete' and outcome='success'") == "1", "the deletion must be in the trail")
    check(sql(f"select status from apps.applications where id='{application}'") == "Deleted", "the row must be kept")
    print("deleting the application: ok")


def main():
    subprocess.run([shutil.which("bash") or "bash", (_here / "dev-cert.sh").as_posix()], check=True)
    directory = console.DIRECTORY
    context = ssl.create_default_context(cafile=str(directory / "certs" / "dev.crt"))
    compose_owner.OPENER = urllib.request.build_opener(compose_owner.NoRedirect, urllib.request.HTTPSHandler(context=context))
    environment = directory / ".env"
    if not environment.exists():
        environment.write_text((directory / ".env.example").read_text())
    settings = dict(line.split("=", 1) for line in environment.read_text().splitlines() if "=" in line and not line.startswith("#"))
    port = settings.get("SYNVRO_TLS_PORT", "18443")
    console.tls_port = port
    compose_owner.HOST = f"platform.auth.localhost:{port}"
    console.browser_origin = f"https://platform.auth.localhost:{port}"
    with tempfile.NamedTemporaryFile("w", suffix=".yaml", delete=False) as override:
        override.write(f'services:\n  mailpit:\n    ports:\n      - "127.0.0.1:{console.MAILPIT_PORT}:8025"\n')
    compose = [*console.COMPOSE, "-f", override.name]
    try:
        subprocess.run([*compose, "up", "-d", "--build"], cwd=directory, check=True)
        scenario(f"https://127.0.0.1:{port}")
        print("OK: what an application sees is as specified on the real stack")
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
