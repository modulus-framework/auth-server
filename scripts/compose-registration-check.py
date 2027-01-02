#!/usr/bin/env python3
"""Compose registration checkpoint (FR-USR-002, FR-AUT-005, AS-USR-03, AS-USR-21): a visitor registers at a tenant organization through the real stack. The pages, the queue, the worker, the real
SMTP delivery to Mailpit with the real system template, and the login with the chosen password. Then
wrong passwords lock the new account and the lockout email arrives the same way (FR-USR-004). The web host is given a one-entry breached-password list, which first-run setup is refused by
(FR-USR-003).

DIRECT DATABASE WRITES: the check switches `settings.registration.selfRegistration` on with SQL, and later `requireApproval` and one role assignment. This stack runs without the Console, so a tenant has no admin sign-in client here. A tenant
owner switching it on through the API is checked by scripts/compose-console-check.py. Everything else goes through the real endpoints.

Needs the same .env values as the other Compose checks. COMPOSE="podman compose" for Podman, KEEP=1 to leave the stack running. Standard library only.
"""
import hashlib, json, os, re, secrets, shlex, subprocess, sys, tempfile, time, urllib.request
from pathlib import Path

import compose_owner
from compose_owner import CALLBACK, Browser, Failed, check, field, sign_in_owner

DIRECTORY = Path(__file__).resolve().parent.parent / "deploy" / "compose"
COMPOSE = shlex.split(os.environ.get("COMPOSE", "docker compose"))
CLI = COMPOSE[0]
MAILPIT_PORT = os.environ.get("MAILPIT_PORT", "18025")
PASSWORD = "a-visitors-own-password-31"
BREACHED = "a-password-from-some-breach-77"
BREACHED_PATH = "/etc/synvro/breached-passwords.txt"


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


def sql(query):
    return run(CLI, "exec", "-i", container("postgres"), "psql", "-U", "synvro_migrator", "synvro", "-tA", "-v", "ON_ERROR_STOP=1", "-c", query).stdout.strip()


metrics_port = "19464"


def mails_to(address):
    with urllib.request.urlopen(f"http://127.0.0.1:{MAILPIT_PORT}/api/v1/messages?limit=100", timeout=10) as response:
        listed = json.load(response)["messages"]
    result = []
    for item in listed:
        if any(t["Address"].lower() == address.lower() for t in item["To"]):
            with urllib.request.urlopen(f"http://127.0.0.1:{MAILPIT_PORT}/api/v1/message/{item['ID']}", timeout=10) as response:
                result.append(json.load(response))
    return result


