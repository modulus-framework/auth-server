#!/usr/bin/env python3
"""Rollback rehearsal, scenario A, steps A1 to A3 and A6 (docs/operations/rehearsal-plan-rollback-failover.md; G-44). A dry run: it destroys nothing outside its own Compose project.

A1  the PREVIOUS release (a commit, default 75fbd6d, checked out in a temporary git worktree) is started on new volumes, its first owner enrols an authenticator, a machine client is made.
A2  the CURRENT tree is built and started on the same volumes: its migrator runs, web and worker are replaced. The same checks as at A1 must pass (the upgrade is the baseline).
A3  the images of the PREVIOUS release are started again over the migrated database, with no migrator run (the runbook's first rollback path, `up --no-deps web worker`). Every check is run and its result
    recorded, pass or fail: a failure here is a finding for the runbook, not a failure of the rehearsal.
A6  the seconds from "decision" to "healthy" for A2 and A3.
NARROW=1 runs A4b: like INCOMPATIBLE=1, but the throwaway migration sessions/0099 narrows a role: UPDATE on sessions.sessions is taken from synvro_app and given back for the columns revoked_at and token_hash only,
and the copy's TouchAsync no longer updates last_seen_at (it reads instead), so the new release works and the previous images, which update last_seen_at, are refused by PostgreSQL (42501) where they touch a session.
INCOMPATIBLE=1 runs A4 instead: the same A1 to A3, but "the current tree" is a throwaway worktree of the current commit in which migration sessions/0099 renames the column `sessions.sessions.amr` to `amr_v2` and
the queries that name it (PostgresSessionStore, SessionsPersonalData) are changed to match, so the new release works and the previous images, which read `amr`, cannot. (No column that the previous release
reads and the current one does not exists in the 75fbd6d..HEAD range, so the incompatibility is made in the copy.) The result of A3 is then expected to be a failure, and is recorded as such.
RESTORE=1 runs A5 instead of A3 (combine with INCOMPATIBLE=1 for the case the runbook sends to the restore): PostgreSQL of the project archives its WAL (an overlay written by this script), a base backup and a
recovery time are taken after A1, the upgrade A2 is made, then web, worker and database are stopped, the database volume is destroyed and restored with scripts/ops/restore.sh to the recovery time, and the previous
release is started over it. Expected: what was written after the recovery time is gone and the previous release works fully. What it does not cover: OpenBao is not restored (the development one stays; the
real drill is scripts/compose-restore-check.py) and the Valkey volume is kept: OpenBao is never stopped, so it still holds the keys written after the recovery time, which the restored database does not list.

Checks at each step: readiness (and what it says of migrations), sign-in with the authenticator and the token exchange, a machine client's token, the admin API key list, a signing key rotation, audit:verify.
Isolation (plan section 1): its own project `synvro-rehearsal-a-<time>`; refuses to start if a container or volume of the projects `synvro`, `synvro-production` or `synvro-production-check` exists or the web port is
taken; secrets from deploy/compose/.env, shared by both trees; nothing but its own project is removed, by label. KEEP=1 leaves the stack. COMPOSE="podman compose" for Podman. PREVIOUS=<commit> chooses the release.
Standard library only; needs git and a container engine.
"""
import json, os, re, shlex, shutil, socket, subprocess, sys, tempfile, time
from datetime import datetime, timezone
from pathlib import Path

from compose_owner import CALLBACK, OWNER, OWNER_PASSWORD, Browser, Failed, check, exchange, field, start_sign_in, totp

ROOT = Path(__file__).resolve().parent.parent
COMPOSE = shlex.split(os.environ.get("COMPOSE", "docker compose"))
CLI = COMPOSE[0]
PREVIOUS = os.environ.get("PREVIOUS", "75fbd6d")
STAMP = datetime.now(timezone.utc).strftime("%Y%m%d%H%M%S")
NARROW = os.environ.get("NARROW") == "1"  # A4b: the throwaway migration narrows a role grant instead of renaming a column
INCOMPATIBLE = os.environ.get("INCOMPATIBLE") == "1" or NARROW  # A4: the upgrade is a throwaway copy of the current commit with a migration the previous release cannot work with
RESTORE = os.environ.get("RESTORE") == "1"  # A5: instead of A3, restore the database to just before the upgrade and start the previous release over it
PROJECT = f"synvro-rehearsal-a{'4b' if NARROW else '4' if INCOMPATIBLE else ''}{'5' if RESTORE else ''}-{STAMP}"
OVERLAY = []  # A5: the path of the Compose file that archives the database's WAL
FORBIDDEN = {"synvro", "synvro-production", "synvro-production-check"}
ENVIRONMENT = ROOT / "deploy" / "compose" / ".env"
LAST_STEP = [0]


