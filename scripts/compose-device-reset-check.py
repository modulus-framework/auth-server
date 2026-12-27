#!/usr/bin/env python3
"""Compose device lock reset checkpoint (FR-SES-015, AS-SES-29): an organization that locked everyone out is returned to monitor by the platform, on the real stack.

The first owner invites two platform administrators; a tenant is created and its owner accepts. Device lock is then enforced with nobody holding an approved device, so the owner
is stopped at the device step. One administrator asks for a reset, the other and the platform owner approve it, the tenant's owner is mailed twice and signs in again.

One thing is not real: enforcing is done with SQL, because the API refuses it from a person without an approved device of their own.

Same needs as compose-owner-recovery-check.py, whose helpers it uses. COMPOSE="podman compose" for Podman, KEEP=1 to leave the stack running. Standard library only.
"""
import importlib.util, json, os, re, secrets, shutil, ssl, subprocess, sys, tempfile, time, urllib.request
from pathlib import Path

import compose_owner
from compose_owner import OWNER, OWNER_PASSWORD, Browser, Failed, check, field, totp

_spec = importlib.util.spec_from_file_location("recovery_check", Path(__file__).resolve().parent / "compose-owner-recovery-check.py")
recovery = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(recovery)
console = recovery.console
Person, PASSWORD = recovery.Person, recovery.PASSWORD


