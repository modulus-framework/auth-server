#!/usr/bin/env python3
"""Single-server check (FR-OPS-001, AS-OPS-01 in part): deploy/production, installed the way its README says, with production settings and nothing the development stack allows.

Secrets from generate-env.sh, a platform host name that is not localhost, no published development keys, OpenBao with Raft storage initialised with 5 shares and unsealed with 3, hosts signing in
with their own AppRoles, the root token revoked, a database owner that is not a superuser. Checked: only the proxy publishes ports; the owner signs in with an authenticator through the proxy and
creates a tenant, whose invitation mail arrives; the session works on either web instance, also with the other stopped; WAL is archived and a base backup and an OpenBao snapshot (with the backup
operator's policy only) are taken with scripts/ops; no secret of .env is in a log.

Differences from a server, all added by this script: a self-signed certificate, ports 18443 and 18081 on loopback, temporary backup and anchor folders on this disk, and a mail catcher without TLS.
So it shows nothing about DNS, a public certificate, off-host storage, a real mail server, a reboot or load. It runs as its own Compose project and removes its volumes. COMPOSE="podman compose"
for Podman, KEEP=1 to leave it running. Standard library only; needs openssl.
"""
import importlib.util, json, os, re, secrets, shlex, shutil, ssl, subprocess, sys, tempfile, time, urllib.request
from pathlib import Path

import compose_owner
from compose_owner import OWNER, OWNER_PASSWORD, Browser, Failed, check, field, totp

if os.name == "nt" and shutil.which("sh"):
    # Git for Windows: its MSYS openssl (next to sh) leaves `-subj "/CN=..."` alone; the native one first on PATH would rewrite it as a path and internal-certs.sh would fail.
    os.environ["PATH"] = str(Path(shutil.which("sh")).parent) + os.pathsep + os.environ["PATH"]

ROOT = Path(__file__).resolve().parent.parent
DIRECTORY = ROOT / "deploy" / "production"
PROJECT = "synvro-production-check"
HOSTNAME, PORT, MAIL_PORT = "auth.synvro.test", "18443", "18026"  # tenants are <slug>.auth.synvro.test
BAO = "http://127.0.0.1:8200"


def load_console_check():
    spec = importlib.util.spec_from_file_location("console_check", ROOT / "scripts" / "compose-console-check.py")
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


def wait(what, probe, seconds=180):
    for _ in range(seconds):
        try:
            value = probe()
        except (OSError, ValueError, IndexError, Failed):
            value = None
        if value:
            return value
        time.sleep(1)
    raise Failed("timed out waiting for " + what)


class Stack:
    def __init__(self, work):
        self.work, self.environment_file = work, work / "env"
        override = work / "override.yaml"
        override.write_text(f'''services:
  mailpit:
    image: docker.io/axllent/mailpit:v1.21
    ports:
      - "127.0.0.1:{MAIL_PORT}:8025"
    networks:
      - egress
''')
        provider = shlex.split(os.environ.get("COMPOSE", "docker compose"))
        self.cli = provider[0]
        self.compose_command = [*provider, "-p", PROJECT, "--env-file", str(self.environment_file), "-f", "compose.yaml", "-f", str(override)]

    def run(self, *arguments, env=None, input_text=None, fails=False):
        result = subprocess.run(arguments, cwd=DIRECTORY, text=True, capture_output=True, input=input_text, env={**os.environ, **(env or {})})
        check(fails or result.returncode == 0, f"{' '.join(str(a) for a in arguments[:6])} failed ({result.returncode}): {result.stderr[-1500:]}")
        return result

    def compose(self, *arguments):
        return self.run(*self.compose_command, *arguments)

    def container(self, service):
        return self.run(self.cli, "ps", "-a", "--filter", "label=com.docker.compose.project=" + PROJECT, "--filter", "label=com.docker.compose.service=" + service, "--format", "{{.Names}}").stdout.split()[0]

    def exec(self, service, *arguments, env=None, user=None, input_text=None, fails=False):
        """Secrets go to the container through the environment or standard input, never the command line."""
        passed = [part for name in (env or {}) for part in ("-e", name)]
        who = ["-u", user] if user else []
        return self.run(self.cli, "exec", "-i", *who, *passed, self.container(service), *arguments, env=env, input_text=input_text, fails=fails)

    def sql(self, query, database="synvro"):
        return self.exec("postgres", "psql", "-U", "postgres", database, "-tA", "-v", "ON_ERROR_STOP=1", "-c", query).stdout.strip()

    def settings(self):
        return dict(line.split("=", 1) for line in self.environment_file.read_text().splitlines() if "=" in line and not line.startswith("#"))

    def set(self, **values):
        text = self.environment_file.read_text()
        for name, value in values.items():
            text, count = re.subn(rf"^{name}=.*$", lambda _: f"{name}={value}", text, flags=re.MULTILINE)
            check(count == 1, f"{name} is not in the generated .env")
        self.environment_file.write_text(text)


