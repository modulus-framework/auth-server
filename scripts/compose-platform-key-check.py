#!/usr/bin/env python3
"""Compose platform key check (FR-KEY-004, AS-KEY-14 to AS-KEY-16; G-44): a key of the Platform Organization is revoked by two platform owners on the real stack, through the real API.

The first owner invites a second platform owner, who accepts by mail and enrols an authenticator. Then, on the Platform Organization's own keys:
1. the first owner's call opens a request (202) and revokes nothing; a second call for the same key is refused; the requester cannot approve their own request;
2. a different owner approves with the request's id: the key leaves the published keys, a fresh one takes over, and the audit trail holds the request and the revocation by two different people;
3. a request whose window has passed (moved into the past with SQL, the only thing written to the database) cannot be approved;
4. a request is cancelled; 5. the platform route lists a key set as metadata only, recorded, and a platform administrator without `key.read_tenant` is refused and recorded (AS-KEY-21).

Needs the Console stack and the same .env values as the other Compose checks. COMPOSE="podman compose" for Podman, KEEP=1 to leave the stack running. Standard library only.
"""
import importlib.util, json, os, shutil, ssl, subprocess, sys, tempfile, urllib.parse, urllib.request
from pathlib import Path

import compose_owner
from compose_owner import OWNER, OWNER_PASSWORD, Browser, Failed, check

_here = Path(__file__).resolve().parent
_spec = importlib.util.spec_from_file_location("owner_recovery_check", _here / "compose-owner-recovery-check.py")
recovery = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(recovery)
console = recovery.console


