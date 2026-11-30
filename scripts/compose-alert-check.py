#!/usr/bin/env python3
"""Compose alert delivery check (FR-AUD-002 and the alert rules of deploy/prometheus): a real Prometheus loads the rule files as shipped and scrapes the real hosts, a real
Alertmanager mails what fires to the development mail catcher, and two faults are made for real:

 1. Valkey is stopped and a request is rate limited: RateLimitCountersUnavailable.
 2. A stored audit record is changed with the database owner's rights, in this throwaway database, and the worker is restarted: AuditChainBreak.

Before the faults, both hosts must be scraped, every rule must be loaded and healthy, and neither alert may be firing or mailed. PlatformAdminChanged must be mailed too: first-run
setup creates the platform owner. Only these three alerts are shown to be delivered.
It proves nothing about any production monitoring. Standard library only; COMPOSE="podman compose" for Podman, KEEP=1 to leave the stack running. It removes the stack's volumes.
"""
import json, os, re, shlex, subprocess, sys, tempfile, time, urllib.request
from pathlib import Path

import compose_owner
from compose_owner import OWNER, OWNER_PASSWORD, Browser, Failed, check

ROOT = Path(__file__).resolve().parent.parent
DIRECTORY = ROOT / "deploy" / "compose"
COMPOSE = [*shlex.split(os.environ.get("COMPOSE", "docker compose")), "-f", "compose.yaml", "-f", "compose.alerts.yaml"]
CLI = COMPOSE[0]
MAILPIT_PORT = os.environ.get("MAILPIT_PORT", "18025")
PROMETHEUS_PORT = os.environ.get("SYNVRO_PROMETHEUS_PORT", "19090")
RECIPIENT = "alerts@mail.example"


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
    # By compose labels, never by part of a name: another project's containers must not be picked.
    return run(CLI, "ps", "-a", "--filter", "label=com.docker.compose.project=synvro", "--filter", "label=com.docker.compose.service=" + name, "--format", "{{.Names}}").stdout.split()[0]


def sql(query):
    return run(CLI, "exec", "-i", container("postgres"), "psql", "-U", "synvro_migrator", "synvro", "-qtA", "-v", "ON_ERROR_STOP=1", "-c", query).stdout.strip()


def read_json(url):
    with urllib.request.urlopen(url, timeout=10) as response:
        return json.load(response)


def prometheus(path):
    return read_json(f"http://127.0.0.1:{PROMETHEUS_PORT}/api/v1/{path}")["data"]


def firing():
    return {alert["labels"]["alertname"] for alert in prometheus("alerts")["alerts"] if alert["state"] == "firing"}


def mailed(alert):
    """The subjects of the mails Alertmanager sent about one alert."""
    listed = read_json(f"http://127.0.0.1:{MAILPIT_PORT}/api/v1/messages?limit=100")["messages"]
    return [item["Subject"] for item in listed if any(to["Address"] == RECIPIENT for to in item["To"]) and "FIRING" in item["Subject"] and alert in item["Subject"]]


def shipped_alerts():
    """The alert names of the rule files, read from the files themselves."""
    return sorted(name for rules in (ROOT / "deploy" / "prometheus").glob("*-alerts.yml") for name in re.findall(r"^\s*- alert: (\S+)", rules.read_text(encoding="utf-8"), re.M))


