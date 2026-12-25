#!/usr/bin/env python3
"""A request sent to a web instance that has just gone must still be answered (FR-OPS-005, G-51).

Runs the proxy image with the repository's own configuration in front of two upstreams: a stand-in web host, and one that does not answer, as an instance that was
removed or hangs before the proxy noticed. Four POSTs in turn must each be answered 200 within 8 s (our clients give up at 10 s). No stack is needed: two containers on an own network,
removed afterwards. Two cases: the address is gone (nothing has it), and the instance is silent (paused: it takes the connection and says nothing). Usage: compose-proxy-failover-check.py haproxy|nginx. COMPOSE="podman compose" selects Podman. Needs openssl. Standard library only.
"""
import os, ssl, subprocess, sys, tempfile, time, urllib.error, urllib.request
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
CLI = os.environ.get("COMPOSE", "docker compose").split()[0]
IMAGES = {"haproxy": "docker.io/library/haproxy:3.2-alpine", "nginx": "docker.io/library/nginx:1.28-alpine"}
NAME = f"synvro-failover-check-{os.getpid()}"
LIMIT = 8.0


def run(*arguments, check=True):
    done = subprocess.run(arguments, capture_output=True, text=True)
    if check and done.returncode != 0:
        raise SystemExit(f"FAIL: {' '.join(arguments)}\n{done.stderr.strip()}")
    return done.stdout.strip()


def certificate(directory):
    run("openssl", "req", "-x509", "-newkey", "rsa:2048", "-nodes", "-days", "1", "-subj", "/CN=localhost", "-addext", "subjectAltName=DNS:localhost",
        "-keyout", str(directory / "tls.key"), "-out", str(directory / "tls.crt"))
    (directory / "backend-ca.crt").write_bytes((directory / "tls.crt").read_bytes())
    (directory / "both.pem").write_bytes((directory / "tls.crt").read_bytes() + (directory / "tls.key").read_bytes())
    for file in directory.iterdir():
        file.chmod(0o644)  # test certificates only; the images do not run as root
    directory.chmod(0o755)


def requests(proxy, work, upstream):
    """Starts the proxy in front of `upstream` and the good instance, sends four POSTs, removes it."""
    if proxy == "haproxy":
        (work / "backend.cfg").write_text("backend web\n  balance roundrobin\n  default-server ssl verify required ca-file /certs/backend-ca.crt sni str(localhost) verifyhost localhost\n"
                                          f"  server other {upstream}:8443\n  server good good:8443\n")
        mounts = ["-v", f"{ROOT / 'deploy/proxy/haproxy.cfg'}:/proxy/haproxy.cfg:ro", "-v", f"{work / 'backend.cfg'}:/proxy/backend.cfg:ro"]
        command = ["haproxy", "-f", "/proxy/haproxy.cfg", "-f", "/proxy/backend.cfg"]
    else:
        config = (ROOT / "deploy/proxy/nginx.conf").read_text()
        if config.count("server web:8443;") != 1:
            raise SystemExit("FAIL: nginx.conf no longer names the upstream this check replaces")
        (work / "nginx.conf").write_text(config.replace("server web:8443;", f"server {upstream}:8443; server good:8443;"))
        (work / "nginx.conf").chmod(0o644)
        mounts, command = ["-v", f"{work / 'nginx.conf'}:/etc/nginx/nginx.conf:ro"], []
    run(CLI, "run", "-d", "--name", f"{NAME}-proxy", "--network", NAME, "-p", "127.0.0.1::8443", "-v", f"{work}:/certs:ro", *mounts, IMAGES[proxy], *command)
    port = run(CLI, "port", f"{NAME}-proxy", "8443").splitlines()[0].rsplit(":", 1)[1]
    time.sleep(3)
    context = ssl.create_default_context(cafile=str(work / "tls.crt"))
    opener = urllib.request.build_opener(urllib.request.ProxyHandler({}), urllib.request.HTTPSHandler(context=context))
    results = []
    for _ in range(4):
        started = time.time()
        try:
            outcome = opener.open(urllib.request.Request(f"https://localhost:{port}/connect/token", data=b"x=1", method="POST"), timeout=30).status
        except urllib.error.HTTPError as error:
            outcome = error.code
        except OSError as error:
            outcome = type(error).__name__
        results.append((outcome, round(time.time() - started, 1)))
    run(CLI, "rm", "-f", "-v", f"{NAME}-proxy")
    return results


def main():
    proxy = sys.argv[1] if len(sys.argv) == 2 else ""
    if proxy not in IMAGES:
        raise SystemExit(__doc__)
    with tempfile.TemporaryDirectory() as temporary:
        work = Path(temporary)
        certificate(work)
        try:
            run(CLI, "network", "create", NAME)
            subnet = run(CLI, "network", "inspect", NAME, "--format", "{{(index .Subnets 0).Subnet}}" if CLI == "podman" else "{{(index .IPAM.Config 0).Subnet}}")
            gone = subnet.split("/")[0].rsplit(".", 1)[0] + ".250"
            (work / "good.cfg").write_text("defaults\n  mode http\n  timeout connect 5s\n  timeout client 30s\n  timeout server 30s\n"
                                           "frontend f\n  bind :8443 ssl crt /certs/both.pem\n  http-request return status 200\n")
            run(CLI, "run", "-d", "--name", f"{NAME}-good", "--network", NAME, "--network-alias", "good", "-v", f"{work}:/certs:ro",
                "-v", f"{work / 'good.cfg'}:/usr/local/etc/haproxy/haproxy.cfg:ro", IMAGES["haproxy"])
            run(CLI, "run", "-d", "--name", f"{NAME}-silent", "--network", NAME, "--network-alias", "silent", "-v", f"{work}:/certs:ro",
                "-v", f"{work / 'good.cfg'}:/usr/local/etc/haproxy/haproxy.cfg:ro", IMAGES["haproxy"])
            time.sleep(2)
            run(CLI, "pause", f"{NAME}-silent")
            results = {case: requests(proxy, work, upstream) for case, upstream in (("gone", gone), ("silent", "silent"))}
        finally:
            run(CLI, "unpause", f"{NAME}-silent", check=False)
            run(CLI, "rm", "-f", "-v", f"{NAME}-proxy", f"{NAME}-good", f"{NAME}-silent", check=False)
            run(CLI, "network", "rm", NAME, check=False)
    for case, answers in results.items():
        print(f"{proxy}, instance {case}: (answer, seconds) {answers}")
    if failed := [case for case, answers in results.items() if any(outcome != 200 or seconds > LIMIT for outcome, seconds in answers)]:
        raise SystemExit(f"FAIL: behind {proxy}, requests were not all answered 200 within {LIMIT:.0f} s with an instance {' or '.join(failed)}")
    print(f"OK: behind {proxy}, requests are answered although one instance is gone or silent")


if __name__ == "__main__":
    main()
