#!/usr/bin/env python3
"""Rehearsal, scenario B: PostgreSQL failover (docs/operations/rehearsal-plan-rollback-failover.md; G-44). Destroys nothing outside its own Compose project `synvro-rehearsal-b-<time>`.

B1 a streaming standby (pg_basebackup -R with a replication slot, a role `synvro_replicator` made in the rehearsal's own database only; the standby is a second container, `postgres-standby`).
B2 a writer inserts numbered rows for LOAD_SECONDS (default 30), one at a time, each acknowledged by the primary before the next; the last acknowledged number is the write log.
B3 the primary container is killed (SIGKILL); web and worker are stopped.
B4 the standby is promoted (`pg_promote()`); web and worker are pointed at it (the network alias `postgres` moves to it, the effect of a connection string or DNS change) and started.
B5 rows acknowledged but not on the standby = the loss (RPO). SYNC=1 repeats with synchronous_standby_names and synchronous_commit=remote_apply: what it saves and what it costs per write.
B6 readiness and migrations, a person signed in BEFORE the kill (token still works), a new sign-in, a signing key rotation (writes work), audit:verify, the outbox (nothing Pending after a while, dead letters).
B7 the old primary is started again: it is shown to come back as a second writer (it is not fenced by anything), then stopped and removed; it can only be rebuilt from a new base backup.
PARTITION=1 (scenario B8) replaces B3's kill by a network partition: the primary keeps running but is disconnected from the Compose network, so the web host, the worker and the standby lose it, while the writer
(which reaches it through the container runtime, not the network) goes on writing for PARTITION_SECONDS (default 10) more. It measures how long the web host's readiness takes to notice, the rows acknowledged before the cut that the standby lacks (RPO),
and the rows acknowledged only by the isolated primary (split brain, lost for good). B7 then connects the isolated primary again.
Not shown: real data and load, a fenced production set-up, Valkey and OpenBao failover (OpenBao here is a development one and is left running), a network partition instead of a kill, the time a person needs to decide.
The helpers are those of scripts/compose-rollback-rehearsal.py. Standard library only. KEEP=1 leaves the stack.
"""
import importlib.util, json, os, subprocess, sys, tempfile, threading, time, statistics
from pathlib import Path

HERE = Path(__file__).resolve().parent
spec = importlib.util.spec_from_file_location("rr", HERE / "compose-rollback-rehearsal.py")
rr = importlib.util.module_from_spec(spec)
spec.loader.exec_module(rr)
from compose_owner import CALLBACK, OWNER, OWNER_PASSWORD, Browser, Failed, check

SYNC = os.environ.get("SYNC") == "1"
PARTITION = os.environ.get("PARTITION") == "1"
PARTITION_SECONDS = int(os.environ.get("PARTITION_SECONDS", "10"))
LOAD_SECONDS = int(os.environ.get("LOAD_SECONDS", "30"))
rr.PROJECT = f"synvro-rehearsal-b{'p' if PARTITION else ''}{'s' if SYNC else ''}-{rr.STAMP}"
CLI = rr.CLI
REPLICATOR_PASSWORD = "rehearsal-replicator-only"
SLOT = "rehearsal_slot"
NAME = "standby1"


def write_overlay(directory):
    path = Path(directory) / "standby.yaml"
    path.write_text(f"""services:
  postgres:
    command: ["postgres", "-c", "wal_level=replica", "-c", "max_wal_senders=5", "-c", "max_replication_slots=5", "-c", "listen_addresses=*"]
  postgres-standby:
    image: docker.io/library/postgres:17-alpine
    entrypoint: ["sh", "-c", "mkdir -p /var/lib/postgresql/data && chown postgres:postgres /var/lib/postgresql/data && chmod 700 /var/lib/postgresql/data && if [ ! -f /var/lib/postgresql/data/PG_VERSION ]; then su postgres -c 'pg_basebackup -h postgres -U synvro_replicator -D /var/lib/postgresql/data -R -C -S {SLOT} -X stream -d \\"host=postgres user=synvro_replicator password={REPLICATOR_PASSWORD} application_name={NAME}\\"'; fi && exec docker-entrypoint.sh postgres"]
    environment:
      PGPASSWORD: {REPLICATOR_PASSWORD}
      POSTGRES_PASSWORD: unused-standby
    volumes:
      - standbydata:/var/lib/postgresql/data
volumes:
  standbydata:
""", encoding="utf-8")
    return path.as_posix()


