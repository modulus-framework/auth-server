#!/usr/bin/env python3
"""Compose owner recovery checkpoint (FR-RLM-009, R008; FR-PLT-003, AS-PLT-22): a lost owner is replaced on the real stack, by real people through the real API and pages.

The first owner invites two platform administrators, who accept by mail and enrol an authenticator: a recovery needs three platform people. A tenant is created and its owner accepts. Then:
1. a recovery is requested and approved twice, the tenant's owner is mailed and cancels it;
2. a second one, for an address nobody has: the Worker sends the invitation after the waiting period, the new owner chooses a password, signs in on the tenant's Console and takes
   the owner role from the earlier owner;
3. a third one, for an account that is already Active: the link alone gives nothing, the account signs in through the real login, comes back to the confirmation page and confirms.

One thing is not real: the 72 hour waiting period is skipped by moving the times of the approved recovery into the past, with SQL. Nothing else writes to the database.

Needs the Console stack and the same .env values as the other Compose checks. COMPOSE="podman compose" for Podman, KEEP=1 to leave the stack running. It takes several minutes: the Worker
looks once a minute. Standard library only.
"""
import importlib.util, json, os, re, secrets, shutil, ssl, subprocess, sys, tempfile, time, urllib.parse, urllib.request
from pathlib import Path

import compose_owner
from compose_owner import OWNER, OWNER_PASSWORD, Browser, Failed, check, field, totp

# The Console check has the helpers for signing in through the BFF; its file name is no module name.
_spec = importlib.util.spec_from_file_location("console_check", Path(__file__).resolve().parent / "compose-console-check.py")
console = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(console)

PASSWORD = "violet-harbour-lantern-47"
SSO = console.SSO


class Person:
    """Someone on one organization's host, signed in to its Console."""

    def __init__(self, base, host):
        self.host, self.origin, self.browser = host, "https://" + host, console.Recorder(base)

    def on_host(self):
        compose_owner.HOST, console.browser_origin = self.host, self.origin

    def request(self, *arguments, **options):
        self.on_host()
        return self.browser.request(*arguments, **options)

    def sign_in(self, email, password):
        """First sign-in to the Console: the password alone gives no session, an authenticator is set up."""
        self.email, self.password = email, password
        self.on_host()
        page = submit_login(self, console.login_page(self.browser), email, password)
        key = re.search(r"<strong>Key</strong><br><code>([A-Z2-7 ]+)</code>", page[2])
        check(key and SSO not in self.browser.cookies, f"{email} must be made to enrol ({page[0]}): {page[2][-500:]}")
        return_url, self.key = field(page[2], "return_url"), key.group(1).replace(" ", "")
        status, _, answer = self.request("/auth/login/enroll", {"code": totp(self.key), "return_url": return_url, "csrf": field(page[2], "csrf")})
        check(status == 200 and SSO in self.browser.cookies, f"enrolment of {email} answered {status}: {answer[-500:]}")
        self.on_host()
        console.finish(self.browser, return_url)
        self.me = console.user_of(self.browser)
        check(self.me["authenticated"], f"{email} has no Console session: {self.me}")
        return self

    def sign_in_again(self):
        """A new sign-in with both steps: step-up lasts five minutes, and the Worker's waits are longer."""
        self.on_host()
        page = submit_login(self, console.login_page(self.browser, "/bff/login?returnTo=/console/&reauthenticate=true"), self.email, self.password)[2]
        return_url = field(page, "return_url")
        time.sleep(31 - time.time() % 30)  # an authenticator code works once
        status, _, answer = self.request("/auth/login/mfa", {"code": totp(self.key), "return_url": return_url, "csrf": field(page, "csrf")})
        check(status in (200, 302, 303), f"the second step of {self.email} answered {status}: {answer[-500:]}")
        self.on_host()
        console.finish(self.browser, return_url)
        self.me = console.user_of(self.browser)

    def etag(self, path):
        return self.request("/bff/api/" + path, headers={}, method="GET")[1].get("ETag")

    def call(self, path, body=None, method="GET", key=None, if_match=None):
        headers = {"X-CSRF-Token": self.me["csrfToken"], "Origin": self.origin, "Sec-Fetch-Site": "same-origin"} if method != "GET" else {}
        if if_match:
            headers["If-Match"] = if_match
        if key:
            headers["Idempotency-Key"] = key
        status, _, answer = self.request("/bff/api/" + path, body={} if body is None and method == "POST" else body, headers=headers, method=method)
        return status, answer


