#!/usr/bin/env python3
"""Restore drill (FR-OPS-002, AS-OPS-02) on the development stack, with compose.backup.yaml: PostgreSQL archives its WAL and OpenBao keeps its data in Raft storage.

The owner sets up the platform and a tenant. A base backup is taken; a second tenant is created after it, so that only the archived WAL holds it; then an OpenBao snapshot is taken and a recovery
time is noted. Then the disaster: after that time the second tenant is renamed and the database and OpenBao volumes are destroyed. Both are restored with scripts/ops/restore.sh into empty volumes.
Checked: the second tenant is there under its first name, the change made after the recovery time is not, the signing key ids are the same, the owner signs in with the same password and
authenticator, the admin API works with the new token, and the audit chains verify. The time from the destruction to the last check is printed.

What this does not show: a production set-up. The backup volume is on the same machine, the WAL segment is switched by hand instead of waiting for archive_timeout (4 minutes), the data is tiny, so
the times say nothing about the 1 hour objective on real data, and the host configuration keys come from the unchanged .env file.

Needs the same .env values as the other Compose checks. COMPOSE="podman compose" for Podman, KEEP=1 to leave the stack running. It removes the stack's volumes. Standard library only.
"""
import json, os, re, secrets, shlex, subprocess, sys, tempfile, time
from pathlib import Path

import compose_owner
from compose_owner import OWNER, OWNER_PASSWORD, Browser, Failed, check, exchange, field, start_sign_in, totp

ROOT = Path(__file__).resolve().parent.parent
DIRECTORY = ROOT / "deploy" / "compose"
COMPOSE = [*shlex.split(os.environ.get("COMPOSE", "docker compose")), "-f", "compose.yaml", "-f", "compose.backup.yaml"]
CLI = COMPOSE[0]
SSO = "__Host-synvro_session"
BAO = "http://127.0.0.1:8200"


def run(*arguments, input_text=None, env=None):
    result = subprocess.run(arguments, cwd=DIRECTORY, text=True, capture_output=True, input=input_text, env={**os.environ, **(env or {})})
    check(result.returncode == 0, f"{' '.join(arguments[:6])} failed ({result.returncode}): {result.stderr[-1500:]}")
    return result.stdout.strip()


def compose(*arguments):
    return run(*COMPOSE, *arguments)


def container(name):
    return run(CLI, "ps", "-a", "--filter", "label=com.docker.compose.project=synvro", "--filter", "label=com.docker.compose.service=" + name, "--format", "{{.Names}}").split()[0]


def wait(what, probe, seconds=120):
    for _ in range(seconds):
        try:
            value = probe()
        except (OSError, ValueError, Failed, IndexError):
            value = None
        if value:
            return value
        time.sleep(1)
    raise Failed("timed out waiting for " + what)


def sql(query):
    return run(CLI, "exec", "-i", container("postgres"), "psql", "-U", "synvro_migrator", "synvro", "-tA", "-v", "ON_ERROR_STOP=1", "-c", query)


def bao(*arguments, token=None, input_text=None):
    """`bao` inside the OpenBao container. The token goes through the environment, never the command line."""
    environment = {"BAO_ADDR": BAO, **({"BAO_TOKEN": token} if token else {})}
    passed = [part for name in environment for part in ("-e", name)]
    return run(CLI, "exec", "-i", *passed, container("openbao"), *arguments, input_text=input_text, env=environment)


def start_openbao():
    """Starts a new, empty node, initialises and unseals it. One unseal share, because this is a drill; production uses several custodians."""
    compose("up", "-d", "openbao")
    status = lambda: json.loads(subprocess.run([CLI, "exec", "-e", "BAO_ADDR=" + BAO, container("openbao"), "bao", "status", "-format=json"], cwd=DIRECTORY, text=True, capture_output=True).stdout)
    wait("OpenBao to answer", lambda: status() is not None)
    keys = json.loads(bao("bao", "operator", "init", "-key-shares=1", "-key-threshold=1", "-format=json"))
    token, share = keys["root_token"], keys["unseal_keys_b64"][0]
    unseal(share)
    wait("an active OpenBao node", lambda: status()["sealed"] is False)
    return token, share


def unseal(share):
    # `bao operator unseal` asks a terminal for the share; the API takes it from standard input instead, so it is in no process list.
    bao("sh", "-c", "wget -qO- --header 'Content-Type: application/json' --post-file=- $BAO_ADDR/v1/sys/unseal >/dev/null", input_text=json.dumps({"key": share}))


