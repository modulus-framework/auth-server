#!/usr/bin/env python3
"""Multi-instance check (FR-OPS-005, AS-OPS-05 in part, AC-024): three web instances and one worker behind HAProxy, which sends each request to the next instance.

Checked: all three serve; a sign-in whose steps land on different instances works; a tenant's signing key revoked through one instance is at once gone from the published keys of every instance; a platform key asked to be revoked is only requested, and stays published on every instance until a second platform owner approves (AS-KEY-14; compose-platform-key-check.py covers the approval on one instance) (FR-KEY-004, ADR-005: PostgreSQL decides kid state); a rotated signing key is used and accepted by every instance at once; a suspended organization is refused by every instance
within 5 seconds. The Console's own flows on three instances are `SCALE=3 PROXY=haproxy python3 scripts/compose-console-check.py`.

What it does not show: load, an instance failing in the middle of a flow, or the whole .NET suite, which runs against one in-process host. COMPOSE="podman compose" for Podman, KEEP=1 to leave
the stack running. It removes the stack's volumes. Standard library only.
"""
import base64, json, os, re, secrets, shlex, shutil, ssl, subprocess, sys, time, urllib.parse, urllib.request
from pathlib import Path

import compose_owner
from compose_owner import OWNER, OWNER_PASSWORD, Browser, Failed, check, exchange, field, start_sign_in, totp

ROOT = Path(__file__).resolve().parent.parent
DIRECTORY = ROOT / "deploy" / "compose"
COMPOSE = [*shlex.split(os.environ.get("COMPOSE", "docker compose")), "-f", "compose.yaml", "-f", "compose.console.yaml", "-f", "compose.haproxy.yaml", "-f", "compose.scale.yaml"]
CLI = COMPOSE[0]
INSTANCES = 3
ROUNDS = INSTANCES * 4  # the proxy takes turns, so this many requests in a row reach every instance several times


def wait(what, probe, seconds=240):
    deadline = time.monotonic() + seconds
    while time.monotonic() < deadline:
        try:
            value = probe()
        except (OSError, ValueError, IndexError, subprocess.CalledProcessError):
            value = None
        if value:
            return value
        time.sleep(1)
    raise Failed("timed out waiting for " + what)


def run(*arguments):
    return subprocess.run(arguments, cwd=DIRECTORY, check=True, text=True, capture_output=True)


def containers(name):
    return run(CLI, "ps", "--filter", "label=com.docker.compose.project=synvro", "--filter", "label=com.docker.compose.service=" + name, "--format", "{{.Names}}").stdout.split()


def sql(query):
    return run(CLI, "exec", "-i", containers("postgres")[0], "psql", "-U", "synvro_migrator", "synvro", "-qtA", "-v", "ON_ERROR_STOP=1", "-c", query).stdout.strip()


def serving():
    """The instances the proxy has sent a request to."""
    logs = run(CLI, "logs", containers("proxy")[0])
    return set(re.findall(r" web/(web\d+) ", logs.stdout + logs.stderr))


def owner_sessions(base):
    """The owner's first sign-in (enrolment), and a way to sign in again with the same authenticator."""
    browser, verifier, return_url, status, page = start_sign_in(base, OWNER, OWNER_PASSWORD)
    match = re.search(r"<strong>Key</strong><br><code>([A-Z2-7 ]+)</code>", page)
    check(status == 200 and match, f"the owner must be made to enrol, got {status}: {page[-400:]}")
    key = match.group(1).replace(" ", "")

    def second_step(browser, verifier, return_url, page, path):
        status, _, answer = browser.request(path, {"code": totp(key), "return_url": return_url, "csrf": field(page, "csrf")})
        check("__Host-synvro_session" in browser.cookies, f"the second step answered {status}: {answer[-400:]}")
        return exchange(browser, verifier, return_url)

    def again():
        browser, verifier, return_url, status, page = start_sign_in(base, OWNER, OWNER_PASSWORD)
        check(status == 200, f"the owner's password answered {status}")
        return second_step(browser, verifier, return_url, page, "/auth/login/mfa")

    return second_step(browser, verifier, return_url, page, "/auth/login/enroll"), again


def remove():
    """Removes the stack and its volumes. podman-compose cannot remove replicas that others depend on and keeps the volumes, so Podman's containers go first."""
    if "podman" in CLI:
        ids = subprocess.run([CLI, "ps", "-aq", "--filter", "label=com.docker.compose.project=synvro"], text=True, capture_output=True).stdout.split()
        if ids:
            subprocess.run([CLI, "rm", "-f", "--depend", *ids], capture_output=True)
    subprocess.run([*COMPOSE, "down", "-v", "--remove-orphans"], cwd=DIRECTORY, capture_output=True)


