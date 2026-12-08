#!/usr/bin/env python3
"""Compose introspection check (FR-OID-010, AS-OID-18, T023c; G-44, proposal-offline-token-window.md): what a resource server that checks a sensitive operation by introspection
is told on the real stack, in the two cases the proposal lists as untested through the whole stack.

A tenant is created; its owner accepts the invitation by mail and signs in on the tenant's host. Tokens come from the tenant's own confidential client (`synvro-admin-console`, its
secret read from OpenBao), and the same client introspects them. Then:
1. the tenant owner revokes the tenant's signing key: a token it signed is inactive at once, while a token signed afterwards by the fresh key is active (so the inactive answer is
   not introspection failing); the revoked key leaves the published keys;
2. the platform owner suspends the tenant: introspection on the tenant's host answers 403 `organization.unavailable` and never `active:true`, so the helper, which accepts only
   `active:true`, refuses (fail closed); the token endpoint is refused too;
3. the platform owner activates the tenant again: the token from before the suspension is inactive (AS-RLM-50, owner decision 2026-12-07: suspension signs everyone out, and the
   sign-out gate answers before the Worker's sweep), and so is the one from the revoked key.

Not covered: a suspended device, because device registration (spec 011, T015 to T025) is not built.

Needs the Console stack and the same .env values as the other Compose checks. COMPOSE="podman compose" for Podman, KEEP=1 to leave the stack running. Reads PostgreSQL and
OpenBao, writes to neither. Standard library only.
"""
import base64, hashlib, importlib.util, json, os, secrets, shutil, ssl, subprocess, sys, tempfile, urllib.parse, urllib.request
from pathlib import Path

import compose_owner
from compose_owner import OWNER, OWNER_PASSWORD, Browser, Failed, check

_here = Path(__file__).resolve().parent
_spec = importlib.util.spec_from_file_location("owner_recovery_check", _here / "compose-owner-recovery-check.py")
recovery = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(recovery)
console = recovery.console

