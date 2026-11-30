#!/usr/bin/env python3
"""Compose erasure checkpoint (FR-RLM-010, E009): a deleted organization is erased on the real stack, following docs/operations/runbooks/organization-erasure.md.

Two tenants are created, used by their owners, and deleted. One is put under legal hold. Then:
1. with erasure off, the grace period passes: both stay PendingDeletion and the metric counts them;
2. synvro_eraser is given a login and the worker is recreated with erasure on: the free tenant starts and its stored data is erased, the held one does not;
3. the erasure waits; the operator's command runs with a token that has the policy deploy/openbao/policies/synvro-erasure-operator.hcl and nothing else;
4. the tenant becomes Deleted. No row, secret or key of it is left, its host answers 421, its slug is refused, every audit chain holds; the held tenant keeps what it had.

One thing is not real: the 30 day grace period is skipped by moving the deletion's times into the past, with SQL. Giving synvro_eraser its login is the runbook's SQL.

Needs the Console stack and the same .env values as the other Compose checks. COMPOSE="podman compose" for Podman, KEEP=1 to leave the stack running. It removes the stack's volumes.
Standard library only.
"""
import importlib.util, json, os, secrets, shutil, ssl, subprocess, sys, tempfile, urllib.request
from pathlib import Path

import compose_owner
from compose_owner import OWNER, OWNER_PASSWORD, Browser, Failed, check

# The owner recovery check has the helpers for people who use the Console; its file name is no module name.
_spec = importlib.util.spec_from_file_location("recovery_check", Path(__file__).resolve().parent / "compose-owner-recovery-check.py")
recovery = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(recovery)
console = recovery.console

ERASER_PASSWORD = "eraser-" + secrets.token_hex(16)
# Kept for good (data-model.md, erasure inventory).
KEPT = {"audit.audit_events", "audit.event_addresses", "organizations.organization_tombstones"}