def run(*arguments, cwd=None, fails=False, **options):
    result = subprocess.run(arguments, cwd=cwd, text=True, capture_output=True, **options)
    if result.returncode != 0 and not fails:
        raise Failed(f"{' '.join(arguments)[:200]} failed ({result.returncode}): {result.stderr[-800:]}")
    return result


def project_things(project):
    """Containers and volumes of one Compose project, found by label only."""
    label = f"label=com.docker.compose.project={project}"
    containers = run(CLI, "ps", "-a", "--filter", label, "--format", "{{.Names}}").stdout.split()
    volumes = run(CLI, "volume", "ls", "--filter", label, "--format", "{{.Name}}").stdout.split()
    return containers, volumes


def refuse_if_unsafe(port):
    for name in sorted(FORBIDDEN):
        containers, volumes = project_things(name)
        check(not containers and not volumes, f"refusing to start: the project {name} has {containers + volumes}; the rehearsal never runs next to it")
    with socket.socket() as probe:
        probe.settimeout(1)
        check(probe.connect_ex(("127.0.0.1", int(port))) != 0, f"refusing to start: port {port} is taken")


def compose_in(tree, *arguments, **options):
    directory = tree / "deploy" / "compose"
    overlay = ["-f", OVERLAY[0]] if OVERLAY else []
    return run(*COMPOSE, "-p", PROJECT, "--env-file", str(ENVIRONMENT), "-f", str(directory / "compose.yaml"), *overlay, *arguments, cwd=directory, **options)


def container(service):
    names = run(CLI, "ps", "-a", "--filter", f"label=com.docker.compose.project={PROJECT}", "--filter", f"label=com.docker.compose.service={service}", "--format", "{{.Names}}").stdout.split()
    check(names, f"no container for {service} in {PROJECT}")
    return names[0]


def images():
    """The image ids the web and worker containers run: what shows that a step really replaced the code."""
    return {service: run(CLI, "inspect", "--format", "{{.Image}}", container(service)).stdout.strip() for service in ("web", "worker")}


def worker_logged_retention():
    """Event 110 (OperationalRetention) exists only in the current release: it shows which code a worker runs."""
    logs = run(CLI, "logs", container("worker"), fails=True)
    return "OperationalRetention[110]" in logs.stdout + logs.stderr


def sql(query):
    return run(CLI, "exec", "-i", container("postgres"), "psql", "-U", "synvro_migrator", "synvro", "-tA", "-v", "ON_ERROR_STOP=1", "-c", query).stdout.strip()


def wait(what, probe, seconds=180):
    last = None
    for _ in range(seconds):
        try:
            value = probe()
            if value:
                return value
        except (Failed, OSError, subprocess.SubprocessError) as error:
            last = error
        time.sleep(1)
    raise Failed(f"timed out waiting for {what}" + (f" ({last})" if last else ""))