def setup_openbao(token):
    settings = dict(line.split("=", 1) for line in (DIRECTORY / ".env").read_text().splitlines() if "=" in line and not line.startswith("#"))
    environment = {"BAO_ADDR": BAO, "BAO_TOKEN": token,
                   "OPENBAO_WEB_SECRET_ID": settings.get("OPENBAO_WEB_SECRET_ID") or "dev-only-web-secret-id",
                   "OPENBAO_WORKER_SECRET_ID": settings.get("OPENBAO_WORKER_SECRET_ID") or "dev-only-worker-secret-id"}
    passed = [part for name in environment for part in ("-e", name)]
    wait("the OpenBao setup", lambda: run(CLI, "exec", *passed, container("openbao"), "sh", "/openbao-setup/setup.sh", env=environment) or True, 60)


def ready(base):
    wait("the stack", lambda: '"status":"up"' in Browser(base).request("/health/ready")[2], 240)


class Owner:
    """The platform owner. The authenticator key is kept: after the restore the same one must work."""

    def __init__(self, base):
        self.base, self.key, self.step = base, None, -1

    def code(self):
        while self.step >= int(time.time()) // 30:
            time.sleep(1)
        self.step = int(time.time()) // 30
        return totp(self.key)

    def sign_in(self):
        browser, verifier, return_url, status, page = start_sign_in(self.base, OWNER, OWNER_PASSWORD)
        enrol = re.search(r"<strong>Key</strong><br><code>([A-Z2-7 ]+)</code>", page)
        if enrol:
            check(self.key is None, "the restored platform asked the owner to enrol again: the authenticator was lost")
            self.key = enrol.group(1).replace(" ", "")
            status, _, answer = browser.request("/auth/login/enroll", {"code": self.code(), "return_url": return_url, "csrf": field(page, "csrf")})
        else:
            check(self.key and status == 200, f"signing in answered {status}: {page[-400:]}")
            status, _, answer = browser.request("/auth/login/mfa", {"code": self.code(), "return_url": return_url, "csrf": field(page, "csrf")})
        check(SSO in browser.cookies, f"signing in answered {status}: {answer[-400:]}")
        self.token = exchange(browser, verifier, return_url)
        return self

    def api(self, path, body=None, method="GET", headers=None):
        status, answered, text = Browser(self.base).request("/admin/v1/" + path, body=body, method=method, headers={"Authorization": "Bearer " + self.token, **(headers or {})})
        return status, answered, text


def create_tenant(owner, label):
    slug = label + secrets.token_hex(4)
    status, _, body = owner.api("organizations", {"name": label.title(), "slug": slug, "primaryHostname": slug + ".auth.localhost", "ownerEmail": f"owner-{slug}@mail.example"}, "POST",
                                {"Idempotency-Key": "drill-" + slug})
    check(status == 202, f"creating a tenant answered {status}: {body}")
    wait("an Active tenant", lambda: sql(f"select status from organizations.organizations where slug='{slug}'") == "Active")
    return slug


def key_ids(base, host):
    browser = Browser(base)
    status, _, body = browser.request("/.well-known/openid-configuration", headers={"Host": host})
    check(status == 200, f"discovery of {host} answered {status}: {body}")
    path = "/" + json.loads(body)["jwks_uri"].split("://", 1)[1].split("/", 1)[1]
    status, _, body = browser.request(path, headers={"Host": host})
    check(status == 200, f"the keys of {host} answered {status}: {body}")
    ids = sorted(key["kid"] for key in json.loads(body)["keys"])
    check(ids, f"{host} publishes no key")
    return ids