def scenario(base, compose, metrics_port):
    sql, wait, run = console.sql, console.wait, console.run
    platform_host = compose_owner.HOST
    port = platform_host.rsplit(":", 1)[1]

    probe = Browser(base)
    wait("the stack", lambda: '"status":"up"' in probe.request("/health/ready")[2], 180)
    setup = wait("the setup token", lambda: run(console.CLI, "exec", console.container("web"), "dotnet", "Synvro.Host.Web.dll", "setup-token").stdout.strip(), 60)
    status, _, body = probe.request("/setup/owner", body={"setupToken": setup, "email": OWNER, "displayName": "Owner", "password": OWNER_PASSWORD})
    check(status == 201, f"setup answered {status}: {body}")
    wait("an Active platform organization", lambda: sql("select status from organizations.organizations where slug='platform'") == "Active")
    owner = recovery.Person(base, platform_host).sign_in(OWNER, OWNER_PASSWORD)

    def metric(name):
        with urllib.request.urlopen(f"http://127.0.0.1:{metrics_port}/metrics", timeout=10) as response:
            for line in response.read().decode().splitlines():
                if line.startswith(name + " ") or line.startswith(name + "{"):
                    sample = line.rsplit("}", 1)[-1] if "{" in line else line[len(name):]
                    return float(sample.split()[0])  # a timestamp may follow the value
        return None

    def tenant_with_owner(label):
        slug = label + secrets.token_hex(4)
        host, email = f"{slug}.auth.localhost:{port}", f"owner-{slug}@mail.example"
        status, body = owner.call("organizations", {"name": label.title(), "slug": slug, "primaryHostname": host.split(":")[0], "ownerEmail": email}, "POST", "create-" + slug)
        check(status == 202, f"creating a tenant answered {status}: {body}")
        wait("an Active tenant", lambda: sql(f"select status from organizations.organizations where slug='{slug}'") == "Active")
        person = recovery.Person(base, host)
        invitation = recovery.new_mail(email, set(), "accept-invitation?token=")
        wait("the tenant's host", lambda: person.request("/health/live")[0] != 421)
        recovery.accept_invitation(person, recovery.token_in(invitation, host, "accept-invitation"))
        person.sign_in(email, recovery.PASSWORD)
        return {"id": sql(f"select id from organizations.organizations where slug='{slug}'"), "slug": slug, "host": host, "email": email, "person": person}

    gone, held = tenant_with_owner("gone"), tenant_with_owner("held")

    # An SMTP password, as an operator would store it: erasure has to find it as well as what provisioning stored.
    def bao(*arguments, token=None):
        environment = {**os.environ, "BAO_ADDR": "http://127.0.0.1:8200", "BAO_TOKEN": token or settings()["OPENBAO_DEV_TOKEN"]}
        command = [console.CLI, "exec", "-e", "BAO_ADDR", "-e", "BAO_TOKEN", console.container("openbao"), "bao", *arguments]
        return subprocess.run(command, cwd=console.DIRECTORY, env=environment, text=True, capture_output=True)

    for tenant in (gone, held):
        written = bao("kv", "put", f"secret/synvro/organizations/{tenant['id']}/smtp", "password=not-a-real-password")
        check(written.returncode == 0, f"storing a secret failed: {written.stderr}")

    def secrets_of(tenant):
        found = []
        for folder in (f"secret/organizations/{tenant['id']}", f"secret/synvro/organizations/{tenant['id']}"):
            listed = bao("kv", "list", "-format=json", folder)
            found += [f"{folder}/{name}" for name in json.loads(listed.stdout or "[]")] if listed.returncode == 0 else []
        return sorted(found)

    def keys_of(tenant):
        listed = bao("list", "-format=json", "transit/keys")
        check(listed.returncode == 0, f"listing keys failed: {listed.stderr}")
        return sorted(name for name in json.loads(listed.stdout) if name.startswith(tenant["id"].replace("-", "") + "-"))

    def rows_of(tenant):
        """Tables, partitions left out, that still hold something of the organization and are not kept. The announcement of a completed erasure is not counted."""
        tables = sql("select string_agg(format('%I.%I', n.nspname, k.relname), ',') from pg_attribute a join pg_class k on k.oid = a.attrelid join pg_namespace n on n.oid = k.relnamespace "
                     "where a.attname = 'organization_id' and not a.attisdropped and k.relkind in ('r', 'p') and not k.relispartition and n.nspname not in ('pg_catalog', 'information_schema')").split(",")

        def count(table):
            condition = f"organization_id = '{tenant['id']}'" + (" and type <> 'organization.deleted'" if table == "core.outbox_messages" else "")
            return int(sql(f"select count(*) from {table} where {condition}"))

        return {table: n for table in tables if table not in KEPT and (n := count(table))}

    check(secrets_of(gone) and keys_of(gone) and rows_of(gone).get("users.users"), f"the tenant must have secrets, keys and users before: {secrets_of(gone)} {keys_of(gone)} {rows_of(gone)}")
    held_secrets, held_keys, held_users = secrets_of(held), keys_of(held), rows_of(held)["users.users"]

    owner.sign_in_again()
    status, body = owner.call(f"organizations/{held['id']}/legal-hold", {"reason": "a dispute"}, "PUT")
    check(status == 200, f"setting a hold answered {status}: {body}")
    for tenant in (gone, held):
        for action in ("suspend", "archive", "delete"):
            status, body = owner.call(f"organizations/{tenant['id']}:{action}", {"reason": "closing"}, "POST", f"{action}-{tenant['slug']}")
            check(status == 200, f"{action} answered {status}: {body}")
        recovery.new_mail(tenant["email"], set(), "may be erased on or after")  # FR-RLM-012, before anything is erased

    def status_of(tenant):
        return sql(f"select status || ':' || coalesce((erasure_started_at is not null)::text, '') from organizations.organizations where id='{tenant['id']}'")

    # 1. Erasure off: the grace period passes and nothing happens, but it is counted (AS-RLM-31).
    sql("update organizations.organizations set pending_deletion_at = pending_deletion_at - interval '31 days', delete_after = delete_after - interval '31 days' where status = 'PendingDeletion'")
    wait("two overdue organizations in the metric", lambda: metric("synvro_erasure_organizations_overdue") == 2, 150)
    check(status_of(gone) == status_of(held) == "PendingDeletion:false" and rows_of(gone).get("users.users"), "with erasure off nothing may start")
    print("off: two organizations overdue, nothing started")

    # FR-RLM-013, on the stack: the hosts' own login, with plain SQL, can bring nothing forward.
    def as_hosts(statement):
        command = [console.CLI, "exec", "-i", "-e", "PGPASSWORD", console.container("postgres"), "psql", "-h", "127.0.0.1", "-U", "synvro_app", "synvro", "-v", "ON_ERROR_STOP=1", "-qtA"]
        script = f"BEGIN;\nSET LOCAL ROLE synvro_platform;\n{statement};\nROLLBACK;\n"
        return subprocess.run(command, cwd=console.DIRECTORY, env={**os.environ, "PGPASSWORD": settings()["APP_DB_PASSWORD"]}, input=script, text=True, capture_output=True)

    reached = as_hosts("SELECT 1 FROM organizations.organizations LIMIT 1")
    check(reached.returncode == 0, f"the hosts' login must work, or the refusals below prove nothing: {reached.stderr}")
    for statement in (f"UPDATE organizations.organizations SET delete_after = now() - interval '1 day' WHERE id = '{held['id']}'",
                      f"UPDATE organizations.organizations SET erasure_started_at = now() WHERE id = '{gone['id']}'",
                      f"SELECT organizations.start_erasure('{gone['id']}')",
                      f"UPDATE organizations.organizations SET status = 'Provisioning' WHERE id = '{gone['id']}'",
                      f"DELETE FROM organizations.organizations WHERE id = '{gone['id']}'",
                      # FR-FND-009: nor delete an account, also of the held organization, or the record of a handled event.
                      f"DELETE FROM users.users WHERE organization_id = '{held['id']}'",
                      "DELETE FROM core.consumed_events"):
        refused = as_hosts(statement)
        check(refused.returncode != 0 and "ERROR" in refused.stderr, f"the hosts' login must be refused: {statement}: {refused.stdout} {refused.stderr}")

    # 2. The runbook's switch: a login for synvro_eraser, then the worker alone is recreated. OpenBao in development mode keeps its keys in memory, so no dependency may restart.
    sql(f"alter role synvro_eraser login password '{ERASER_PASSWORD}'")
    connection = f"Host=postgres;Port=5432;Database=synvro;Username=synvro_eraser;Password={ERASER_PASSWORD}"
    with tempfile.NamedTemporaryFile("w", suffix=".yaml", delete=False) as switch:
        switch.write(f'services:\n  worker:\n    environment:\n      SYNVRO_Organizations__Erasure__Enabled: "true"\n      SYNVRO_Database__EraserConnectionString: "{connection}"\n')
    try:
        worker = console.container("worker")
        run(console.CLI, "rm", "-f", worker)
        run(*compose, "-f", switch.name, "up", "-d", "--no-deps", "worker")
    finally:
        os.unlink(switch.name)
    wait("the erasure to wait for the operator", lambda: metric("synvro_erasure_organizations_waiting_for_operator") == 1, 240)
    check(status_of(gone) == "PendingDeletion:true", f"the erasure must have started and not be complete: {status_of(gone)}")
    check(status_of(held) == "PendingDeletion:false" and rows_of(held)["users.users"] == held_users, f"a held organization must not start: {status_of(held)}")
    check("users.users" not in rows_of(gone) and secrets_of(gone) and keys_of(gone), "stored data is erased first, and keys last")
    owner.sign_in_again()
    status, body = owner.call(f"organizations/{gone['id']}:restore", {"reason": "too late"}, "POST", "restore-" + gone["slug"])
    check(status == 409, f"restoring after the start answered {status}: {body}")
    print("on: the free organization waits for the operator, the held one has not started")

    # 3. The operator's step, with the least-privilege token (AS-RLM-39, AS-RLM-40). The policy is given on standard input, the token by the environment only.
    policy = (Path(__file__).resolve().parent.parent / "deploy" / "openbao" / "policies" / "synvro-erasure-operator.hcl").read_text()
    environment = {**os.environ, "BAO_ADDR": "http://127.0.0.1:8200", "BAO_TOKEN": settings()["OPENBAO_DEV_TOKEN"]}
    written = subprocess.run([console.CLI, "exec", "-i", "-e", "BAO_ADDR", "-e", "BAO_TOKEN", console.container("openbao"), "bao", "policy", "write", "synvro-erasure-operator", "-"],
                             cwd=console.DIRECTORY, env=environment, input=policy, text=True, capture_output=True)
    check(written.returncode == 0, f"writing the operator policy failed: {written.stderr}")
    issued = bao("token", "create", "-policy=synvro-erasure-operator", "-no-default-policy", "-ttl=15m", "-format=json")
    check(issued.returncode == 0, f"issuing the operator token failed: {issued.stderr}")
    operator = json.loads(issued.stdout)["auth"]["client_token"]
    environment = {**os.environ, "SYNVRO_Organizations__Erasure__OperatorToken": operator}
    erased = subprocess.run([console.CLI, "exec", "-e", "SYNVRO_Organizations__Erasure__OperatorToken", console.container("worker"), "dotnet", "/app/Synvro.Host.Worker.dll", "erase-secrets", gone["id"]],
                            cwd=console.DIRECTORY, env=environment, text=True, capture_output=True)
    check(erased.returncode == 0 and operator not in erased.stdout + erased.stderr, f"erase-secrets exited {erased.returncode}: {erased.stdout} {erased.stderr}")
    print(erased.stdout.strip().splitlines()[-1])

    # 4. Complete, and nothing left (AS-RLM-32, AS-RLM-40).
    wait("the organization to be Deleted", lambda: sql(f"select status from organizations.organizations where id='{gone['id']}'") in ("", "Deleted"), 240)
    check(sql(f"select count(*) from organizations.organization_tombstones where organization_id='{gone['id']}'") == "1", "there must be a tombstone")
    wait("no row of the organization", lambda: not rows_of(gone), 60)
    check(sql(f"select count(*) from core.outbox_messages where organization_id='{gone['id']}' and type='organization.deleted'") == "1", "the erasure must be announced once")
    check(not secrets_of(gone) and not keys_of(gone), f"secrets or keys are left: {secrets_of(gone)} {keys_of(gone)}")
    check(secrets_of(held) == held_secrets and keys_of(held) == held_keys and rows_of(held)["users.users"] == held_users and status_of(held) == "PendingDeletion:false",
          f"the held organization changed: {status_of(held)} {secrets_of(held)} {keys_of(held)}")
    wait("the erased host to answer 421", lambda: gone["person"].request("/.well-known/openid-configuration")[0] == 421, 60)
    owner.sign_in_again()
    status, body = owner.call("organizations", {"name": "Again", "slug": gone["slug"], "primaryHostname": "again-" + gone["slug"] + ".auth.localhost", "ownerEmail": "again@mail.example"}, "POST", "again-" + gone["slug"])
    check(status in (409, 422), f"the reserved slug answered {status}: {body}")
    check(sql(f"select count(*) from audit.audit_events where scope_key='{gone['id']}'") != "0", "the organization's audit chain is kept")
    check(not sql("select string_agg(h.scope_key, ',') from audit.chain_heads h, lateral audit.verify_chain(h.scope_key) v"), "an audit chain does not hold")
    # (8): the platform's trail holds the start, each of the 12 steps and the completion, and the database's own record of the deletion (FR-RLM-013).
    trail = sql(f"select string_agg(action || ':' || n, ',' order by action) from (select action, count(*) n from audit.audit_events where scope_key='platform' and target_id='{gone['id']}' "
                "and action like 'organization.erasure.%' and outcome='success' group by action) x")
    check(trail == "organization.erasure.complete:1,organization.erasure.deletion_recorded:1,organization.erasure.start:1,organization.erasure.step_completed:12", f"the platform trail holds {trail}")
    check(sql(f"select count(*) from core.outbox_messages where payload::text ilike '%{gone['email']}%'") == "0", "the owner's address is in an event or audit record")
    for name in ("web", "worker"):
        result = run(console.CLI, "logs", console.container(name))
        check(gone["email"] not in result.stdout + result.stderr and ERASER_PASSWORD not in result.stdout + result.stderr, f"an address or the eraser's password is in the {name} log")


