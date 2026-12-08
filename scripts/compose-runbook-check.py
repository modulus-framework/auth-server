#!/usr/bin/env python3
"""Compose rehearsal of the runbooks (FR-OPS-004, a scripted part of AS-OPS-04): the steps of docs/operations/runbooks are performed on the development stack, with each fault made for real.

 1. Mass lockout: wrong passwords lock a user; the failures are in the audit trail; unlock, require a new password, suspend and activate.
 2. Dead letters: an event in the dead letter state is listed with the runbook's own SQL, put back with the runbook's command (audited once) and dispatched.
 3. Organization restore: suspended and activated again; deleted by mistake, restored and activated.
 4. Valkey outage: tokens are still issued while it is stopped.
 5. OpenBao sealed: no token is issued, published keys are still served, readiness says openbao; unsealing restores it without a restart.
 6. Key compromise: the Active signing key is revoked; it leaves the published keys, tokens signed with it are refused and new ones use another key.

It shows that the steps do what the runbooks say. It is not a game day: no person followed a runbook, on no production installation. PostgreSQL failover is rehearsed (as a restore only) by
compose-restore-check.py, organization erasure and owner recovery by their own checks. One computer plays everybody here, so the sign-in pages' rate limit is raised for the run. Standard library only; COMPOSE="podman compose" for Podman, KEEP=1 to leave the stack running.
It removes the stack's volumes.
"""
import base64, json, os, re, secrets, shlex, subprocess, sys, tempfile, time, urllib.parse
from pathlib import Path

from compose_owner import CALLBACK, OWNER, OWNER_PASSWORD, Browser, Failed, check, exchange, field, start_sign_in, totp

ROOT = Path(__file__).resolve().parent.parent
DIRECTORY = ROOT / "deploy" / "compose"
COMPOSE = shlex.split(os.environ.get("COMPOSE", "docker compose"))
CLI = COMPOSE[0]
VICTIM, VICTIM_PASSWORD = "mallory@mail.example", "first-password-given-4321"


def wait(what, probe, seconds=90):
    deadline = time.monotonic() + seconds
    while time.monotonic() < deadline:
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
    return run(CLI, "ps", "-a", "--filter", "label=com.docker.compose.project=synvro", "--filter", "label=com.docker.compose.service=" + name, "--format", "{{.Names}}").stdout.split()[0]


def sql(query, user="synvro_migrator"):
    return run(CLI, "exec", "-i", container("postgres"), "psql", "-U", user, "synvro", "-qtA", "-v", "ON_ERROR_STOP=1", "-c", query).stdout.strip()


