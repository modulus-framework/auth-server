#!/usr/bin/env python3
"""Compose approval from an existing device (FR-SES-009, FR-ACC-001; AS-SES-13): the Account Portal's devices screen in two real Chromium browsers against the real stack.

A tenant is created. Its owner signs in to the portal in a first browser, which registers, and in a second one, which waits. The first browser approves the second from the devices screen: the signature
is made by the key in its IndexedDB and checked by the server. The second browser then signs in under `enforce` without being asked anything. Under the default approval mode (`admin`) the same click is refused.

The policy and the first browser's approval are written with SQL: setting them through the admin API is covered by compose-device-check.py and the integration tests.

Needs the same .env values as the other Compose checks, `npm ci` in web/ and Playwright's Chromium (CHROMIUM_PATH selects another). COMPOSE="podman compose" for Podman, KEEP=1 to leave the stack running.
"""
import importlib.util, json, os, shutil, ssl, subprocess, sys, tempfile, urllib.request
from pathlib import Path

import compose_owner
from compose_owner import Failed, check, field

_spec = importlib.util.spec_from_file_location("account_check", Path(__file__).with_name("compose-account-check.py"))
ac = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(ac)
cc = ac.cc
WEB = Path(__file__).resolve().parent.parent / "web"


def scenario(base, profiles):
    platform, platform_token = ac.sign_in_platform_owner(base)
    _, host, email, tenant, invitation = ac.create_tenant(base, platform, platform_token)
    origin = f"https://{host}:{cc.tls_port}"

    platform_host = compose_owner.HOST
    compose_owner.HOST = f"{host}:{cc.tls_port}"
    try:
        person = cc.Recorder(base)
        _, _, page = cc.wait("the tenant's host", lambda: (lambda answer: answer if answer[0] == 200 else None)(person.request("/auth/accept-invitation?token=" + invitation)))
        _, _, answer = person.request("/auth/accept-invitation", {"csrf": field(page, "csrf"), "token": invitation, "password": ac.ACCEPTED, "confirm": ac.ACCEPTED})
        check("Account ready" in answer, f"accepting the invitation did not complete: {answer[-400:]}")
    finally:
        compose_owner.HOST = platform_host

    def browse(command, profile, label):
        arguments = ["node", "e2e/account-devices.e2e.mjs", command, str(profiles / profile), origin, email, ac.ACCEPTED, label]
        result = subprocess.run(arguments, cwd=WEB, text=True, capture_output=True, timeout=180)
        check(result.returncode == 0, f"the browser run failed: {result.stderr[-2000:]}")
        answer = json.loads(result.stdout.strip().splitlines()[-1])
        # The refusal below is an HTTP 403, which Chromium itself writes to the console.
        unexpected = [p for p in answer["problems"] if "status of 403" not in p]
        check(not unexpected, f"the page raised errors: {unexpected}")
        return answer

    def state(label):
        return cc.sql(f"select state from sessions.device_registrations where organization_id = '{tenant}' and label = '{label}'")

    def policy(mode, approval):
        cc.sql(f"insert into sessions.device_policies (organization_id, scope_type, mode, approval_mode, max_devices_per_user, row_version, updated_at) "
               f"values ('{tenant}', 'organization', '{mode}', '{approval}', 3, 1, now()) "
               f"on conflict (organization_id, scope_type, scope_id) do update set mode = excluded.mode, approval_mode = excluded.approval_mode")

    policy("monitor", "admin")
    check(browse("sign-in", "laptop", "Laptop")["registered"], "the first browser must be offered registration")
    check(state("Laptop") == "Pending", f"the first browser waits for approval, is {state('Laptop')!r}")
    # The Worker tells the person that a registration is waiting (FR-SES-009).
    cc.wait("the waiting-device mail", lambda: any("waiting for approval" in ((m.get("Text") or "") + (m.get("HTML") or "")) for m in cc.mails_to(email)))
    # Stands in for an administrator's decision.
    cc.sql(f"update sessions.device_registrations set state = 'Approved' where organization_id = '{tenant}' and label = 'Laptop'")
    check(browse("sign-in", "phone", "Phone")["registered"] and state("Phone") == "Pending", "the second browser must register and wait")

    refused = browse("approve", "laptop", "Phone")
    check("does not let one device approve another" in refused["text"] and state("Phone") == "Pending", f"under admin approval the click must be refused: {refused}")

    policy("monitor", "existing-device")
    approved = browse("approve", "laptop", "Phone")
    check("The device was approved." in approved["text"] and state("Phone") == "Approved", f"the approved browser must approve the waiting one: {approved}")
    check(cc.sql(f"select count(*) from audit.audit_events where organization_id = '{tenant}' and action = 'device.approve_by_device' and outcome = 'success'") == "1"
          or cc.wait("the approval's audit record", lambda: cc.sql(f"select count(*) from audit.audit_events where organization_id = '{tenant}' and action = 'device.approve_by_device'") == "1"), "the approval must be audited")

    policy("enforce", "existing-device")
    check(not browse("sign-in", "phone", "Phone")["registered"], "the newly approved browser signs in under enforce without being asked anything")


def main():
    subprocess.run([shutil.which("bash") or "bash", (Path(__file__).resolve().parent / "dev-cert.sh").as_posix()], check=True)
    context = ssl.create_default_context(cafile=str(ac.DIRECTORY / "certs" / "dev.crt"))
    compose_owner.OPENER = urllib.request.build_opener(compose_owner.NoRedirect, urllib.request.HTTPSHandler(context=context))
    environment = ac.DIRECTORY / ".env"
    if not environment.exists():
        environment.write_text((ac.DIRECTORY / ".env.example").read_text())
    settings = dict(line.split("=", 1) for line in environment.read_text().splitlines() if "=" in line and not line.startswith("#"))
    port = settings.get("SYNVRO_TLS_PORT", "18443")
    cc.tls_port = port
    cc.worker_metrics_port = settings.get("SYNVRO_WORKER_METRICS_PORT", "19465")
    cc.web_metrics_port = settings.get("SYNVRO_METRICS_PORT", "19464")
    compose_owner.HOST = f"platform.auth.localhost:{port}"
    cc.browser_origin = f"https://platform.auth.localhost:{port}"
    with tempfile.NamedTemporaryFile("w", suffix=".yaml", delete=False) as override:
        override.write(f'services:\n  mailpit:\n    ports:\n      - "127.0.0.1:{cc.MAILPIT_PORT}:8025"\n')
    compose = [*ac.COMPOSE, "-f", override.name]
    profiles = Path(tempfile.mkdtemp(prefix="synvro-account-device-"))
    try:
        subprocess.run([*compose, "up", "-d", "--build"], cwd=ac.DIRECTORY, check=True)
        scenario(f"https://127.0.0.1:{port}", profiles)
        print("OK: an approved browser approves a waiting one from the Account Portal only where the organization chose existing-device; the approved one then signs in under enforce")
        return 0
    except Failed as failure:
        print("FAIL:", failure)
        return 1
    finally:
        shutil.rmtree(profiles, ignore_errors=True)
        if os.environ.get("KEEP") != "1":
            subprocess.run([*compose, "down", "-v"], cwd=ac.DIRECTORY, capture_output=True)
        os.unlink(override.name)


if __name__ == "__main__":
    sys.exit(main())
