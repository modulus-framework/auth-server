#!/usr/bin/env python3
"""Compose check of `private_key_jwt` with a published key set, read over TLS with the web host's outbound guard on (FR-APP-002, AS-APP-04, AS-APP-43).

A tenant is created; its owner gives a machine application the address of its key set, on a small HTTPS server on its own network outside the private ranges. The application then gets
a token with an assertion signed by that key, and no longer does once the address is removed. A private address, and a name that resolves to one, are refused when set.

Needs the Console stack's .env values, and openssl. COMPOSE="podman compose" for Podman, KEEP=1 to leave the stack running. Standard library only.
"""
import base64, hashlib, importlib.util, json, os, secrets, shutil, ssl, subprocess, sys, tempfile, time, urllib.request
from pathlib import Path

import compose_owner
from compose_owner import OWNER, OWNER_PASSWORD, Browser, Failed, check

_here = Path(__file__).resolve().parent
_spec = importlib.util.spec_from_file_location("logout_check", _here / "compose-logout-check.py")
logout = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(logout)
recovery, console = logout.recovery, logout.console

RP_HOST = logout.RP_HOST
SERVER = """
import functools, http.server, ssl
server = http.server.HTTPServer(('0.0.0.0', 8443), functools.partial(http.server.SimpleHTTPRequestHandler, directory='/certs/published'))
context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
context.load_cert_chain('/certs/rp.crt', '/certs/rp.key')
server.socket = context.wrap_socket(server.socket, server_side=True)
server.serve_forever()
"""
# As in the logout check, the client's server sits on a subnet that is not a private one, so that the guard (AB-16) stays on as in production. Here it is the web host that fetches.
OVERRIDE = """
services:
  mailpit:
    ports:
      - "127.0.0.1:%(mailpit)s:8025"
  web:
    environment:
      SSL_CERT_FILE: /certs/logout-bundle.crt
    volumes:
      - ./certs:/certs:ro
    networks:
      - default
      - rp
  client-server:
    image: docker.io/library/python:3.13-slim
    command: ["python", "/certs/keyserver.py"]
    volumes:
      - ./certs:/certs:ro
    networks:
      rp:
        aliases:
          - %(rp)s
networks:
  default: {}
  rp:
    ipam:
      config:
        - subnet: 11.214.0.0/24
"""


def text(data):
    return base64.urlsafe_b64encode(data).decode().rstrip("=")


def new_key():
    """A P-256 key without a library (the curve arithmetic is the logout check's). For this check only."""
    secret = secrets.randbelow(logout.N - 1) + 1
    x, y = logout.multiply(secret, logout.G)
    return secret, {"kty": "EC", "crv": "P-256", "x": text(x.to_bytes(32, "big")), "y": text(y.to_bytes(32, "big")), "kid": secrets.token_hex(8), "use": "sig", "alg": "ES256"}


def assertion(client_id, audience, secret, kid):
    now = int(time.time())
    signed = ".".join(text(json.dumps(part).encode()) for part in (
        {"alg": "ES256", "typ": "client-authentication+jwt", "kid": kid},
        {"iss": client_id, "sub": client_id, "aud": audience, "jti": secrets.token_hex(16), "iat": now, "nbf": now, "exp": now + 60}))
    digest = int.from_bytes(hashlib.sha256(signed.encode()).digest(), "big")
    while True:
        k = secrets.randbelow(logout.N - 1) + 1
        r = logout.multiply(k, logout.G)[0] % logout.N
        s = pow(k, -1, logout.N) * (digest + r * secret) % logout.N
        if r and s:
            return signed + "." + text(r.to_bytes(32, "big") + s.to_bytes(32, "big"))