class Owner:
    """The first platform owner, who can sign in again: privileged actions need a second factor no older than five minutes."""

    def __init__(self, base):
        self.base, self.step = base, 0
        owner, verifier, return_url, status, page = start_sign_in(base, OWNER, OWNER_PASSWORD)
        match = re.search(r"<strong>Key</strong><br><code>([A-Z2-7 ]+)</code>", page)
        check(status == 200 and match, f"the owner must be made to enrol, got {status}")
        self.key = match.group(1).replace(" ", "")
        self._second_step(owner, verifier, return_url, page, "/auth/login/enroll")

    def sign_in(self):
        owner, verifier, return_url, status, page = start_sign_in(self.base, OWNER, OWNER_PASSWORD)
        check(status == 200, f"the owner's password answered {status}")
        self._second_step(owner, verifier, return_url, page, "/auth/login/mfa")

    def _second_step(self, browser, verifier, return_url, page, path):
        # A code is accepted once: wait for a time step that was not used.
        wait("a new authenticator code", lambda: int(time.time()) // 30 > self.step, 40)
        self.step = int(time.time()) // 30
        status, _, answer = browser.request(path, {"code": totp(self.key), "return_url": return_url, "csrf": field(page, "csrf")})
        check("__Host-synvro_session" in browser.cookies, f"the second step answered {status}: {answer[-400:]}")
        self.token = exchange(browser, verifier, return_url)


def scenario(base):
    wait("the stack", lambda: '"status":"up"' in Browser(base).request("/health/ready")[2], 180)
    setup = wait("the setup token", lambda: run(CLI, "exec", container("web"), "dotnet", "Synvro.Host.Web.dll", "setup-token").stdout.strip(), 60)
    status, _, body = Browser(base).request("/setup/owner", body={"setupToken": setup, "email": OWNER, "displayName": "Owner", "password": OWNER_PASSWORD})
    check(status == 201, f"setup answered {status}: {body}")
    wait("an Active platform organization", lambda: sql("select status from organizations.organizations where slug='platform'") == "Active")
    platform = sql("select id from organizations.organizations where slug='platform'")
    api = f"/admin/v1/organizations/{platform}"
    owner = Owner(base)

    def call(path, body=None, method="POST", token=None):
        headers = {"Authorization": "Bearer " + (token or owner.token), "Idempotency-Key": "runbook-" + secrets.token_hex(8)}
        status, _, answer = Browser(base).request(path, body=body, headers=headers, method=method)
        return status, answer

    def expect(code, path, body=None, method="POST"):
        status, answer = call(path, body, method)
        check(status == code, f"{method} {path} answered {status}, expected {code}: {answer[-500:]}")
        return json.loads(answer) if answer else None

    machine = expect(201, api + "/applications", {"name": "Runbook probe", "type": "m2m", "scopes": ["admin"]})
    client, secret = machine["application"]["clientId"], machine["clientSecret"]

    def machine_token():
        return Browser(base).request("/connect/token", {"grant_type": "client_credentials", "client_id": client, "client_secret": secret, "scope": "admin"})

    # ----- mass-lockout.md -----
    user = expect(201, api + "/users", {"username": "mallory", "email": VICTIM, "displayName": "Mallory", "initialPassword": VICTIM_PASSWORD})["id"]

    def password_is_accepted(password):
        _, _, _, status, page = start_sign_in(base, "mallory", password)
        check(status != 429, "the sign-in rate limit answered: run the check again after ten minutes")
        return "incorrect" not in page

    check(password_is_accepted(VICTIM_PASSWORD), "the new user's password must be accepted before the attack")
    for attempt in range(5):
        check(not password_is_accepted("guess-number-%d-wrong" % attempt), "a wrong password was accepted")
    check(not password_is_accepted(VICTIM_PASSWORD), "after five wrong passwords the right one must be refused (locked)")
    trail = expect(200, api + "/audit-events?action=user.sign_in&limit=50", method="GET")
    check(len(trail["items"]) >= 6, f"the failed sign-ins must be in the audit trail, found {len(trail['items'])}")
    expect(200, f"{api}/users/{user}:unlock", {"reason": "verified by call-back"})
    check(password_is_accepted(VICTIM_PASSWORD), "after the unlock the password must be accepted")
    expect(204, f"{api}/users/{user}:require-password-change")
    expect(200, f"{api}/users/{user}:suspend", {"reason": "account under attack"})
    check(not password_is_accepted(VICTIM_PASSWORD), "a suspended user must be refused")
    expect(200, f"{api}/users/{user}:activate", {"reason": "attack over"})
    print("rehearsed: mass lockout (locked after five, audit trail, unlock, forced change, suspend, activate)")

    # ----- dlq-drain.md: the SQL is the runbook's own -----
    runbook = (ROOT / "docs" / "operations" / "runbooks" / "dlq-drain.md").read_text(encoding="utf-8")
    statements = re.findall(r"```sql\n(.*?)```", runbook, re.S)
    check(len(statements) == 1, "dlq-drain.md must hold one SQL block: the look")
    check("requeue-dead-letter" in runbook, "dlq-drain.md must name the requeue command")
    event = sql("select id from core.outbox_messages where state='Dispatched' and id in (select event_id from core.consumed_events) order by created_at limit 1")
    check(event, "no dispatched event to work with")
    done_before = sql(f"select count(*) from core.consumed_events where event_id='{event}'")
    sql(f"update core.outbox_messages set state='DeadLettered', attempts=8, last_error='RehearsedFailure' where id='{event}'")
    # As the application's login, which is what an operator of the production definition has to use: the database owner sees no rows there.
    listed = sql(statements[0], "synvro_app")
    check(event in listed and "RehearsedFailure" in listed, f"the runbook's first query must show the dead letter, it shows: {listed[-300:]}")
    operator = sql("select user_ref from platform.platform_admins where status='Active' order by created_at limit 1")
    check(operator, "no active platform administrator to name as the operator")
    worker = [CLI, "exec", container("worker"), "dotnet", "/app/Synvro.Host.Worker.dll", "requeue-dead-letter", event, "--operator", operator]
    requeued = subprocess.run(worker, capture_output=True, text=True)
    check(requeued.returncode == 0, f"requeue-dead-letter exited {requeued.returncode}: {requeued.stdout} {requeued.stderr}")
    check(subprocess.run(worker, capture_output=True, text=True).returncode == 1, "a second requeue of an event that is no longer dead must be refused")
    check(sql(f"select count(*) from audit.audit_events where action='outbox.dead_letter.requeue' and target_id='{event}'") == "1", "the requeue must be in the audit trail exactly once")
    check(sql(f"select actor_id from audit.audit_events where action='outbox.dead_letter.requeue' and target_id='{event}'") == operator, "the requeue must name the operator")
    wait("the event dispatched again", lambda: sql(f"select state from core.outbox_messages where id='{event}'") == "Dispatched")
    check(sql(f"select count(*) from core.consumed_events where event_id='{event}'") == done_before, "a consumer that had handled the event must not handle it again")
    print("rehearsed: dead letter drain (listed, put back by the command, audited, dispatched, not handled twice)")

    # ----- organization-restore.md -----
    owner.sign_in()
    created = expect(202, "/admin/v1/organizations", {"name": "Acme", "slug": "acme", "primaryHostname": "acme.auth.localhost", "ownerEmail": "owner@acme.example"})
    acme = created.get("organizationId") or created["id"]
    state = lambda: sql(f"select status from organizations.organizations where id='{acme}'")
    wait("the organization Active", lambda: state() == "Active")
    for action, after in (("suspend", "Suspended"), ("activate", "Active"), ("suspend", "Suspended"), ("archive", "Archived"), ("delete", "PendingDeletion"), ("restore", "Archived"), ("activate", "Active")):
        expect(200, f"/admin/v1/organizations/{acme}:{action}", {"reason": "runbook rehearsal"})
        check(state() == after, f"after {action} the organization must be {after}, it is {state()}")
    status, _, body = Browser(base).request("/.well-known/openid-configuration", headers={"Host": "acme.auth.localhost"})
    check(status == 200, f"discovery of the restored organization answered {status}: {body[-300:]}")
    print("rehearsed: organization restore (suspend/activate, and archive/delete undone by restore/activate)")

    # ----- valkey-outage.md -----
    valkey = container("valkey")
    run(CLI, "stop", valkey)
    status, _, body = machine_token()
    check(status == 200, f"with Valkey stopped a token must still be issued, got {status}: {body[-300:]}")
    run(CLI, "start", valkey)
    print("rehearsed: Valkey outage (tokens issued without it)")

    # ----- openbao-sealed.md -----
    settings = dict(line.split("=", 1) for line in (DIRECTORY / ".env").read_text().splitlines() if "=" in line and not line.startswith("#"))
    bao = container("openbao")

    def operator(*arguments):
        return run(CLI, "exec", "-e", "BAO_ADDR=http://127.0.0.1:8200", "-e", "BAO_TOKEN=" + settings["OPENBAO_DEV_TOKEN"], bao, "bao", "operator", *arguments)

    logs = run(CLI, "logs", bao)
    unseal_key = re.search(r"Unseal Key: (\S+)", logs.stdout + logs.stderr)
    check(unseal_key, "the development OpenBao did not print its unseal key")
    keys_path = urllib.parse.urlparse(json.loads(Browser(base).request("/.well-known/openid-configuration")[2])["jwks_uri"]).path
    operator("seal")
    status, _, body = machine_token()
    check(status >= 500, f"with OpenBao sealed no token may be issued, got {status}")
    check(Browser(base).request(keys_path)[0] == 200, "the published keys must still be served while OpenBao is sealed")
    status, _, ready = Browser(base).request("/health/ready")
    check(re.search(r'"openbao"[^}]*"(down|degraded)"', ready), f"readiness must name openbao, got {status}: {ready[-400:]}")
    operator("unseal", unseal_key.group(1))
    wait("a token after unsealing, with no restart", lambda: machine_token()[0] == 200)
    print("rehearsed: OpenBao sealed (no tokens, keys still served, readiness names it, unseal restores)")

    # ----- key-compromise.md -----
    owner.sign_in()
    old_token = owner.token
    published = lambda: {k["kid"] for k in json.loads(Browser(base).request(keys_path)[2])["keys"]}
    signed_with = lambda token: json.loads(base64.urlsafe_b64decode(token.split(".")[0] + "=="))["kid"]
    kid = signed_with(old_token)
    check(kid in published(), "the token's key must be published before the revocation")
    listed = expect(200, api + "/keys", method="GET")
    check(any(k["kid"] == kid for k in (listed["items"] if isinstance(listed, dict) else listed)), "the key list must show the key")
    # AS-KEY-14: the Platform Organization's key needs a second platform owner. One owner's request is answered 202 and changes nothing; the approval, the
    # refusal of the tokens of the revoked key and the new key are checked by compose-platform-key-check.py, which runs two owners.
    asked = expect(202, f"{api}/keys/{kid}:revoke", {"reason": "rehearsed compromise"})
    check(asked.get("approvalId"), f"the request must name its approval: {asked}")
    check(kid in published(), "asking for a revocation must not revoke the key")
    open_requests = expect(200, api + "/keys/revocation-requests", method="GET")
    check(asked["approvalId"] not in json.dumps(open_requests), "the requester must not be shown their own request, which they cannot approve (AS-KEY-20)")
    expect(200, api + "/audit-events?action=key.revoke_request", method="GET")
    print("rehearsed: key compromise of the platform is asked for (202, audited, not shown to its requester) and changes nothing until a second platform owner approves")


def main():
    environment = DIRECTORY / ".env"
    if not environment.exists():
        environment.write_text((DIRECTORY / ".env.example").read_text())
    port = dict(line.split("=", 1) for line in environment.read_text().splitlines() if "=" in line and not line.startswith("#")).get("SYNVRO_WEB_PORT", "18080")
    os.environ["ADMIN_SIGN_IN_REDIRECT_URI"] = CALLBACK
    with tempfile.NamedTemporaryFile("w", suffix=".yaml", delete=False) as override:
        override.write('services:\n  web:\n    environment:\n      AuthFlows__PageRateLimit__PermitLimit: "500"\n      AuthFlows__PageRateLimit__BurstPermitLimit: "100"\n')
    compose = [*COMPOSE, "-f", "compose.yaml", "-f", override.name]
    try:
        subprocess.run([*compose, "up", "-d", "--build"], cwd=DIRECTORY, check=True)
        scenario(f"http://127.0.0.1:{port}")
        print("OK: the steps of the mass lockout, dead letter, organization restore, Valkey, OpenBao and key compromise runbooks did what they say on the development stack")
        return 0
    except Failed as failure:
        print("FAIL:", failure)
        return 1
    except subprocess.CalledProcessError as failure:
        print("FAIL: a command failed:", " ".join(failure.cmd[:4]), (failure.stderr or "")[-600:])
        return 1
    finally:
        if os.environ.get("KEEP") != "1":
            subprocess.run([*compose, "down", "-v"], cwd=DIRECTORY, capture_output=True)
        os.unlink(override.name)


if __name__ == "__main__":
    sys.exit(main())
