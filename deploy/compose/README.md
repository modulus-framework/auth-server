# Development Compose stack

```
cd deploy/compose
cp .env.example .env            # development defaults only
docker compose up --build       # or: podman compose up --build
curl http://127.0.0.1:18080/health/ready
```
Or run the end-to-end check (brings the stack up, waits for readiness, asserts PostgreSQL, Valkey, OpenBao and migrations are up, tears it down): `scripts/compose-smoke.sh` (set `COMPOSE="podman compose"` for Podman, `KEEP=1` to leave it running).

| Service | What | Notes |
|---|---|---|
| `postgres` | PostgreSQL 17 | not published; owner role `synvro_migrator` |
| `valkey` | Valkey 8 | not published; password required |
| `openbao` | OpenBao 2, **dev mode** (profile `dev`, on by default in `.env.example`) | in-memory, unsealed, fixed dev token: development only |
| `openbao-init` | one-shot (profile `dev`): `deploy/openbao/setup.sh` | applies one least-privilege policy and AppRole per service; `web` and `worker` never hold the root token. OpenBao dev mode forgets everything on restart, so rerun it then |
| `otel-collector` | OpenTelemetry collector | prints OTLP data; exporters come with the observability pack (module 021) |
| `migrate` | one-shot migrator (`Synvro.Host.Migrator`) | creates schemas `core` and `quartz`, the application roles (their passwords are required while the roles do not exist), the outbox; exits 0 |
| `web` | `Synvro.Host.Web` | the only published port (`SYNVRO_WEB_PORT`, default 18080); `/health/live`, `/health/ready` |
| `worker` | `Synvro.Host.Worker` | key maintenance, back-channel logout delivery and mail delivery; the audit anchors, the hourly audit check and the deletion of client addresses past their period |

Hardening applied to the .NET containers: non-root user, read-only root filesystem, all capabilities dropped, `no-new-privileges`.

The stack runs the hosts as Production with the public keys of `.env.example`, so `compose.yaml` sets `Security:AllowPublishedDevelopmentKeys`. Hosts honour it only on a localhost platform host name. Never copy these keys to a real installation.

The worker writes the audit chains' daily anchors into the volume `anchors`, which the web host mounts read-only (`anchors-init` gives it to the hosts' user first). A volume on the same machine is for development only; see "Audit anchors" in `docs/operations/deployment.md`. The worker also checks every chain hourly; its metrics are at `http://127.0.0.1:19465/metrics` (`SYNVRO_WORKER_METRICS_PORT`). The stack runs no Prometheus, so nothing alerts, except in `compose-alert-check.py` below.

## The Identity Console
```
../../scripts/dev-cert.sh                                                    # self-signed certificate for this machine (git-ignored)
podman compose -f compose.yaml -f compose.console.yaml up -d --build         # or docker compose; start on new volumes
podman compose -f compose.yaml -f compose.console.yaml exec web dotnet Synvro.Host.Web.dll setup-token
curl --cacert certs/dev.crt --resolve platform.auth.localhost:18443:127.0.0.1 https://platform.auth.localhost:18443/setup/owner \
  -H 'Content-Type: application/json' -d '{"setupToken":"<token>","email":"you@example.com","displayName":"You","password":"<12 or more characters>"}'
```
Then open <https://platform.auth.localhost:18443/console/>, accept the self-signed certificate, sign in and set up an authenticator. If you opened the page before setup, wait up to 30 seconds (the server remembers an unknown host). Stop and remove everything with `... down -v`. Checks: `scripts/compose-console-check.py` (HTTP) and with `--browser` (Chromium; run `npm ci` in `web/` first, `CHROMIUM_PATH` selects a browser).

## Behind a reverse proxy
Add `-f compose.haproxy.yaml` or `-f compose.nginx.yaml` to the Console's command: the proxy takes port 18443 (and redirects from 18081), connects to the web host over verified TLS, and the web host trusts that one address for `X-Forwarded-For`. The configurations are in `deploy/proxy` (`docs/operations/deployment.md` section 3). Checks: `scripts/compose-proxy-check.py haproxy|nginx`, and `PROXY=haproxy|nginx scripts/compose-console-check.py` (also `--browser`); passed on rootless Podman on 2026-12-05, the browser run behind Nginx only. The Account Portal has not been run behind a proxy.

