#!/usr/bin/env python3
"""Reverse proxy check (FR-OPS-001, AS-OPS-01 in part): the Console stack behind HAProxy or Nginx with the example configuration of deploy/proxy.

    python3 scripts/compose-proxy-check.py haproxy|nginx

Checked: TLS with a verified certificate, plain HTTP redirected, HSTS on successful and refused answers, /metrics and /health/ready not published, requests over 2 MiB refused, a client's own
X-Forwarded-For replaced (the audit trail holds the real address, not the proxy's and not the claimed one), no query string in the proxy's log, and the proxy cannot reach the database.
The application's own flows behind the proxy are checked by `PROXY=haproxy python3 scripts/compose-console-check.py`.

What it does not show: a real server, DNS, a public certificate, Dokploy, behaviour under load or attack. Needs the same .env values as the other Compose checks. COMPOSE="podman compose" for
Podman, KEEP=1 to leave the stack running. It removes the stack's volumes. Standard library only.
"""
import http.client, json, os, shlex, shutil, ssl, subprocess, sys, time
from pathlib import Path

from compose_owner import OWNER, OWNER_PASSWORD, Failed, check

ROOT = Path(__file__).resolve().parent.parent
DIRECTORY = ROOT / "deploy" / "compose"
CLAIMED, CLIENT_ADDRESS, CANARY = "203.0.113.77", "10.89.77.20", "canary-token-7f3a91d2"