def settings():
    return dict(line.split("=", 1) for line in (console.DIRECTORY / ".env").read_text().splitlines() if "=" in line and not line.startswith("#"))


def main():
    subprocess.run([shutil.which("bash") or "bash", (Path(__file__).resolve().parent / "dev-cert.sh").as_posix()], check=True)
    directory = console.DIRECTORY
    context = ssl.create_default_context(cafile=str(directory / "certs" / "dev.crt"))
    compose_owner.OPENER = urllib.request.build_opener(compose_owner.NoRedirect, urllib.request.HTTPSHandler(context=context))
    if not (directory / ".env").exists():
        (directory / ".env").write_text((directory / ".env.example").read_text())
    port = settings().get("SYNVRO_TLS_PORT", "18443")
    console.tls_port = port
    compose_owner.HOST = f"platform.auth.localhost:{port}"
    console.browser_origin = f"https://platform.auth.localhost:{port}"
    with tempfile.NamedTemporaryFile("w", suffix=".yaml", delete=False) as override:
        override.write(f'services:\n  mailpit:\n    ports:\n      - "127.0.0.1:{console.MAILPIT_PORT}:8025"\n')
    compose = [*console.COMPOSE, "-f", override.name]
    try:
        subprocess.run([*compose, "up", "-d", "--build"], cwd=directory, check=True)
        scenario(f"https://127.0.0.1:{port}", compose, settings().get("SYNVRO_WORKER_METRICS_PORT", "19465"))
        print("OK: with erasure off nothing happened; switched on, a deleted organization was erased with a least-privilege operator token and nothing of it is left; "
              "the organization under legal hold was not touched (the 30 day grace period was skipped by moving the deletion's times)")
        return 0
    except Failed as failure:
        print("FAIL:", failure)
        for name in ("worker", "web"):
            found = console.run(console.CLI, "logs", "--tail", "40", console.container(name))
            print(f"--- {name}\n{found.stdout[-4000:]}{found.stderr[-4000:]}")
        return 1
    finally:
        if os.environ.get("KEEP") != "1":
            subprocess.run([*compose, "down", "-v"], cwd=directory, capture_output=True)
        os.unlink(override.name)


if __name__ == "__main__":
    sys.exit(main())