def prepare(stack):
    work = stack.work
    stack.run("sh", "generate-env.sh", Path(stack.environment_file).as_posix())
    check(stack.run("sh", "generate-env.sh", Path(stack.environment_file).as_posix(), fails=True).returncode != 0, "generate-env.sh must not overwrite an existing file")
    tls, backup, anchors, internal = (work / name for name in ("tls", "backup", "anchors", "internal-tls"))
    for directory in (tls, backup, anchors):
        directory.mkdir()
    stack.run("openssl", "req", "-x509", "-newkey", "ec", "-pkeyopt", "ec_paramgen_curve:prime256v1", "-nodes", "-days", "2", "-keyout", str(tls / "tls.key"), "-out", str(tls / "tls.crt"),
              "-subj", "/CN=" + HOSTNAME, "-addext", f"subjectAltName=DNS:{HOSTNAME},DNS:*.{HOSTNAME},IP:127.0.0.1")
    os.chmod(tls / "tls.key", 0o644)
    stack.run("sh", "internal-certs.sh", Path(internal).as_posix(), HOSTNAME, "*." + HOSTNAME)
    # The web instances and the worker run as uid 1654.
    stack.run(stack.cli, "run", "--rm", "--user", "root", "-v", f"{anchors}:/d", "docker.io/library/postgres:17-alpine", "chown", "1654:1654", "/d")
    stack.set(PLATFORM_HOSTNAME=HOSTNAME, PUBLIC_ORIGIN=f"https://{HOSTNAME}:{PORT}", HTTPS_PORT=f"127.0.0.1:{PORT}", HTTP_PORT="127.0.0.1:18081", TLS_DIR=tls, BACKUP_DIR=backup,
              ANCHOR_DIR=anchors, SMTP_HOST="mailpit", SMTP_PORT="1025", SMTP_SECURITY="None", SMTP_FROM="no-reply@synvro.test")
    with stack.environment_file.open("a") as file:
        file.write(f"INTERNAL_TLS_DIR={internal}\n")


def set_up_openbao(stack):
    """README steps 3 and 4. Returns nothing secret: the root token is revoked here."""
    status = lambda: json.loads(stack.exec("openbao", "bao", "status", "-format=json", env={"BAO_ADDR": BAO}, fails=True).stdout)
    wait("OpenBao to answer", lambda: status() is not None)
    keys = json.loads(stack.exec("openbao", "bao", "operator", "init", "-key-shares=5", "-key-threshold=3", "-format=json", env={"BAO_ADDR": BAO}).stdout)
    for share in keys["unseal_keys_b64"][:3]:
        stack.exec("openbao", "sh", "-c", f"wget -qO- --header 'Content-Type: application/json' --post-file=- {BAO}/v1/sys/unseal >/dev/null", input_text=json.dumps({"key": share}))
    wait("an active OpenBao node", lambda: status()["sealed"] is False)
    root = {"BAO_ADDR": BAO, "BAO_TOKEN": keys["root_token"]}
    wait("the OpenBao setup", lambda: stack.exec("openbao", "sh", "/openbao-setup/setup.sh", env=root), 60)
    credentials = {}
    for service in ("web", "worker"):
        role = stack.exec("openbao", "bao", "read", "-field=role_id", f"auth/approle/role/synvro-{service}/role-id", env=root).stdout.strip()
        secret = stack.exec("openbao", "bao", "write", "-f", "-field=secret_id", f"auth/approle/role/synvro-{service}/secret-id", env=root).stdout.strip()
        credentials |= {f"OPENBAO_{service.upper()}_ROLE_ID": role, f"OPENBAO_{service.upper()}_SECRET_ID": secret}
    stack.set(**credentials)
    stack.exec("openbao", "bao", "policy", "write", "synvro-backup-operator", "/openbao-setup/policies/synvro-backup-operator.hcl", env=root)
    backup_token = stack.exec("openbao", "bao", "token", "create", "-orphan", "-policy=synvro-backup-operator", "-no-default-policy", "-ttl=30m", "-field=token", env=root).stdout.strip()
    stack.exec("openbao", "bao", "token", "revoke", "-self", env=root)
    check(stack.exec("openbao", "bao", "token", "lookup", env=root, fails=True).returncode != 0, "the root token must be revoked")
    return backup_token