def second_step(base, host, email, key):
    """A fresh browser through password and second step, up to the device step's page."""
    person = Person(base, host)
    person.on_host()
    page = recovery.submit_login(person, console.login_page(person.browser), email, PASSWORD)[2]
    return_url = field(page, "return_url")
    time.sleep(31 - time.time() % 30)  # an authenticator code works once
    status, headers, answer = person.request("/auth/login/mfa", {"code": totp(key), "return_url": return_url, "csrf": field(page, "csrf")})
    location = headers.get("Location") or ""
    check(status == 302 and location.startswith("/auth/device?"), f"with device lock on, the second step must lead to the device step: {status} {location} {answer[-300:]}")
    status, _, page = person.request(location)
    check(status == 200, f"the device step answered {status}: {page[-300:]}")
    return person, page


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
    owner = Person(base, platform_host).sign_in(OWNER, OWNER_PASSWORD)

    slug = "lock" + secrets.token_hex(4)
    host, tenant_email = f"{slug}.auth.localhost:{port}", f"first-{slug}@mail.example"
    status, body = owner.call("organizations", {"name": "Locked", "slug": slug, "primaryHostname": host.split(":")[0], "ownerEmail": tenant_email}, "POST", "create-" + slug)
    check(status == 202, f"creating the tenant answered {status}: {body}")
    wait("an Active tenant", lambda: sql(f"select status from organizations.organizations where slug='{slug}'") == "Active")
    tenant = sql(f"select id from organizations.organizations where slug='{slug}'")
    first = Person(base, host)
    invitation = recovery.new_mail(tenant_email, set(), "accept-invitation?token=")
    wait("the tenant's host", lambda: first.request("/health/live")[0] != 421)
    recovery.accept_invitation(first, recovery.token_in(invitation, host, "accept-invitation"))
    first.sign_in(tenant_email, PASSWORD)

    admins = []
    for number in (1, 2):
        email = f"admin{number}-{slug}@mail.example"
        status, body = owner.call("platform/admins", {"email": email, "role": "platform-admin"}, "POST", f"invite-{number}-{slug}")
        check(status == 201, f"inviting a platform administrator answered {status}: {body}")
        person = Person(base, platform_host)
        recovery.accept_invitation(person, recovery.token_in(recovery.new_mail(email, set(), "accept-invitation?token="), platform_host, "accept-invitation"))
        admins.append(person.sign_in(email, PASSWORD))
    requester, second = admins

    sql("insert into sessions.device_policies (organization_id, scope_type, mode, approval_mode, max_devices_per_user, reason, row_version, updated_at) "
        f"values ('{tenant}', 'organization', 'enforce', 'admin', 3, 'locked out', 0, now())")
    _, page = second_step(base, host, tenant_email, first.key)
    check("Continue without registering" not in page, "under enforce the device step must offer no way past it")

    for person in (owner, requester, second):
        person.sign_in_again()
    seen = recovery.seen_by(tenant_email)
    resets = f"organizations/{tenant}/device-policy-resets"
    status, body = requester.call(resets, {"reason": f"reset-reason-{slug}", "ticketReference": "T-1"}, "POST")
    check(status == 201, f"asking for a reset answered {status}: {body}")
    reset = json.loads(body)["id"]
    recovery.new_mail(tenant_email, seen, "has been asked")

    status, body = requester.call(f"{resets}/{reset}:approve", method="POST")
    check(status == 403 and "approval.same_person" in body, f"the requester's own approval answered {status}: {body}")
    status, body = second.call(resets)
    check(status == 200 and [r["id"] for r in json.loads(body)["items"]] == [reset], f"the other administrator must see the open request: {status} {body}")
    status, body = second.call(f"{resets}/{reset}:approve", method="POST")
    check(status == 200 and json.loads(body)["approvals"] == 1, f"the first approval answered {status}: {body}")
    mode = f"select mode from sessions.device_policies where organization_id='{tenant}'"
    check(sql(mode) == "enforce", "one approval must change nothing")
    seen = recovery.seen_by(tenant_email)
    status, body = owner.call(f"{resets}/{reset}:approve", method="POST")
    check(status == 200 and json.loads(body)["status"] == "Completed", f"the second approval answered {status}: {body}")
    check(sql(mode) == "monitor", f"the policy is {sql(mode)}")
    recovery.new_mail(tenant_email, seen, "no longer enforced")

    person, page = second_step(base, host, tenant_email, first.key)
    check("Continue without registering" in page, f"after the reset the device step must let the owner go on: {page[-400:]}")
    return_url = field(page, "return_url")
    status, _, answer = person.request("/auth/device", {"csrf": field(page, "csrf"), "return_url": return_url, "go": "continue"})
    check(status in (200, 302, 303) and console.SSO in person.browser.cookies, f"going on without a device answered {status}: {answer[-300:]}")
    person.on_host()
    console.finish(person.browser, return_url)
    check(console.user_of(person.browser)["authenticated"], "after the reset the owner must reach the Console")
    check(sql(f"select count(*) from core.outbox_messages where payload::text like '%reset-reason-{slug}%'") == "0", "the reason is in an event or audit record")
    platform = sql("select id from organizations.organizations where slug='platform'")
    for chain in (tenant, platform):
        found = sql(f"select string_agg(action || ':' || n, ',' order by action) from (select action, count(*) n from audit.audit_events where scope_key='{chain}' and action like 'device.policy_reset.%' and outcome='success' group by action) x")
        check(found == "device.policy_reset.approve:2,device.policy_reset.request:1", f"the trail of {'the tenant' if chain == tenant else 'the platform'} holds {found}")
    check(not sql("select string_agg(h.scope_key, ',') from audit.chain_heads h, lateral audit.verify_chain(h.scope_key) v"), "an audit chain does not hold")

    # The runbook's last resort (device-lock runbook, section C): which database role can run it. A production install's migrator owns the tables but has no BYPASSRLS
    # (deploy/production/init-database.sh), and this stack's is a superuser, so a role like the production one stands in for it.
    runbook = (Path(__file__).resolve().parent.parent / "docs" / "operations" / "runbooks" / "device-lock-rollout-and-recovery.md").read_text(encoding="utf-8")
    statement = re.search(r"`(UPDATE sessions\.device_policies SET [^`]+);`", runbook)
    check(statement, "the runbook no longer holds the statement")
    counted = f"with changed as ({statement.group(1).replace('<id>', tenant)} returning 1) select count(*) from changed"
    sql(f"update sessions.device_policies set mode = 'enforce' where organization_id = '{tenant}'")
    sql("create role table_owner nosuperuser nobypassrls; grant usage on schema sessions to table_owner; alter table sessions.device_policies owner to table_owner")
    changed = sql(f"set role table_owner; {counted}").splitlines()[-1]
    check(changed == "0" and sql(mode) == "enforce", f"an owner without BYPASSRLS changed {changed} rows: the runbook's warning is wrong")
    sql("alter table sessions.device_policies owner to synvro_migrator")
    changed = sql(counted)
    check(changed == "1" and sql(mode) == "monitor", f"the runbook's statement as a superuser changed {changed} rows")


def main():
    subprocess.run([shutil.which("bash") or "bash", (Path(__file__).resolve().parent / "dev-cert.sh").as_posix()], check=True)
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
        print("OK: an organization that locked everyone out is returned to monitor by one administrator's request and two others' approvals; its owner is told both times and gets past the device step "
              "(enforcing was done with SQL)")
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