def scenario(base):
    wait("the stack", lambda: Browser(base).request("/health/live")[0] == 200)
    check(len(containers("web")) == INSTANCES, f"expected {INSTANCES} web containers, found {containers('web')}")

    def setup_tokens():
        # Each instance that started replaced the token and left its own file: only the last one is valid. (An installation starts one instance for setup.)
        tokens = []
        for name in containers("web"):
            result = subprocess.run([CLI, "exec", name, "dotnet", "Synvro.Host.Web.dll", "setup-token"], cwd=DIRECTORY, text=True, capture_output=True)
            if result.returncode == 0 and result.stdout.strip():
                tokens.append(result.stdout.strip())
        return tokens

    tokens = wait("a setup token from each instance", lambda: (found := setup_tokens()) and found, 90)
    answers = []
    for token in tokens:
        status, _, body = Browser(base).request("/setup/owner", body={"setupToken": token, "email": OWNER, "displayName": "Owner", "password": OWNER_PASSWORD})
        answers.append(status)
        if status == 201:
            break
    check(answers[-1] == 201, f"setup answered {answers}: {body}")
    wait("an Active platform organization", lambda: sql("select status from organizations.organizations where slug='platform'") == "Active")
    platform = sql("select id from organizations.organizations where slug='platform'")
    api = f"/admin/v1/organizations/{platform}"
    # Each instance remembers for up to 30 seconds that the host name was unknown before setup.
    wait("every instance knowing the platform", lambda: all(Browser(base).request("/.well-known/openid-configuration")[0] == 200 for _ in range(ROUNDS)), 90)
    wait("all instances serving", lambda: len(serving()) == INSTANCES, 90)
    print(f"{INSTANCES} instances serving: {sorted(serving())}")

    admin, sign_in_again = owner_sessions(base)  # authorize, password, enrolment, authorize and the code exchange go to different instances
    print("signed in with the steps of one sign-in spread over the instances")

    def call(path, token, body=None, method="GET"):
        status, _, answer = Browser(base).request(path, body=body, headers={"Authorization": "Bearer " + token, "Idempotency-Key": "scale-" + secrets.token_hex(8)}, method=method)
        return status, answer

    status, answer = call(api + "/applications", admin, {"name": "Scale probe", "type": "m2m", "scopes": ["admin"]}, "POST")
    check(status == 201, f"create machine client answered {status}: {answer}")
    machine = json.loads(answer)

    def machine_kid():
        status, _, body = Browser(base).request("/connect/token", {"grant_type": "client_credentials", "client_id": machine["application"]["clientId"], "client_secret": machine["clientSecret"], "scope": "admin"})
        check(status == 200, f"machine token answered {status}: {body[-300:]}")
        return kid_of(json.loads(body)["access_token"])

    kid_of = lambda value: json.loads(base64.urlsafe_b64decode(value.split(".")[0] + "=="))["kid"]
    keys_path = urllib.parse.urlparse(json.loads(Browser(base).request("/.well-known/openid-configuration")[2])["jwks_uri"]).path
    published = lambda: {k["kid"] for k in json.loads(Browser(base).request(keys_path)[2])["keys"]}

    kid = kid_of(admin)
    # Every instance has the platform's key in its caches before anything is asked of it.
    for _ in range(ROUNDS):
        check(kid in published(), "the signing key must be published")
        check(call(api + "/keys", admin)[0] == 200, "the token must be accepted by every instance before the revocation")
        check(machine_kid() == kid, "every instance must sign with the Active key before the revocation")

    # A tenant's signing key revoked through one instance is at once gone from the published keys of every instance. The tenant is created here, and suspended further down.
    status, answer = call("/admin/v1/organizations", admin, {"name": "Acme", "slug": "acme", "primaryHostname": "acme.auth.localhost", "ownerEmail": "owner@acme.example"}, "POST")
    check(status == 202, f"create organization answered {status}: {answer}")
    wait("the organization Active", lambda: sql("select status from organizations.organizations where slug='acme'") == "Active")
    acme = sql("select id from organizations.organizations where slug='acme'")
    host = {"Host": "acme.auth.localhost"}
    wait("every instance serving the organization", lambda: all(Browser(base).request("/.well-known/openid-configuration", headers=host)[0] == 200 for _ in range(ROUNDS)), 90)

    def tenant_published():
        config = json.loads(Browser(base).request("/.well-known/openid-configuration", headers=host)[2])
        path = urllib.parse.urlparse(config["jwks_uri"]).path
        return {k["kid"] for k in json.loads(Browser(base).request(path, headers=host)[2])["keys"]}

    status, answer = call(f"/admin/v1/platform/organizations/{acme}/keys", admin)
    check(status == 200, f"listing the tenant's keys answered {status}: {answer}")
    tenant_kid = next(k["kid"] for k in json.loads(answer)["items"] if k["purpose"] == "signing" and k["state"] == "Active")
    for _ in range(ROUNDS):
        check(tenant_kid in tenant_published(), "the tenant's signing key must be published on every instance before it is revoked")

    status, answer = call(f"/admin/v1/organizations/{acme}/keys/{tenant_kid}:revoke", admin, {"reason": "multi-instance check"}, "POST")
    check(status == 200, f"revoke answered {status}: {answer}")
    still_published = sum(tenant_kid in tenant_published() for _ in range(ROUNDS))
    check(still_published == 0, f"after the revocation, of {ROUNDS} requests {still_published} still listed the revoked tenant key")
    print("revoked tenant key: gone from the published keys of every instance at once")

    # The platform's own key needs a second platform owner (AS-KEY-14): asking for it must change nothing on any instance.
    status, answer = call(f"{api}/keys/{kid}:revoke", admin, {"reason": "multi-instance check"}, "POST")
    check(status == 202, f"asking to revoke the platform key answered {status}: {answer}")
    missing = sum(kid not in published() for _ in range(ROUNDS))
    check(missing == 0, f"after the request, of {ROUNDS} requests {missing} did not list the platform key")
    print("platform key: a revocation is requested on one instance and changes nothing on any instance until a second platform owner approves")

    # Rotation: tokens signed with the new key are accepted by every instance, including those that had not seen it (AS-KEY-03).
    time.sleep(31)  # the authenticator accepts a code once
    admin = sign_in_again()
    for _ in range(ROUNDS):
        check(call(api + "/keys", admin)[0] == 200, "the new token must be accepted by every instance")
    status, answer = call(api + "/keys:rotate", admin, {"reason": "multi-instance check", "purpose": "signing"}, "POST")
    check(status == 200, f"rotate answered {status}: {answer}")
    rotated = []
    for _ in range(ROUNDS):
        status, _, body = Browser(base).request("/connect/token", {"grant_type": "client_credentials", "client_id": machine["application"]["clientId"], "client_secret": machine["clientSecret"], "scope": "admin"})
        check(status == 200, f"machine token answered {status}")
        rotated.append(json.loads(body)["access_token"])
    old_signed = sum(kid_of(value) == kid_of(admin) for value in rotated)
    # A machine client holds no role: 403 says the token was accepted, 401 that it was not.
    refused = sum(call(api + "/keys", value)[0] == 401 for value in rotated)
    check((old_signed, refused) == (0, 0), f"after the rotation, of {ROUNDS} requests each: {old_signed} signed with the old key, {refused} tokens of the new key refused")
    for _ in range(ROUNDS):
        check(call(api + "/keys", admin)[0] == 200, "a token signed before the rotation must stay accepted")
    print("rotated key: used by every instance at once, old and new tokens accepted")

    # A tenant organization suspended through one instance is refused by all within 5 seconds (AS-RLM-05).
    status, answer = call(f"/admin/v1/organizations/{acme}:suspend", admin, {"reason": "multi-instance check"}, "POST")
    check(status == 200, f"suspend answered {status}: {answer}")
    time.sleep(5)
    served = sum(Browser(base).request("/.well-known/openid-configuration", headers=host)[0] == 200 for _ in range(ROUNDS))
    check(served == 0, f"5 seconds after the suspension {served} of {ROUNDS} requests were still served")
    print("suspended organization: refused by every instance within 5 seconds")


