#!/usr/bin/env python3
"""Compose check of units and groups on the real stack (module 005; FR-ORG-001 to FR-ORG-004, AS-ORG-06, AB-14).

A tenant is created; its owner accepts the invitation by mail and signs in on the tenant's Console. The owner invites a second person, who has no role and is refused the unit list.
Then, all through the admin API behind the BFF:
1. a unit under a unit, the person a member of it; a group inside a group, the person a member of the inner one;
2. the owner gives the outer group the `auditor` role: the person's next request is allowed, in the same session, and the role is named in their capabilities; they still may not
   change who is in a group;
3. a second save from the version already used is refused (412), and a custom role a group holds is not deleted (409);
4. the person is taken out of the group: their next request is refused again;
5. the owner invites them to a unit: the mail arrives, they confirm on the sign-in pages, and the link does not work a second time.
The changes of roles are in the stored audit trail.

Needs the Console stack and the same .env values as the other Compose checks. COMPOSE="podman compose" for Podman, KEEP=1 to leave the stack running. Reads PostgreSQL, writes
nothing to it. Standard library only.
"""
import importlib.util, json, os, secrets, shutil, ssl, subprocess, sys, tempfile, urllib.request
from pathlib import Path

import compose_owner
from compose_owner import OWNER, OWNER_PASSWORD, Browser, Failed, check