def scenario(base, port):
    platform = Browser(base)
    wait("the stack", lambda: '"status":"up"' in platform.request("/health/ready")[2], 180)
    setup = wait("the setup token", lambda: run(CLI, "exec", container("web"), "dotnet", "Synvro.Host.Web.dll", "setup-token").stdout.strip(), 60)
    # The mounted breached-password list is searched by the real web host (FR-USR-003, AS-USR-30): a listed password is refused and the setup token is not spent. Only the internal port says that a list is loaded.
    owner = {"setupToken": setup, "email": compose_owner.OWNER, "displayName": "Owner"}
    status, _, body = platform.request("/setup/owner", body={**owner, "password": BREACHED})
    check(status == 422 and "user.password_breached" in body and BREACHED not in body, f"a breached password at setup answered {status}: {body}")
    with urllib.request.urlopen(f"http://127.0.0.1:{metrics_port}/metrics", timeout=10) as response:
        reported = response.read().decode()
    check(re.search(r"(?m)^synvro_passwords_breached_list_loaded 1\r?$", reported), "the internal port must report that a list is loaded")
    check(re.search(r"(?m)^synvro_passwords_breached_check_failures_total 0\r?$", reported), "no check may have failed")
    check("breach" not in platform.request("/health/ready")[2].lower(), "the public health endpoint must say nothing about the list")
    logged = run(CLI, "logs", container("web"))
    check("A breached-password list is loaded" in logged.stdout + logged.stderr and BREACHED not in logged.stdout + logged.stderr, "the web log must say that the list is loaded, without any password")
    status, _, body = platform.request("/setup/owner", body={**owner, "password": compose_owner.OWNER_PASSWORD})
    check(status == 201, f"setup answered {status}: {body}")
    wait("an Active platform organization", lambda: sql("select status from organizations.organizations where slug='platform'") == "Active")
    token = sign_in_owner(base)

    slug = "reg" + secrets.token_hex(4)
    host = f"{slug}.auth.localhost"
    status, _, body = Browser(base).request("/admin/v1/organizations", body={"name": "Registrations", "slug": slug, "primaryHostname": host, "ownerEmail": f"owner-{slug}@mail.example"},
                                            headers={"Authorization": "Bearer " + token, "Idempotency-Key": "reg-" + slug}, method="POST")
    check(status == 202, f"creating the tenant answered {status}: {body}")
    wait("an Active tenant", lambda: sql(f"select status from organizations.organizations where slug='{slug}'") == "Active")
    tenant = sql(f"select id from organizations.organizations where slug='{slug}'")

    compose_owner.HOST = host
    visitor = Browser(base)
    email = f"Visitor-{secrets.token_hex(4)}@mail.example"

    # 1. Off by default: no pages, and no link on the login page.
    check(wait("the tenant's host", lambda: visitor.request("/auth/register")[0] != 421 and True), "the tenant host must resolve")
    check(visitor.request("/auth/register")[0] == 404, "registration must be off by default")
    login = "/auth/login?return_url=%2Fconnect%2Fauthorize%3Fclient_id%3Dx"
    check("/auth/register" not in visitor.request(login)[2], "no link while registration is off")

    switch_on = "update organizations.organizations set settings_jsonb = jsonb_set(settings_jsonb, '{registration}', coalesce(settings_jsonb->'registration', '{}'::jsonb) || '{\"selfRegistration\": true}'::jsonb, true) where "
    sql(switch_on + f"id = '{tenant}'")  # the one direct write (see above)
    check(sql(f"select settings_jsonb #>> '{{registration,selfRegistration}}' from organizations.organizations where id = '{tenant}'") == "true", "the flag must be stored")

    # 2. The login page offers it; the form asks for no password; a forged post is refused.
    check('href="/auth/register"' in visitor.request(login)[2], "the login page must offer registration")
    status, _, page = visitor.request("/auth/register")
    check(status == 200 and 'type="password"' not in page, f"the registration form answered {status}")
    check(visitor.request("/auth/register", {"csrf": "forged", "email": email})[0] == 400, "a forged post must be refused")
    status, _, answer = visitor.request("/auth/register", {"csrf": field(page, "csrf"), "email": email, "display_name": "Click https evil"})
    check(status == 200 and "If that address can be used here" in answer, f"registration answered {status}: {answer[-400:]}")

    # 3. The mail arrives through real SMTP, linking to the tenant's own host, with nothing the visitor typed except the address.
    mail = wait("the verification mail", lambda: mails_to(email), 90)[0]
    content = mail["Subject"] + (mail.get("Text") or "") + (mail.get("HTML") or "")
    check("evil" not in content, "text typed into the form reached a mailbox")
    link = re.search(rf"https://{re.escape(host)}(?::\d+)?/auth/verify-email\?token=([A-Za-z0-9_-]+)", content)
    check(link, f"no verification link on the tenant host in the mail: {content[:600]}")
    user = f"select status || ' ' || (e.verified_at is not null) from users.users u join users.user_emails e on e.user_id = u.id where u.organization_id = '{tenant}' and e.email_normalized = '{email.lower()}'"
    check(sql(user) == "Pending false", f"unexpected user before confirmation: {sql(user)}")

    # 4. The address is confirmed and the password chosen; the link works once; the person can sign in.
    verify = "/auth/verify-email?token=" + link.group(1)
    status, _, page = visitor.request(verify)
    check(status == 200 and 'type="password"' in page and sql(user) == "Pending false", "opening the link must change nothing")
    status, _, answer = visitor.request("/auth/verify-email", {"csrf": field(page, "csrf"), "token": link.group(1), "password": PASSWORD, "confirm": PASSWORD})
    check(status == 200 and "Account ready" in answer, f"confirmation answered {status}: {answer[-400:]}")
    check(sql(user) == "Active true", f"unexpected user after confirmation: {sql(user)}")
    _, _, page = visitor.request(verify)
    status, _, answer = visitor.request("/auth/verify-email", {"csrf": field(page, "csrf"), "token": link.group(1), "password": PASSWORD + "x", "confirm": PASSWORD + "x"})
    check("invalid or has expired" in answer, "a used link must be refused")
    _, _, page = visitor.request(login)
    status, _, answer = visitor.request("/auth/login", {"username": email, "password": PASSWORD, "return_url": field(page, "return_url"), "csrf": field(page, "csrf")})
    check(status in (302, 303) and "__Host-synvro_session" in visitor.cookies, f"signing in answered {status}: {answer[-400:]}")

    # Both registration records carry the client's address, also the one written after the page had already answered (FR-AUD-001).
    addressed = f"select string_agg(e.action || ' ' || (a.ip is not null), ', ' order by e.seq) from audit.audit_events e left join audit.event_addresses a on a.event_id = e.id where e.organization_id = '{tenant}' and e.action like 'user.register%'"
    check(sql(addressed) == "user.register true, user.register.verify true", f"registration records without the client's address: {sql(addressed)}")

    # A stranger's wrong passwords lock the account, and the holder is told by real mail (FR-USR-004, AS-USR-27). Five, the number that locks: the page limit per client address counts them too.
    stranger = Browser(base)
    _, _, page = stranger.request(login)
    for attempt in range(5):
        # Each page carries a new form token.
        status, _, page = stranger.request("/auth/login", {"username": email, "password": f"not-the-password-{attempt}", "return_url": field(page, "return_url"), "csrf": field(page, "csrf")})
        check(status not in (302, 303, 400, 429), f"wrong password {attempt + 1} answered {status}")
    failures = f"select c.failed_attempts || ' ' || coalesce(u.locked_until > now(), false) from users.users u join users.password_credentials c on c.user_id = u.id where u.organization_id = '{tenant}'"
    check(sql(failures) == "5 true", f"five wrong passwords must be counted and lock the account: {sql(failures)}")
    lock_mails = lambda: [m for m in mails_to(email) if m["Subject"].startswith("Security alert")]
    told = wait("the lockout mail", lock_mails, 90)
    time.sleep(5)
    check(len(lock_mails()) == 1, f"one lockout mail expected, got {len(lock_mails())}")
    text = told[0].get("Text") or ""
    check("wrong passwords were entered for your account" in text and re.search(r"The lock started at \d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}Z\.", text), f"unexpected lockout mail: {text}")
    check("://" not in text + (told[0].get("HTML") or ""), "the lockout mail must have no link")
    check(sql(f"select count(*) from core.outbox_messages where organization_id = '{tenant}' and type = 'user.locked'") == "1", "one lock, one event")
    check(sql(f"select lock_type from users.lockout_notices where organization_id = '{tenant}'") == "account_password", "the sent notice must be remembered")

    # Approval (FR-USR-002, AS-USR-03, AS-USR-55): a confirmed registration waits, and the person and the security administrator are mailed. TWO MORE DIRECT WRITES, as the one above: the setting,
    # and the role for the first registrant, since this tenant's owner never accepted the invitation.
    sql(f"update organizations.organizations set settings_jsonb = jsonb_set(settings_jsonb, '{{registration,requireApproval}}', 'true'::jsonb, true) where id = '{tenant}'")
    admin = sql(f"select u.id from users.users u join users.user_emails e on e.user_id = u.id where u.organization_id = '{tenant}' and e.email_normalized = '{email.lower()}'")
    sql(f"insert into authz.role_assignments (id, organization_id, subject_type, subject_id, role_ref, assigned_by) values (gen_random_uuid(), '{tenant}', 'user', '{admin}', 'security-admin', '{admin}')")
    time.sleep(61)  # the sign-in pages allow 10 posts a minute from one address, and the steps above used them
    waiting = f"Waiting-{secrets.token_hex(4)}@mail.example"
    applicant = Browser(base)
    _, _, page = applicant.request("/auth/register")
    status, _, answer = applicant.request("/auth/register", {"csrf": field(page, "csrf"), "email": waiting, "display_name": "Wanda"})
    check(status == 200, f"registration answered {status}: {answer[-400:]}")
    mail = wait("the second verification mail", lambda: mails_to(waiting), 90)[0]
    token = re.search(r"/auth/verify-email\?token=([A-Za-z0-9_-]+)", (mail.get("Text") or "") + (mail.get("HTML") or "")).group(1)
    _, _, page = applicant.request("/auth/verify-email?token=" + token)
    status, _, answer = applicant.request("/auth/verify-email", {"csrf": field(page, "csrf"), "token": token, "password": PASSWORD, "confirm": PASSWORD})
    check(status == 200, f"confirmation answered {status}: {answer[-400:]}")
    state = sql(f"select u.status || ' ' || (e.verified_at is not null) from users.users u join users.user_emails e on e.user_id = u.id where u.organization_id = '{tenant}' and e.email_normalized = '{waiting.lower()}'")
    check(state == "Pending true", f"a registration that needs approval must stay Pending: {state}")
    says = lambda address, words: [m for m in mails_to(address) if words in (m.get("Text") or "")]
    wait("the mail to the person waiting", lambda: says(waiting, "has to approve your account"), 90)
    asked = wait("the mail to the security administrator", lambda: says(email, "registration is waiting for approval"), 90)
    text = asked[0].get("Text") or ""
    check(waiting.lower() not in text.lower() and "Wanda" not in text and "://" not in text, f"the administrator's mail names the registrant or has a link: {text}")
    _, _, page = applicant.request(login)
    status, _, _ = applicant.request("/auth/login", {"username": waiting, "password": PASSWORD, "return_url": field(page, "return_url"), "csrf": field(page, "csrf")})
    check(status not in (302, 303) and "__Host-synvro_session" not in applicant.cookies, f"a waiting account signed in: {status}")

    # 5. The Platform Organization never offers registration, whatever its settings say; no token or password is in a log or event.
    compose_owner.HOST = "platform.auth.localhost"
    sql(switch_on + "slug = 'platform'")
    check(sql("select settings_jsonb #>> '{registration,selfRegistration}' from organizations.organizations where slug = 'platform'") == "true", "the platform flag must be stored for this check to mean anything")
    time.sleep(1)
    check(Browser(base).request("/auth/register")[0] == 404, "the Platform Organization must never offer registration")
    for secret in (link.group(1), PASSWORD):
        check(sql(f"select count(*) from core.outbox_messages where position('{secret}' in payload::text) > 0") == "0", "a token or password is in an event")
        for name in ("web", "worker"):
            result = run(CLI, "logs", container(name))
            check(secret not in result.stdout + result.stderr, f"a token or password is in the {name} log")


