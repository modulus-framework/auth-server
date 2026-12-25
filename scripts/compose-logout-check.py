#!/usr/bin/env python3
"""Compose check of back-channel logout to a real relying party over TLS after a platform sign-out of a tenant (AS-SES-27, AS-OID-27), with the Worker's outbound guard on.

A tenant is created; its owner registers two confidential web applications with a back-channel logout address, one signing with ES256 and one with RS256. A member signs in to
both. A platform owner then signs everyone of that tenant out. The relying party (a small HTTPS server on its own network, outside the private ranges) must receive one logout
token per application, signed with that application's algorithm by a key the tenant publishes, with the tenant's issuer and the session of the ID token; the member's refresh tokens
must be refused and signing in again must work.

Needs the Console stack's .env values, and openssl. COMPOSE="podman compose" for Podman, KEEP=1 to leave the stack running. Standard library only.
"""
import base64, hashlib, importlib.util, json, os, secrets, shutil, ssl, subprocess, sys, tempfile, time, urllib.parse, urllib.request
from pathlib import Path

import compose_owner
from compose_owner import CALLBACK, OWNER, OWNER_PASSWORD, Browser, Failed, check, field

_here = Path(__file__).resolve().parent
_spec = importlib.util.spec_from_file_location("owner_recovery_check", _here / "compose-owner-recovery-check.py")
recovery = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(recovery)
console = recovery.console

