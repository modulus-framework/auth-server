#!/usr/bin/env python3
"""Compose check of webhook delivery to a real receiver over TLS, with the Worker's outbound guard on and the real OpenBao (FR-API-005, AS-API-06).

A tenant is created; its owner registers a webhook for `user.created` and creates a member. The receiver (a small HTTPS server on its own network, outside the private ranges) must get
the event, signed with the secret shown at registration, and then a test event signed with the rotated secret. A private address is refused at registration, and a name that resolves
to one is refused at delivery.

Needs the Console stack's .env values, and openssl. COMPOSE="podman compose" for Podman, KEEP=1 to leave the stack running. Standard library only.
"""
import base64, hashlib, hmac, importlib.util, json, os, secrets, ssl, subprocess, sys, tempfile, time, urllib.request
from pathlib import Path

import compose_owner
from compose_owner import OWNER, OWNER_PASSWORD, Browser, Failed, check

_here = Path(__file__).resolve().parent
_spec = importlib.util.spec_from_file_location("logout_check", _here / "compose-logout-check.py")
logout = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(logout)
recovery, console = logout.recovery, logout.console

RP_HOST = logout.RP_HOST
# Prints what it is sent, with the exact bytes, and answers 200. Runs in the receiver's container.
RECEIVER = """
import base64, http.server, json, ssl
class Handler(http.server.BaseHTTPRequestHandler):
    def do_POST(self):
        body = self.rfile.read(int(self.headers.get('Content-Length', 0)))
        print('RECEIVED ' + json.dumps({'path': self.path, 'timestamp': self.headers.get('Synvro-Webhook-Timestamp'), 'signature': self.headers.get('Synvro-Webhook-Signature'),
                                        'correlation': self.headers.get('X-Correlation-Id'), 'body': base64.b64encode(body).decode()}), flush=True)
        self.send_response(200)
        self.end_headers()
context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
context.load_cert_chain('/certs/rp.crt', '/certs/rp.key')
server = http.server.HTTPServer(('0.0.0.0', 8443), Handler)
server.socket = context.wrap_socket(server.socket, server_side=True)
server.serve_forever()
"""


def scenario(base):
    sql, wait = console.sql, console.wait
    platform_host = compose_owner.HOST
    port = platform_host.rsplit(":", 1)[1]
    probe = Browser(base)
    wait("the stack", lambda: '"status":"up"' in probe.request("/health/ready")[2], 180)
    setup = wait("the setup token", lambda: console.run(console.CLI, "exec", console.container("web"), "dotnet", "Synvro.Host.Web.dll", "setup-token").stdout.strip(), 60)
    status, _, body = probe.request("/setup/owner", body={"setupToken": setup, "email": OWNER, "displayName": "Owner", "password": OWNER_PASSWORD})
    check(status == 201, f"setup answered {status}: {body}")
    wait("an Active platform organization", lambda: sql("select status from organizations.organizations where slug='platform'") == "Active")
    platform = recovery.Person(base, platform_host).sign_in(OWNER, OWNER_PASSWORD)

    slug = "hook" + secrets.token_hex(4)
    host, email = f"{slug}.auth.localhost:{port}", f"owner-{slug}@mail.example"
    status, body = platform.call("organizations", {"name": "Hooked", "slug": slug, "primaryHostname": host.split(":")[0], "ownerEmail": email}, "POST", "create-" + slug)
    check(status == 202, f"creating the tenant answered {status}: {body}")
    wait("an Active tenant", lambda: sql(f"select status from organizations.organizations where slug='{slug}'") == "Active")
    tenant = sql(f"select id from organizations.organizations where slug='{slug}'")

    person = recovery.Person(base, host)
    invitation = recovery.new_mail(email, set(), "accept-invitation?token=")
    wait("the tenant's host", lambda: person.request("/health/live")[0] != 421)
    recovery.accept_invitation(person, recovery.token_in(invitation, host, "accept-invitation"))
    owner = person.sign_in(email, recovery.PASSWORD)
    webhooks = f"organizations/{tenant}/webhooks"

    def expect(wanted, path, body=None, method="GET", key=None):
        status, answer = owner.call(path, body, method, key)
        check(status == wanted, f"{method} {path} answered {status}, not {wanted}: {answer[:400]}")
        return json.loads(answer) if answer else None

    refused = expect(422, webhooks, {"url": "https://10.0.0.5/hooks", "events": ["user.created"]}, "POST", "private-" + slug)
    check(refused["code"] == "webhook.url_not_allowed", f"a private address was refused with {refused}")

    created = expect(201, webhooks, {"url": f"https://{RP_HOST}:8443/hooks", "events": ["user.created"]}, "POST", "hook-" + slug)
    webhook, secret = created["id"], created["secret"]

    def received(event_type):
        lines = console.run(console.CLI, "logs", console.container("relying-party")).stdout.splitlines()
        for line in lines:
            if line.startswith("RECEIVED "):
                sent = json.loads(line.split(" ", 1)[1])
                raw = base64.b64decode(sent["body"])
                event = json.loads(raw)
                if event["organizationId"] == tenant and event["type"] == event_type:
                    return sent, raw, event
        return None

    def verified(sent, raw, signing_secret):
        expected = hmac.new(signing_secret.encode(), sent["timestamp"].encode() + b"." + raw, hashlib.sha256).hexdigest()
        check(hmac.compare_digest(expected, sent["signature"]), "the signature does not hold under the webhook's secret")
        check(abs(time.time() - int(sent["timestamp"])) < 300, "the timestamp is outside the replay window")

    member = f"mia-{slug}@mail.example"
    user = expect(201, f"organizations/{tenant}/users", {"username": member, "email": member, "displayName": "Mia", "sendInvitation": True}, "POST", "mia-" + slug)
    sent, raw, event = wait("the user.created delivery", lambda: received("user.created"), 90)
    verified(sent, raw, secret)
    check(sent["path"] == "/hooks" and event["data"]["userId"] == user["id"], f"the delivery is not about the new user: {event}")
    check(sent["correlation"] == event["correlationId"], "the correlation header does not match the event")
    check(member.encode() not in raw and b"Mia" not in raw, "the delivery carries personal data")

    rotated = expect(200, f"{webhooks}/{webhook}:rotate-secret", None, "POST")["secret"]
    check(rotated != secret, "rotation did not change the secret")
    expect(200, f"{webhooks}/{webhook}:test", None, "POST")
    sent, raw, _ = wait("the test delivery", lambda: received("webhook.test"), 90)
    verified(sent, raw, rotated)

    def statuses(of):
        return [(d["status"], d.get("lastError")) for d in expect(200, f"{webhooks}/{of}/deliveries")["items"]]

    wait("both deliveries to be recorded", lambda: statuses(webhook) == [("Delivered", None), ("Delivered", None)], 60)

    # A name is judged when it is resolved: this one is a service of the stack, on a private network.
    inside = expect(201, webhooks, {"url": "https://mailpit:8025/hooks", "events": ["user.created"]}, "POST", "inside-" + slug)["id"]
    expect(200, f"{webhooks}/{inside}:test", None, "POST")
    wait("the private destination to be refused", lambda: statuses(inside) == [("Failed", "address_blocked")], 60)

    expect(204, f"{webhooks}/{inside}", None, "DELETE")
    expect(204, f"{webhooks}/{webhook}", None, "DELETE")