def scenario(base):
    sql, wait = console.sql, console.wait
    platform_host = compose_owner.HOST
    probe = Browser(base)
    wait("the stack", lambda: '"status":"up"' in probe.request("/health/ready")[2], 180)
    setup = wait("the setup token", lambda: console.run(console.CLI, "exec", console.container("web"), "dotnet", "Synvro.Host.Web.dll", "setup-token").stdout.strip(), 60)
    status, _, body = probe.request("/setup/owner", body={"setupToken": setup, "email": OWNER, "displayName": "Owner", "password": OWNER_PASSWORD})
    check(status == 201, f"setup answered {status}: {body}")
    wait("an Active platform organization", lambda: sql("select status from organizations.organizations where slug='platform'") == "Active")
    platform = sql("select id from organizations.organizations where slug='platform'")
    first = recovery.Person(base, platform_host).sign_in(OWNER, OWNER_PASSWORD)

    # A second platform owner, invited and activated the real way.
    email = "owner2@mail.example"
    status, body = first.call("platform/admins", {"email": email, "role": "platform-owner"}, "POST", "invite-second-owner")
    check(status == 201, f"inviting a platform owner answered {status}: {body}")
    second = recovery.Person(base, platform_host)
    recovery.accept_invitation(second, recovery.token_in(recovery.new_mail(email, set(), "accept-invitation?token="), platform_host, "accept-invitation"))
    second.sign_in(email, recovery.PASSWORD)

    keys = f"organizations/{platform}/keys"
    jwks = urllib.parse.urlparse(json.loads(first.request("/.well-known/openid-configuration")[2])["jwks_uri"]).path
    published = lambda: {k["kid"] for k in json.loads(first.request(jwks)[2])["keys"]}
    def active():
        status, _, body = first.request("/bff/api/" + keys)
        check(status == 200, f"listing the keys answered {status}: {body}")
        return [k["kid"] for k in json.loads(body)["items"] if k["purpose"] == "signing" and k["state"] == "Active"]

    # Two signing keys are Active from the start: the ES256 one and, since module 014's RS256 work, the RS256 one (same purpose).
    before = sorted(active())
    # The ES256 one: it signs the owners' tokens, which the end of this check expects to be refused. Which id sorts first is chance.
    [kid] = [k["kid"] for k in json.loads(first.request(jwks)[2])["keys"] if k["alg"] == "ES256" and k["kid"] in before]
    check(kid in published(), "the platform's signing key must be published")

    # 1. A request revokes nothing; only one is open; the requester cannot approve.
    seen = recovery.seen_by(email)
    status, body = first.call(f"{keys}/{kid}:revoke", {"reason": "the platform key was exposed"}, "POST", "ask-1")
    check(status == 202, f"asking answered {status}: {body}")
    approval = json.loads(body)["approvalId"]
    # AS-KEY-18: the other owner is mailed (the key and the request, no link, no reason); the requester is not.
    told = recovery.text_of(recovery.new_mail(email, seen, approval))
    check(kid in told and "://" not in told and "exposed" not in told, f"the notice must name the key, hold no link and not the reason: {told[-500:]}")
    check(not any(approval in recovery.text_of(m) for m in console.mails_to(OWNER)), "the requester must not be mailed about their own request")
    check(kid in published() and sorted(active()) == before, "asking must not revoke the key")
    # AS-KEY-20: the other owner finds the request in the list, with no reason in it.
    status, body = second.call(f"{keys}/revocation-requests")
    check(status == 200 and approval in body and "exposed" not in body, f"the open requests answered {status}: {body}")
    # The requester is not shown their own request (they cannot approve it).
    status, body = first.call(f"{keys}/revocation-requests")
    check(status == 200 and approval not in body, f"the requester must not see their own request in the list: {status} {body}")
    check(sql(f"select status from keys.platform_key_approvals where id='{approval}'") == "Pending", "the request must be pending")
    status, body = first.call(f"{keys}/{kid}:revoke", {"reason": "again"}, "POST", "ask-2")
    check(status == 409 and "approval.already_open" in body, f"a second request answered {status}: {body}")
    status, body = first.call(f"{keys}/{kid}:revoke", {"reason": "mine", "approvalId": approval}, "POST", "self-approve")
    check(status == 403 and "approval.same_person" in body, f"the requester's own approval answered {status}: {body}")
    check(kid in published(), "a refused approval must not revoke the key")

    # 2. A different owner approves.
    status, body = second.call(f"{keys}/{kid}:revoke", {"reason": "ignored", "approvalId": approval}, "POST", "approve")
    check(status == 200, f"the approval answered {status}: {body}")
    wait("the key to leave the published keys", lambda: kid not in published())
    # The revoked key signed these sessions' tokens: they are refused now (the real effect of the revocation), so both owners sign in again.
    status, body = first.call(keys)
    check(status == 401, f"a token signed by the revoked key must be refused, got {status}: {body[:300]}")
    first.sign_in_again()
    second.sign_in_again()
    fresh = active()
    check(fresh and kid not in fresh, f"a fresh signing key must have taken over: {fresh}")
    check(sql(f"select revoked_reason from keys.key_versions where kid='{kid}'") == "the platform key was exposed", "the request's reason must be the one recorded")
    check(sql(f"select (requested_by <> approved_by)::text || ':' || status from keys.platform_key_approvals where id='{approval}'") == "true:Approved", "two different people must be recorded")
    actions = sql(f"select string_agg(action, ',' order by seq) from audit.audit_events where scope_key = '{platform}' and action in ('key.revoke_request', 'key.revoke') and outcome = 'success'")
    check(actions == "key.revoke_request,key.revoke", f"the audit trail must hold the request and the revocation, it holds {actions}")
    actors = sql(f"select count(distinct actor_id) from audit.audit_events where scope_key = '{platform}' and action in ('key.revoke_request', 'key.revoke') and outcome = 'success' and target_id = '{kid}'")
    refused = sql(f"select count(*) from audit.audit_events where scope_key = '{platform}' and action = 'key.revoke' and outcome <> 'success'")
    check(refused == "1", f"the requester's refused approval must be audited as one failed attempt: {refused}")
    check(actors == "2", f"the request and the revocation must name two people: {actors}")
    status, body = second.call(f"{keys}/{kid}:revoke", {"reason": "x", "approvalId": approval}, "POST", "approve-again")
    check(status in (404, 409), f"a used request answered {status}: {body}")

    # 3. A request that lapsed cannot be approved.
    new_kid = fresh[0]
    status, body = first.call(f"{keys}/{new_kid}:revoke", {"reason": "another"}, "POST", "ask-3")
    check(status == 202, f"asking again answered {status}: {body}")
    lapsing = json.loads(body)["approvalId"]
    sql(f"update keys.platform_key_approvals set requested_at = requested_at - interval '20 minutes', expires_at = expires_at - interval '20 minutes' where id='{lapsing}'")
    status, body = second.call(f"{keys}/{new_kid}:revoke", {"reason": "late", "approvalId": lapsing}, "POST", "approve-late")
    check(status == 409 and "approval.expired" in body, f"a lapsed request answered {status}: {body}")
    check(new_kid in published(), "a lapsed request must not revoke the key")

    # 4. A request is withdrawn by the other owner (AS-KEY-19) and cannot be approved afterwards.
    status, body = first.call(f"{keys}/{new_kid}:revoke", {"reason": "withdrawn"}, "POST", "ask-4")
    check(status == 202, f"asking a fourth time answered {status}: {body}")
    withdrawn = json.loads(body)["approvalId"]
    status, body = second.call(f"{keys}/{new_kid}/revocation-requests/{withdrawn}", None, "DELETE")
    check(status == 204, f"cancelling answered {status}: {body}")
    check(sql(f"select status from keys.platform_key_approvals where id='{withdrawn}'") == "Cancelled", "the request must be Cancelled")
    status, body = second.call(f"{keys}/{new_kid}:revoke", {"reason": "late", "approvalId": withdrawn}, "POST", "approve-cancelled")
    check(status == 409 and "approval.not_pending" in body, f"a cancelled request answered {status}: {body}")
    check(new_kid in published(), "a cancelled request must not revoke the key")

    # 5. A platform owner lists keys on the platform route (AS-KEY-21): metadata only, recorded; a platform administrator without key.read_tenant is refused and the refusal is recorded.
    status, body = first.call(f"platform/organizations/{platform}/keys")
    check(status == 200 and new_kid in body and kid in body, f"the tenant key list answered {status}: {body}")
    check(all(word not in body.lower() for word in ("vault", "jwk", "revokedreason", "the platform key was exposed")), f"the list must hold no reason, vault reference or key material: {body}")
    listed = sql(f"select count(*) from audit.audit_events where scope_key = '{platform}' and action = 'key.tenant_list' and outcome = 'success'")
    check(listed == "1", f"the listing must be audited once: {listed}")
    admin = "admin3@mail.example"
    status, body = first.call("platform/admins", {"email": admin, "role": "platform-admin"}, "POST", "invite-admin")
    check(status == 201, f"inviting a platform administrator answered {status}: {body}")
    third = recovery.Person(base, platform_host)
    recovery.accept_invitation(third, recovery.token_in(recovery.new_mail(admin, set(), "accept-invitation?token="), platform_host, "accept-invitation"))
    third.sign_in(admin, recovery.PASSWORD)
    status, body = third.call(f"platform/organizations/{platform}/keys")
    check(status == 403, f"a platform administrator without key.read_tenant answered {status}: {body}")
    refused = sql(f"select count(*) from audit.audit_events where scope_key = '{platform}' and action = 'key.tenant_list' and outcome <> 'success'")
    check(refused == "1", f"the refused listing must be audited as one failed attempt: {refused}")
    check(sql(f"select count(*) from audit.audit_events where scope_key = '{platform}' and action = 'key.tenant_list' and outcome = 'success'") == "1", "a refusal must not count as a listing")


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
        print("OK: a key of the Platform Organization is asked for by one platform owner (nothing revoked), refused to that owner, revoked on a different owner's approval (a fresh key takes over, two people in the audit trail), the other owner mailed and the requester not, a lapsed request is refused (its window was moved with SQL), a cancelled request cannot be approved, and the open requests are listed to the other owner; a platform owner lists the keys on the platform route (recorded, no reason or key material) and a platform administrator is refused and the refusal recorded")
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
