#!/usr/bin/env python3
"""Load check of the admin API's request limits (FR-API-004, AS-API-05, AS-API-10; G-44 follow-up, the 3,000 a minute default was chosen without one).
Own Compose project `synvro-rehearsal-q-<time>` on the current tree, one web instance, one machine, tiny data. Standard library only. KEEP=1 leaves the stack.

Q1 baseline: the owner, a real answer (the key list), sequential GETs of the key list: latency p50, p95, p99.
Q2 under the quota (the machine clients have no role: their requests pass the limits and are then denied with 403, which still counts, so the latencies of Q2 and Q3 are those of a denied request, less work than a real one): PRINCIPALS machine clients, each paced to RATE requests a minute (default 8 x 250 = 2,000 a minute, under the quota of 3,000), DURATION seconds: expected no 429.
Q3 over the quota: the same clients paced to 500 a minute each (4,000 a minute in all, each under its own 600): expected 429 for the excess, counted as `admin_organization`, none as `admin`.
Each phase prints the answers by status, the requests that were served per minute, latency percentiles and the refusal counters of the web host's /metrics.
Not shown: several instances or Valkey outage (see compose-multi-instance-check.py and the unit tests), the limit of the machine's own capacity beyond what the generator reached, a real network.
"""
import json, os, statistics, sys, threading, time, urllib.error, urllib.parse, urllib.request
from pathlib import Path
import importlib.util

HERE = Path(__file__).resolve().parent
spec = importlib.util.spec_from_file_location("rr", HERE / "compose-rollback-rehearsal.py")
rr = importlib.util.module_from_spec(spec)
spec.loader.exec_module(rr)
import compose_owner
from compose_owner import CALLBACK, OWNER, OWNER_PASSWORD, Browser, Failed, check

rr.PROJECT = f"synvro-rehearsal-q-{rr.STAMP}"
CLI = rr.CLI
PRINCIPALS = int(os.environ.get("PRINCIPALS", "8"))
DURATION = int(os.environ.get("DURATION", "70"))


def percentile(values, p):
    values = sorted(values)
    return values[min(len(values) - 1, int(len(values) * p / 100))] if values else float("nan")


def one(base, path, token):
    started = time.perf_counter()
    request = urllib.request.Request(base + path, headers={"Host": compose_owner.HOST, "Authorization": "Bearer " + token})
    try:
        with urllib.request.urlopen(request, timeout=20) as answer:
            status, body, retry = answer.status, answer.read(), None
    except urllib.error.HTTPError as error:
        status, body, retry = error.code, error.read(), error.headers.get("Retry-After")
    return status, (time.perf_counter() - started) * 1000, body, retry


def metrics(port):
    with urllib.request.urlopen(f"http://127.0.0.1:{port}/metrics", timeout=5) as answer:
        text = answer.read().decode()
    return {line.rsplit(" ", 1)[0]: float(line.rsplit(" ", 1)[1]) for line in text.splitlines() if line.startswith("synvro_rate_limit_refused_total{")}


def phase(name, base, path, tokens, per_minute, seconds, metrics_port):
    before = metrics(metrics_port)
    results, lock = [], threading.Lock()
    stop_at = time.time() + seconds
    interval = 60.0 / per_minute

    def worker(token):
        next_at = time.time()
        while time.time() < stop_at:
            status, ms, body, retry = one(base, path, token)
            with lock:
                results.append((time.time(), status, ms, retry, body[:200] if status != 200 else b""))
            next_at += interval
            time.sleep(max(0.0, next_at - time.time()))

    started = time.time()
    threads = [threading.Thread(target=worker, args=(t,)) for t in tokens]
    for t in threads:
        t.start()
    for t in threads:
        t.join()
    elapsed = time.time() - started
    counts = {}
    for _, status, _, _, _ in results:
        counts[status] = counts.get(status, 0) + 1
    ok = [ms for _, status, ms, _, _ in results if status != 429]
    refused = [r for r in results if r[1] == 429]
    after = metrics(metrics_port)
    delta = {k.split("{", 1)[1].rstrip("}"): v - before.get(k, 0) for k, v in after.items() if v - before.get(k, 0) > 0}
    print(f"\n{name}: {len(tokens)} principals, {per_minute * len(tokens)} requests a minute asked for, {elapsed:.0f} s")
    print(f"  answers {counts}; sent {len(results) / elapsed * 60:.0f} a minute, passed the limits (not 429) {len(ok) / elapsed * 60:.0f} a minute")
    if ok:
        print(f"  latency of those that passed: p50 {percentile(ok, 50):.1f} ms, p95 {percentile(ok, 95):.1f} ms, p99 {percentile(ok, 99):.1f} ms, max {max(ok):.0f} ms")
    if refused:
        first = refused[0]
        print(f"  first 429 after {first[0] - started:.0f} s; Retry-After {sorted({r[3] for r in refused})[:5]}; body {first[4].decode(errors='replace')[:120]}")
    print(f"  refusal counters moved by: {delta or 'nothing'}")
    return counts, delta, results