def main():
    environment = DIRECTORY / ".env"
    if not environment.exists():
        environment.write_text((DIRECTORY / ".env.example").read_text())
    global metrics_port
    settings = dict(line.split("=", 1) for line in environment.read_text().splitlines() if "=" in line and not line.startswith("#"))
    port, metrics_port = settings.get("SYNVRO_WEB_PORT", "18080"), settings.get("SYNVRO_METRICS_PORT", "19464")
    with tempfile.NamedTemporaryFile("w", suffix=".txt", delete=False) as listed:
        listed.write(hashlib.sha1(BREACHED.encode()).hexdigest().upper() + ":3\n")
    os.chmod(listed.name, 0o644)  # the web host runs as its own user
    os.environ["PASSWORDS_BREACHED_LIST_PATH"] = BREACHED_PATH
    with tempfile.NamedTemporaryFile("w", suffix=".yaml", delete=False) as override:
        override.write(f'services:\n  mailpit:\n    ports:\n      - "127.0.0.1:{MAILPIT_PORT}:8025"\n  web:\n    volumes:\n      - "{Path(listed.name).as_posix()}:{BREACHED_PATH}:ro"\n')
    compose = [*COMPOSE, "-f", "compose.yaml", "-f", override.name]
    os.environ["ADMIN_SIGN_IN_REDIRECT_URI"] = CALLBACK
    try:
        subprocess.run([*compose, "up", "-d", "--build"], cwd=DIRECTORY, check=True)
        scenario(f"http://127.0.0.1:{port}", port)
        print("OK: first-run setup refused a password on the mounted breached list; a visitor registered at a tenant, confirmed by real mail, chose a password and signed in, and was told by mail when wrong passwords locked the account; with approval on, a second registration stayed Pending and the person and the security administrator were mailed; off by default and never on the Platform Organization (one setting written directly here; compose-console-check.py does it through the API)")
        return 0
    except Failed as failure:
        print("FAIL:", failure)
        return 1
    finally:
        if os.environ.get("KEEP") != "1":
            subprocess.run([*compose, "down", "-v"], cwd=DIRECTORY, capture_output=True)
        os.unlink(override.name)
        os.unlink(listed.name)


if __name__ == "__main__":
    sys.exit(main())
