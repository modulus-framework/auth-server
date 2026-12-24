#!/usr/bin/env python3
"""Rehearsal, scenario A7: a rolling upgrade and a rolling rollback of three web instances behind HAProxy (docs/operations/rehearsal-plan-rollback-failover.md; G-44).
Own Compose project `synvro-rehearsal-r-<time>`; refuses to run next to the projects synvro, synvro-production and synvro-production-check. Standard library only.

R1  the previous release (PREVIOUS=<commit>, default as in compose-rollback-rehearsal.py) on three web instances and a worker, seeded (owner, authenticator, a machine client).
R2  the current tree is built, its migrator runs, then web instance 1, 2 and 3 are replaced one at a time (stop, remove, create from the new image, wait until healthy) and the worker last.
    The cluster is mixed after the first and second step. After every step: a person signs in twice and the tokens are used on six requests in a row (the proxy takes turns, so every
    instance, old and new, sees them), the machine client's token is issued, readiness. A traffic thread asks for a machine token about 40 times a minute (the endpoint allows 60 a minute per client) the whole time; every
    answer is counted by outcome and time, without any retry.
R3  the previous images are built again and the same is done backwards (worker first, then web 1 to 3), over the migrated database.
End: the checks of compose-rollback-rehearsal.py on the rolled-back cluster, and the traffic result. A finding is a result: the script prints it and fails only on what could not run.
Not shown: load, an upgrade with a migration the old code cannot work with (A4), the proxy's behaviour under real traffic volumes, several workers. KEEP=1 leaves the stack.
"""
import importlib.util, json, os, re, shutil, ssl, subprocess, sys, tempfile, threading, time, urllib.error, urllib.parse, urllib.request
from pathlib import Path

HERE = Path(__file__).resolve().parent
spec = importlib.util.spec_from_file_location("rr", HERE / "compose-rollback-rehearsal.py")
rr = importlib.util.module_from_spec(spec)
spec.loader.exec_module(rr)
import compose_owner
from compose_owner import CALLBACK, OWNER, OWNER_PASSWORD, Browser, Failed, check

rr.PROJECT = f"synvro-rehearsal-r-{rr.STAMP}"
PROJECT, CLI, ROOT = rr.PROJECT, rr.CLI, rr.ROOT
FILES = ["compose.yaml", "compose.console.yaml", "compose.haproxy.yaml", "compose.scale.yaml"]
INSTANCES = 3


def compose_in(tree, *arguments, **options):
    directory = tree / "deploy" / "compose"
    files = [item for name in FILES for item in ("-f", str(directory / name))]
    return rr.run(*rr.COMPOSE, "-p", PROJECT, "--env-file", str(rr.ENVIRONMENT), *files, *arguments, cwd=directory, **options)


def replicas():
    names = rr.run(CLI, "ps", "-a", "--filter", f"label=com.docker.compose.project={PROJECT}", "--filter", "label=com.docker.compose.service=web", "--format", "{{.Names}}").stdout.split()
    return sorted(names, key=lambda name: int(re.split("[-_]", name)[-1]))  # Docker Compose names them web-1, podman-compose web_1


def image_of(name):
    return rr.run(CLI, "inspect", "--format", "{{.Image}}", name).stdout.strip()


def built_image(service):
    name = f"{PROJECT}-{service}"  # Docker Compose; podman-compose writes an underscore
    if rr.run(CLI, "image", "inspect", name, fails=True).returncode != 0:
        name = f"{PROJECT}_{service}"
    return rr.run(CLI, "image", "inspect", "--format", "{{.Id}}", name).stdout.strip()


def container_id(name):
    return rr.run(CLI, "inspect", "--format", "{{.Id}}", name).stdout.strip()


def healthy(name):
    return rr.run(CLI, "inspect", "--format", "{{.State.Health.Status}}", name, fails=True).stdout.strip() == "healthy"


