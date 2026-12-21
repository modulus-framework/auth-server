#!/usr/bin/env python3
"""Rollback rehearsal, scenario A, steps A1 to A3 and A6 (docs/operations/rehearsal-plan-rollback-failover.md; G-44). A dry run: it destroys nothing outside its own Compose project.

A1  the PREVIOUS release (a commit, default 75fbd6d, checked out in a temporary git worktree) is started on new volumes, its first owner enrols an authenticator, a machine client is made.
A2  the CURRENT tree is built and started on the same volumes: its migrator runs, web and worker are replaced. The same checks as at A1 must pass (the upgrade is the baseline).
A3  the images of the PREVIOUS release are started again over the migrated database, with no migrator run (the runbook's first rollback path, `up --no-deps web worker`). Every check is run and its result
    recorded, pass or fail: a failure here is a finding for the runbook, not a failure of the rehearsal.
A6  the seconds from "decision" to "healthy" for A2 and A3.
INCOMPATIBLE=1 runs A4 instead: the same A1 to A3, but "the current tree" is a throwaway worktree of the current commit in which migration sessions/0099 renames the column `sessions.sessions.amr` to `amr_v2` and
the queries that name it (PostgresSessionStore, SessionsPersonalData) are changed to match, so the new release works and the previous images, which read `amr`, cannot. (No column that the previous release
reads and the current one does not exists in the 75fbd6d..HEAD range, so the incompatibility is made in the copy.) The result of A3 is then expected to be a failure, and is recorded as such.
Not in this script (separate approval, plan section 3): A5 the point-in-time restore. No base backup is taken here: nothing is restored.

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
INCOMPATIBLE = os.environ.get("INCOMPATIBLE") == "1"  # A4: the upgrade is a throwaway copy of the current commit with a migration the previous release cannot work with
PROJECT = f"synvro-rehearsal-a{'4' if INCOMPATIBLE else ''}-{STAMP}"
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
    return run(*COMPOSE, "-p", PROJECT, "--env-file", str(ENVIRONMENT), "-f", str(directory / "compose.yaml"), *arguments, cwd=directory, **options)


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

    outcome(results, "readiness", ready)
    outcome(results, "owner signs in with the authenticator (token exchange)", person)
    outcome(results, "machine client's token", machine_token)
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
    check(not worker_logged_retention(), "the rolled-back worker logged event 110, which only the current release has: A3 would not be running the previous code")
    print("A3 runs the previous code: the worker has no retention job (no event 110, which the upgraded worker logged); " + ", ".join(f"{s} {'same image as A1' if image_a3[s] == image_a1[s] else 'a different image from A1 and A2 (rebuilt)'}" for s in image_a3))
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
    try:
        refuse_if_unsafe(port)
        run("git", "-C", str(ROOT), "worktree", "add", "--detach", str(previous_tree), PREVIOUS)
        worktree = True
        commit = run("git", "-C", str(previous_tree), "rev-parse", "--short", "HEAD").stdout.strip()
        current = run("git", "-C", str(ROOT), "rev-parse", "--short", "HEAD").stdout.strip()
        print(f"project {PROJECT}; previous release {commit}; current tree {current} (uncommitted changes in it are part of it)")
        current_tree = ROOT
        if INCOMPATIBLE:
            run("git", "-C", str(ROOT), "worktree", "add", "--detach", str(incompatible_tree), "HEAD")
            print(f"A4: throwaway copy of {current}; renamed amr in {make_incompatible(incompatible_tree)} query lines and added migration 0099")
            current_tree = incompatible_tree
        scenario(previous_tree, current_tree, f"http://127.0.0.1:{port}", port)
        print("\nOK: the rehearsal ran A1 to A3" + (" with an incompatible migration (A4)" if INCOMPATIBLE else " (dry run)") + "; read the A3 results above, they are the findings")
        return 0
    except Failed as failure:
        print("FAIL:", failure)
        return 1
    finally:
        if os.environ.get("KEEP") != "1":
            run(*COMPOSE, "-p", PROJECT, "--env-file", str(ENVIRONMENT), "-f", str(ROOT / "deploy" / "compose" / "compose.yaml"), "down", "-v", cwd=ROOT / "deploy" / "compose", fails=True)
            containers, volumes = project_things(PROJECT)
            print(f"left behind in {PROJECT}: containers {containers or 'none'}, volumes {volumes or 'none'}")
            if worktree:
                run("git", "-C", str(ROOT), "worktree", "remove", "--force", str(previous_tree), fails=True)
            shutil.rmtree(previous_tree, ignore_errors=True)
            if incompatible_tree:
                run("git", "-C", str(ROOT), "worktree", "remove", "--force", str(incompatible_tree), fails=True)
                shutil.rmtree(incompatible_tree, ignore_errors=True)


if __name__ == "__main__":
    sys.exit(main())