def main():
    check(rr.ENVIRONMENT.exists(), f"{rr.ENVIRONMENT} must exist")
    settings = dict(line.split("=", 1) for line in rr.ENVIRONMENT.read_text().splitlines() if "=" in line and not line.startswith("#"))
    port = settings.get("SYNVRO_WEB_PORT", "18080")
    metrics_port = settings.get("SYNVRO_METRICS_PORT", "19464")
    os.environ["ADMIN_SIGN_IN_REDIRECT_URI"] = CALLBACK
    base = f"http://127.0.0.1:{port}"
    findings = []
    try:
        rr.refuse_if_unsafe(port)
        print(f"project {rr.PROJECT}; current tree {rr.run('git', '-C', str(rr.ROOT), 'rev-parse', '--short', 'HEAD').stdout.strip()}; {PRINCIPALS} principals, {DURATION} s a phase")
        rr.compose_in(rr.ROOT, "up", "-d", "--build")
        rr.wait("the stack to be ready", lambda: '"status":"up"' in Browser(base).request("/health/ready")[2])
        setup = rr.wait("the setup token", lambda: rr.run(CLI, "exec", rr.container("web"), "dotnet", "Synvro.Host.Web.dll", "setup-token", fails=True).stdout.strip(), 60)
        status, _, body = Browser(base).request("/setup/owner", body={"setupToken": setup, "email": OWNER, "displayName": "Owner", "password": OWNER_PASSWORD})
        check(status == 201, f"setup answered {status}: {body}")
        rr.wait("an Active platform organization", lambda: rr.sql("select status from organizations.organizations where slug='platform'") == "Active")
        organization = rr.sql("select id from organizations.organizations where slug='platform'")
        key = rr.enrol_owner(base)
        person = rr.sign_in(base, key)
        clients = []
        for n in range(PRINCIPALS):
            status, _, body = Browser(base).request(f"/admin/v1/organizations/{organization}/applications", body={"name": f"Load bot {n}", "type": "m2m", "scopes": ["admin"]},
                                                   headers={"Authorization": "Bearer " + person, "Idempotency-Key": f"load-bot-{n}"}, method="POST")
            check(status == 201, f"machine client {n} not made: {status} {body[:200]}")
            made = json.loads(body)
            clients.append((made["application"]["clientId"], made["clientSecret"]))
        tokens = []
        for client, secret in clients:
            status, _, body = Browser(base).request("/connect/token", {"grant_type": "client_credentials", "client_id": client, "client_secret": secret, "scope": "admin"})
            check(status == 200, f"token for {client}: {status} {body[:200]}")
            tokens.append(json.loads(body)["access_token"])
        path = f"/admin/v1/organizations/{organization}/keys"
        status, ms, body, _ = one(base, path, tokens[0])
        check(status in (200, 403), f"a machine client's key list answered {status}: {body[:200]!r}")  # 403: the client has no role; the limits are counted before authorization

        # Q1
        latencies = []
        for _ in range(60):
            status, ms, _, _ = one(base, path, person)
            check(status == 200, f"Q1 answered {status}")
            latencies.append(ms)
            time.sleep(0.2)  # 300 a minute: under the principal's 600
        print(f"\nQ1 one principal, sequential: p50 {percentile(latencies, 50):.1f} ms, p95 {percentile(latencies, 95):.1f} ms, p99 {percentile(latencies, 99):.1f} ms")

        time.sleep(62)  # the counters of Q1 leave the window
        counts, delta, _ = phase("Q2 under the quota", base, path, tokens, 250, DURATION, metrics_port)
        if counts.get(429):
            findings.append(f"Q2 was refused {counts.get(429)} times although each principal asked for 250 a minute and all together 2,000: {delta}")
        time.sleep(62)
        counts, delta, results = phase("Q3 over the quota", base, path, tokens, 500, DURATION, metrics_port)
        if not counts.get(429):
            findings.append("Q3 was never refused although 4,000 a minute were asked for in one organization")
        if any("admin_organization" not in k for k in delta if "admin" in k and "admin_organization" not in k) or any('limit="admin"' in k for k in delta):
            findings.append(f"Q3 moved the per-principal counter, but each principal stayed under 600 a minute: {delta}")
        served = sum(v for k, v in counts.items() if k != 429)
        print(f"  passed the limits in Q3: {served} in {DURATION} s")
        print("\nFINDINGS" if findings else "\nNO FINDINGS: no refusal under the quota; over it the organization's quota refused and no principal limit did")
        for f in findings:
            print("  -", f)
        print("\nOK: the load check ran")
        return 0
    except Failed as failure:
        print("FAIL:", failure)
        return 1
    finally:
        if os.environ.get("KEEP") != "1":
            rr.run(*rr.COMPOSE, "-p", rr.PROJECT, "--env-file", str(rr.ENVIRONMENT), "-f", str(rr.ROOT / "deploy" / "compose" / "compose.yaml"), "down", "-v", cwd=rr.ROOT / "deploy" / "compose", fails=True)
            containers, volumes = rr.project_things(rr.PROJECT)
            print(f"left behind in {rr.PROJECT}: containers {containers or 'none'}, volumes {volumes or 'none'}")


if __name__ == "__main__":
    sys.exit(main())
