#!/usr/bin/env python3
"""Compose alert delivery check (FR-AUD-002 and the alert rules of deploy/prometheus): a real Prometheus loads the rule files as shipped and scrapes the real hosts, a real
Alertmanager mails what fires to the development mail catcher, and four faults are made for real:

 1. An event that has waited an hour is written into the outbox: OutboxLag (AS-OPS-03).
 2. Valkey is stopped and a request is rate limited: RateLimitCountersUnavailable and ReadinessFailing (AS-OPS-03).
 3. A stored audit record is changed with the database owner's rights, in this throwaway database, and the worker is restarted: AuditChainBreak.
 4. A sign-out of everyone an hour old is left pending and the table the sweep revokes in is renamed, so the sweep fails on every run: SignOutSweepStalled (AS-SES-31).

Before the faults, both hosts must be scraped, every rule must be loaded and healthy, the metrics the operations rules read must be there under those names, and none of these alerts may be
firing or mailed. PlatformAdminChanged must be mailed too: first-run setup creates the platform owner. Only these six alerts are shown to be delivered; the others are tested with
promtool on made-up series, and the application's tests show that their metrics are counted.
It proves nothing about any production monitoring. Standard library only; COMPOSE="podman compose" for Podman, KEEP=1 to leave the stack running. It removes the stack's volumes.
"""
import json, os, re, shlex, subprocess, sys, tempfile, time, urllib.parse, urllib.request
from pathlib import Path

import compose_owner
from compose_owner import OWNER, OWNER_PASSWORD, Browser, Failed, check, start_sign_in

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
    # The names the operations rules read, as Prometheus has them: a rule on a misspelled name would never fire and promtool would not notice.
    wait("an Active platform organization", lambda: sql("select status from organizations.organizations where slug='platform'") == "Active")
    start_sign_in(base, OWNER, "not-the-password")
    for metric in ('synvro_auth_password_total{outcome="failure"}', "synvro_keys_active_age_ratio", "synvro_keys_watch_last_success_timestamp_seconds", "synvro_outbox_oldest_pending_age_seconds",
                   "synvro_outbox_dead_lettered", "synvro_outbox_watch_last_success_timestamp_seconds", 'synvro_readiness_status{component="openbao"}'):
        wait("the metric " + metric, lambda: prometheus("query?query=" + urllib.parse.quote(metric))["result"], 150)
    # Counters must have been scraped at zero before a fault, or increase() cannot see them rise.
    time.sleep(12)
    for alert in ("RateLimitCountersUnavailable", "AuditChainBreak", "OutboxLag", "ReadinessFailing", "SignOutSweepStalled"):
        check(alert not in firing() and not mailed(alert), f"{alert} must be quiet before its fault is made")
    print(f"monitoring is connected: 2 targets up, {len(expected)} rules healthy; firing before the faults: {sorted(firing()) or 'nothing'}")

    # An event an hour old that is not due for a day, so that nothing dispatches it away. Its type has consumers: the dispatcher closes a pending event nobody subscribes to after 2 minutes (AS-OPS-06), which would remove the fault.
    sql("insert into core.outbox_messages (id, type, payload, correlation_id, available_at, created_at) values (gen_random_uuid(), 'organization.created', '{}', 'alert-check', now() + interval '1 day', now() - interval '1 hour')")
    wait("OutboxLag by mail", lambda: mailed("OutboxLag"), 180)
    print("delivered: OutboxLag")

    # Fault 2: Valkey stops, and a failed client authentication has to be counted.
    run(CLI, "stop", container("valkey"))
    status, _, body = browser.request("/connect/token", {"grant_type": "client_credentials", "client_id": "nobody", "client_secret": "wrong"})
    check(status in (400, 401), f"an unknown client must still be refused without Valkey, got {status}: {body[-300:]}")
    wait("RateLimitCountersUnavailable by mail", lambda: mailed("RateLimitCountersUnavailable"), 120)
    print("delivered: RateLimitCountersUnavailable")
    wait("ReadinessFailing by mail", lambda: mailed("ReadinessFailing"), 180)
    check([a for a in prometheus("alerts")["alerts"] if a["labels"]["alertname"] == "ReadinessFailing" and a["labels"]["component"] == "valkey"], "the readiness alert must name Valkey")
    print("delivered: ReadinessFailing")
    run(CLI, "start", container("valkey"))

    # Fault 3: the owner of the database changes a stored record. The worker checks every chain when it starts.
    check(not mailed("AuditChainBreak"), "AuditChainBreak must not have been sent before the record was changed")
    changed = sql("update audit.audit_events set action = 'tampered.by.alert.check' where (scope_key, seq) = (select scope_key, seq from audit.audit_events order by scope_key, seq limit 1) returning seq")
    check(changed.isdigit(), f"exactly one record must have been changed, got {changed!r}")
    # Stop and start, not restart: Podman refuses to restart a container whose one-off dependencies have exited.
    worker = container("worker")
    run(CLI, "stop", worker)
    run(CLI, "start", worker)
    wait("AuditChainBreak by mail", lambda: mailed("AuditChainBreak"), 180)
    print("delivered: AuditChainBreak")

    # Fault 4: a sign-out of everyone from an hour ago is pending and the sweep cannot finish (the table it revokes in is gone), so it fails on every run and the row stays pending (AS-SES-30, AS-SES-31).
    check(not mailed("SignOutSweepStalled"), "SignOutSweepStalled must not have been sent before the fault")
    sql("insert into sessions.organization_sign_outs (organization_id, valid_from) select id, now() - interval '1 hour' from organizations.organizations where slug = 'platform'")
    sql("alter table protocol.oidc_authorizations rename to oidc_authorizations_broken_by_alert_check")
    wait("SignOutSweepStalled by mail", lambda: mailed("SignOutSweepStalled"), 240)
    print("delivered: SignOutSweepStalled")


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
        print("OK: a real Prometheus ran the shipped rules against the real hosts, and a real Alertmanager mailed PlatformAdminChanged (first-run setup), OutboxLag (an old event), RateLimitCountersUnavailable and ReadinessFailing (Valkey stopped), AuditChainBreak (a record changed) and SignOutSweepStalled (a sweep that cannot finish)")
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