_here = Path(__file__).resolve().parent
_spec = importlib.util.spec_from_file_location("owner_recovery_check", _here / "compose-owner-recovery-check.py")
recovery = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(recovery)
console = recovery.console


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

    slug = "units" + secrets.token_hex(4)
    host, email = f"{slug}.auth.localhost:{port}", f"owner-{slug}@mail.example"
    status, body = platform.call("organizations", {"name": "Grouped", "slug": slug, "primaryHostname": host.split(":")[0], "ownerEmail": email}, "POST", "create-" + slug)
    check(status == 202, f"creating the tenant answered {status}: {body}")
    wait("an Active tenant", lambda: sql(f"select status from organizations.organizations where slug='{slug}'") == "Active")
    tenant = sql(f"select id from organizations.organizations where slug='{slug}'")

    def join(address):
        person = recovery.Person(base, host)
        invitation = recovery.new_mail(address, set(), "accept-invitation?token=")
        wait("the tenant's host", lambda: person.request("/health/live")[0] != 421)
        recovery.accept_invitation(person, recovery.token_in(invitation, host, "accept-invitation"))
        return person.sign_in(address, recovery.PASSWORD)

    owner = join(email)
    organization = f"organizations/{tenant}"

    def expect(person, wanted, path, body=None, method="GET", key=None, if_match=None):
        status, answer = person.call(path, body, method, key, if_match)
        check(status == wanted, f"{method} {path} answered {status}, not {wanted}: {answer[:400]}")
        return json.loads(answer) if answer else None

    address = f"bob-{slug}@mail.example"
    bob = expect(owner, 201, f"{organization}/users", {"username": address, "email": address, "displayName": "Bob", "sendInvitation": True}, "POST", "bob-" + slug)
    bob_id = bob.get("id") or bob.get("userId")
    person = join(address)
    expect(person, 403, f"{organization}/units")

    unit = expect(owner, 201, f"{organization}/units", {"name": "Manufacturing"}, "POST", "unit-" + slug)["id"]
    child = expect(owner, 201, f"{organization}/units", {"name": "HR", "parentId": unit}, "POST", "child-" + slug)["id"]
    expect(owner, 201, f"{organization}/units/{child}/members", {"userId": bob_id, "role": "member"}, "POST", "member-" + slug)
    outer = expect(owner, 201, f"{organization}/groups", {"name": "Finance"}, "POST", "outer-" + slug)["id"]
    inner = expect(owner, 201, f"{organization}/groups", {"name": "Payroll", "parentId": outer}, "POST", "inner-" + slug)["id"]
    expect(owner, 201, f"{organization}/groups/{inner}/members", {"userId": bob_id}, "POST", "join-" + slug)
    expect(person, 403, f"{organization}/units")

    roles = f"{organization}/groups/{outer}/role-assignments"
    unused = owner.etag(roles)
    expect(owner, 200, roles, {"ids": ["auditor"]}, "PUT", if_match=unused)
    listed = expect(person, 200, f"{organization}/units")
    check({u["id"] for u in listed["items"]} == {unit, child}, f"the auditor must see both units: {listed}")
    capabilities = expect(person, 200, "me/capabilities")
    check("auditor" in json.dumps(capabilities), f"the capabilities must name the role of the group: {capabilities}")
    expect(person, 403, f"{organization}/groups/{outer}/members", {"userId": bob_id}, "POST", "self-" + slug)

    expect(owner, 412, roles, {"ids": []}, "PUT", if_match=unused)
    role = expect(owner, 201, f"{organization}/roles", {"name": "Support", "permissions": ["user.read"]}, "POST", "role-" + slug)["id"]
    expect(owner, 200, roles, {"ids": ["auditor", role]}, "PUT", if_match=owner.etag(roles))
    refused = expect(owner, 409, f"{organization}/roles/{role}", method="DELETE")
    check(refused.get("code") == "role.in_use", f"the role must be in use: {refused}")

    expect(owner, 204, f"{organization}/groups/{inner}/members?userId={bob_id}", method="DELETE")
    expect(person, 403, f"{organization}/units")

    # An invitation by mail (FR-ORG-002, AS-ORG-03): the invited person, signed in, confirms; the link works once.
    seen = recovery.seen_by(address)
    expect(owner, 201, f"{organization}/units/{unit}/invitations", {"email": address}, "POST", "invite-" + slug)
    token = recovery.token_in(recovery.new_mail(address, seen, "accept-unit-invitation?token="), host, "accept-unit-invitation")
    page_path = "/auth/accept-unit-invitation?token=" + token
    status, _, page = recovery.limited(lambda: person.request(page_path))
    check(status == 200 and "Manufacturing" in page, f"the invitation page answered {status}: {page[-400:]}")
    status, _, answer = recovery.limited(lambda: person.request("/auth/accept-unit-invitation", {"csrf": compose_owner.field(page, "csrf"), "token": token}))
    check("You have joined" in answer, f"accepting answered {status}: {answer[-400:]}")
    members = expect(owner, 200, f"{organization}/units/{unit}/members")
    check(bob_id in {m["userId"] for m in members["items"]}, f"the invited person must be a member: {members}")
    status, _, page = recovery.limited(lambda: person.request(page_path))
    check("Invitation not valid" in page, f"a used link answered {status}: {page[-400:]}")

    # A unit that requires MFA (FR-ORG-005): read back, and refused for what is not enforced. That a password-only grant ends under it is in the .NET tests; here everyone has MFA.
    policy = f"{organization}/units/{unit}/policy"
    owner.sign_in_again()
    expect(owner, 200, policy, {"mfaRequired": True}, "PUT")
    check(expect(owner, 200, policy) == {"mfaRequired": True}, "the policy must be read back")
    refused = expect(owner, 422, policy, {"mfaRequired": True, "sessionMaxMinutes": 30}, "PUT")
    check(refused.get("code") == "unit.policy_not_supported", f"unexpected refusal: {refused}")
    expect(person, 200, "me/capabilities")

    stored = sql(f"select count(*) from audit.audit_events where organization_id='{tenant}' and action='group.roles.replace' and outcome='success'")
    check(stored == "2", f"both role changes must be in the trail: {stored}")


def main():
    # Through bash, found on PATH: Windows cannot start a script itself, and its own bash.exe is WSL.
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
        print("OK: units and groups on the real stack; a role given to a group reaches a member of a group inside it at their next request and leaves with them, a used version is "
              "refused, a held role is not deleted, a unit invitation is mailed and accepted once, and the changes are in the audit trail")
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