class Traffic(threading.Thread):
    """Machine-token requests through the proxy with no retry: what a client would see while instances are replaced."""

    def __init__(self, base, machine):
        super().__init__(daemon=True)
        self.base, self.machine, self.stop, self.log = base, machine, False, []

    def run(self):
        form = urllib.parse.urlencode({"grant_type": "client_credentials", "client_id": self.machine["client"], "client_secret": self.machine["secret"], "scope": "admin"}).encode()
        while not self.stop:
            started = time.time()
            try:
                request = urllib.request.Request(self.base + "/connect/token", data=form, method="POST", headers={"Host": compose_owner.HOST, "Content-Type": "application/x-www-form-urlencoded"})
                try:
                    status = compose_owner.OPENER.open(request, timeout=10).status
                except urllib.error.HTTPError as error:
                    status = error.code
                outcome = str(status)
            except Exception as error:  # a connection that failed is part of the result
                outcome = type(error.reason).__name__ if isinstance(error, urllib.error.URLError) else type(error).__name__
            self.log.append((started, outcome))
            time.sleep(1.5)

    def summary(self, since=0.0):
        counts = {}
        for at, outcome in self.log:
            if at >= since:
                counts[outcome] = counts.get(outcome, 0) + 1
        return counts


def cluster_checks(base, key, organization, machine, step):
    """The checks of the rollback rehearsal; its readiness check goes through the proxy, which does not publish /health/ready: here every instance's own health check stands in."""
    results = [r for r in rr.checks(base, key, organization, machine, step) if r[0] != "readiness"]
    states = {n: rr.run(CLI, "inspect", "--format", "{{.State.Health.Status}}", n, fails=True).stdout.strip() for n in replicas()}
    results.insert(0, ("every web instance healthy (container health check)", all(v == "healthy" for v in states.values()), str(states)))
    return results


def mixed_checks(base, key, organization, machine, label, problems):
    """Tokens and sessions that cross releases: a person signs in (some instance issues the token), the token is used on every instance."""
    notes = []
    for attempt in (1, 2):
        try:
            token = rr.sign_in(base, key)
            statuses = []
            for _ in range(6):
                status, _, body = Browser(base).request(f"/admin/v1/organizations/{organization}/keys", headers={"Authorization": "Bearer " + token})
                statuses.append(status)
            ok = all(s == 200 for s in statuses)
            notes.append(f"sign-in {attempt}: token used on 6 requests -> {statuses}")
            if not ok:
                problems.append(f"{label}: a token issued by one instance was refused by another: {statuses}")
        except Exception as error:
            notes.append(f"sign-in {attempt}: {str(error)[:200]}")
            problems.append(f"{label}: sign-in {attempt} failed: {str(error)[:200]}")
    try:
        status, _, body = Browser(base).request("/connect/token", {"grant_type": "client_credentials", "client_id": machine["client"], "client_secret": machine["secret"], "scope": "admin"})
        notes.append(f"machine token {status}")
        if status != 200:
            problems.append(f"{label}: machine token answered {status}: {body[:150]}")
    except Exception as error:
        problems.append(f"{label}: machine token failed: {str(error)[:200]}")
    print(f"  {label}: " + "; ".join(notes))


def replace_web(tree, old_image, traffic, timings):
    """Replaces the first instance that still runs old_image. The new container may get a new number (Docker Compose) or the old one (podman-compose), so it is found by its id."""
    before = replicas()
    name = next(n for n in before if image_of(n) == old_image)
    known = {container_id(n) for n in before}
    since = time.time()
    rr.run(CLI, "stop", name)
    rr.run(CLI, "rm", name)
    compose_in(tree, "up", "-d", "--no-deps", "--no-recreate", "--scale", f"web={INSTANCES}", "web")
    created = [n for n in replicas() if container_id(n) not in known]
    check(len(created) == 1, f"one new instance was expected after replacing {name}: {created}")
    rr.wait(f"{created[0]} to be healthy", lambda: healthy(created[0]), 180)
    # The proxy's own health check (2 s, rise 2) must have taken it back before the next instance goes.
    time.sleep(6)
    seconds = time.time() - since
    timings.append((f"{name} -> {created[0]}", seconds))
    summary = traffic.summary(since)
    print(f"  replaced {name} by {created[0]} in {seconds:.0f} s; machine-token requests meanwhile: {summary}")
    return summary