def limited(action):
    """The sign-in pages take 10 submissions a minute from one address per organization; this check is one address."""
    for _ in range(14):
        result = action()
        if result[0] != 429:
            return result
        time.sleep(5)
    raise Failed("the sign-in pages stayed rate limited")


def submit_login(person, page, email, password):
    form = {"username": email, "password": password, "return_url": field(page, "return_url"), "csrf": field(page, "csrf")}
    return limited(lambda: person.request("/auth/login", form))


def text_of(mail):
    return (mail.get("Text") or "") + (mail.get("HTML") or "")


def new_mail(address, seen, containing, seconds=150):
    """The first mail to the address that was not there before and contains the text."""
    def probe():
        for mail in console.mails_to(address):
            if mail["ID"] not in seen and containing in text_of(mail):
                return mail
        return None

    return console.wait(f"a mail to {address} containing {containing!r}", probe, seconds)


def seen_by(address):
    return {mail["ID"] for mail in console.mails_to(address)}


def token_in(mail, host, page):
    found = re.search(rf"https://{re.escape(host.split(':')[0])}(?::\d+)?/auth/{page}\?token=([A-Za-z0-9_-]+)", text_of(mail))
    check(found, f"no {page} link on {host} in the mail")
    return found.group(1)


def accept_invitation(person, token, password=PASSWORD):
    status, _, page = person.request("/auth/accept-invitation?token=" + token)
    check(status == 200, f"the invitation page answered {status}")
    form = {"csrf": field(page, "csrf"), "token": token, "password": password, "confirm": password}
    status, _, answer = limited(lambda: person.request("/auth/accept-invitation", form))
    check("Account ready" in answer, f"accepting the invitation answered {status}: {answer[-400:]}")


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
    platform = sql("select id from organizations.organizations where slug='platform'")

    owner = Person(base, platform_host).sign_in(OWNER, OWNER_PASSWORD)

    # 1. A tenant whose owner accepts. Its owner will be the one who is "lost".
    slug = "rec" + secrets.token_hex(4)
    host, first_email = f"{slug}.auth.localhost:{port}", f"first-{slug}@mail.example"
    status, body = owner.call("organizations", {"name": "Recovered", "slug": slug, "primaryHostname": host.split(":")[0], "ownerEmail": first_email}, "POST", "create-" + slug)
    check(status == 202, f"creating the tenant answered {status}: {body}")
    wait("an Active tenant", lambda: sql(f"select status from organizations.organizations where slug='{slug}'") == "Active")
    tenant = sql(f"select id from organizations.organizations where slug='{slug}'")
    first = Person(base, host)
    invitation = new_mail(first_email, set(), "accept-invitation?token=")
    wait("the tenant's host", lambda: first.request("/health/live")[0] != 421)
    accept_invitation(first, token_in(invitation, host, "accept-invitation"))
    first.sign_in(first_email, PASSWORD)

    # 2. Two more platform people, invited and activated the real way (AS-PLT-22): without them no recovery can be approved.
    admins = []
    for number in (1, 2):
        email = f"admin{number}-{slug}@mail.example"
        status, body = owner.call("platform/admins", {"email": email, "role": "platform-admin"}, "POST", f"invite-{number}-{slug}")
        check(status == 201, f"inviting a platform administrator answered {status}: {body}")
        admin_id = json.loads(body)["id"]
        person = Person(base, platform_host)
        mail = new_mail(email, set(), "accept-invitation?token=")
        check(sql(f"select status from platform.platform_admins where id='{admin_id}'") == "Invited", "an administrator who has not accepted must be Invited")
        accept_invitation(person, token_in(mail, platform_host, "accept-invitation"))
        check(sql(f"select status || ':' || (invitation_email is null)::text from platform.platform_admins where id='{admin_id}'") == "Active:true", "accepting must activate the administrator and erase the address")
        admins.append(person.sign_in(email, PASSWORD))
    requester, second_admin = admins

    def recovery_of(rid):
        return sql(f"select status from organizations.owner_recoveries where id='{rid}'")

    def request_and_approve(claimant, ticket):
        status, body = requester.call(f"organizations/{tenant}/owner-recoveries", {"ownerEmail": claimant, "reason": "the owner left", "ticketReference": ticket}, "POST", ticket + slug)
        check(status == 201, f"requesting a recovery answered {status}: {body}")
        rid = json.loads(body)["id"]
        path = f"organizations/{tenant}/owner-recoveries/{rid}:approve"
        status, body = requester.call(path, method="POST")
        check(status == 403 and "owner_recovery_self_approval" in body, f"the requester's own approval answered {status}: {body}")
        for approver in (second_admin, owner):
            status, body = approver.call(path, method="POST")
            check(status == 200, f"an approval answered {status}: {body}")
        check(recovery_of(rid) == "Waiting", f"two approvals must leave the recovery waiting: {recovery_of(rid)}")
        return rid

    def let_the_waiting_period_pass(rid):
        sql(f"update organizations.owner_recoveries set requested_at = requested_at - interval '72 hours 1 minute', approved_at = approved_at - interval '72 hours 1 minute' where id='{rid}'")

    def owners():
        return sql(f"select coalesce(string_agg(u.username, ',' order by u.username), '') from authz.role_assignments a join users.users u on u.id = a.subject_id where a.organization_id='{tenant}' and a.role_ref='organization-owner'")

    # 3. The current owner is told at once and cancels (AS-RLM-23, AS-RLM-24).
    seen = seen_by(first_email)
    cancelled = request_and_approve(f"cancelled-{slug}@mail.example", "T-1")
    new_mail(first_email, seen, cancelled)
    status, body = first.call(f"organizations/{tenant}/owner-recovery")
    check(status == 200 and json.loads(body)["id"] == cancelled, f"the owner must see the open recovery: {status} {body}")
    status, body = first.call(f"organizations/{tenant}/owner-recovery/{cancelled}:cancel", method="POST")
    check(status == 200 and recovery_of(cancelled) == "Cancelled", f"cancelling answered {status}: {body}")

    # 4. An address nobody has: invited only after the waiting period, and the new owner chooses a password (AS-RLM-23, AS-RLM-26).
    newcomer_email = f"newcomer-{slug}@mail.example"
    rid = request_and_approve(newcomer_email, "T-2")
    check(not console.mails_to(newcomer_email), "nothing may be sent to the claimant before the waiting period has passed")
    seen = seen_by(first_email)
    let_the_waiting_period_pass(rid)
    wait("the Worker to send the invitation", lambda: recovery_of(rid) == "Invited", 150)
    mail = new_mail(newcomer_email, set(), "accept-invitation?token=")
    new_mail(first_email, seen, "has been sent")  # the earlier owner is told again
    check(owners() == first_email, f"nothing may be granted before acceptance: {owners()}")
    newcomer = Person(base, host)
    accept_invitation(newcomer, token_in(mail, host, "accept-invitation"))
    check(recovery_of(rid) == "Accepted" and owners() == ",".join(sorted([first_email, newcomer_email])), f"acceptance must add the owner and keep the earlier one: {owners()}")

    # 5. A user who is Active already. Created now, while the earlier owner still may.
    member_email = f"member-{slug}@mail.example"
    status, body = first.call(f"organizations/{tenant}/users", {"username": member_email, "email": member_email, "displayName": "Member", "sendInvitation": True}, "POST", "member-" + slug)
    check(status == 201, f"creating a user answered {status}: {body}")
    member = Person(base, host)
    accept_invitation(member, token_in(new_mail(member_email, set(), "accept-invitation?token="), host, "accept-invitation"))

    # 6. The new owner takes the owner role from the earlier one with the ordinary operation (R007).
    newcomer.sign_in(newcomer_email, PASSWORD)
    first_id = sql(f"select id from users.users where organization_id='{tenant}' and username='{first_email}'")
    status, body = newcomer.call(f"organizations/{tenant}/role-assignments", {"assignments": [{"subjectType": "user", "subjectId": first_id, "roleId": "auditor"}]}, "PUT", if_match=newcomer.etag(f"organizations/{tenant}/role-assignments?subjectType=user&subjectId={first_id}"))
    check(status == 200 and owners() == newcomer_email, f"removing the earlier owner answered {status}: {body}; owners: {owners()}")

    # 7. The Active account: the link alone gives nothing; the real login brings it back to the confirmation page (AS-RLM-29).
    for person in (requester, second_admin, owner):
        person.sign_in_again()
    rid = request_and_approve(member_email, "T-3")
    seen = seen_by(member_email)
    let_the_waiting_period_pass(rid)
    wait("the Worker to send the invitation", lambda: recovery_of(rid) == "Invited", 150)
    token = token_in(new_mail(member_email, seen, "accept-owner-recovery?token="), host, "accept-owner-recovery")
    claimant = Person(base, host)
    page_path = "/auth/accept-owner-recovery?token=" + token
    status, headers, _ = limited(lambda: claimant.request(page_path))
    check(status == 302 and headers.get("Location") == "/auth/login?return_url=" + urllib.parse.quote(page_path, safe=""), f"without a sign-in the page must send to the login: {status} {headers.get('Location')}")
    _, _, login = claimant.request(headers["Location"])
    status, headers, answer = submit_login(claimant, login, member_email, PASSWORD)
    check(status == 302 and headers.get("Location") == page_path and SSO in claimant.browser.cookies, f"the login must return to the confirmation page: {status} {headers.get('Location')} {answer[-300:]}")
    check(owners() == newcomer_email, "signing in alone must grant nothing")
    status, _, page = limited(lambda: claimant.request(page_path))
    check(status == 200 and "Become an owner" in page, f"the confirmation page answered {status}: {page[-400:]}")
    form = {"csrf": field(page, "csrf"), "token": token}
    status, _, answer = limited(lambda: claimant.request("/auth/accept-owner-recovery", form))
    check("You are now an owner" in answer, f"confirming answered {status}: {answer[-400:]}")
    check(recovery_of(rid) == "Accepted" and owners() == ",".join(sorted([member_email, newcomer_email])), f"unexpected owners: {owners()}")

    # 8. Legal hold (FR-RLM-011): only a platform owner sets and releases it, with a fresh sign-in; the tenant sees nothing of it.
    owner.sign_in_again()
    requester.sign_in_again()
    hold, hold_reason = f"organizations/{tenant}/legal-hold", f"hold-reason-{slug}"
    status, body = requester.call(hold, {"reason": hold_reason}, "PUT")
    check(status == 403 and "authz.denied" in body, f"a platform administrator who is not an owner answered {status}: {body}")
    status, body = newcomer.call(hold)
    check(status in (403, 404) and hold_reason not in body, f"a tenant's owner must not read a hold: {status} {body}")
    status, body = owner.call(hold, {"reason": hold_reason}, "PUT")
    check(status == 200 and json.loads(body) == {"held": True, "reason": hold_reason}, f"setting a hold answered {status}: {body}")
    status, body = requester.call(hold)
    check(status == 200 and json.loads(body)["held"], f"a platform caller must see the hold: {status} {body}")
    status, body = owner.call(hold + ":release", {"reason": "closed"}, "POST")
    check(status == 200 and not json.loads(body)["held"], f"releasing the hold answered {status}: {body}")
    for chain in (tenant, platform):
        found = sql(f"select string_agg(action || ' ' || outcome, ',' order by seq) from audit.audit_events where scope_key='{chain}' and action like 'organization.legal_hold.%'")
        expected = "organization.legal_hold.set denied,organization.legal_hold.set success,organization.legal_hold.release success"
        check(found == expected, f"the legal hold records of {'the tenant' if chain == tenant else 'the platform'} are {found}")
    check(sql(f"select count(*) from core.outbox_messages where payload::text like '%{hold_reason}%'") == "0", "the reason of a hold is in an event or audit record")

    # 9. Deletion notice (FR-RLM-012, AS-RLM-43): both owners are mailed through the platform's server with the earliest date of erasure.
    owner.sign_in_again()
    for action in ("suspend", "archive"):
        status, body = owner.call(f"organizations/{tenant}:{action}", {"reason": "closing"}, "POST", f"{action}-{slug}")
        check(status == 200, f"{action} answered {status}: {body}")
    seen = {address: seen_by(address) for address in (member_email, newcomer_email)}
    status, body = owner.call(f"organizations/{tenant}:delete", {"reason": f"delete-reason-{slug}"}, "POST", "delete-" + slug)
    check(status == 200, f"requesting deletion answered {status}: {body}")
    due = sql(f"""select to_char(delete_after at time zone 'UTC', 'YYYY-MM-DD HH24:MI:SS"Z"') from organizations.organizations where id='{tenant}'""")
    for address, before in seen.items():
        notice = new_mail(address, before, due)
        check("Recovered" in notice["Subject"] and "://" not in text_of(notice) and f"delete-reason-{slug}" not in text_of(notice), f"unexpected deletion notice: {notice['Subject']} {text_of(notice)}")
    check(sql(f"select count(*) || ':' || count(*) filter (where status='Sent') from notify.deliveries where organization_id='{tenant}' and template_key='organization-deletion'") == "2:2", "one notice per owner must be sent")

    # 10. Both trails hold every step, every chain holds, and no event or log holds a claimant's address (AS-RLM-27).
    for chain in (tenant, platform):
        found = sql(f"select string_agg(action || ':' || n, ',' order by action) from (select action, count(*) n from audit.audit_events where scope_key='{chain}' and action like 'organization.owner_recovery.%' and outcome='success' group by action) x")
        expected = "organization.owner_recovery.accept:2,organization.owner_recovery.approve:6,organization.owner_recovery.cancel:1,organization.owner_recovery.invite:2,organization.owner_recovery.request:3"
        check(found == expected, f"the trail of {'the tenant' if chain == tenant else 'the platform'} holds {found}")
    check(sql("select count(*) from core.outbox_messages where payload::text ilike '%@mail.example%'") == "0", "an address is in an event or audit record")
    check(not sql("select string_agg(h.scope_key, ',') from audit.chain_heads h, lateral audit.verify_chain(h.scope_key) v"), "an audit chain does not hold")
    for name in ("web", "worker"):
        result = console.run(console.CLI, "logs", console.container(name))
        check(newcomer_email not in result.stdout + result.stderr and member_email not in result.stdout + result.stderr, f"a claimant's address is in the {name} log")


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
        print("OK: platform administrators activate by accepting; an owner recovery is cancelled by the owner, completed by a new user and completed by an Active account through the real login; "
              "the new owner removes the earlier one; a platform owner alone sets and releases a legal hold; both owners are told of a requested deletion; both audit trails hold (the 72 hour wait was skipped by moving the recovery's times)")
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