def published(stack):
    """host address:port of everything the project publishes, by service."""
    found = {}
    for line in stack.run(stack.cli, "ps", "--filter", "label=com.docker.compose.project=" + PROJECT, "--format", '{{.Label "com.docker.compose.service"}}|{{.Ports}}').stdout.splitlines():
        service, _, ports = line.partition("|")
        mapped = [part.strip() for part in ports.split(",") if "->" in part]
        if mapped:
            found[service] = mapped
    return found


def mails_to(address):
    with urllib.request.urlopen(f"http://127.0.0.1:{MAIL_PORT}/api/v1/messages?limit=100", timeout=10) as response:
        return [m for m in json.load(response)["messages"] if any(t["Address"].lower() == address.lower() for t in m["To"])]


def scenario(stack, console):
    stack.compose("build")
    stack.compose("up", "-d", "postgres", "valkey", "openbao")
    backup_token = set_up_openbao(stack)
    stack.compose("up", "-d", "web1", "proxy")

    context = ssl.create_default_context(cafile=str(stack.work / "tls" / "tls.crt"))
    compose_owner.OPENER = urllib.request.build_opener(compose_owner.NoRedirect, urllib.request.HTTPSHandler(context=context))
    base = f"https://127.0.0.1:{PORT}"
    compose_owner.HOST, console.browser_origin = f"{HOSTNAME}:{PORT}", f"https://{HOSTNAME}:{PORT}"
    browser = Browser(base)
    wait("the first web instance behind the proxy", lambda: browser.request("/health/live")[0] == 200, 240)
    token = wait("the setup token", lambda: stack.exec("web1", "dotnet", "Synvro.Host.Web.dll", "setup-token").stdout.strip(), 60)
    status, _, body = browser.request("/setup/owner", body={"setupToken": token, "email": OWNER, "displayName": "Owner", "password": OWNER_PASSWORD})
    check(status == 201, f"setup answered {status}: {body}")
    stack.compose("up", "-d")
    wait("an Active platform organization", lambda: stack.sql("select status from organizations.organizations where slug='platform'") == "Active")

    roles = stack.sql("select rolname || ':' || rolsuper || ':' || rolbypassrls from pg_roles where rolname in ('synvro_migrator','synvro_app','synvro_retention') order by 1").split()
    check(roles == ["synvro_app:false:false", "synvro_migrator:false:false", "synvro_retention:false:false"], f"no role of Synvro may be a superuser or pass row level security: {roles}")
    ports = published(stack)
    check(set(ports) == {"proxy", "mailpit"}, f"only the proxy may publish ports (the mail catcher is this check's own): {ports}")
    settings = stack.settings()
    for service in ("web1", "web2", "worker"):
        environment = stack.run(stack.cli, "inspect", stack.container(service), "--format", "{{range .Config.Env}}{{println .}}{{end}}").stdout
        check("AllowPublishedDevelopmentKeys" not in environment and "RequireHttps=false" not in environment and "OpenBao__Token" not in environment, f"{service} runs with a development allowance")

    # Both instances behind the proxy, then one sign-in whose requests go to them in turn.
    def running(service):
        return stack.exec(service, "bash", "-c", "exec 3<>/dev/tcp/127.0.0.1/8080 && printf 'GET /health/ready HTTP/1.0\\r\\n\\r\\n' >&3 && grep -q '\"status\":\"up\"' <&3", fails=True).returncode == 0
    for service in ("web1", "web2"):
        wait(f"{service} ready", lambda: running(service))
    time.sleep(12)  # two health checks of the proxy
    page = console.login_page(browser)
    return_url = field(page, "return_url")
    status, _, page = browser.request("/auth/login", {"username": OWNER, "password": OWNER_PASSWORD, "return_url": return_url, "csrf": field(page, "csrf")})
    key = re.search(r"<strong>Key</strong><br><code>([A-Z2-7 ]+)</code>", page)
    check(status == 200 and key, f"the owner must be made to enrol ({status}): {page[-500:]}")
    status, _, answer = browser.request("/auth/login/enroll", {"code": totp(key.group(1).replace(" ", "")), "return_url": return_url, "csrf": field(page, "csrf")})
    check(status == 200, f"enrolment answered {status}: {answer[-500:]}")
    console.finish(browser, return_url)
    user = console.user_of(browser)
    check(user["authenticated"], f"not signed in: {user}")

    slug = "first" + secrets.token_hex(4)
    email = f"owner-{slug}@mail.example"
    status, _, body = browser.request("/bff/api/organizations", body={"name": "First", "slug": slug, "primaryHostname": f"{slug}.{HOSTNAME}", "ownerEmail": email}, method="POST",
                                      headers={"X-CSRF-Token": user["csrfToken"], "Origin": console.browser_origin, "Idempotency-Key": "production-" + slug})
    check(status == 202, f"creating a tenant answered {status}: {body}")
    wait("an Active tenant", lambda: stack.sql(f"select status from organizations.organizations where slug='{slug}'") == "Active")
    wait("the owner's invitation mail", lambda: mails_to(email), 120)

    def listed():
        status, _, body = browser.request("/bff/api/organizations?limit=25")
        return status == 200 and slug in body
    check(all(listed() for _ in range(6)), "the session must work on both web instances")
    time.sleep(1)
    log = stack.run(stack.cli, "logs", stack.container("proxy"))
    served = {m for m in re.findall(r' web/(web[12]) [^\n]* 200 [^\n]*"/bff/api/organizations"', log.stdout + log.stderr)}
    check(served == {"web1", "web2"}, f"both instances must have answered the signed-in requests, only these did: {sorted(served)}")
    for stopped in ("web1", "web2"):
        stack.run(stack.cli, "stop", stack.container(stopped))
        wait(f"the proxy to go on without {stopped}", listed, 60)
        check(all(listed() for _ in range(4)), f"requests must not fail once {stopped} is out")
        stack.run(stack.cli, "start", stack.container(stopped))
        wait(f"{stopped} ready again", lambda: running(stopped))
        time.sleep(12)

    # Backups: the archive receives WAL, and both scripts work, OpenBao's with the operator's policy only.
    segment = stack.sql("select pg_walfile_name(pg_switch_wal())")
    wait("the WAL segment in the archive", lambda: stack.sql(f"select coalesce(last_archived_wal >= '{segment}', false) from pg_stat_archiver") == "t")
    stack.exec("postgres", "sh", "/ops/backup.sh", "postgres", env={"BACKUP_DIR": "/backup", "PGUSER": "synvro_migrator"}, user="postgres")
    stack.exec("openbao", "sh", "/ops/backup.sh", "openbao", env={"BACKUP_DIR": "/backup", "BAO_ADDR": BAO, "BAO_TOKEN": backup_token})
    check(stack.exec("openbao", "bao", "secrets", "list", env={"BAO_ADDR": BAO, "BAO_TOKEN": backup_token}, fails=True).returncode != 0, "the backup operator's token must not do anything else")

    secret_names = ("PASSWORD", "KEY", "SALT", "PEPPER", "SECRET_ID")
    for service in ("proxy", "web1", "web2", "worker", "migrate", "postgres", "openbao", "valkey"):
        result = stack.run(stack.cli, "logs", stack.container(service))
        text = result.stdout + result.stderr
        for name, value in settings.items():
            check(not (value and any(part in name for part in secret_names) and value in text), f"the {service} log holds the value of {name}")