def psql(service, query, user="synvro_migrator", fails=False):
    return rr.run(CLI, "exec", "-i", rr.container(service), "psql", "-U", user, "synvro", "-tA", "-v", "ON_ERROR_STOP=1", "-c", query, fails=fails).stdout.strip()


class Writer(threading.Thread):
    """One session on the primary; every row is acknowledged (the RETURNING line is read) before the next is sent."""

    def __init__(self, container_name, seconds):
        super().__init__(daemon=True)
        self.process = subprocess.Popen([CLI, "exec", "-i", container_name, "psql", "-U", "synvro_migrator", "synvro", "-qAt", "-v", "ON_ERROR_STOP=1"],
                                        stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, text=True, bufsize=1)
        self.seconds, self.acked, self.latencies, self.stop = seconds, 0, [], False

    def run(self):
        end = time.time() + self.seconds
        n = 0
        try:
            while not self.stop and time.time() < end + 3600:
                n += 1
                started = time.perf_counter()
                self.process.stdin.write(f"insert into failover_writes(n) values ({n}) returning n;\n")
                self.process.stdin.flush()
                line = self.process.stdout.readline()
                if not line or line.strip() != str(n):
                    return
                self.latencies.append((time.perf_counter() - started) * 1000)
                self.acked = n
                time.sleep(0.02)
        except (OSError, ValueError):
            return