def main():
    subprocess.run([shutil.which("bash") or "bash", (ROOT / "scripts" / "dev-cert.sh").as_posix()], check=True)
    context = ssl.create_default_context(cafile=str(DIRECTORY / "certs" / "dev.crt"))
    compose_owner.OPENER = urllib.request.build_opener(compose_owner.NoRedirect, urllib.request.HTTPSHandler(context=context))
    environment = DIRECTORY / ".env"
    if not environment.exists():
        environment.write_text((DIRECTORY / ".env.example").read_text())
    settings = dict(line.split("=", 1) for line in environment.read_text().splitlines() if "=" in line and not line.startswith("#"))
    port = settings.get("SYNVRO_TLS_PORT") or "18443"
    compose_owner.HOST = f"platform.auth.localhost:{port}"
    os.environ["ADMIN_SIGN_IN_REDIRECT_URI"] = compose_owner.CALLBACK
    os.environ["SCALE_CONSOLE"] = "false"
    remove()  # setup runs once on a database: start on new volumes
    try:
        subprocess.run([*COMPOSE, "up", "-d", "--build", "--scale", f"web={INSTANCES}"], cwd=DIRECTORY, check=True)
        scenario(f"https://127.0.0.1:{port}")
        print("OK: three web instances and one worker behind HAProxy: sign-in across instances, key revocation, rotation and organization suspension seen by all")
        return 0
    except Failed as failure:
        print("FAIL:", failure)
        return 1
    except subprocess.CalledProcessError as failure:
        print("FAIL: a command failed:", " ".join(map(str, failure.cmd[:6])), (failure.stderr or "")[-800:])
        return 1
    finally:
        if os.environ.get("KEEP") != "1":
            remove()


if __name__ == "__main__":
    sys.exit(main())