def scenario(base):
    browser = Browser(base)
    wait("the stack", lambda: '"status":"up"' in browser.request("/health/ready")[2], 180)

    # First-run setup writes audit records into the platform's chain.
    setup = wait("the setup token", lambda: run(CLI, "exec", container("web"), "dotnet", "Synvro.Host.Web.dll", "setup-token").stdout.strip(), 60)
    status, _, body = browser.request("/setup/owner", body={"setupToken": setup, "email": OWNER, "displayName": "Owner", "password": OWNER_PASSWORD})
    check(status == 201, f"setup answered {status}: {body}")
    wait("stored audit records", lambda: int(sql("select count(*) from audit.audit_events")) > 0)

    # Monitoring is connected: both hosts answer, and Prometheus runs every shipped rule without error.
    wait("both hosts scraped", lambda: sorted(target["labels"]["job"] for target in prometheus("targets")["activeTargets"] if target["health"] == "up") == ["synvro-web", "synvro-worker"])
    expected = shipped_alerts()
    rules = wait("every rule evaluated", lambda: (found := [rule for group in prometheus("rules")["groups"] for rule in group["rules"]]) and all(rule["health"] == "ok" for rule in found) and found)
    check(sorted(rule["name"] for rule in rules) == expected, f"Prometheus must run exactly the shipped rules {expected}, it runs {sorted(rule['name'] for rule in rules)}")
    wait("a completed audit check", lambda: any(float(sample["value"][1]) > 0 for sample in prometheus("query?query=synvro_audit_check_last_success_timestamp_seconds")["result"]))
    # FR-FND-009: first-run setup created the platform owner, a real change of the administrators. No fault is needed.
    wait("PlatformAdminChanged by mail", lambda: mailed("PlatformAdminChanged"), 180)
    print("delivered: PlatformAdminChanged")
    # Counters must have been scraped at zero before a fault, or increase() cannot see them rise.
    time.sleep(12)
    for alert in ("RateLimitCountersUnavailable", "AuditChainBreak"):
        check(alert not in firing() and not mailed(alert), f"{alert} must be quiet before its fault is made")
    print(f"monitoring is connected: 2 targets up, {len(expected)} rules healthy; firing before the faults: {sorted(firing()) or 'nothing'}")

    # Fault 1: Valkey stops, and a failed client authentication has to be counted.
    run(CLI, "stop", container("valkey"))
    status, _, body = browser.request("/connect/token", {"grant_type": "client_credentials", "client_id": "nobody", "client_secret": "wrong"})
    check(status in (400, 401), f"an unknown client must still be refused without Valkey, got {status}: {body[-300:]}")
    wait("RateLimitCountersUnavailable by mail", lambda: mailed("RateLimitCountersUnavailable"), 120)
    print("delivered: RateLimitCountersUnavailable")
    run(CLI, "start", container("valkey"))

    # Fault 2: the owner of the database changes a stored record. The worker checks every chain when it starts.
    check(not mailed("AuditChainBreak"), "AuditChainBreak must not have been sent before the record was changed")
    changed = sql("update audit.audit_events set action = 'tampered.by.alert.check' where (scope_key, seq) = (select scope_key, seq from audit.audit_events order by scope_key, seq limit 1) returning seq")
    check(changed.isdigit(), f"exactly one record must have been changed, got {changed!r}")
    # Stop and start, not restart: Podman refuses to restart a container whose one-off dependencies have exited.
    worker = container("worker")
    run(CLI, "stop", worker)
    run(CLI, "start", worker)
    wait("AuditChainBreak by mail", lambda: mailed("AuditChainBreak"), 180)
    print("delivered: AuditChainBreak")


def main():
    environment = DIRECTORY / ".env"
    if not environment.exists():
        environment.write_text((DIRECTORY / ".env.example").read_text())
    settings = dict(line.split("=", 1) for line in environment.read_text().splitlines() if "=" in line and not line.startswith("#"))
    port = settings.get("SYNVRO_WEB_PORT", "18080")
    with tempfile.NamedTemporaryFile("w", suffix=".yaml", delete=False) as override:
        override.write(f'services:\n  mailpit:\n    ports:\n      - "127.0.0.1:{MAILPIT_PORT}:8025"\n')
    compose = [*COMPOSE, "-f", override.name]
    os.environ["ADMIN_SIGN_IN_REDIRECT_URI"] = compose_owner.CALLBACK
    try:
        subprocess.run([*compose, "up", "-d", "--build"], cwd=DIRECTORY, check=True)
        scenario(f"http://127.0.0.1:{port}")
        print("OK: a real Prometheus ran the shipped rules against the real hosts, and a real Alertmanager mailed PlatformAdminChanged (first-run setup), RateLimitCountersUnavailable (Valkey stopped) and AuditChainBreak (a record changed)")
        return 0
    except Failed as failure:
        print("FAIL:", failure)
        return 1
    finally:
        if os.environ.get("KEEP") != "1":
            subprocess.run([*compose, "down", "-v"], cwd=DIRECTORY, capture_output=True)
        os.unlink(override.name)


if __name__ == "__main__":
    sys.exit(main())