def scenario(base, port):
    results = {}
    rr.compose_in(rr.ROOT, "up", "-d", "--build")
    rr.wait("the stack to be ready", lambda: '"status":"up"' in Browser(base).request("/health/ready")[2])
    setup = rr.wait("the setup token", lambda: rr.run(CLI, "exec", rr.container("web"), "dotnet", "Synvro.Host.Web.dll", "setup-token", fails=True).stdout.strip(), 60)
    status, _, body = Browser(base).request("/setup/owner", body={"setupToken": setup, "email": OWNER, "displayName": "Owner", "password": OWNER_PASSWORD})
    check(status == 201, f"setup answered {status}: {body}")
    rr.wait("an Active platform organization", lambda: rr.sql("select status from organizations.organizations where slug='platform'") == "Active")
    organization = rr.sql("select id from organizations.organizations where slug='platform'")
    key = rr.enrol_owner(base)

    # B1
    psql("postgres", f"create role synvro_replicator replication login password '{REPLICATOR_PASSWORD}'")
    hba = psql("postgres", "show hba_file")
    rr.run(CLI, "exec", rr.container("postgres"), "sh", "-c", f"echo 'host replication synvro_replicator all scram-sha-256' >> {hba}")
    psql("postgres", "select pg_reload_conf()")
    psql("postgres", "create table failover_writes(n bigint primary key, at timestamptz not null default clock_timestamp())")
    rr.compose_in(rr.ROOT, "up", "-d", "--no-deps", "postgres-standby")
    # The base backup waits for the primary's checkpoint, which took over two minutes on a slow disk (Docker Desktop on Windows): 120 s was not enough there.
    rr.wait("the standby to stream", lambda: psql("postgres", f"select state from pg_stat_replication where application_name='{NAME}'") == "streaming", 420)
    if SYNC:
        psql("postgres", f"alter system set synchronous_standby_names = '{NAME}'")
        psql("postgres", "alter system set synchronous_commit = 'remote_apply'")
        psql("postgres", "select pg_reload_conf()")
        rr.wait("the standby to be synchronous", lambda: psql("postgres", f"select sync_state from pg_stat_replication where application_name='{NAME}'") == "sync", 30)
    print(f"B1 standby streaming ({'synchronous, remote_apply' if SYNC else 'asynchronous'}); slot {SLOT}")

    token = rr.sign_in(base, key)  # a person signed in before the kill
    primary = rr.container("postgres")
    standby = rr.container("postgres-standby")

    # B2 and B3
    writer = Writer(primary, LOAD_SECONDS)
    writer.start()
    time.sleep(LOAD_SECONDS)
    lag = psql("postgres", f"select coalesce(replay_lag::text, 'none') || ' / ' || (pg_current_wal_lsn() - replay_lsn) || ' bytes' from pg_stat_replication where application_name='{NAME}'", fails=True)
    killed = time.time()
    acked_before_cut = writer.acked
    detected = None
    if PARTITION:
        network_of_primary = rr.run(CLI, "inspect", "--format", "{{range $k, $v := .NetworkSettings.Networks}}{{$k}}{{end}}", primary).stdout.strip()
        rr.run(CLI, "network", "disconnect", network_of_primary, primary)
        acked_before_cut = writer.acked
        cut_at = time.time()
        while time.time() - cut_at < 120 and detected is None:
            try:
                status, _, body = Browser(base).request("/health/ready")
                if status != 200 or '"status":"up"' not in body:
                    detected = time.time() - cut_at
            except OSError:
                detected = time.time() - cut_at
            time.sleep(0.5)
        time.sleep(PARTITION_SECONDS)
    else:
        rr.run(CLI, "kill", primary)
    writer.stop = True
    writer.join(15)
    try:
        writer.process.kill()
        writer.process.stdin.close()
        writer.process.stdout.close()
    except OSError:
        pass
    acked = writer.acked
    rr.compose_in(rr.ROOT, "stop", "web", "worker")
    print(f"B2 {acked} rows acknowledged in {LOAD_SECONDS} s (median {statistics.median(writer.latencies):.1f} ms, p95 {sorted(writer.latencies)[int(len(writer.latencies) * .95) - 1]:.1f} ms per write); replay lag and distance just before the kill: {lag}")
    if PARTITION:
        print(f"B3 primary cut off from the network at row {acked_before_cut} and left running; the web host's readiness noticed after {detected if detected is None else f'{detected:.1f}'} s; the writer went on and the isolated primary acknowledged {acked - acked_before_cut} more rows; web and worker stopped")
    else:
        print("B3 primary killed (SIGKILL); web and worker stopped")

    # B4
    promoted = time.time()
    rr.run(CLI, "exec", standby, "psql", "-U", "synvro_migrator", "synvro", "-tA", "-c", "select pg_promote(wait => true)")
    check(rr.run(CLI, "exec", standby, "psql", "-U", "synvro_migrator", "synvro", "-tA", "-c", "select pg_is_in_recovery()").stdout.strip() == "f", "the standby did not leave recovery")
    network = rr.run(CLI, "inspect", "--format", "{{range $k, $v := .NetworkSettings.Networks}}{{$k}}{{end}}", standby).stdout.strip()
    rr.run(CLI, "network", "disconnect", network, standby)
    rr.run(CLI, "network", "connect", "--alias", "postgres", "--alias", "postgres-standby", network, standby)
    rr.compose_in(rr.ROOT, "up", "-d", "--no-deps", "web", "worker")
    rr.wait("web to be ready on the promoted standby", lambda: '"status":"up"' in Browser(base).request("/health/ready")[2], 180)
    ready_at = time.time()
    print(f"B4 standby promoted and web and worker started against it: {ready_at - promoted:.0f} s from the promotion, {ready_at - killed:.0f} s from the kill (a scripted, attended failover: no time to decide)")

    # B5
    on_standby = int(rr.run(CLI, "exec", standby, "psql", "-U", "synvro_migrator", "synvro", "-tA", "-c", "select coalesce(max(n), 0) from failover_writes").stdout.strip())
    lost = max(0, acked_before_cut - on_standby)
    print(f"B5 last row acknowledged before the cut {acked_before_cut}; last row on the promoted standby {on_standby}; **rows lost before the cut: {lost}** ({'synchronous' if SYNC else 'asynchronous'} replication)"
          + (f"; **rows acknowledged only by the isolated primary: {acked - acked_before_cut}** (split brain: a client that still reached it believed they were saved)" if PARTITION else ""))
    results["lost"] = lost

    # B6
    outcome = rr.outcome
    rows = []
    state = {}

    def readiness():
        status, _, body = Browser(base).request("/health/ready")
        check(status == 200 and '"status":"up"' in body, f"readiness {status}: {body[:200]}")
        return "up"

    def old_token():
        status, _, body = Browser(base).request(f"/admin/v1/organizations/{organization}/keys", headers={"Authorization": "Bearer " + token})
        check(status == 200, f"the token of a person signed in before the kill answered {status}: {body[:200]}")
        return "the admin API accepts it"

    def new_sign_in():
        state["token"] = rr.sign_in(base, key)
        return "signed in again"

    def rotate():
        status, _, body = Browser(base).request(f"/admin/v1/organizations/{organization}/keys:rotate", body={"reason": "failover rehearsal", "purpose": "signing"},
                                               headers={"Authorization": "Bearer " + state["token"], "Idempotency-Key": "failover-rotate"}, method="POST")
        check(status == 200, f"rotation answered {status}: {body[:200]}")
        return "a write through the new primary works"

    def audit():
        status, _, body = Browser(base).request("/admin/v1/audit:verify", body={}, headers={"Authorization": "Bearer " + state["token"]}, method="POST")
        answer = json.loads(body)
        check(status == 200 and answer["verified"], f"audit:verify {status}: {body[:200]}")
        return f"verified, {answer['eventsChecked']} records"

    def outbox():
        def drained():
            return rr.run(CLI, "exec", standby, "psql", "-U", "synvro_migrator", "synvro", "-tA", "-c", "select count(*) from core.outbox_messages where state='Pending' and created_at < now() - interval '3 minutes'").stdout.strip() == "0"
        rr.wait("no outbox message older than three minutes to be Pending", drained, 240)
        dead = rr.run(CLI, "exec", standby, "psql", "-U", "synvro_migrator", "synvro", "-tA", "-c", "select count(*) from core.outbox_messages where state='DeadLettered'").stdout.strip()
        return f"nothing old Pending; dead letters {dead}"

    outcome(rows, "readiness", readiness)
    outcome(rows, "a person signed in before the kill: token still accepted", old_token)
    outcome(rows, "a new sign-in with the authenticator", new_sign_in)
    if "token" in state:
        outcome(rows, "write through the new primary (key rotation)", rotate)
        outcome(rows, "audit:verify", audit)
    outcome(rows, "outbox dispatcher resumed", outbox)
    rr.show("B6 after the failover", rows)
    results["checks"] = rows

    # B7
    if PARTITION:
        rr.run(CLI, "network", "connect", network_of_primary, primary)
    else:
        rr.run(CLI, "start", primary)
    time.sleep(8)
    second = rr.run(CLI, "exec", primary, "psql", "-U", "synvro_migrator", "synvro", "-tA", "-c", "select pg_is_in_recovery() || ' ' || coalesce(max(n), 0) from failover_writes", fails=True).stdout.strip()
    recovering, _, last = second.partition(" ")
    print(f"B7 the old primary {'was connected to the network again' if PARTITION else 'started again by itself'}: in recovery = {recovering}, last row {last} (the promoted standby has {on_standby}); " + ("it accepts writes: a second writer, fenced by nothing but the operator" if recovering == "false" else "it is in recovery") + f"; rows it holds that the new primary never saw: {max(0, int(last or 0) - on_standby)}")
    rr.run(CLI, "stop", primary, fails=True)
    rr.run(CLI, "rm", "-f", primary, fails=True)
    print("B7 the old primary was stopped and removed; it can only come back as a new standby from a new base backup (or pg_rewind), never by restarting it")
    return results