def certificates(directory):
    logout.certificates(directory)
    receiver = directory / "certs" / "receiver.py"
    receiver.write_text(RECEIVER)
    os.chmod(receiver, 0o644)


def main():
    import shutil

    subprocess.run([shutil.which("bash") or "bash", (_here / "dev-cert.sh").as_posix()], check=True)
    directory = console.DIRECTORY
    certificates(directory)
    context = ssl.create_default_context(cafile=str(directory / "certs" / "dev.crt"))
    compose_owner.OPENER = urllib.request.build_opener(compose_owner.NoRedirect, urllib.request.HTTPSHandler(context=context))
    environment = directory / ".env"
    if not environment.exists():
        environment.write_text((directory / ".env.example").read_text())
    settings = dict(line.split("=", 1) for line in environment.read_text().splitlines() if "=" in line and not line.startswith("#"))
    port = settings.get("SYNVRO_TLS_PORT", "18443")
    console.tls_port = port
    compose_owner.HOST = f"platform.auth.localhost:{port}"
    console.browser_origin = f"https://platform.auth.localhost:{port}"
    with tempfile.NamedTemporaryFile("w", suffix=".yaml", delete=False) as override:
        override.write(logout.OVERRIDE % {"mailpit": console.MAILPIT_PORT, "rp": RP_HOST})
    compose = [*console.COMPOSE, "-f", override.name]
    try:
        subprocess.run([*compose, "up", "-d", "--build"], cwd=directory, check=True)
        scenario(f"https://127.0.0.1:{port}")
        print("OK: webhook delivery over TLS with the guard on: user.created and a test event signed with the secret held in OpenBao (also after rotation), no personal data in the body, "
              "and a private destination refused at registration and at delivery")
        return 0
    except Failed as failure:
        print("FAIL:", failure)
        for service in ("web", "worker"):
            lines = console.run(console.CLI, "logs", console.container(service)).stdout.splitlines()
            print(f"--- {service}:", *[line for line in lines if "ebhook" in line or "fail:" in line or "error" in line.lower()][-25:], sep="\n")
        return 1
    finally:
        if os.environ.get("KEEP") != "1":
            subprocess.run([*compose, "down", "-v"], cwd=directory, capture_output=True)
        os.unlink(override.name)


if __name__ == "__main__":
    sys.exit(main())