def main():
    work = Path(tempfile.mkdtemp(prefix="synvro-production-"))
    os.chmod(work, 0o755)
    stack = Stack(work)
    stack.environment_file.touch()
    stack.environment_file.unlink()
    try:
        prepare(stack)
        scenario(stack, load_console_check())
        print("OK: installed with production settings; sign-in with MFA through the proxy, a tenant and its invitation; either web instance serves alone; WAL archived, base backup and OpenBao snapshot taken")
        return 0
    except Failed as failure:
        print("FAIL:", failure)
        if stack.environment_file.exists():
            print(subprocess.run([*stack.compose_command, "logs", "--tail", "30", "web1", "worker", "migrate", "proxy"], cwd=DIRECTORY, text=True, capture_output=True).stdout[-6000:])
        return 1
    finally:
        if os.environ.get("KEEP") != "1" and stack.environment_file.exists():
            subprocess.run([*stack.compose_command, "down", "-v", "--remove-orphans"], cwd=DIRECTORY, capture_output=True)
            # Files the containers' accounts own are removed from inside a container.
            subprocess.run([stack.cli, "run", "--rm", "--user", "root", "-v", f"{work}:/work", "docker.io/library/postgres:17-alpine", "sh", "-c", "rm -rf /work/backup /work/anchors"], capture_output=True)
            shutil.rmtree(work, ignore_errors=True)
        elif stack.environment_file.exists():
            print("kept:", work)


if __name__ == "__main__":
    sys.exit(main())