def main():
    kind = sys.argv[1] if len(sys.argv) == 2 else ""
    if kind not in ("haproxy", "nginx"):
        print("usage: compose-proxy-check.py haproxy|nginx")
        return 2
    compose = [*shlex.split(os.environ.get("COMPOSE", "docker compose")), "-f", "compose.yaml", "-f", "compose.console.yaml", "-f", f"compose.{kind}.yaml"]
    cli = compose[0]

    def run(*arguments, fails=False):
        result = subprocess.run(arguments, cwd=DIRECTORY, text=True, capture_output=True)
        check(fails or result.returncode == 0, f"{' '.join(arguments[:6])} failed ({result.returncode}): {result.stderr[-1500:]}")
        return result

    def container(name):
        return run(cli, "ps", "--filter", "label=com.docker.compose.project=synvro", "--filter", "label=com.docker.compose.service=" + name, "--format", "{{.Names}}").stdout.split()[0]

    def wait(what, probe, seconds=240):
        for _ in range(seconds):
            try:
                value = probe()
            except (OSError, ValueError, IndexError, Failed, http.client.HTTPException):
                value = None
            if value:
                return value
            time.sleep(1)
        raise Failed("timed out waiting for " + what)

    subprocess.run([shutil.which("bash") or "bash", (ROOT / "scripts" / "dev-cert.sh").as_posix()], check=True)
    context = ssl.create_default_context(cafile=str(DIRECTORY / "certs" / "dev.crt"))
    environment = DIRECTORY / ".env"
    if not environment.exists():
        environment.write_text((DIRECTORY / ".env.example").read_text())
    settings = dict(line.split("=", 1) for line in environment.read_text().splitlines() if "=" in line and not line.startswith("#"))
    port, redirect_port = settings.get("SYNVRO_TLS_PORT") or "18443", os.environ.get("SYNVRO_HTTP_REDIRECT_PORT", "18081")
    host = f"platform.auth.localhost:{port}"

    def https(method, path, body=None, headers=None):
        # The certificate names 127.0.0.1 and is verified; the Host header selects the organization.
        connection = http.client.HTTPSConnection("127.0.0.1", int(port), context=context, timeout=30)
        try:
            connection.request(method, path, body=body, headers={"Host": host, **(headers or {})})
            response = connection.getresponse()
            return response.status, response.headers, response.read().decode(errors="replace")
        finally:
            connection.close()

    try:
        run(*compose, "up", "-d", "--build")
        wait("the web host behind the proxy", lambda: https("GET", "/health/live")[0] == 200)

        plain = http.client.HTTPConnection("127.0.0.1", int(redirect_port), timeout=10)
        plain.request("GET", "/health/live", headers={"Host": host})
        answer = plain.getresponse()
        check(answer.status == 308 and answer.headers["Location"].startswith("https://"), f"plain HTTP must be redirected, got {answer.status} {answer.headers['Location']}")

        for path, expected in (("/health/live", 200), ("/metrics", 404), ("/METRICS", 404), ("/health/ready", 404), ("/%6Detrics", (404, 421)), ("/nothing-here", (404, 421))):
            status, headers, body = https("GET", path)
            check(status in (expected if isinstance(expected, tuple) else (expected,)), f"{path} must answer {expected}, got {status}")
            check((headers["Strict-Transport-Security"] or "").startswith("max-age=31536000"), f"{path} ({status}) has no HSTS: {dict(headers)}")
            check("synvro_" not in body and "postgres" not in body.lower(), f"{path} shows internal data: {body[:300]}")

        try:
            status = https("POST", "/connect/token", body=b"a=" + b"x" * (3 * 1024 * 1024), headers={"Content-Type": "application/x-www-form-urlencoded"})[0]
        except (BrokenPipeError, ConnectionResetError):
            status = 413  # the proxy answered and closed before the whole body was sent
        check(status == 413, f"a request of 3 MiB must be refused by the proxy, got {status}")

        # First-run setup through the proxy, then a failed client authentication: the platform's audit trail records its address.
        setup = wait("the setup token", lambda: run(cli, "exec", container("web"), "dotnet", "Synvro.Host.Web.dll", "setup-token").stdout.strip(), 60)
        status, _, body = https("POST", "/setup/owner", body=json.dumps({"setupToken": setup, "email": OWNER, "displayName": "Owner", "password": OWNER_PASSWORD}),
                                headers={"Content-Type": "application/json"})
        check(status == 201, f"setup through the proxy answered {status}: {body}")

        def sql(query):
            return run(cli, "exec", "-i", container("postgres"), "psql", "-U", "synvro_migrator", "synvro", "-tA", "-v", "ON_ERROR_STOP=1", "-c", query).stdout.strip()

        wait("an Active platform organization", lambda: sql("select status from organizations.organizations where slug='platform'") == "Active", 120)
        # From a client with a known address on the proxy's network: through a published port, rootless Podman shows every client as the proxy's own address.
        def wrong_secret():
            answer = run(cli, "run", "--rm", "--network", "synvro_edge", "--ip", CLIENT_ADDRESS, "--add-host", "platform.auth.localhost:10.89.77.10", "docker.io/library/postgres:17-alpine",
                         "wget", "-S", "-qO-", "--no-check-certificate", "--header", "X-Forwarded-For: " + CLAIMED, "--header", "Forwarded: for=" + CLAIMED,
                         "--post-data", "grant_type=client_credentials&client_id=synvro-admin-console&client_secret=wrong&scope=admin", "https://platform.auth.localhost:8443/connect/token", fails=True)
            return " 401 " in answer.stderr or " 400 " in answer.stderr

        # 421 at first: the host remembers for up to 30 seconds that the name was unknown before setup.
        wait("a refusal of the wrong client secret", wrong_secret, 90)
        addresses = wait("the audited address", lambda: sql(
            "select string_agg(distinct host(a.ip), ',') from audit.event_addresses a join audit.audit_events e on e.id = a.event_id where e.action = 'client.authentication'"), 60)
        check(addresses == CLIENT_ADDRESS, f"the audit trail must hold the client's real address {CLIENT_ADDRESS}, not a claimed one ({CLAIMED}) or the proxy's: {addresses}")

        https("GET", f"/auth/accept-invitation?token={CANARY}", headers={"Referer": f"https://{host}/x?token={CANARY}"})
        time.sleep(2)
        logs = run(cli, "logs", container("proxy"))
        text = logs.stdout + logs.stderr
        check("/auth/accept-invitation" in text, "the proxy must log the request, otherwise the next check proves nothing")
        check(CANARY not in text, "the proxy logged a query string")
        for name in ("web", "worker"):
            logs = run(cli, "logs", container(name))
            check(CANARY not in logs.stdout + logs.stderr, f"the {name} host logged a query string")

        for name in ("postgres", "openbao", "valkey"):
            reached = run(cli, "exec", container("proxy"), "sh", "-c", f"getent hosts {name}", fails=True)
            check(reached.returncode != 0, f"the proxy can resolve {name}: {reached.stdout}")
        # Post-quantum key exchange: the hybrid is what a client that offers it gets. Skipped where this machine's openssl cannot offer it (before 3.5).
        post_quantum = "post-quantum key exchange not checked (this openssl has no ML-KEM)"
        groups = subprocess.run(["openssl", "list", "-tls-groups"], capture_output=True, text=True)
        if "X25519MLKEM768" in groups.stdout:
            handshake = subprocess.run(["openssl", "s_client", "-connect", f"127.0.0.1:{port}", "-servername", "platform.auth.localhost", "-brief"], input="", capture_output=True, text=True, timeout=30)
            check("X25519MLKEM768" in handshake.stdout + handshake.stderr, f"the proxy did not negotiate X25519MLKEM768: {handshake.stderr}")
            post_quantum = "X25519MLKEM768 negotiated"
        print(f"OK: behind {kind}: {post_quantum}, TLS, redirect, HSTS, internal paths hidden, 2 MiB limit, client address from the proxy only ({addresses}), no query string in logs, data services not reachable from the proxy")
        return 0
    except Failed as failure:
        print("FAIL:", failure)
        print(subprocess.run([*compose, "logs", "--tail", "40", "proxy", "web"], cwd=DIRECTORY, text=True, capture_output=True).stdout[-5000:])
        return 1
    finally:
        if os.environ.get("KEEP") != "1":
            subprocess.run([*compose, "down", "-v", "--remove-orphans"], cwd=DIRECTORY, capture_output=True)


if __name__ == "__main__":
    sys.exit(main())