def main():
    check(rr.ENVIRONMENT.exists(), f"{rr.ENVIRONMENT} must exist")
    settings = dict(line.split("=", 1) for line in rr.ENVIRONMENT.read_text().splitlines() if "=" in line and not line.startswith("#"))
    port = settings.get("SYNVRO_WEB_PORT", "18080")
    os.environ["ADMIN_SIGN_IN_REDIRECT_URI"] = CALLBACK
    directory = tempfile.mkdtemp(prefix="synvro-standby-")
    try:
        rr.refuse_if_unsafe(port)
        rr.OVERLAY.append(write_overlay(directory))
        print(f"project {rr.PROJECT}; current tree {rr.run('git', '-C', str(rr.ROOT), 'rev-parse', '--short', 'HEAD').stdout.strip()}")
        scenario(f"http://127.0.0.1:{port}", port)
        print("\nOK: scenario B ran; the numbers above are the findings")
        return 0
    except Failed as failure:
        print("FAIL:", failure)
        return 1
    finally:
        if os.environ.get("KEEP") != "1":
            rr.run(*rr.COMPOSE, "-p", rr.PROJECT, "--env-file", str(rr.ENVIRONMENT), "-f", str(rr.ROOT / "deploy" / "compose" / "compose.yaml"), "-f", rr.OVERLAY[0], "down", "-v", cwd=rr.ROOT / "deploy" / "compose", fails=True)
            containers, volumes = rr.project_things(rr.PROJECT)
            print(f"left behind in {rr.PROJECT}: containers {containers or 'none'}, volumes {volumes or 'none'}")
        import shutil
        shutil.rmtree(directory, ignore_errors=True)


if __name__ == "__main__":
    sys.exit(main())