## A server
This stack is for development only. For one server see `deploy/production/README.md`.

## First-run setup and the first sign-in
The setup token (valid 30 minutes) is never logged. The web host leaves it in a file on its in-memory `/tmp`; read it once with `docker compose exec web dotnet Synvro.Host.Web.dll setup-token`, which prints it and removes the file. Restarting the `web` service while setup is open issues a new one.

Set `ADMIN_SIGN_IN_REDIRECT_URI` in `.env` to the exact address your admin application returns to (https, or http on loopback). `POST /setup/owner` on the Platform Organization's host answers 503 `setup.admin_sign_in_unconfigured` without it. Setup creates the client `synvro-admin-console` with that address (public here; confidential, with its secret in OpenBao, when the Console is enabled); no administrator operation can change it. Without the Console the owner signs in through it with authorization code and PKCE (scope `openid admin`) and must set up an authenticator. `scripts/compose_owner.py` does exactly this for the checks. There is no bootstrap client or secret.

## Other end-to-end checks
### The Account Portal
Add `-f compose.account.yaml` to the Console's command. Each tenant's portal is then at `https://{its hostname}:18443/account/` (the Platform Organization has none): the person signs in with the tenant's own portal client (secret read from OpenBao by the web host), and can change the password. Other sections say they are not available yet. Start on new volumes: the portal client's redirect address is fixed when an organization is created. Check: `scripts/compose-account-check.py`.