def scenario(base, key, kid):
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

    slug = "jwks" + secrets.token_hex(4)
    host, email = f"{slug}.auth.localhost:{port}", f"owner-{slug}@mail.example"
    status, body = platform.call("organizations", {"name": "Keyed", "slug": slug, "primaryHostname": host.split(":")[0], "ownerEmail": email}, "POST", "create-" + slug)
    check(status == 202, f"creating the tenant answered {status}: {body}")
    wait("an Active tenant", lambda: sql(f"select status from organizations.organizations where slug='{slug}'") == "Active")
    tenant = sql(f"select id from organizations.organizations where slug='{slug}'")

    person = recovery.Person(base, host)
    invitation = recovery.new_mail(email, set(), "accept-invitation?token=")
    wait("the tenant's host", lambda: person.request("/health/live")[0] != 421)
    recovery.accept_invitation(person, recovery.token_in(invitation, host, "accept-invitation"))
    owner = person.sign_in(email, recovery.PASSWORD)

    def expect(wanted, path, body=None, method="GET", key=None):
        status, answer = owner.call(path, body, method, key)
        check(status == wanted, f"{method} {path} answered {status}, not {wanted}: {answer[:400]}")
        return json.loads(answer) if answer else None

    created = expect(201, f"organizations/{tenant}/applications", {"name": "Batch", "type": "m2m", "firstParty": True}, "POST", "app-" + slug)["application"]
    client_id, address = created["clientId"], f"organizations/{tenant}/applications/{created['id']}/jwks-uri"
    for inside in ("https://10.0.0.5/jwks.json", "https://mailpit:8025/jwks.json"):
        refused = expect(422, address, {"jwksUri": inside}, "PUT")
        check(refused["code"] == "application.jwks_uri_unreachable", f"{inside} was refused with {refused}")
    published = f"https://{RP_HOST}:8443/jwks.json"
    expect(200, address, {"jwksUri": published}, "PUT")

    compose_owner.HOST = host
    issuer = json.loads(Browser(base).request("/.well-known/openid-configuration")[2])["issuer"]

    def token():
        compose_owner.HOST = host
        status, _, body = Browser(base).request("/connect/token", {"grant_type": "client_credentials", "client_assertion_type": "urn:ietf:params:oauth:client-assertion-type:jwt-bearer",
                                                                    "client_assertion": assertion(client_id, issuer, key, kid)})
        return status, body

    status, body = token()
    check(status == 200 and "access_token" in body, f"an assertion signed with the published key answered {status}: {body}")
    expect(200, address, {"jwksUri": None}, "PUT")
    status, body = token()
    check(status in (400, 401) and "invalid_client" in body, f"after the address was removed the token endpoint answered {status}: {body}")


def main():
    subprocess.run([shutil.which("bash") or "bash", (_here / "dev-cert.sh").as_posix()], check=True)
    directory = console.DIRECTORY
    logout.certificates(directory)
    key, jwk = new_key()
    published = directory / "certs" / "published"
    published.mkdir(exist_ok=True)
    published.chmod(0o755)
    (published / "jwks.json").write_text(json.dumps({"keys": [jwk]}))
    (directory / "certs" / "keyserver.py").write_text(SERVER)
    for file in (published / "jwks.json", directory / "certs" / "keyserver.py"):
        file.chmod(0o644)  # the containers run as unprivileged users; development only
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
        override.write(OVERRIDE % {"mailpit": console.MAILPIT_PORT, "rp": RP_HOST})
    compose = [*console.COMPOSE, "-f", override.name]
    try:
        subprocess.run([*compose, "up", "-d", "--build"], cwd=directory, check=True)
        scenario(f"https://127.0.0.1:{port}", key, jwk["kid"])
        print("OK: a machine application authenticated with the key it publishes, read over TLS with the guard on; private destinations were refused, and removing the address ended it")
        return 0
    except Failed as failure:
        print("FAIL:", failure)
        lines = console.run(console.CLI, "logs", console.container("web")).stdout.splitlines()
        print("--- web:", *[line for line in lines if "jwks" in line.lower() or "fail:" in line or "error" in line.lower()][-25:], sep="\n")
        return 1
    finally:
        if os.environ.get("KEEP") != "1":
            subprocess.run([*compose, "down", "-v"], cwd=directory, capture_output=True)
        os.unlink(override.name)


if __name__ == "__main__":
    sys.exit(main())