def scenario(base):
    compose("up", "-d", "postgres")
    token, share = start_openbao()
    setup_openbao(token)
    compose("up", "-d", "--build")
    ready(base)

    probe = Browser(base)
    setup = wait("the setup token", lambda: run(CLI, "exec", container("web"), "dotnet", "Synvro.Host.Web.dll", "setup-token"), 60)
    status, _, body = probe.request("/setup/owner", body={"setupToken": setup, "email": OWNER, "displayName": "Owner", "password": OWNER_PASSWORD})
    check(status == 201, f"setup answered {status}: {body}")
    wait("an Active platform organization", lambda: sql("select status from organizations.organizations where slug='platform'") == "Active")
    owner = Owner(base).sign_in()
    first = create_tenant(owner, "first")

    for name in ("web", "worker"):
        run(CLI, "exec", container(name), "sh", "-c", "test ! -e /backup")
    # What an earlier restore leaves behind and the base backup copies. restore.sh must remove it: PostgreSQL refuses two recovery targets.
    sql("alter system set recovery_target_name = 'left-by-an-earlier-restore'")
    base_backup = run(CLI, "exec", "-u", "postgres", "-e", "BACKUP_DIR=/backup", "-e", "PGUSER=synvro_migrator", container("postgres"), "sh", "/ops/backup.sh", "postgres").splitlines()[-1]
    print("base backup:", base_backup)

    # Only the WAL archive holds this tenant. Its keys are in the snapshot because the snapshot is taken after it.
    second = create_tenant(owner, "second")
    before = {host: key_ids(base, host) for host in (compose_owner.HOST, first + ".auth.localhost", second + ".auth.localhost")}

    environment = {"BAO_ADDR": BAO, "BAO_TOKEN": token, "BACKUP_DIR": "/backup"}
    passed = [part for name in environment for part in ("-e", name)]
    snapshot = run(CLI, "exec", *passed, container("openbao"), "sh", "/ops/backup.sh", "openbao", env=environment).splitlines()[-1]
    print("OpenBao snapshot:", snapshot)

    time.sleep(2)
    until = sql("select to_char(clock_timestamp() at time zone 'utc', 'YYYY-MM-DD HH24:MI:SS.US') || '+00'")
    time.sleep(2)
    # The damage to undo.
    sql(f"update organizations.organizations set name = 'damaged' where slug = '{second}'")
    segment = sql("select pg_walfile_name(pg_switch_wal())")
    wait("the WAL segment in the archive", lambda: sql(f"select coalesce(last_archived_wal >= '{segment}', false) from pg_stat_archiver") == "t")
    print("recovery time:", until)

    started = time.monotonic()
    compose("down")  # containers only: the volumes stay until they are removed by name below
    for volume in ("synvro_pgdata", "synvro_baodata", "synvro_valkeydata"):
        run(CLI, "volume", "rm", volume)
    print("destroyed: database, OpenBao and Valkey")

    # OpenBao first (backup-recovery-dr.md 2.1): a new node, the snapshot, then the ORIGINAL unseal share.
    new_token, _ = start_openbao()
    environment = {"BAO_ADDR": BAO, "BAO_TOKEN": new_token}
    passed = [part for name in environment for part in ("-e", name)]
    run(CLI, "exec", *passed, container("openbao"), "sh", "/ops/restore.sh", "openbao", snapshot, env=environment)
    unseal(share)
    wait("the restored OpenBao to accept the original root token", lambda: bao("bao", "token", "lookup", token=token))

    # PostgreSQL: an empty volume, filled by the restore script as the database's account, then started normally.
    compose("run", "--rm", "--no-deps", "--user", "root", "--entrypoint", "sh", "postgres", "-c",
            f"mkdir -p /var/lib/postgresql/data && chown postgres:postgres /var/lib/postgresql/data && su postgres -c \"sh /ops/restore.sh postgres '{base_backup}' /backup/wal /var/lib/postgresql/data '{until}'\"")
    compose("up", "-d")
    ready(base)
    wait("the end of recovery", lambda: sql("select pg_is_in_recovery()") == "f")

    check(sql(f"select name || ':' || status from organizations.organizations where slug='{second}'") == "Second:Active", "the tenant created after the base backup must be back, without the later damage")
    for host, expected in before.items():
        check(key_ids(base, host) == expected, f"the signing key ids of {host} changed: {expected} -> {key_ids(base, host)}")
    owner.sign_in()
    status, _, body = owner.api("organizations?limit=25")
    check(status == 200 and first in body and second in body, f"the admin API after the restore answered {status}: {body[:400]}")
    for chain in ("", "?chain=platform"):
        status, _, body = owner.api("audit:verify" + chain, method="POST")
        answer = json.loads(body)
        check(status == 200 and answer["verified"] and answer["eventsChecked"] > 0, f"audit:verify{chain} after the restore answered {status}: {body}")
    third = create_tenant(owner, "third")  # new keys and secrets can be written again
    key_ids(base, third + ".auth.localhost")
    print(f"PASS: restored and verified in {time.monotonic() - started:.0f} s (tiny data; not a measure of the 1 h objective)")


def main():
    environment = DIRECTORY / ".env"
    check(environment.exists(), "deploy/compose/.env is missing: copy .env.example")
    values = dict(line.split("=", 1) for line in environment.read_text().splitlines() if "=" in line and not line.startswith("#"))
    port = os.environ.get("SYNVRO_WEB_PORT") or values.get("SYNVRO_WEB_PORT") or "18080"
    os.environ.setdefault("ADMIN_SIGN_IN_REDIRECT_URI", compose_owner.CALLBACK)
    compose("down", "-v", "--remove-orphans")
    try:
        scenario(f"http://127.0.0.1:{port}")
    except Failed as failure:
        print("FAIL:", failure)
        print(subprocess.run([*COMPOSE, "logs", "--tail", "40", "web", "postgres", "openbao"], cwd=DIRECTORY, text=True, capture_output=True).stdout[-6000:])
        sys.exit(1)
    finally:
        if os.environ.get("KEEP") != "1":
            subprocess.run([*COMPOSE, "down", "-v", "--remove-orphans"], cwd=DIRECTORY, capture_output=True)


if __name__ == "__main__":
    main()