def fresh_totp(key):
    """The authenticator accepts a code once per 30 second step: wait for the next step after the last one used."""
    while int(time.time() // 30) <= LAST_STEP[0]:
        time.sleep(1)
    LAST_STEP[0] = int(time.time() // 30)
    return totp(key)


def enrol_owner(base):
    """First sign-in: the owner must enrol an authenticator (AS-PLT-06). Returns its key."""
    owner, verifier, return_url, status, page = start_sign_in(base, OWNER, OWNER_PASSWORD)
    match = re.search(r"<strong>Key</strong><br><code>([A-Z2-7 ]+)</code>", page)
    check(status == 200 and match, f"the owner must be made to enrol ({status}): {page[-400:]}")
    key = match.group(1).replace(" ", "")
    status, _, answer = owner.request("/auth/login/enroll", {"code": fresh_totp(key), "return_url": return_url, "csrf": field(page, "csrf")})
    check(status == 200 and "__Host-synvro_session" in owner.cookies, f"enrolment answered {status}: {answer[-400:]}")
    exchange(owner, verifier, return_url)
    return key


def sign_in(base, key):
    owner, verifier, return_url, status, page = start_sign_in(base, OWNER, OWNER_PASSWORD)
    check(status == 200, f"the password page answered {status}")
    status, _, answer = owner.request("/auth/login/mfa", {"code": fresh_totp(key), "return_url": return_url, "csrf": field(page, "csrf")})
    check(status in (302, 303), f"the second step answered {status}: {answer[-300:]}")
    return exchange(owner, verifier, return_url)


def outcome(results, name, probe):
    """One check, its result recorded whatever it is."""
    try:
        detail = probe()
        results.append((name, True, detail or ""))
    except Exception as error:  # a finding, not a crash: the rehearsal records what the old code does
        results.append((name, False, str(error)[:300].replace("\n", " ")))


def checks(base, key, organization, machine, step):
    results = []
    state = {}

    def ready():
        status, _, body = Browser(base).request("/health/ready")
        components = {c["name"]: c["status"] for c in json.loads(body).get("components", [])} if body.startswith("{") else {}
        check(status == 200 and '"status":"up"' in body, f"readiness answered {status}: {body[:200]}")
        return f"migrations {components.get('migrations', '?')}"

    def person():
        state["token"] = sign_in(base, key)
        return "signed in with the authenticator, token issued"

    def machine_token():
        status, _, body = Browser(base).request("/connect/token", {"grant_type": "client_credentials", "client_id": machine["client"], "client_secret": machine["secret"], "scope": "admin"})
        check(status == 200, f"the machine token answered {status}: {body[:200]}")
        return "issued"

    def admin(method, path, body=None):
        headers = {"Authorization": "Bearer " + state["token"], "Idempotency-Key": f"rehearsal-{step}-{abs(hash(path)) % 10**6}"}
        return Browser(base).request(f"/admin/v1/organizations/{organization}/{path}", body=body, headers=headers, method=method) if body is not None else Browser(base).request(f"/admin/v1/organizations/{organization}/{path}", headers=headers, method=method)

    def key_list():
        status, _, body = admin("GET", "keys")
        check(status == 200, f"the key list answered {status}: {body[:200]}")
        return f"{len(json.loads(body)['items'])} keys"

    def rotate():
        status, _, body = admin("POST", "keys:rotate", {"reason": f"rehearsal {step}", "purpose": "signing"})
        check(status == 200, f"rotation answered {status}: {body[:200]}")
        return "a new signing key is active"

    def audit():
        headers = {"Authorization": "Bearer " + state["token"]}
        status, _, body = Browser(base).request("/admin/v1/audit:verify", body={}, headers=headers, method="POST")
        check(status == 200, f"audit:verify answered {status}: {body[:200]}")
        answer = json.loads(body)
        check(answer["verified"], f"the chain is not verified: {body[:200]}")
        return f"verified, {answer['eventsChecked']} records, anchorMatch {answer['anchorMatch']}"

    def session_reuse():
        """The session of a person is used again after more than a minute: the release writes last_seen_at (the touch, Sessions.cs). The age is set in SQL, not waited for."""
        owner, verifier, return_url, status, page = start_sign_in(base, OWNER, OWNER_PASSWORD)
        check(status == 200, f"the password page answered {status}")
        status, _, answer = owner.request("/auth/login/mfa", {"code": fresh_totp(key), "return_url": return_url, "csrf": field(page, "csrf")})
        check(status in (302, 303), f"the second step answered {status}: {answer[-300:]}")
        sql("update sessions.sessions set last_seen_at = now() - interval '5 minutes' where revoked_at is null")
        status, headers, answer = owner.request(return_url)
        check(status in (302, 303) and headers.get("Location", "").startswith(CALLBACK), f"using the session again answered {status}: {answer[-300:]}")
        return "the session of a person was used again after its last use was backdated by 5 minutes"

    outcome(results, "readiness", ready)
    outcome(results, "owner signs in with the authenticator (token exchange)", person)
    outcome(results, "machine client's token", machine_token)
    outcome(results, "an existing session used again after a minute (touch)", session_reuse)
    if "token" in state:
        outcome(results, "admin API: key list", key_list)
        outcome(results, "admin API: signing key rotation", rotate)
        outcome(results, "audit:verify", audit)
    else:
        for name in ("admin API: key list", "admin API: signing key rotation", "audit:verify"):
            results.append((name, False, "not run: no token"))
    return results


def show(step, results):
    print(f"\n{step}")
    for name, ok, detail in results:
        print(f"  {'PASS' if ok else 'FAIL'}  {name}: {detail}")


def scenario(previous_tree, current_tree, base, port):
    timings, report = {}, {}
    migrations = lambda: set(sql("select id from core.schema_migrations").split())

    # A1: the previous release, new volumes, seeded.
    started = time.time()
    compose_in(previous_tree, "up", "-d", "--build")
    wait("the previous release to be ready", lambda: '"status":"up"' in Browser(base).request("/health/ready")[2])
    timings["A1 previous release up (build and start)"] = time.time() - started
    setup = wait("the setup token", lambda: run(CLI, "exec", container("web"), "dotnet", "Synvro.Host.Web.dll", "setup-token", fails=True).stdout.strip(), 60)
    status, _, body = Browser(base).request("/setup/owner", body={"setupToken": setup, "email": OWNER, "displayName": "Owner", "password": OWNER_PASSWORD})
    check(status == 201, f"setup answered {status}: {body}")
    wait("an Active platform organization", lambda: sql("select status from organizations.organizations where slug='platform'") == "Active")
    organization = sql("select id from organizations.organizations where slug='platform'")
    key = enrol_owner(base)
    token = sign_in(base, key)
    status, _, body = Browser(base).request(f"/admin/v1/organizations/{organization}/applications", body={"name": "Rehearsal bot", "type": "m2m", "scopes": ["admin"]},
                                           headers={"Authorization": "Bearer " + token, "Idempotency-Key": "rehearsal-bot"}, method="POST")
    check(status == 201, f"the machine client was not made: {status} {body[:200]}")
    made = json.loads(body)
    machine = {"client": made["application"]["clientId"], "secret": made["clientSecret"]}
    before = migrations()
    image_a1 = images()
    report["A1 previous release"] = checks(base, key, organization, machine, "A1")
    show("A1 previous release " + PREVIOUS, report["A1 previous release"])
    check(all(ok for _, ok, _ in report["A1 previous release"]), "the previous release must pass its own checks before anything is upgraded")
    if RESTORE:
        base_backup = run(CLI, "exec", "-u", "postgres", "-e", "BACKUP_DIR=/backup", "-e", "PGUSER=synvro_migrator", container("postgres"), "sh", "/ops/backup.sh", "postgres").stdout.strip().splitlines()[-1]
        time.sleep(2)
        until = sql("select to_char(clock_timestamp() at time zone 'utc', 'YYYY-MM-DD HH24:MI:SS.US') || '+00'")
        audit_at_target = sql("select count(*) from audit.audit_events")
        time.sleep(2)
        print(f"A5 base backup {base_backup}; recovery time {until}, {audit_at_target} audit events")

    # A2: the current tree over the same volumes.
    started = time.time()
    compose_in(current_tree, "up", "-d", "--build")
    wait("the new release to be ready", lambda: '"status":"up"' in Browser(base).request("/health/ready")[2])
    timings["A2 upgrade: build, migrate, replace web and worker, ready"] = time.time() - started
    after = migrations()
    added = sorted(after - before)
    image_a2 = images()
    wait("the current worker to log its retention run (event 110)", worker_logged_retention, 90)
    check(all(image_a2[s] != image_a1[s] for s in image_a1), f"the upgrade must replace the web and worker images, or A2 proves nothing: {image_a1} then {image_a2}")
    report["A2 upgraded release"] = checks(base, key, organization, machine, "A2")
    show(f"A2 current tree; migrations applied by the upgrade: {', '.join(added) or 'none'}", report["A2 upgraded release"])
    check(all(ok for _, ok, _ in report["A2 upgraded release"]), "the upgraded release must pass the same checks")

    if RESTORE:
        key_list_a2 = next(detail for name, ok, detail in report["A2 upgraded release"] if name == "admin API: key list")
        restore_scenario(previous_tree, current_tree, base, key, organization, machine, base_backup, until, before, audit_at_target, report, timings, key_list_a2)
        print("\nA6 seconds from decision to healthy")
        for name, seconds in timings.items():
            print(f"  {seconds:6.0f} s  {name}")
        return report, added

    # A3: the previous images over the migrated schema, the migrator not run.
    started = time.time()
    compose_in(previous_tree, "up", "-d", "--build", "--no-deps", "web", "worker")
    ready_again = None
    try:
        ready_again = wait("the rolled-back release to be ready", lambda: '"status":"up"' in Browser(base).request("/health/ready")[2], 120)
    except Failed as error:
        print("A3: the rolled-back release did not become ready:", error)
    timings["A3 rollback of the images: build, replace web and worker, ready" + ("" if ready_again else " (never ready)")] = time.time() - started
    image_a3 = images()
    print(f"\nimage ids  A1 {image_a1}\n           A2 {image_a2}\n           A3 {image_a3}")
    check(all(image_a3[s] != image_a2[s] for s in image_a2), "the rollback must replace the web and worker images, or A3 proves nothing")
    time.sleep(20)  # the current worker logs event 110 within seconds of its start
    # The same image ids as A1 prove the previous code. Event 110 proves it only for a previous release older than the retention job (the default, 75fbd6d); a later one has it too.
    same_as_a1 = all(image_a3[s] == image_a1[s] for s in image_a1)
    check(same_as_a1 or not worker_logged_retention(), "the rolled-back worker logged event 110, which only the current release has: A3 would not be running the previous code")
    print("A3 runs the previous code: " + ("the images are those of A1; " if same_as_a1 else "the worker has no retention job (no event 110, which the upgraded worker logged); ") + ", ".join(f"{s} {'same image as A1' if image_a3[s] == image_a1[s] else 'a different image from A1 and A2 (rebuilt)'}" for s in image_a3))
    report["A3 rolled-back release"] = checks(base, key, organization, machine, "A3")
    show("A3 previous images over the upgraded database, no migrator run", report["A3 rolled-back release"])
    for service in ("web", "worker"):
        logs = run(CLI, "logs", "--tail", "400", container(service), fails=True)
        errors = [line for line in (logs.stdout + logs.stderr).splitlines() if re.search(r"^\s*(fail|crit):|exception|permission denied|\berror\b", line, re.I) and "libgssapi" not in line and not re.search(r"\b0 failed\b", line)]
        print(f"\nA3 first errors in the {service} log ({len(errors)} lines match):")
        for line in errors[:6]:
            print("  " + line[:260])
    print("\nA6 seconds from decision to healthy")
    for name, seconds in timings.items():
        print(f"  {seconds:6.0f} s  {name}")
    return report, added


def write_overlay(directory):
    """A5: WAL archiving for the project's PostgreSQL only, like deploy/compose/compose.backup.yaml, which also changes OpenBao and is not used here."""
    ops = (ROOT / "scripts" / "ops").as_posix()
    path = Path(directory) / "archive.yaml"
    path.write_text(f"""services:
  postgres:
    entrypoint: ["sh", "-c", "mkdir -p /backup/wal /backup/base && chown postgres:postgres /backup/wal /backup/base && exec docker-entrypoint.sh \\"$$0\\" \\"$$@\\""]
    command: ["postgres", "-c", "wal_level=replica", "-c", "archive_mode=on", "-c", "archive_timeout=240", "-c", "archive_command=sh /ops/archive-wal.sh \\"%p\\" \\"%f\\" /backup/wal"]
    volumes:
      - backups:/backup
      - {ops}:/ops:ro
volumes:
  backups:
""", encoding="utf-8")
    return path.as_posix()


def restore_scenario(previous_tree, current_tree, base, key, organization, machine, base_backup, until, before, audit_at_target, report, timings, key_list_a2):
    """A5: after the upgrade, destroy the database and restore it to `until`, then start the previous release."""
    segment = sql("select pg_walfile_name(pg_switch_wal())")
    wait("the WAL segment in the archive", lambda: sql(f"select coalesce(last_archived_wal >= '{segment}', false) from pg_stat_archiver") == "t", 120)
    audit_now = sql("select count(*) from audit.audit_events")
    check(int(audit_now) > int(audit_at_target), "the upgrade must have written audit events after the recovery time, or A5 proves nothing")
    started = time.time()
    # Only web, worker and the database go: the development OpenBao keeps its data in memory, so taking it down would lose every key (it stands for an OpenBao that survived; the full drill is compose-restore-check.py).
    compose_in(current_tree, "stop", "web", "worker", "postgres")
    # Through the engine, not Compose: podman-compose has no `rm`. The migrator's container goes before the database it depends on, or Podman refuses.
    for service in ("web", "worker", "migrate", "postgres"):
        run(CLI, "rm", "-f", container(service))
    run(CLI, "volume", "rm", f"{PROJECT}_pgdata")
    print(f"\nA5 destroyed the database volume; restoring to {until} (audit events {audit_now} before, {audit_at_target} at the recovery time)")
    compose_in(previous_tree, "run", "--rm", "--no-deps", "--user", "root", "--entrypoint", "sh", "postgres", "-c",
               f"mkdir -p /var/lib/postgresql/data && chown postgres:postgres /var/lib/postgresql/data && su postgres -c \"sh /ops/restore.sh postgres '{base_backup}' /backup/wal /var/lib/postgresql/data '{until}'\"")
    compose_in(previous_tree, "up", "-d", "--build")
    wait("the end of recovery", lambda: sql("select pg_is_in_recovery()") == "f", 180)
    wait("the previous release to be ready", lambda: '"status":"up"' in Browser(base).request("/health/ready")[2], 180)
    timings["A5 restore to the recovery time, previous release started and ready"] = time.time() - started
    restored = sql("select count(*) from audit.audit_events")
    check(restored == audit_at_target, f"after the restore the database must hold the audit events of the recovery time ({audit_at_target}), it holds {restored}")
    check(set(sql("select id from core.schema_migrations").split()) == before, "the restored database must have exactly the migrations of the previous release")
    print(f"A5 restored database: {restored} audit events (the recovery time's), the migrations of the previous release; the data written by the upgrade is gone, as expected")
    results = checks(base, key, organization, machine, "A5")
    listed = [detail for name, ok, detail in results if name == "admin API: key list"]
    outcome(results, "keys written after the recovery time are gone", lambda: check(listed and listed[0] == key_list_a2, f"key list {listed} is not the one of the recovery time ({key_list_a2})") or listed[0])
    report["A5 restored, previous release"] = results
    show("A5 previous release over the restored database", results)


def make_narrowed(tree):
    """A4b: in a throwaway worktree, take UPDATE on sessions.sessions from synvro_app except for the two columns the current release still updates, and stop the current release updating last_seen_at."""
    sql_dir = tree / "src/Modules/Sessions/Synvro.Modules.Sessions.Infrastructure/Migrations/Sql"
    (sql_dir / "0099_rehearsal_narrowed.sql").write_text("-- Throwaway migration of the A4b rehearsal: the previous release updates last_seen_at.\nREVOKE UPDATE ON sessions.sessions FROM synvro_app;\nGRANT UPDATE (revoked_at, token_hash) ON sessions.sessions TO synvro_app;\n", encoding="utf-8")
    path = tree / "src/Modules/Sessions/Synvro.Modules.Sessions.Infrastructure/PostgresSessionStore.cs"
    text = path.read_text(encoding="utf-8")
    old = "UPDATE sessions.sessions SET last_seen_at = @now WHERE id = @id AND revoked_at IS NULL"
    check(text.count(old) == 1, "the touch query was not found exactly once in the copy")
    path.write_text(text.replace(old, "SELECT 1 FROM sessions.sessions WHERE id = @id AND @now IS NOT NULL AND revoked_at IS NULL"), encoding="utf-8")


def make_incompatible(tree):
    """A4: in a throwaway worktree, rename sessions.sessions.amr and the queries that name it. Nothing of this is committed."""
    sql_dir = tree / "src/Modules/Sessions/Synvro.Modules.Sessions.Infrastructure/Migrations/Sql"
    (sql_dir / "0099_rehearsal_incompatible.sql").write_text("-- Throwaway migration of the A4 rehearsal: the previous release reads amr.\nALTER TABLE sessions.sessions RENAME COLUMN amr TO amr_v2;\n", encoding="utf-8")
    changed = 0
    for name, only_lines in (("PostgresSessionStore.cs", None), ("SessionsPersonalData.cs", None)):
        path = tree / "src/Modules/Sessions/Synvro.Modules.Sessions.Infrastructure" / name
        text = path.read_text(encoding="utf-8")
        lines = []
        for line in text.split("\n"):
            if re.search(r"(SELECT|INSERT INTO)", line) and re.search(r"(?<![@\"])\bamr\b(?!\")", line):
                line = re.sub(r"(?<![@\"])\bamr\b(?!\")", "amr_v2", line)
                changed += 1
            lines.append(line)
        path.write_text("\n".join(lines), encoding="utf-8")
    check(changed >= 4, f"expected to rename amr in at least 4 query lines of the copy, changed {changed}")
    return changed


def main():
    check(ENVIRONMENT.exists(), f"{ENVIRONMENT} must exist (copy .env.example)")
    settings = dict(line.split("=", 1) for line in ENVIRONMENT.read_text().splitlines() if "=" in line and not line.startswith("#"))
    port = settings.get("SYNVRO_WEB_PORT", "18080")
    os.environ["ADMIN_SIGN_IN_REDIRECT_URI"] = CALLBACK
    previous_tree = Path(tempfile.mkdtemp(prefix="synvro-previous-"))
    incompatible_tree = Path(tempfile.mkdtemp(prefix="synvro-incompatible-")) if INCOMPATIBLE else None
    worktree = False
    overlay_directory = tempfile.mkdtemp(prefix="synvro-overlay-")
    try:
        refuse_if_unsafe(port)
        if RESTORE:
            OVERLAY.append(write_overlay(overlay_directory))
        run("git", "-C", str(ROOT), "worktree", "add", "--detach", str(previous_tree), PREVIOUS)
        worktree = True
        commit = run("git", "-C", str(previous_tree), "rev-parse", "--short", "HEAD").stdout.strip()
        current = run("git", "-C", str(ROOT), "rev-parse", "--short", "HEAD").stdout.strip()
        print(f"project {PROJECT}; previous release {commit}; current tree {current} (uncommitted changes in it are part of it)")
        current_tree = ROOT
        if INCOMPATIBLE:
            run("git", "-C", str(ROOT), "worktree", "add", "--detach", str(incompatible_tree), "HEAD")
            if NARROW:
                make_narrowed(incompatible_tree)
                print(f"A4b: throwaway copy of {current}; migration 0099 narrows UPDATE on sessions.sessions to revoked_at and token_hash, touch no longer writes last_seen_at")
            else:
                print(f"A4: throwaway copy of {current}; renamed amr in {make_incompatible(incompatible_tree)} query lines and added migration 0099")
            current_tree = incompatible_tree
        scenario(previous_tree, current_tree, f"http://127.0.0.1:{port}", port)
        print("\nOK: the rehearsal ran " + ("A1, A2 and A5" if RESTORE else "A1 to A3") + (" with an incompatible migration (A4)" if INCOMPATIBLE else " (dry run)") + "; read the A3 results above, they are the findings")
        return 0
    except Failed as failure:
        print("FAIL:", failure)
        return 1
    finally:
        if os.environ.get("KEEP") != "1":
            run(*COMPOSE, "-p", PROJECT, "--env-file", str(ENVIRONMENT), "-f", str(ROOT / "deploy" / "compose" / "compose.yaml"), *(["-f", OVERLAY[0]] if OVERLAY else []), "down", "-v", cwd=ROOT / "deploy" / "compose", fails=True)
            containers, volumes = project_things(PROJECT)
            print(f"left behind in {PROJECT}: containers {containers or 'none'}, volumes {volumes or 'none'}")
            if worktree:
                run("git", "-C", str(ROOT), "worktree", "remove", "--force", str(previous_tree), fails=True)
            shutil.rmtree(previous_tree, ignore_errors=True)
            shutil.rmtree(overlay_directory, ignore_errors=True)
            if incompatible_tree:
                run("git", "-C", str(ROOT), "worktree", "remove", "--force", str(incompatible_tree), fails=True)
                shutil.rmtree(incompatible_tree, ignore_errors=True)


if __name__ == "__main__":
    sys.exit(main())