| Script (in `scripts/`) | What it drives |
|---|---|
| `compose-tenant-check.sh` | setup, owner sign-in with MFA enrolment, a new tenant becomes Active with its portal client |
| `compose-mail-check.sh` | password reset and both mails (the notice must say in words that the password was changed) |
| `compose-invitation-check.sh` | invitation sent, delivered and accepted |
| `compose-registration-check.py` | first-run setup refuses a password on a one-entry breached list that the check mounts into the web container; a visitor registers at a tenant, confirms by real mail and signs in; wrong passwords then lock the account and the lockout email arrives (writes one setting with SQL, because this stack has no Console) |
| `compose-account-check.py` | with the Console and `compose.account.yaml` (HTTPS): a tenant owner signs in through the Account Portal's backend with the tenant's own client, changes the password through it (antiforgery token, own origin), another session ends and the portal's stays; the person downloads their data and asks for deletion, and the Worker removes their data once the date (moved with SQL) has passed; the Platform Organization has no portal; the portal's and the Console's sessions never cross; no token or secret reaches the browser, logs, events or database in clear |
| `compose-rotation-check.py` | with the Console and `compose.account.yaml`: a platform owner replaces the Console and Account Portal client secrets; sign-in succeeds at the first attempt during the overlap, after it, and when older secrets are stopped at once (the web host rereads, without a restart) |
| `compose-password-check.py` | an administrator-set initial password and an administrator's request each force a new password after the second step; a tenant owner changes theirs through the account API (as the Account Portal client, its secret read from OpenBao with the root token) and the security page, gets the notices by real mail and replaces an expired password (writes the expiry setting and one password's age with SQL, because this stack has no Console). Passed on rootless Podman on 2026-12-02 |
| `compose-introspection-check.py` | with the Console (also needs the .NET SDK): introspection after a signing-key revocation and during a suspension; a resource's audience in a person's and a machine's token, told only to its linked client; `Synvro.ResourceServer` against the stack. Passed on rootless Podman on 2026-12-14 |
| `compose-restore-check.py` | with `compose.backup.yaml`: base backup, WAL archive and OpenBao snapshot; destroys the data volumes and restores to a point in time (`docs/operations/backup-recovery-dr.md` 3.1, including what it does not show). Passed on rootless Podman on 2026-12-05 |
| `compose-multi-instance-check.py` | with `compose.console.yaml`, `compose.haproxy.yaml` and `compose.scale.yaml` (`--scale web=3`): one sign-in over three instances; a signing key revoked or rotated through one counts on all at once; a suspended organization within 5 s (passed 2026-12-05 on rootless Podman) |
| `compose-runbook-check.py` | the steps of six runbooks with each fault made for real: wrong passwords, a dead letter, organization deletion undone, Valkey stopped, OpenBao sealed, a signing key revoked (passed 2026-12-05 on rootless Podman) |
| `compose-alert-check.py` | with `compose.alerts.yaml`: Prometheus runs the shipped alert rules against both hosts, and Alertmanager mails five alerts: first-run setup, an old outbox event, Valkey stopped (two) and a changed audit record (passed 2026-12-05 on rootless Podman; CI results not read) |
| `compose-mfa-check.py` (Python 3, standard library) | owner administration through the API, refusal of another application with the `admin` scope, both MFA notices |
| `compose-device-check.py` (also needs `npm ci` in `web/` and Playwright's Chromium) | device lock in a real browser: registration and approval in `monitor`, `enforce` refused without the asker's own device, an approved browser signs in, a new one waits, a suspended one is refused |
| `compose-owner-recovery-check.py` (Console stack) | two invited platform administrators activate by accepting; an owner recovery is cancelled by the owner, completed by a new user, and completed by an `Active` account through the real login; the new owner removes the earlier one; a platform owner alone sets and releases a legal hold; both audit trails. The 72 hour wait is skipped with SQL, the only direct write. Takes several minutes (the worker looks once a minute). Passed on rootless Podman, last with the legal hold step on 2026-11-30 |
| `compose-erasure-check.py` (Console stack) | with erasure off an overdue organization is only counted; switched on, one deleted organization is erased with a least-privilege operator token and nothing of it is left, while one under legal hold is untouched. Skips the 30 day grace period with SQL and gives `synvro_eraser` its login as the runbook does. Passed on rootless Podman on 2026-11-30 |

These checks, `compose-smoke.sh` and the two Console checks above passed on 2026-11-26 on rootless Podman (Linux); five of them passed earlier on Docker Desktop (Windows). The workflow runs all of them on Docker Engine (the later ones since 2026-11-29); its results have not been read (gap G-03). All but the alert check and the browser run also passed on 2026-11-29 on rootless Podman. Each check removes the stack and its volumes when it ends (`KEEP=1` keeps them). The checks that sign in the owner need Python 3 (`compose_owner.py`). In Git Bash on Windows, make sure `python3` is a real interpreter, not the Microsoft Store shortcut, and set `PYTHONUTF8=1`. The scripts create `.env` only when it is missing: if yours predates a new setting, copy the missing lines from `.env.example`.

## Breached-password list
The stack has **no list by default**, so new passwords are not checked against one and the web log says so. To try one, mount a file into the `web` service with an override file and set `PASSWORDS_BREACHED_LIST_PATH` to its path inside the container (`docs/operations/deployment.md`, "Breached-password list").

## Known development-only differences from production
- Plain HTTP (`Protocol:RequireHttps=false`) and the OpenBao root token are used for development only.
- The migrator connects as the image's bootstrap user, which is a **superuser** in the PostgreSQL image. Production creates a non-superuser owner role (spike S3 plan, section 2) and never runs the application as the owner.
- OpenBao runs in dev mode. Production uses raft storage initialised with Shamir shares (`docs/operations/deployment.md`).
- Images use tags. Release builds pin every image by digest and sign them (`docs/operations/deployment.md` section 7).
- Role passwords in `.env.example` are placeholders: never reuse them.
- The migrator prints a harmless Kerberos library message when probing GSS encryption; it does not affect the result.

## Private certificate authority for SMTP
If the mail server's certificate comes from a private CA, mount the CA certificates (PEM, certificates only, never a key) read-only into the `worker` service and set `Notifications__Smtp__TrustedCaBundlePath` to the mounted path. The system CAs stay trusted. The worker does not start if the file is unreadable or invalid, and it reads the file once, so restart it after changing the bundle. Rules: `specs/003-notifications/spec.md` section 7. There is no setting that turns certificate validation off.