CLIENT = "synvro-admin-console"
observed = []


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

    # A tenant and its owner, the real way.
    slug = "intro" + secrets.token_hex(4)
    host, email = f"{slug}.auth.localhost:{port}", f"owner-{slug}@mail.example"
    status, body = platform.call("organizations", {"name": "Introspected", "slug": slug, "primaryHostname": host.split(":")[0], "ownerEmail": email}, "POST", "create-" + slug)
    check(status == 202, f"creating the tenant answered {status}: {body}")
    wait("an Active tenant", lambda: sql(f"select status from organizations.organizations where slug='{slug}'") == "Active")
    tenant = sql(f"select id from organizations.organizations where slug='{slug}'")
    owner = recovery.Person(base, host)
    invitation = recovery.new_mail(email, set(), "accept-invitation?token=")
    wait("the tenant's host", lambda: owner.request("/health/live")[0] != 421)
    recovery.accept_invitation(owner, recovery.token_in(invitation, host, "accept-invitation"))
    owner.sign_in(email, recovery.PASSWORD)
    credentials = {"client_id": CLIENT, "client_secret": console.secret_at(f"organizations/{tenant}/console-client")}

    def token():
        """An access token for the tenant owner from the tenant's confidential client, through the owner's sign-in session."""
        verifier = secrets.token_urlsafe(48)
        challenge = base64.urlsafe_b64encode(hashlib.sha256(verifier.encode()).digest()).decode().rstrip("=")
        callback = owner.origin + "/bff/callback"
        query = urllib.parse.urlencode({"response_type": "code", "client_id": CLIENT, "redirect_uri": callback, "scope": "openid admin", "state": "introspection",
                                        "code_challenge": challenge, "code_challenge_method": "S256"})
        status, headers, page = owner.request("/connect/authorize?" + query)
        code = urllib.parse.parse_qs(urllib.parse.urlparse(headers.get("Location", "")).query).get("code", [""])[0]
        check(status in (302, 303) and code, f"authorize must give the signed-in owner a code, got {status} {headers.get('Location', '')[:120]}: {page[-300:]}")
        owner.on_host()
        status, _, body = Browser(base).request("/connect/token", {"grant_type": "authorization_code", "code": code, "code_verifier": verifier, "redirect_uri": callback, **credentials})
        check(status == 200, f"the token endpoint answered {status}: {body}")
        return json.loads(body)["access_token"]

    def introspect(access):
        """What the resource server's helper is told: (status, answer as JSON or None)."""
        owner.on_host()
        status, _, body = Browser(base).request("/connect/introspect", {"token": access, "token_type_hint": "access_token", **credentials})
        try:
            return status, json.loads(body)
        except ValueError:
            return status, None

    def active(access):
        status, answer = introspect(access)
        return status == 200 and answer is not None and answer.get("active") is True

    def kid_of(access):
        header = access.split(".")[0]
        return json.loads(base64.urlsafe_b64decode(header + "=" * (-len(header) % 4)))["kid"]

    jwks = urllib.parse.urlparse(json.loads(owner.request("/.well-known/openid-configuration")[2])["jwks_uri"]).path

    def published():
        return {k["kid"] for k in json.loads(owner.request(jwks)[2])["keys"]}

    # 0. Introspection works: a fresh token is active, for this client, with the token's subject.
    first = token()
    status, answer = introspect(first)
    check(status == 200 and answer and answer.get("active") is True and answer.get("client_id") == CLIENT, f"a fresh token must be active: {status} {answer}")
    check(not active("not-a-token-" + secrets.token_hex(8)), "a made-up token must not be active")

    # 1. The tenant revokes its signing key: a token it signed is inactive at once; a token signed by the fresh key is active.
    revoked = kid_of(first)
    check(revoked in published(), "the signing key of the token must be published before it is revoked")
    # key.revoke belongs to the security administrator, not the owner (permission catalogue): the owner takes that role, as a tenant would.
    status, body = owner.call(f"organizations/{tenant}/users?limit=25")
    me = next(u["id"] for u in json.loads(body)["items"] if u["username"] == email)
    assignments = f"organizations/{tenant}/role-assignments"
    status, body = owner.call(assignments, {"assignments": [{"subjectId": me, "roleId": r} for r in ("organization-owner", "security-admin")]}, "PUT",
                              if_match=owner.etag(f"{assignments}?subjectType=user&subjectId={me}"))
    check(status == 200, f"taking the security administrator role answered {status}: {body}")
    status, body = owner.call(f"organizations/{tenant}/keys/{revoked}:revoke", {"reason": "the key was exposed"}, "POST", "revoke-" + slug)
    check(status == 200, f"revoking the tenant's signing key answered {status}: {body}")
    status, answer = introspect(first)
    check(status == 200 and answer == {"active": False}, f"a token signed by a revoked key must be inactive, and say nothing else: {status} {answer}")
    check(revoked not in published(), "the revoked key must leave the published keys")
    second = token()
    check(kid_of(second) != revoked, "a token issued after the revocation must be signed by the fresh key")
    check(active(second), "a token signed by the fresh key must be active: otherwise the inactive answer above proves nothing")

    # 2. The platform suspends the tenant: introspection refuses, and never says active.
    platform.sign_in_again()  # suspension needs a step-up within 5 minutes
    status, body = platform.call(f"organizations/{tenant}:suspend", {"reason": "introspection check"}, "POST", "suspend-" + slug)
    check(status == 200, f"suspending the tenant answered {status}: {body}")
    wait("the tenant's host to refuse", lambda: introspect(second)[0] == 403, 15)
    status, answer = introspect(second)
    check(status == 403 and answer and answer.get("code") == "organization.unavailable" and "active" not in answer,
          f"introspection for a suspended organization must be refused without an answer about the token: {status} {answer}")
    owner.on_host()
    status, _, body = Browser(base).request("/connect/token", {"grant_type": "client_credentials", **credentials})
    check(status == 403, f"the token endpoint of a suspended organization answered {status}: {body}")
    check(sql(f"select count(*) from audit.audit_events where action = 'organization.suspend' and target_id = '{tenant}' and outcome = 'success'") == "1", "the suspension must be audited once")

    # 3. Activated again: what was issued before the suspension stays ended (AS-RLM-50).
    platform.sign_in_again()
    status, body = platform.call(f"organizations/{tenant}:activate", {"reason": "introspection check over"}, "POST", "activate-" + slug)
    check(status == 200, f"activating the tenant answered {status}: {body}")
    wait("the tenant's host to serve again", lambda: introspect(second)[0] == 200, 15)
    status, answer = introspect(second)
    check(status == 200 and answer == {"active": False}, f"a token issued before the suspension must be inactive after activation, and say nothing else: {status} {answer}")
    check(not active(first), "the token of the revoked key must stay inactive after activation")
    check(sql(f"select count(*) from sessions.organization_sign_outs where organization_id = '{tenant}'") == "1", "the sign-out gate of the suspension must be set")


def main():
    subprocess.run([shutil.which("bash") or "bash", (_here / "dev-cert.sh").as_posix()], check=True)
    directory = console.DIRECTORY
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
        override.write(f'services:\n  mailpit:\n    ports:\n      - "127.0.0.1:{console.MAILPIT_PORT}:8025"\n')
    compose = [*console.COMPOSE, "-f", override.name]
    try:
        subprocess.run([*compose, "up", "-d", "--build"], cwd=directory, check=True)
        scenario(f"https://127.0.0.1:{port}")
        print("OK: introspection on the real stack says inactive at once for a token signed by a revoked signing key (and active for one signed by the fresh key, which "
              "replaced it in the published keys), and refuses with 403 organization.unavailable, never active, while the organization is suspended; the token endpoint "
              "is refused too")
        for line in observed:
            print("OBSERVED:", line)
        return 0
    except Failed as failure:
        print("FAIL:", failure)
        for line in observed:
            print("OBSERVED:", line)
        return 1
    finally:
        if os.environ.get("KEEP") != "1":
            subprocess.run([*compose, "down", "-v"], cwd=directory, capture_output=True)
        os.unlink(override.name)


if __name__ == "__main__":
    sys.exit(main())