def main():
    check(rr.ENVIRONMENT.exists(), f"{rr.ENVIRONMENT} must exist (copy .env.example)")
    settings = dict(line.split("=", 1) for line in rr.ENVIRONMENT.read_text().splitlines() if "=" in line and not line.startswith("#"))
    port = settings.get("SYNVRO_TLS_PORT", "18443")
    os.environ["ADMIN_SIGN_IN_REDIRECT_URI"] = CALLBACK
    os.environ["SCALE_CONSOLE"] = "false"
    subprocess.run([shutil.which("bash") or "bash", (ROOT / "scripts" / "dev-cert.sh").as_posix()], check=True)
    context = ssl.create_default_context(cafile=str(ROOT / "deploy" / "compose" / "certs" / "dev.crt"))
    compose_owner.OPENER = urllib.request.build_opener(compose_owner.NoRedirect, urllib.request.HTTPSHandler(context=context))
    compose_owner.HOST = f"platform.auth.localhost:{port}"
    base = f"https://127.0.0.1:{port}"
    previous_tree = Path(tempfile.mkdtemp(prefix="synvro-previous-"))
    worktree, traffic = False, None
    problems, timings = [], []
    try:
        rr.refuse_if_unsafe(port)
        rr.run("git", "-C", str(ROOT), "worktree", "add", "--detach", str(previous_tree), rr.PREVIOUS)
        worktree = True
        shutil.copytree(ROOT / "deploy" / "compose" / "certs", previous_tree / "deploy" / "compose" / "certs")
        previous = rr.run("git", "-C", str(previous_tree), "rev-parse", "--short", "HEAD").stdout.strip()
        current = rr.run("git", "-C", str(ROOT), "rev-parse", "--short", "HEAD").stdout.strip()
        print(f"project {PROJECT}; previous release {previous}; current tree {current} (uncommitted changes in it are part of it)")

        # R1
        compose_in(previous_tree, "up", "-d", "--build", "--scale", f"web={INSTANCES}")
        previous_image = built_image("web")
        rr.wait("three healthy web instances", lambda: len(replicas()) == INSTANCES and all(healthy(n) for n in replicas()), 240)
        rr.wait("the proxy to serve", lambda: compose_owner.OPENER and Browser(base).request("/health/live")[0] == 200, 120)
        def setup():
            for name in replicas():
                result = rr.run(CLI, "exec", name, "dotnet", "Synvro.Host.Web.dll", "setup-token", fails=True)
                if result.returncode == 0 and result.stdout.strip():
                    status, _, body = Browser(base).request("/setup/owner", body={"setupToken": result.stdout.strip(), "email": OWNER, "displayName": "Owner", "password": OWNER_PASSWORD})
                    if status == 201:
                        return True
            return False
        rr.wait("the first-run setup", setup, 60)
        rr.wait("an Active platform organization", lambda: rr.sql("select status from organizations.organizations where slug='platform'") == "Active")
        organization = rr.sql("select id from organizations.organizations where slug='platform'")
        key = rr.enrol_owner(base)
        token = rr.sign_in(base, key)
        status, _, body = Browser(base).request(f"/admin/v1/organizations/{organization}/applications", body={"name": "Rehearsal bot", "type": "m2m", "scopes": ["admin"]},
                                               headers={"Authorization": "Bearer " + token, "Idempotency-Key": "rehearsal-bot"}, method="POST")
        check(status == 201, f"the machine client was not made: {status} {body[:200]}")
        made = json.loads(body)
        machine = {"client": made["application"]["clientId"], "secret": made["clientSecret"]}
        check(all(image_of(n) == previous_image for n in replicas()), "R1: every instance must run the previous image")
        before = set(rr.sql("select id from core.schema_migrations").split())
        r1 = cluster_checks(base, key, organization, machine, "R1")
        rr.show(f"R1 previous release {previous}, three instances", r1)
        check(all(ok for _, ok, _ in r1), "the previous release must pass its own checks first")

        # R2
        print("\nR2 rolling upgrade")
        started = time.time()
        compose_in(ROOT, "build", "web", "worker", "migrate")
        current_image = built_image("web")
        check(current_image != previous_image, "the build must give a new image, or R2 proves nothing")
        # A one-off container: `up migrate` makes podman-compose recreate the web instances that depend on it, and Podman keeps the old migrator while they do.
        compose_in(ROOT, "run", "--rm", "--no-deps", "migrate")
        added = sorted(set(rr.sql("select id from core.schema_migrations").split()) - before)
        print(f"  migrations applied before the first instance moved: {', '.join(added) or 'none'}")
        traffic = Traffic(base, machine)
        traffic.start()
        time.sleep(3)
        for index in (1, 2, 3):
            replace_web(ROOT, previous_image, traffic, timings)
            running = [("current" if image_of(n) == current_image else "previous") for n in replicas()]
            print(f"  instances now: {running}")
            mixed_checks(base, key, organization, machine, f"R2 step {index}", problems)
        compose_in(ROOT, "up", "-d", "--no-deps", "worker")
        rr.wait("the current worker to log its retention run (event 110)", rr.worker_logged_retention, 90)
        timings.append(("R2 total", time.time() - started))
        r2 = cluster_checks(base, key, organization, machine, "R2")
        rr.show("R2 all three instances and the worker on the current tree", r2)
        problems += [f"R2 check failed: {n}: {d}" for n, ok, d in r2 if not ok]

        # R3
        print("\nR3 rolling rollback of the images (the migrator is not run)")
        started = time.time()
        compose_in(previous_tree, "build", "web", "worker")
        rolled_image = built_image("web")
        check(rolled_image != current_image, "the previous build must give an image other than the current one")
        current_worker = image_of(rr.container("worker"))
        rr.run(CLI, "stop", rr.container("worker"))
        compose_in(previous_tree, "up", "-d", "--no-deps", "--force-recreate", "worker")
        for index in (1, 2, 3):
            replace_web(previous_tree, current_image, traffic, timings)
            running = [("current" if image_of(n) == current_image else "previous") for n in replicas()]
            print(f"  instances now: {running}")
            mixed_checks(base, key, organization, machine, f"R3 step {index}", problems)
        timings.append(("R3 total", time.time() - started))
        time.sleep(20)
        # By image, not by log: a previous release that has the retention job logs event 110 too.
        check(image_of(rr.container("worker")) != current_worker, "the rolled-back worker runs the current image: it is not running the previous code")
        r3 = cluster_checks(base, key, organization, machine, "R3")
        rr.show("R3 previous images on all three instances and the worker, over the migrated database", r3)
        problems += [f"R3 check failed: {n}: {d}" for n, ok, d in r3 if not ok]

        traffic.stop = True
        traffic.join(15)
        total = traffic.summary()
        failures = {k: v for k, v in total.items() if k != "200"}
        print(f"\ntraffic over the whole run: {total}")
        print("seconds per step: " + ", ".join(f"{n} {s:.0f}" for n, s in timings))
        if failures:
            problems.append(f"requests that did not get a token while instances were replaced: {failures}")
        print("\nFINDINGS" if problems else "\nNO FINDINGS: every step passed and no request failed")
        for problem in problems:
            print("  -", problem)
        print("\nOK: the rehearsal ran R1 to R3")
        return 0
    except Failed as failure:
        print("FAIL:", failure)
        return 1
    finally:
        if traffic:
            traffic.stop = True
        if os.environ.get("KEEP") != "1":
            compose_in(ROOT, "down", "-v", "--remove-orphans", fails=True)
            containers, volumes = rr.project_things(PROJECT)
            print(f"left behind in {PROJECT}: containers {containers or 'none'}, volumes {volumes or 'none'}")
            if worktree:
                rr.run("git", "-C", str(ROOT), "worktree", "remove", "--force", str(previous_tree), fails=True)
            shutil.rmtree(previous_tree, ignore_errors=True)


if __name__ == "__main__":
    sys.exit(main())