RP_HOST = "rp.example.test"
# Prints what it is sent, answers 200. Runs in the relying party's container.
RECEIVER = """
import http.server, ssl, sys
class Handler(http.server.BaseHTTPRequestHandler):
    def do_POST(self):
        body = self.rfile.read(int(self.headers.get('Content-Length', 0))).decode()
        print('RECEIVED ' + self.path + ' ' + body, flush=True)
        self.send_response(200)
        self.end_headers()
context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
context.load_cert_chain('/certs/rp.crt', '/certs/rp.key')
server = http.server.HTTPServer(('0.0.0.0', 8443), Handler)
server.socket = context.wrap_socket(server.socket, server_side=True)
server.serve_forever()
"""
# The relying party sits on a subnet that is not a private one, so that the guard (AB-16) stays on as in production. The network is local to this machine.
OVERRIDE = """
services:
  mailpit:
    ports:
      - "127.0.0.1:%(mailpit)s:8025"
  web:
    environment:
      SYNVRO_AuthFlows__PageRateLimit__PermitLimit: "200"
      SYNVRO_AuthFlows__PageRateLimit__BurstPermitLimit: "600"
  worker:
    environment:
      SSL_CERT_FILE: /certs/logout-bundle.crt
    volumes:
      - ./certs:/certs:ro
    networks:
      - default
      - rp
  relying-party:
    image: docker.io/library/python:3.13-slim
    command: ["python", "/certs/receiver.py"]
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

# P-256, for checking ES256 signatures without a library.
P = 0xffffffff00000001000000000000000000000000ffffffffffffffffffffffff
N = 0xffffffff00000000ffffffffffffffffbce6faada7179e84f3b9cac2fc632551
G = (0x6b17d1f2e12c4247f8bce6e563a440f277037d812deb33a0f4a13945d898c296, 0x4fe342e2fe1a7f9b8ee7eb4a7c0f9e162bce33576b315ececbb6406837bf51f5)


def add(one, two):
    if one is None or two is None:
        return one or two
    if one[0] == two[0] and (one[1] + two[1]) % P == 0:
        return None
    slope = (3 * one[0] * one[0] - 3) * pow(2 * one[1], -1, P) if one == two else (two[1] - one[1]) * pow(two[0] - one[0], -1, P)
    x = (slope * slope - one[0] - two[0]) % P
    return x, (slope * (one[0] - x) - one[1]) % P


def multiply(scalar, point):
    result = None
    while scalar:
        if scalar & 1:
            result = add(result, point)
        point, scalar = add(point, point), scalar >> 1
    return result


def raw(text):
    return base64.urlsafe_b64decode(text + "=" * (-len(text) % 4))


def number(text):
    return int.from_bytes(raw(text), "big")


def verified(token, keys):
    """The header and claims of a token whose signature holds under the published key it names."""
    head, body, signature = token.split(".")
    header = json.loads(raw(head))
    key = next((k for k in keys if k["kid"] == header["kid"]), None)
    check(key, f"the token names a key that is not published: {header}")
    digest = hashlib.sha256(f"{head}.{body}".encode()).digest()
    if header["alg"] == "RS256":
        modulus = number(key["n"])
        length = (modulus.bit_length() + 7) // 8
        wanted = bytes.fromhex("3031300d060960864801650304020105000420") + digest
        padded = b"\x00\x01" + b"\xff" * (length - len(wanted) - 3) + b"\x00" + wanted
        good = pow(int.from_bytes(raw(signature), "big"), number(key["e"]), modulus).to_bytes(length, "big") == padded
    else:
        check(header["alg"] == "ES256", f"an unexpected algorithm: {header}")
        value = raw(signature)
        r, s = int.from_bytes(value[:32], "big"), int.from_bytes(value[32:], "big")
        inverse = pow(s, -1, N)
        point = add(multiply(int.from_bytes(digest, "big") * inverse % N, G), multiply(r * inverse % N, (number(key["x"]), number(key["y"]))))
        good = len(value) == 64 and 0 < r < N and 0 < s < N and point is not None and point[0] % N == r
    check(good, f"the signature does not hold: {header}")
    return header, json.loads(raw(body))


def scenario(base, compose):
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

    slug = "out" + secrets.token_hex(4)
    host, email = f"{slug}.auth.localhost:{port}", f"owner-{slug}@mail.example"
    status, body = platform.call("organizations", {"name": "Signed out", "slug": slug, "primaryHostname": host.split(":")[0], "ownerEmail": email}, "POST", "create-" + slug)
    check(status == 202, f"creating the tenant answered {status}: {body}")
    wait("an Active tenant", lambda: sql(f"select status from organizations.organizations where slug='{slug}'") == "Active")
    tenant = sql(f"select id from organizations.organizations where slug='{slug}'")

    person = recovery.Person(base, host)
    invitation = recovery.new_mail(email, set(), "accept-invitation?token=")
    wait("the tenant's host", lambda: person.request("/health/live")[0] != 421)
    recovery.accept_invitation(person, recovery.token_in(invitation, host, "accept-invitation"))
    owner = person.sign_in(email, recovery.PASSWORD)
    organization = f"organizations/{tenant}"

    def expect(who, wanted, path, body=None, method="GET", key=None):
        status, answer = who.call(path, body, method, key)
        check(status == wanted, f"{method} {path} answered {status}, not {wanted}: {answer[:400]}")
        return json.loads(answer) if answer else None

    member = f"mia-{slug}@mail.example"
    expect(owner, 201, f"{organization}/users", {"username": member, "email": member, "displayName": "Mia", "sendInvitation": True}, "POST", "mia-" + slug)
    mia = recovery.Person(base, host)
    recovery.accept_invitation(mia, recovery.token_in(recovery.new_mail(member, set(), "accept-invitation?token="), host, "accept-invitation"))

    applications = {}
    for algorithm in ("ES256", "RS256"):
        created = expect(owner, 201, f"{organization}/applications", {"name": "Notes " + algorithm, "type": "web", "scopes": ["openid", "offline_access"], "redirectUris": [CALLBACK],
                                                                       "firstParty": True, "idTokenSigningAlg": algorithm}, "POST", f"{algorithm}-{slug}")
        path = f"/{algorithm.lower()}"
        expect(owner, 200, f"{organization}/applications/{created['application']['id']}/backchannel-logout", {"uri": f"https://{RP_HOST}:8443{path}", "sessionRequired": True}, "PUT")
        applications[path] = {"algorithm": algorithm, "client_id": created["application"]["clientId"], "client_secret": created["clientSecret"]}

    def discovery():
        compose_owner.HOST = host
        document = json.loads(Browser(base).request("/.well-known/openid-configuration")[2])
        keys = json.loads(Browser(base).request(urllib.parse.urlparse(document["jwks_uri"]).path)[2])["keys"]
        return document["issuer"], keys

    def sign_in(browser, application):
        """The code flow with PKCE; a second application reuses the session."""
        compose_owner.HOST = host
        verifier = secrets.token_urlsafe(48)
        challenge = base64.urlsafe_b64encode(hashlib.sha256(verifier.encode()).digest()).decode().rstrip("=")
        query = urllib.parse.urlencode({"response_type": "code", "client_id": application["client_id"], "redirect_uri": CALLBACK, "scope": "openid offline_access", "state": "s",
                                        "code_challenge": challenge, "code_challenge_method": "S256"})
        location, _ = console.go(browser, "/connect/authorize?" + query)
        if "auth/login" in location:
            _, page = console.go(browser, console.local(location), expect=(200,))
            form = {"username": member, "password": recovery.PASSWORD, "csrf": field(page, "csrf"), "return_url": field(page, "return_url")}
            status, headers, answer = recovery.limited(lambda: browser.request("/auth/login", form))
            check(status in (302, 303), f"the member's sign-in answered {status}: {answer[-400:]}")
            location, _ = console.go(browser, console.local(headers["Location"]))
        code = urllib.parse.parse_qs(urllib.parse.urlparse(location).query).get("code")
        check(code, f"no code after sign-in: {location}")
        status, _, body = Browser(base).request("/connect/token", {"grant_type": "authorization_code", "code": code[0], "code_verifier": verifier, "redirect_uri": CALLBACK,
                                                                    "client_id": application["client_id"], "client_secret": application["client_secret"]})
        check(status == 200, f"the code exchange answered {status}: {body}")
        return json.loads(body)

    browser = Browser(base)
    issuer, keys = discovery()
    sessions = {}
    for path, application in applications.items():
        tokens = sign_in(browser, application)
        header, claims = verified(tokens["id_token"], keys)
        check(header["alg"] == application["algorithm"], f"the ID token of {path} is signed with {header['alg']}")
        sessions[path] = claims.get("sid")
        application["refresh_token"] = tokens["refresh_token"]

    platform.sign_in_again()
    expect(platform, 200, f"organizations/{tenant}/sessions:revoke-all", {"reason": "Compose check"}, "POST")

    def received():
        lines = console.run(console.CLI, "logs", console.container("relying-party")).stdout.splitlines()
        # Only this run's applications: a relying party kept from an earlier run (KEEP=1) still has that run's tokens in its log.
        ours = {application["client_id"] for application in applications.values()}
        found = [parts for parts in (line.split(" ", 2) for line in lines if line.startswith("RECEIVED "))
                 if json.loads(raw(urllib.parse.parse_qs(parts[2])["logout_token"][0].split(".")[1]))["aud"] in ours]
        return found if {path for _, path, _ in found} >= set(applications) else None

    for _, path, body in wait("a logout at each application", received, 90):
        token = urllib.parse.parse_qs(body)["logout_token"][0]
        header, claims = verified(token, discovery()[1])
        application = applications[path]
        audience = claims["aud"] if isinstance(claims["aud"], list) else [claims["aud"]]
        check(header["alg"] == application["algorithm"] and header["typ"] == "logout+jwt", f"the logout token of {path} has the header {header}")
        check(claims["iss"] == issuer and audience == [application["client_id"]], f"the logout token of {path} is for someone else: {claims}")
        check("http://schemas.openid.net/event/backchannel-logout" in claims["events"] and "nonce" not in claims, f"not a logout token: {claims}")
        check(sessions[path] and claims["sid"] == sessions[path] and claims["jti"] and claims["exp"] > time.time(), f"the logout token of {path} does not name the session: {claims}")

    compose_owner.HOST = host
    for path, application in applications.items():
        status, _, body = Browser(base).request("/connect/token", {"grant_type": "refresh_token", "refresh_token": application["refresh_token"],
                                                                    "client_id": application["client_id"], "client_secret": application["client_secret"]})
        check(status == 400 and "invalid_grant" in body, f"the refresh token of {path} must be refused after the sign-out, got {status}: {body[:200]}")
    check(sign_in(Browser(base), applications["/rs256"])["id_token"], "the member can sign in again")
    delivered = wait("the deliveries to be recorded", lambda: sql(f"select count(*) from protocol.backchannel_logout_deliveries where organization_id='{tenant}' and status='Delivered'") == "2", 60)
    check(delivered, "both deliveries must be recorded")


def certificates(directory):
    certs = directory / "certs"
    subprocess.run([shutil.which("openssl") or "openssl", "req", "-x509", "-newkey", "ec", "-pkeyopt", "ec_paramgen_curve:prime256v1", "-nodes", "-days", "30", "-keyout", str(certs / "rp.key"),
                    "-out", str(certs / "rp.crt"), "-subj", f"/CN={RP_HOST}", "-addext", f"subjectAltName=DNS:{RP_HOST}", "-addext", "basicConstraints=critical,CA:TRUE",
                    "-addext", "extendedKeyUsage=serverAuth"], check=True, capture_output=True, env={**os.environ, "MSYS2_ARG_CONV_EXCL": "/CN="})
    (certs / "receiver.py").write_text(RECEIVER)
    (certs / "logout-bundle.crt").write_bytes((certs / "dev.crt").read_bytes() + (certs / "rp.crt").read_bytes())
    for name in ("rp.key", "rp.crt", "receiver.py", "logout-bundle.crt"):
        os.chmod(certs / name, 0o644)  # the containers run as unprivileged users; development only


def main():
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
        override.write(OVERRIDE % {"mailpit": console.MAILPIT_PORT, "rp": RP_HOST})
    compose = [*console.COMPOSE, "-f", override.name]
    try:
        subprocess.run([*compose, "up", "-d", "--build"], cwd=directory, check=True)
        scenario(f"https://127.0.0.1:{port}", compose)
        print("OK: a platform sign-out of a tenant reaches a relying party over TLS with the guard on: one logout token per application, ES256 and RS256, verified against the published "
              "keys, naming the session; the refresh tokens are refused and signing in again works")
        return 0
    except Failed as failure:
        print("FAIL:", failure)
        return 1
    finally:
        if os.environ.get("KEEP") != "1":
            subprocess.run([*compose, "down", "-v"], cwd=directory, capture_output=True)
        os.unlink(override.name)


if __name__ == "__main__":
    sys.exit(main())
