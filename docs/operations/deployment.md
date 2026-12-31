# Deployment guide (design)

## 1. Topologies

| Topology | Components | Use |
|---|---|---|
| **Dev** | Compose: web, worker, PostgreSQL, Valkey, OpenBao (dev mode), Mailpit, OTel collector | Local development, CI |
| **Single VPS** (R1 reference) | Proxy, 2× web, worker, PostgreSQL, Valkey, OpenBao (file/raft, initialised and sealed with Shamir keys), OTel collector, Prometheus | Small installations |
| **HA** | Proxy pair, ≥ 3× web, ≥ 1× worker (leader-elected jobs), PostgreSQL primary + replica with WAL archiving, Valkey with replica, OpenBao raft ×3 | Production with NFR-AVAIL-001 |
| **Dokploy** | Same Compose definition; secrets as Dokploy environment variables or mounted files | Managed single-host deployments |

Kubernetes is not required (BRS §7.4).

**As built (2026-12-05):** the single-server topology is `deploy/production` (follow its `README.md`): everything above except the OTel collector and Prometheus. The HA and Dokploy rows are design only.

## 2. Hostnames, DNS and TLS
- Default layout: platform organization `auth.<domain>`; customer organizations `<slug>.auth.<domain>` (configurable).
- Requires **wildcard DNS** `*.auth.<domain>` and either a **wildcard certificate** (DNS-01) or per-host certificates issued on organization provisioning. Custom domains need per-host certificates and a verified CNAME.
- TLS 1.2+ (1.3 preferred); HSTS with preload readiness; HTTP is redirected at the proxy only, never served by the app.

### Development hostnames (owner decision D5, confirmed 2026-11-20)
- Default: `<slug>.auth.localhost` for organizations and `auth.localhost` for the Platform Organization. They resolve to loopback without external DNS, work offline and in CI, and browsers treat them as secure contexts (needed for WebCrypto device keys and passkeys).
- Use `mkcert` for a local CA and a wildcard certificate (`*.auth.localhost`) so dev matches production TLS. Add it to the dependency inventory (BSD-3-Clause, to verify) before use.
- Containers cannot reach the host's loopback: give the proxy container network aliases for the organization hostnames so server-to-server calls (for example a BFF reading its own organization's discovery document) work inside Compose.
- Fallbacks: `<slug>.auth.localtest.me` (needs internet DNS and no rebinding filter) or `/etc/hosts` entries, for clients that do not resolve `*.localhost`. CI should use explicit Compose aliases or `curl --resolve`, not DNS.
- To verify in M0: resolution and cookie behaviour of `*.auth.localhost` in Chrome, Firefox and Safari.

## 3. Reverse proxy requirements (HAProxy or Nginx)
- Overwrite `X-Forwarded-For/Proto/Host`; the application trusts them only from configured `TrustedProxies` CIDRs.
- **As built (2026-11-26):** only `X-Forwarded-For` is read, and only from a peer in a listed network: `SYNVRO_Network__TrustedProxies__0=10.1.2.3/32` (then `__1`, and so on) on the web host. It sets the client address that is audited and that rate limits count. **Behind a proxy without this setting, both see the proxy:** every record has its address and all clients share one rate limit. List only the proxies' own addresses: any host in a listed network can state any client address. The proxy must set or append the header. A value that is not a CIDR network, or covers every address, stops the host. `X-Forwarded-Host` and `X-Forwarded-Proto` are **not** read yet: keep `Host`, and connect the proxy to the app in a way the app's HTTPS requirement accepts.
- Request size and header limits; slow-request timeouts; per-IP connection limits; health-check path `/health/ready`.
- Do not terminate or rewrite `Host` for organization routing; pass it through.
- Separate internal listener for `/metrics` (not exposed on the public interface).

### Example configurations
`deploy/proxy/haproxy.cfg` (with the instances in `haproxy-backend.cfg`) and `deploy/proxy/nginx.conf`. HAProxy looks instance names up while running; Nginx only when it starts. On the development stack add `-f compose.haproxy.yaml` or `-f compose.nginx.yaml` to the Console's command (`deploy/compose/README.md`); `scripts/compose-proxy-check.py` and `PROXY=<name> scripts/compose-console-check.py` test them. To use one on a server:

1. **Certificate:** put yours at `/certs/tls.crt` and `/certs/tls.key`, covering the platform host name and `*.<your auth domain>`.
2. **TLS to the application is required.** The application demands HTTPS and does not read `X-Forwarded-Proto`. Give the web host an internal certificate (`ASPNETCORE_URLS` with `https://+:8443`, `ASPNETCORE_Kestrel__Certificates__Default__Path` and `__KeyPath`) and let the proxy verify it (its CA at `/certs/backend-ca.crt`). **That certificate must also name the platform host and every organization's host name:** the Console's and Account Portal's backends call their own instance and check it against the organization's name (`deploy/production/internal-certs.sh`).
3. **Trust exactly the proxy:** `SYNVRO_Network__TrustedProxies__0=<the proxy's address as the application sees it>/32`. The examples overwrite `X-Forwarded-For`; keep that.
4. List every web instance in the backend or upstream. HAProxy needs its `resolvers` section: without it, an instance whose name did not resolve at start stays disabled. After a web instance gets a new address, reload Nginx.
5. Publish only 443 and 80. Never the application's own ports, never 9464.
6. **Logs:** the examples log the path only, because query strings carry invitation, reset and verification tokens and authorization codes. Keep it so, in any other proxy, CDN or log collector in front as well. Nginx quotes request lines in its error log, so the example logs critical errors only; HAProxy logs no such lines.

What they set: TLS 1.2 or later, redirect of plain HTTP, HSTS for the host and its subdomains (**not** `preload`: decide that for your whole domain), 2 MiB requests, 10 second header timeouts, 100 connections from one address, and no `/metrics` or `/health/ready` from outside. HAProxy checks `/health/ready` of each instance; open-source Nginx only notices failed requests. The limits are starting points, not measured.

**Not done:** tried on the development stack only, with a self-signed certificate. No server, DNS, public certificate, certificate renewal, HTTP/3 or load. Dokploy has not been tried.

7. **Post-quantum key exchange:** the examples offer `X25519MLKEM768` first and need OpenSSL 3.5 in the proxy. Keep it in another proxy or CDN in front (`docs/requirements/proposal-post-quantum.md`).

8. **An instance that stops answering:** the examples give up connecting after 3 s and use another instance (`option redispatch`; `proxy_connect_timeout`). Keep this in your own proxy configuration, or a rolling upgrade fails requests. Check: `scripts/compose-proxy-failover-check.py haproxy` (or `nginx`).

## 3a. Compose services (reference)
`proxy`, `web` (replicas), `worker`, `postgres`, `valkey`, `openbao`, `otel-collector`, `prometheus`, optional `grafana` (separate, unmodified image, AGPL — see licence policy), `mailpit` (dev only). Images are pinned by digest; containers run as non-root with read-only root filesystems where possible.

## 4. Configuration
Layered: defaults → `appsettings.*.json` → environment → OpenBao references. Startup validation fails fast. Required settings include: database connection (separate migration and application roles), Valkey endpoint, OpenBao address and auth method, `TrustedProxies`, base domain, SMTP defaults, setup-token behaviour. Secrets are never stored in files committed to the repository.

### First-run setup token
Set `Platform:SetupTokenDirectory` on the web host to a directory that only its service account can open and that **no backup includes**: an in-memory file system where possible. While setup is open, a start writes the token there (`setup-token`, mode `0600`, directory `0700`) and logs only the location. Read it once, as the same account, with `dotnet Synvro.Host.Web.dll setup-token` (for Compose: `docker compose exec web ...`); this prints it and removes the file. Do not run that command where its output is recorded. Give the token to the first owner over an approved channel within 30 minutes. An unread file is never overwritten: read or remove it, then restart, to get a new token. With several web replicas, only the token of the replica that started last is valid, so complete setup with one replica. Without the setting no token is issued. The host needs Unix file modes (Linux) outside the Development environment.

### What a host refuses
Besides a missing or unusable key (below), a host does not start when:
- any setting holds a key or credential published in this repository (`.env.example`, `compose.yaml`), the development database and Valkey passwords and `change-me` included, also as the password inside a connection string. Only a development stack may allow them, with `Security:AllowPublishedDevelopmentKeys=true` **and** a `Platform:Hostname` that is `localhost` or ends in `.localhost`. Set `Platform:Hostname` to your real name on the web host **and** the worker;
- outside Development, `OpenBao:Token` is set. Use AppRole;
- in Development, there is no `OpenBao:Address` and `Keys:AllowInMemorySigningKeys` is not `true`. With it, signing keys live in memory and are lost on restart; no other environment can use them.

### OpenBao access
Each service signs in with its own AppRole and gets a one-hour token that carries only its policy (`deploy/openbao/policies`). An operator applies mounts, policies and roles with `deploy/openbao/setup.sh` (`BAO_ADDR` and an operator token in the environment; it prints no secret and can be run again). No Synvro host needs an operator or root token.

| Service | `OpenBao:RoleId` of role | May | May not |
|---|---|---|---|
| web | `synvro-web` | create and read keys, sign, decrypt, make wrapped data keys, write portal client secrets, write and read the Console clients' secrets (one per organization), write, read and remove the identity providers' client secrets | read any other secret |
| worker | `synvro-worker` | create and read keys, make wrapped data keys, read organizations' SMTP passwords | sign, decrypt, portal secrets |
| Account Portal BFF (not built) | `synvro-portal-bff` | read portal client secrets | anything else |

No role can export, back up, rotate, delete, list or reconfigure keys, or change mounts, policies or roles.

In production leave `OPENBAO_*_SECRET_ID` unset. For each service read the role id (`bao read auth/approle/role/synvro-<service>/role-id`), issue a secret id (`bao write -f auth/approle/role/synvro-<service>/secret-id`), and give both to that service only, as `OpenBao:RoleId` and `OpenBao:SecretId` from your secret manager. A host signs in again after two thirds of the token lifetime; keep the secret id valid. To rotate it, issue a new one, restart the service with it, then destroy the old one (`.../secret-id-accessor/destroy`). A host refuses to start when it has both `OpenBao:Token` and an AppRole, or only half an AppRole. If OpenBao refuses the sign-in, calls fail (token issuance answers 503) and no other credential is tried.

Limits today: a role is per service, not per organization (ADR-006 asks for both), so the web role can use every organization's keys; and a plain `OpenBao:Token` is accepted in Development.

### External identity providers (spec 014)
An organization may let people sign in through Google, Microsoft Entra ID, another OpenID Connect provider or another Synvro. It is configured per organization in the Console; there is nothing to set on the host.
- **Outbound access:** the web host calls the provider (discovery, token and key addresses) over HTTPS. Private and link-local addresses are refused. `Federation:AllowPrivateNetworks` is for development only, and a production host refuses to start with it.
- **Redirect address to register at the provider:** `https://<organization host>/auth/federation/<alias>/callback`.
- **Client secrets** are kept in OpenBao under `organizations/<id>/identity-providers/`, never in the database.
- **Upgrading:** run the migrator (federation migrations 0001 to 0003), and apply the OpenBao policies again (`deploy/openbao/setup.sh`): the `synvro-web` policy gained create, read, update and delete for those secrets. Without it, registering a provider fails.
- **Not yet verified** against a real provider on a stack.

### Mandatory keys and their rotation
A host does not start without the keys it needs (the error names the setting). Provide them from your secret manager; never reuse the development values of `.env.example`.

| Key | Hosts | Size (base64 of) | Current version | Earlier versions |
|---|---|---|---|---|
| `Mfa:SecretKey` | web | exactly 32 bytes | `Mfa:SecretKeyVersion` (1 to 255, default 1) | `Mfa:RetiredSecretKeys:<version>` |
| `Applications:SecretPepper` | web | at least 32 bytes | `Applications:SecretPepperId` (default 1) | `Applications:RetiredSecretPeppers:<id>` |
| `Notifications:PayloadKey` | web, worker | exactly 32 bytes | `Notifications:PayloadKeyVersion` (default 1) | `Notifications:RetiredPayloadKeys:<version>` |
| `Notifications:RecipientSalt` | web, worker | at least 16 bytes | not versioned | changing it leaves records readable, but new recipient fingerprints no longer match old ones |

To rotate: move the old value to the retired setting under its old version, set the new value with a **new** version number, and give every host that uses the key the same settings. Nothing re-seals or re-hashes existing records, so **keep each retired key as long as any record uses it**; a missing one is only noticed when such a record is read (people cannot use their authenticator, or a client secret stops working). For MFA, a release older than key versioning cannot read records written with version 2 or later, so do not rotate until you no longer need to roll back that far. The Compose file passes only the current values; add variables there to try a rotation.

### Audit anchors
The audit trail is hash-chained, which shows a changed or removed record, but not a chain that someone with the database owner's rights rewrote as a whole. For that, the **worker** writes once a day the head of every chain (one per organization and one for the platform) into a folder, and `POST /admin/v1/audit:verify` on the **web** host compares. Set `Audit:Anchors:Directory` (absolute path) on both, the same files for both.

- **Mount it from storage on another machine that refuses changes and removal** (for example object lock or a WORM share). **No product or storage type has been tried:** accept yours with the test below. The software cannot tell whether you did. A folder on the same host, as in the development Compose stack, protects nothing from whoever controls that host.
- The worker needs to create files there. It writes a temporary file `.{id}.tmp`, then moves it to the final name without replacing anything, **which removes the temporary name**; the web host only reads. Storage that refuses every removal or rename, locks a file as soon as it is closed, or only lets an account add files **may therefore stop the export** (not tested). The hosts of the .NET images run as uid 1654. The folder must exist: it is not created, so that a missing mount fails the export instead of keeping the copies locally.
- Without the setting no anchor is written; the worker logs a warning at start, and every check answers `anchorMatch: false`. The same answer, with an error in the log, is given when the folder cannot be read. **On an `audit:verify` call of your own, treat `anchorMatch: false` or `verified: false` as a failure.**
- A check covers records up to the newest anchor it compared. What was written after the day's anchor is protected from the next day on.
- **Keep the files at least as long as the audit records** (`backup-recovery-dr.md`). There is one file per chain per day (`{chain}_{yyyy-MM-dd}.json`: sequence number and hash, no personal data). A check reads all files of its chain.
- `audit.anchors` in the database lists what was exported: a listed file that is gone makes the check fail. A day's file is never written again.
- Restoring the database to an earlier point leaves newer anchors that the restored chain cannot match, so checks fail until someone accounts for it. Keep those files and record the restore; do not delete them.

**Choosing the storage (open: not decided for any installation, 2026-11-28).** It must be on another machine, appear as a folder to both hosts, let the worker do the write above, and afterwards let nobody who controls the application hosts or the database change, replace or remove a finished file, for at least as long as the audit records are kept.

**Acceptance test**, on the real storage before relying on it. Use test data: a locked file may stay for the whole retention period.
1. Start the worker with the folder mounted. It writes at start: expect no log events 62 to 65, `synvro_audit_anchor_export_last_success_timestamp_seconds` to appear, one `{chain}_{date}.json` per chain, and no `.tmp` file left.
2. `POST /admin/v1/audit:verify` answers `verified: true` and `anchorMatch: true`.
3. On a finished file, try to overwrite it, append to it, truncate it, rename it, replace it by moving another file onto it, and delete it. Try with the worker's account **and as an administrator of the worker's machine**. Every attempt must be refused, by the storage. Check on the storage side that the content is unchanged.
4. Repeat step 3 for the folder: it must not be possible to rename or remove it, or to hide its files with another mount that goes unnoticed (step 5).
5. Remove the mount and restart the worker, in a test installation with Prometheus: the export must fail and the anchor alerts must fire. An empty folder in place of the mount must fail the check (listed anchors are missing).
6. Keep the results with the installation's records.

### Audit integrity check and its alerts
The **worker** checks every chain, whole, against its anchors when it starts and then every hour. It sends nothing by itself: **you only learn of a failure if your monitoring reads it.**

- A chain that fails is logged as `Critical`, event 66, `AuditChainBreak`, with the chain and the first broken record. Event 67: a chain could not be checked; 68: checked without anchors; 69: summary of each run; 70: the run failed as a whole.
- Scrape the worker's `/metrics` on port 9464 from the internal network only (set `ASPNETCORE_URLS=http://+:9464`; unset, it listens on loopback, and the .NET images' default also opens 8080, which serves nothing). Metrics: `synvro_audit_chains_failed`, `synvro_audit_chains_unchecked`, `synvro_audit_anchors_unavailable`, `synvro_audit_check_last_success_timestamp_seconds`, `synvro_audit_anchor_export_last_success_timestamp_seconds`. Each is absent until known.
- Load `deploy/prometheus/audit-alerts.yml` and route the alerts with Alertmanager. It also fires when checks or exports stop, or the worker is not scraped. Neither Prometheus nor Alertmanager is part of the development stack. `scripts/compose-alert-check.py` adds both for one test (see "Testing alert delivery").
- Each run reads every record, so its cost grows with the trail. This is not measured on long chains. A run that does not finish within two hours raises `AuditCheckStale`.
- On `AuditChainBreak`, keep the database and the anchor folder as they are and investigate; the alert stays until a check of the chain passes.

### Testing alert delivery
`scripts/compose-alert-check.py` starts the development stack with Prometheus and Alertmanager (`deploy/compose/compose.alerts.yaml`), loads the five rule files unchanged (last passed on 2026-11-30 on rootless Podman, erasure rules included: 21 rules healthy), stops Valkey, changes a stored audit record, and requires `RateLimitCountersUnavailable` and `AuditChainBreak` to arrive by mail in the development mail catcher. **It tests those two alerts in a development stack, nothing of your monitoring.** In production, send a test alert through your own route to the people who must receive it. Do not copy `deploy/compose/alerts/`: it mails without authentication or TLS.

### Client addresses in the audit trail
The **worker** deletes every client address older than `Audit:ClientAddresses:RetentionDays` when it starts and then every hour. The audit record stays and its chain still verifies. Default **90** days; allowed **30 to 365**, for the whole platform. Another value stops the worker. There is no period per organization and no legal hold: **to keep addresses longer for a legal obligation, raise this setting before they are due; a deleted address cannot be brought back.** The 90 days have had no privacy or legal review.

- Required on the **worker** only: `Database:RetentionConnectionString`, signing in as `synvro_retention`. The worker does not start without it. Do not give it to the web host. That role can also delete rows of `core.outbox_messages` and `core.idempotency_keys`.
- The migrator needs `Database:AppPassword` and `Database:RetentionPassword` while it still has to create those roles: if one is missing, blank or `change-me`, it changes nothing and exits with code 2. A role that already exists is left as it is, but see the next point.
- **On every run the migrator checks that `synvro_app` and `synvro_retention` refuse `change-me`**, which migrators built before 2026-11-27 gave a role without a password. It signs in as each role that may sign in, with that password, using the host, database and TLS settings of `Database:MigratorConnectionString`. **If one accepts it, it changes nothing and exits with code 2:** give the role its own password (`ALTER ROLE ... PASSWORD`), update `Database:ConnectionString` or `Database:RetentionConnectionString`, and run it again (G-31).
  - **If the check cannot answer** it also stops: the access rules (`pg_hba.conf` or the provider's equivalent) refuse that sign-in from the migrator's machine, or accept any password there (`trust`, or authentication without a password). Best: let the migrator sign in as both roles with password authentication. Only after checking the passwords yourself, set `Database:AcceptUncheckedRolePasswords` to `true` (migrator only; `true` or `false`, default `false`; any other value stops it with an error): each run then continues and prints a warning naming the roles. It never covers a role seen to accept `change-me`. Remove it when it is no longer needed, because it stays in force for later changes of the passwords.
  - **Each run leaves one failed sign-in per role in the PostgreSQL log** (user `synvro_app` and `synvro_retention`, from the migrator). Expect it in monitoring that counts failed sign-ins.
  - It checks only this one password, only from the migrator's machine, and not the password of `synvro_migrator`.
- The migrator also creates `synvro_eraser`, the role that deletes the data of erased organizations (FR-RLM-010), **without a login**. Leave it so: do not switch erasure on yet (section 6a). Once an operator gives it a login, the migrator holds it to the same `change-me` check.
- Upgrading: add the setting to the worker before starting the new version. Its first run deletes every address already older than the period.
- Database backups and write-ahead logs keep deleted addresses for as long as you keep them.
- Log event 71: a run and how many it deleted; 72: a run failed. Metrics: `synvro_audit_address_retention_last_success_timestamp_seconds`, `synvro_audit_addresses_deleted_total`. `deploy/prometheus/audit-alerts.yml` alerts after a day without a complete run.

### Retention of operational rows (worker)
The worker deletes, at start and then hourly: delivered and discarded outbox events `Retention:OutboxDays` after they were written, and sign-in sessions `Retention:EndedSessionDays` after they ended (both default **30**, allowed 1 to 3650; `Retention:Enabled=false` switches the job off). It also deletes idempotency records older than 24 hours; that period is fixed. Pending and dead-lettered events and everything of an organization under legal hold stay; an audit record leaves the outbox only once the audit store has it, and the audit trail itself is never touched. Deleted rows cannot be brought back except from a backup. The first run after an upgrade from a build before 2026-12-20 also needs the web host's dispatcher to have closed the old events nobody subscribes to; it does so in batches of 1000.

### Identity Console
`Console:Enabled=true` makes the web host serve the Console on the Platform Organization's host and, when `Console:PublicOrigin` is https, on the registered hostname of every other organization (with the same scheme and port), so each of those names needs DNS and a certificate that covers it (in practice a wildcard). Required: `Console:PublicOrigin` (https origin the browser uses), `Console:SessionKey` (base64, exactly 32 random bytes, the same on every web instance; changing it signs everyone out of the Console), `Console:AssetsPath` (the built `web/console/dist` without `mockServiceWorker.js`; `deploy/docker/console.Dockerfile` does this). `Console:BackchannelAddress` is where the host reaches its own token endpoint (https, or http on loopback; default: the public origin). `Platform:AdminSignInRedirectUris` must hold `<origin>/bff/callback` **before first-run setup**; it cannot be changed afterwards. **Enable the Console before first-run setup too:** setup then makes `synvro-admin-console` a confidential client and stores its secret in OpenBao at `platform/console-client` (the web role writes and reads it; apply `deploy/openbao/setup.sh` first). If setup already ran without the Console, the client is public and has no secret, and Console sign-in fails with a log message. Each tenant created while the Console is on https gets its own confidential sign-in client during provisioning, with its secret at `organizations/{id}/console-client`; provisioning waits if it cannot be stored. Tenants created earlier get none (G-25). **An installation set up before this must apply `deploy/openbao/setup.sh` again**, or new tenants stay `Provisioning`. Signing in to administer always needs a second factor. There is no secret rotation yet. OpenBao is required with the Console. Known limits are listed in `specs/017-identity-console/tasks.md`.

`AccountPortal:Enabled=true` (spec 018) makes the web host serve the Account Portal under `/account/` on the registered hostname of every organization **except the Platform Organization**, which has none. It needs OpenBao (each organization's portal client, with its secret, is read from `organizations/{id}/account-portal-client` with the web role; its policy grants `read` on that path since 2026-12-02, so **an installation that applied `deploy/openbao/setup.sh` before must apply it again**). Required: `AccountPortal:PublicOrigin` (https origin the browser uses; its port is the one every organization's portal is served on), `AccountPortal:SessionKey` (base64, exactly 32 random bytes, **a key of its own, not the Console's**, the same on every web instance; changing it signs everyone out of the portal), `AccountPortal:AssetsPath` (the built `web/account/dist` without `mockServiceWorker.js`; `deploy/docker/console.Dockerfile` does this). `AccountPortal:BackchannelAddress` is where the host reaches its own token endpoint (default: the public origin). The portal can run without the Console. The sign-in uses the scopes `openid profile email account`, the cookie `__Host-synvro_account`, and `/account/callback`; `/account/bff/api/*` is forwarded to `/account/v1/*` with the person's access token. **Redirect address:** the portal client of an organization created while `AccountPortal:PublicOrigin` is set is registered with that origin's port; one created earlier (or with the portal off) has none, and works only if the portal is served on 443. No operation changes the redirect address of an existing portal client yet (it is managed by the platform), so on another port use a new installation; this is a known limit. There is no portal secret rotation yet (G-07). Only the password section has an API so far; the other sections say they are not available.

### Platform administrators
First-run setup creates one platform administrator. Invite more at once with `POST /admin/v1/platform/admins` (`platform-owner`, step-up): each gets a mail with a link, and has no platform role until accepting it. `POST /admin/v1/platform/admins/{adminId}/invitation:resend` sends a new link to the same address. With one administrator, losing that account leaves none; **owner recovery of a tenant needs three** (`docs/operations/runbooks/owner-recovery.md`). An administrator invited before 2026-11-29 cannot be activated or invited again, and neither can the email of a disabled one.

## 5. Capacity guidance (to be validated by load tests, NFR-SCAL-001)
| Load | Web | PostgreSQL | Valkey | OpenBao |
|---|---|---|---|---|
| ≤ 50 auth req/s, ≤ 100 k users | 2 × 2 vCPU/2 GB | 4 vCPU/8 GB, SSD | 1 GB | 1 vCPU/1 GB |
| ≤ 200 auth req/s, ≤ 1 M users | 3 × 4 vCPU/4 GB | 8 vCPU/32 GB, NVMe, replica | 2 GB replica | raft ×3 |

Password hashing (Argon2id, tuned for ≈ 100 ms) is CPU- and memory-heavy: password-login capacity is roughly `cores ÷ hash time` (12 cores ÷ 0.1 s ≈ 120/s theoretical, 4 cores ≈ 40/s), so plan for at most about 50 % of that (≈ 60/s on 3 × 4 vCPU, ≈ 20/s on 2 × 2 vCPU) and keep the limit on hashes computed at once. SSO authorize and token requests do not hash passwords. Guidance only; validated by load tests (NFR-PERF-001, NFR-PERF-006).

### Sign-in rate limits (web host)
One client address may, in one organization, submit the sign-in pages (sign-in, second step, enrolment, forgot and reset password, invitation, registration; one shared allowance) **10 times a minute and 30 times in 10 minutes**, and start or finish a Console sign-in 60 times in 10 minutes. Over a limit: 429 with `Retry-After`. Settings: `AuthFlows:PageRateLimit:BurstPermitLimit` (10), `:BurstWindowSeconds` (60), `:PermitLimit` (30), `:WindowSeconds` (600); the Console's is fixed. **People behind one address (an office, a VPN, a proxy not listed in `Network:TrustedProxies`) share one allowance:** a sign-in with a second step is two submissions, so about five people a minute.

- The counters are in Valkey (`Valkey:Host`, `:Port`, `:Password`), shared by all web instances, under keys `r:{organization}:rl:…` that hold client addresses until their window ends (10 minutes at most by default). **The connection is not encrypted** (no TLS setting): keep it on a private network. One Valkey or one primary; Valkey Cluster is not supported.
- **When Valkey cannot be used** each instance counts by itself and allows **half** of each limit, the pending places of a failure budget included (since 2026-12-21; before, each instance admitted all of them), so the total is stricter than normal with one instance, about normal with two and looser with more. Logins keep working; each request may wait up to about half a second for a Valkey that does not answer. Log event 80 (error) says so once, 81 that Valkey is used again; metric `synvro_rate_limit_fallback_total`. There is no strict mode that refuses logins instead. Alerts: see "Rate limit alerts".

### Admin API request limits (web host)
One principal (a user or a client application) may make **600 admin API requests a minute** in an organization, and the organization as a whole **3,000 a minute**, all principals together (FR-API-004, AS-API-05, AS-API-10). Over a limit: 429 `rate_limit.exceeded` with `Retry-After`. A request refused for its principal's own limit is not counted against the organization, so one noisy principal cannot use up what the others have. The organization's quota is the setting `Protocol:AdminRequestsPerOrganizationPerMinute` (environment `SYNVRO_Protocol__AdminRequestsPerOrganizationPerMinute`), 1 to 1,000,000; anything else stops the web host at start and names the setting. The Platform Organization has the same quota. **3,000 is a default chosen without traffic data:** a load check on 2026-12-22 showed that the quota is enforced as written (nothing refused at 2,000 a minute, 1,000 refused at 4,000, none counted as a principal's limit; `rehearsals/2026-12-22-quota-load-check.md`), not that 3,000 suits anyone's traffic. Measure your own traffic and set it above the normal peak of your busiest organization, including the Console and any automation. The counters are the same Valkey counters as above, half per instance without Valkey. Refusals are counted in `synvro_rate_limit_refused_total` with `limit="admin"` (a principal) or `limit="admin_organization"` (the quota) and the organization; the alert `RequestLimitRefusals` covers both.

### Password lockout and known browsers (web host)
Five wrong passwords in a row lock an account for 15 minutes, doubling with every five more up to 24 hours. A browser that **completed** a sign-in to the account within **90 days** is not held by that lock: it has a count and a lock of its own with the same numbers (cookie `__Host-synvro_browser`: HttpOnly, Secure, SameSite Strict, 90 days; it signs nobody in). The numbers are fixed.

- **Someone can still lock out a person who uses a new browser**, a private window, or one whose cookies were cleared. A completed password reset ends the lock, but also makes every browser of the account unknown. Keep a second administrator, and working mail, so that nobody depends on one browser.
- An administrator's unlock ends the account's lock and the locks of all its browsers. Signing out keeps the browser known. **There is no screen to list or forget known browsers**: a password reset forgets them all. Suspending a user keeps them, but a user who is not `Active` cannot sign in.
- If a computer or its cookies are stolen, the cookie gives 5 more password tries per lock period. Reset the account's password.
- The cookie is there to protect the sign-in. Have whoever handles privacy include it in your cookie notice.
- **Lockout emails:** when the account's lock, a known browser's lock or the second step's lock starts, the user is emailed at their verified address, at most **once in 24 hours for each of the three**. There is no setting to turn this off. The email has no network address and no link, and is in English. It uses the `security-alert` template, so an organization's own version of that template applies. A user without a verified email is told nothing, and administrators are not told. The web host hands the event to the queue and the Worker sends it: without a working mail server nothing arrives.
- Run the migrator when upgrading: migrations 0006 (known browsers), 0007 (which lockout emails were sent) and 0008 (password history). Until 0008 has run, a password reset fails.

### Deletion notice (FR-RLM-012)
When deletion of an organization is requested, each of its owners with a verified email is mailed the earliest date of erasure. The mail has no link and not your reason, and is in English. It **always uses the platform mail server** (`Notifications:Smtp`), never the organization's own, and the organization cannot change its text.

- **Without a platform mail server it does not arrive**, also where every organization has its own. With none configured the message waits or fails and is given up after 8 attempts (about 9 hours); with no `Notifications:Smtp:Host` at all, the Worker sends no mail.
- An organization with no owner (the invitation never accepted), or an owner without a verified email, is told nothing.
- Organizations already marked for deletion before this version are **not** told. Check them before switching erasure on, and tell their owners yourself.
- The web host hands the event to the queue and the Worker sends it. A notice still unsent when erasure starts is dropped.

### Administrators' sign-in limit (web host)
**Admin access ends 8 hours after sign-in**, however long the organization's sessions last; the number is fixed, and a shorter session lifetime ends it sooner. The Console then asks for a new sign-in, and a request made at that moment fails and has to be repeated. The same sign-in keeps working for other applications. A person's admin access tokens never last beyond the limit (so the last ones may be shorter than 10 minutes), and refresh tokens with the `admin` scope stop working. Machine clients (`client_credentials`) are not affected. On upgrade, anyone who signed in more than 8 hours earlier has to sign in again to administer.

### Failed client authentication (web host)
At `/connect/token`, `/connect/introspect` and `/connect/revoke` together, in one organization: **one client id from one address** may fail **10 times a minute and 30 times in 10 minutes**, and **one address**, whatever client ids it names, **30 and 90**. Only failures count. Over a limit, every request it covers, the right secret included, gets 429 with `Retry-After` and the OAuth error `temporarily_unavailable`. The numbers are fixed. Counters, fallback to half and the warnings are those of the sign-in limits above.

- **An application with a wrong or expired secret is refused after 10 attempts**, and again after each window, until it stops retrying or is fixed. Others behind the same address keep working until the address limit is used up.
- **At once:** at most 50 requests of one client from one address, and 150 of one address, may be in progress; more are refused even when all would succeed. A very busy client behind one address should reuse its tokens until they expire.
- Behind a proxy, `Network:TrustedProxies` must list it, or every application shares the proxy's allowance.
- Each checked failure is audited (`client.authentication`). Refused requests are only counted, in `synvro_client_authentication_refused_total`. Alerts: see "Rate limit alerts".
- **Request limits** (per organization, per minute, not configurable): token endpoint 60 for a confidential client and 60 for a public client at each address; authorization endpoint 120 per address; admin API 600 per user or client application. Over a limit the answer is 429 with `Retry-After`; refusals raise `synvro_rate_limit_refused_total` (labels `limit`, `organization`), watched by the alert `RequestLimitRefusals`. A machine client should reuse its access token until it expires instead of asking for one per call. Behind a proxy, set `Network:TrustedProxies`, or all users share one authorization allowance.
- There is no limit on a client id across addresses (spec 007 section 9).

### Several web instances
Web instances keep no state that has to be shared: sessions, tokens, keys and organization status are read from PostgreSQL, rate limits are counted in Valkey. **Each request of an organization first asks PostgreSQL for the state of its keys** (one more query), so a revocation or rotation made through one instance, or by the worker, counts on all at once (ADR-005; the pub/sub it also describes is not built). An organization's status is cached for at most 5 seconds. For first-run setup start **one** instance: every instance that starts replaces the setup token. **No run needs a new setting or migration.**

### Operations alerts (web hosts and worker)
Load `deploy/prometheus/operations-alerts.yml` and scrape **every web instance and the worker** on port 9464, from the internal network only. It covers failed sign-in spikes, refresh token reuse, overdue key rotation, delayed or given-up events and mail, and dependencies or instances that are down (`observability.md` section 4 lists each condition and its threshold). The worker reads the outbox and key ages once a minute through the role `synvro_platform`, read only; each web instance checks its dependencies every 15 seconds. **No run needs a new setting or migration.**

### Rate limit alerts (web host)
Load `deploy/prometheus/rate-limit-alerts.yml` and route the alerts with Alertmanager. Scrape **every web instance** on its internal metrics port 9464, from the internal network only: the web host must also listen there (add `http://+:9464` to its `ASPNETCORE_URLS`; the port is never published by the public proxy).

| Alert | Fires when |
|---|---|
| `RateLimitCountersUnavailable` (high) | any request was counted by one instance alone in the last 5 minutes |
| `RateLimitMetricsMissing` (high) | no web instance has reported the counters for 15 minutes |
| `ClientAuthenticationRefusals` (medium) | more than 100 requests in 10 minutes, all instances together and all organizations, were refused for failed client authentication |
| `RequestLimitRefusals` (medium) | more than 100 requests in 10 minutes, all instances and organizations together, were refused by one request limit (label `limit`). Its counter appears only with a first refusal, so a Prometheus that has just started scraping, or one back after a gap of more than 10 minutes, counts earlier refusals once |

- **The numbers are starting points, not measured.** One application that keeps retrying with a wrong secret once a second passes 100 by itself.
- An outage with **no traffic** raises nothing, as the counter only rises with requests.
- **One unscraped instance among several is not seen** by `RateLimitMetricsMissing`: alert on `up` for each instance too.
- The alerts do not say which organization, application or address: use the audit trail (`client.authentication`) and the logs.

### Refused change alerts (web host)
Attempted changes that are refused for access are stored in the audit trail, at most 10 a minute for one caller in one organization. Load `deploy/prometheus/refusal-audit-alerts.yml`, scraping as above.

Backups: load `deploy/prometheus/backup-alerts.yml`. Its metrics come from `scripts/ops/backup-status.sh`, which you run on the backup host (cron or a timer) and whose file the node exporter's textfile collector must read; Synvro writes none of them itself. It alerts when no **shipped** base backup is newer than 26 hours, no shipped OpenBao snapshot newer than 15 minutes, files wait too long to leave the host, WAL archiving fails, or the status file is old or absent. Thresholds are proposed starting points, not measured. See `backup-recovery-dr.md` section 1.4; the storage that refuses changes from the hosts, and where the alerts go, are yours (gap G-39).

| Alert | Fires when |
|---|---|
| `AuditRefusalRecordsFailed` (high) | any record could not be stored in the last 5 minutes (log event 96) |
| `AuditRefusalRecordsLimited` (medium) | any refusal was over its caller's limit in the last 10 minutes, so it is not in the trail (log event 95) |
| `AuditRefusalMetricsMissing` (high) | no web instance has reported either counter for 15 minutes |

- **Not measured:** a client that keeps retrying something it may not do also raises `AuditRefusalRecordsLimited`.
- **One unscraped instance among several is not seen**, and the alerts do not name a caller: use the web log.

### Password change, forced change and expiry (upgrade, 2026-12-01)
**Not yet tried on the Compose stack or with a migrator that is not a superuser** (spec 004 T-PWC7).
- **Run the migrator first:** users `0013_must_change.sql`, applications `0010_account_scope.sql`.
- **The scope name `account` is now reserved.** An application other than an Account Portal client that has a scope of this name is refused it at sign-in and token requests, and cannot be saved with it (`application.account_scope_reserved`). Before upgrading, look for such applications with a role that sees every organization: `SELECT a.organization_id, a.client_id FROM apps.applications a JOIN apps.application_scopes s ON s.application_id = a.id WHERE s.scope_name = 'account' AND a.system_purpose IS DISTINCT FROM 'account-portal';`
- Every initial password an administrator sets from now on must be replaced at the first sign-in. Earlier ones are not marked.
- Expiry is off by default (`settings.password.expiryDays`, 30 to 365). It applies at the next password sign-in, also to existing passwords. A stored value that is not valid refuses password sign-ins.
- **Rollback:** an older release ignores the mark and expiry, so users who had to change their password can sign in without doing so.

### Consent screen (upgrade, 2026-12-03)
- **Run the migrator first:** consent `0002_decisions.sql`.
- **Third-party applications are no longer refused** at authorization: their users now see a consent screen. Before upgrading, review the applications that are not first-party: `SELECT organization_id, client_id, name FROM apps.applications WHERE NOT first_party AND status = 'Active';`
- First-party applications (except the platform's two sign-in clients) now get a consent record at sign-in, which people see in the Account Portal.
- **Earlier consent revocations did not end tokens** (a defect, fixed here). If one was revoked on an installation, suspend or sign out the affected person, or disable the application.

### Scopes and application deletion (upgrade, 2026-12-28 to 2026-12-31)
**Not yet tried as an upgrade of a database that holds data** (the migrations ran on fresh Compose stacks and in tests).
- **Run the migrator first:** applications `0015_application_deleted.sql` to `0018_scope_claims.sql`, consent `0004_approved_scopes.sql`, audit `0013_scope_claim_records.sql`.
- **A scope must now be registered** before an application or resource is newly given it. The migration registers the names already held.
- The consent flag and claim mappings change nothing until an administrator sets them.
- **Rollback:** an older release ignores the consent flag (flagged scopes are given without asking) and the claim mappings (the claims stop appearing). One from before application deletion cannot read an application with status `Deleted`, so listing the applications of an organization that deleted one fails.

### Breached-password list (web host)
Synvro refuses a **new** password that is on your list: at first-run setup, user creation, invitation acceptance, password reset and self-registration. **No list comes with Synvro and none is configured by default**: until you add one, known breached passwords are accepted.

| Setting | Meaning |
|---|---|
| `Passwords:BreachedListPath` | A file in the Pwned Passwords **ordered by hash** text format: per line the SHA-1 of a password as 40 hexadecimal digits, optionally `:` and a number, in ascending order. Empty or missing: no check. In Compose: `PASSWORDS_BREACHED_LIST_PATH`, a path **inside** the web container; mount the file there yourself, readable by uid 1654. |

- **Getting a list:** download the full Pwned Passwords set as one file ordered by hash with its publisher's downloader, and check its licence terms. Update it as often as you decide (quarterly is recommended). A list of your own must be hashed, upper or lower case, and sorted: `LC_ALL=C sort -u` on hashes all in one case.
- **To change the list,** put the new file in place by renaming it over the old one (or change the mount) and **restart every web instance**. Do not edit or overwrite the file in place: the host keeps it open.
- **A list that cannot be used stops the web host** (missing, unreadable, empty, not the format, not in order). Up to 64 MiB the whole file is checked at start. Of a larger file only the first, the last and 1,000 lines spread over it are checked. After the start the whole file is then read in the background; a fault found there refuses every new password (log event 93) until the file is repaired and the instance restarted, and event 94 says the read passed. **Until it ends, listed passwords may be accepted if the file is disordered.** Each web instance does this read at each start: allow for the disk load. The read was measured on a desktop computer with the file cached: 20 million generated lines (820 MB) in 2.2 s of one processor core, so a list of a billion lines would need about two minutes of processor time; not measured with the full download or an uncached file. Verify the file you download.
- **If the list cannot be searched later** (read error, size changed), new passwords are refused (`user.password_check_unavailable`, 503 in the admin API) until it is repaired and the host restarted. Signing in is not affected. Links are not used up.
- The list is searched on disk: measured on a desktop computer with the file cached, an 839 MiB generated list opened in 5 ms and a lookup took 0.04 ms; a 62 MiB list checked whole took 0.4 s to open. **Not measured** with the full download, a cold cache or network storage.
- **Operator warnings are internal only;** `/health/ready` says nothing about the list. Log event 91 at start: no list. 90: loaded. 92: a check failed. 93: the file failed the full check. 94: the full check passed. Metrics on port 9464: `synvro_passwords_breached_list_loaded` (1 or 0), `synvro_passwords_breached_check_failures_total`. Alerts: `deploy/prometheus/password-alerts.yml` (not delivered through a real Alertmanager, not run in CI); without monitoring you only have the log.
- Passwords already set are not checked again. Only the exact password is compared: a listed password with a character added is accepted.

### Password hashing settings (web host)
| Setting | Default | Allowed |
|---|---|---|
| `Passwords:Argon2:MemoryKiB` | 65536 (64 MiB) | 19456 to 262144 |
| `Passwords:Argon2:Iterations` | 3 | 2 to 10 |
| `Passwords:Argon2:MaxConcurrent` | the number of processors (at most 256) | 1 to 256 |

- Parallelism is 1. A value outside the range stops the web host.
- **Memory:** plan for `MaxConcurrent × MemoryKiB` on top of the rest of the instance (8 processors at the default: 512 MiB). The default of `MaxConcurrent` follows the processors, **not the memory limit**: on a container with many processors and little memory, set it. Logins beyond the limit wait.
- **Tune on your own hardware** to about 100 ms per hash (ADR-004). The default took 48 ms on a Ryzen 5 8600G under Windows, and 83 ms (median) in the web image on a 12-processor development machine with Docker Desktop; server processors are often slower per core. This has not been measured on reference hardware or under load.
- **Measure with the web image** on a machine like production, with the same processor and memory limits and nothing else busy. It needs no database and no network: `docker run --rm --network none -e SYNVRO_Passwords__Argon2__MaxConcurrent=4 --entrypoint dotnet <web image> Synvro.Host.Web.dll password-benchmark` (add `--cpus` and `--memory` as in production; `--entrypoint` is needed). Options: `--samples 1-1000` (default 20), `--configured-only`. It reads the `Passwords:Argon2` environment variables, not other configuration sources.
- It prints, for the configured cost: the median and slowest time of one hash, the same with `MaxConcurrent` hashes running at once and the hashes per second then, and the memory those take; and single-hash times of other costs. It passes no verdict. Without `MaxConcurrent` set, it uses the processors it sees.
- Take the highest cost whose time with all places in use is acceptable, and compare the hashes per second with your peak of password logins. **This is not the login load test** of NFR-PERF-001 (25 logins a second, p95 under 300 ms), which is still to be done.
- Raising a cost upgrades each stored password at that person's next successful login. Lowering one changes only new hashes. A stored hash with a lower cost still verifies.
- Passwords stored as PBKDF2 (before 2026-11-27) keep working and are converted at the next successful login. **Releases from before that date cannot verify Argon2id hashes:** after a rollback, people whose password was converted or set since cannot sign in.
- Native library: libsodium, included in the published output. On Windows it needs the Visual C++ runtime (not tested).

## 6. Upgrade procedure
1. Take a verified backup (database + OpenBao snapshot).
2. Apply **expand** migrations (backward compatible) via the migration role.
3. Rolling-restart web and worker instances.
4. Run smoke tests (`quickstart` suites).
5. Apply **contract** migrations in a later release once no old instance runs.
Rollback: redeploy the previous image; expand-only migrations keep it compatible. Destructive migrations require a restore-based rollback plan.

**Upgrading to per-application PKCE and RS256 (keys `0009`, apps `0014`, 2026-12-25):** the Worker and web host give every organization an RSA signing key, stored under a purpose the previous release never reads, so rolling upgrade and rollback keep working. Change an application's `requirePkce` or `idTokenSigningAlg` only once no old instance runs: an old instance requires PKCE from everyone and signs with `ES256`.

## 6a. Deleted organizations and legal holds
- **Erasure is off by default. Do not switch it on yet** (G-36). It is built and has run once end to end on the development stack (`scripts/compose-erasure-check.py`), but the privacy confirmation of what is kept (spec 001 section 9) is open, and the runbook's preparation, alert and restore sections are untried. While it is off, organizations stay `PendingDeletion` after the 30 day grace period, with all their data and keys. Do not promise erasure.
- **Runbook:** `runbooks/organization-erasure.md` (preparation, switching on, the operator's step, alerts, **erasing again after a restore**). **Keep backups no longer than the 30 day grace period**, and keep a list of erased organization ids outside the backups.
- **What the hosts' database password cannot force (FR-RLM-013):** only `synvro_eraser` starts an erasure; nothing starts earlier than 30 days after a deletion, or within **7 days of a hold's release**; an organization's record is not removed before its erasure starts (a failed provisioning excepted); the database writes its own audit record of each deletion and hold release. Run the migrator to upgrade (module 001 migration 0010). These rules bind the roles `synvro_app` and `synvro_platform`: **never run a host with the migrator's login.**
- **What it still can do** (G-39, see 6b): read and overwrite any organization's data, and delete much of it, also under legal hold. A compromised worker holds the eraser's login too and is not covered.
- **The operator's token** needs only the policy `deploy/openbao/policies/synvro-erasure-operator.hcl`. It can delete any organization's secrets and keys: give it to a person, short-lived, never to a service.
- **How it works once on** (`Organizations:Erasure:Enabled`, `true` or `false`, on the **worker** only). The worker also needs `Database:EraserConnectionString`, signing in as `synvro_eraser` itself, after an operator has given that role a login and a password of its own. Do not give it to the web host. Every minute the worker makes sure of that connection, then starts each organization past its grace period and not under legal hold, and erases its stored data. **A start cannot be undone**, and restore is refused from then on. Every organization already overdue starts in the first runs: read `synvro_erasure_organizations_overdue` and set any holds **before** switching on. The web host must be running, because its dispatcher settles the organization's pending events.
- **The operator's step.** The erasure then waits (worker log event 81). Run `erase-secrets <organization-id>` from the worker image with your **own** OpenBao token in `SYNVRO_Organizations__Erasure__OperatorToken`, never as an argument, plus `Database:EraserConnectionString` and `OpenBao:Address`. It destroys the organization's secrets, then its keys; **this cannot be undone**. It refuses an OpenBao that holds none of the recorded keys; `--keys-already-destroyed` overrides that, only after you have checked the address (for example after restoring the database). Secrets stored outside `organizations/<id>/` and `synvro/organizations/<id>/` are not found. The worker then completes the erasure after a final check (event 82 says what is left).
- **Monitoring.** Load `deploy/prometheus/erasure-alerts.yml`, scraping the worker as above: an erasure not complete 24 hours after its start (also with erasure switched off again), and a job that is stale or not reported. It also alerts on any hold released in the last 7 days (`LegalHoldReleased`, metric `synvro_erasure_holds_released_recently`): **someone must read it within those days.** Metrics: `synvro_erasure_organizations_overdue`, `_waiting_for_operator`, `_stalled`, `synvro_erasure_run_last_success_timestamp_seconds`, `synvro_erasure_failures_total`. Events 83 and 84: an organization, or a whole run, failed.
- Backups keep erased data until they expire. Restoring one brings it back.
- A **platform owner** can put an organization under legal hold and release it, with a sign-in made in the last 5 minutes, through the admin API (`PUT /admin/v1/organizations/{id}/legal-hold`, `POST .../legal-hold:release`; any platform caller with `organization.read` can read it). It keeps erasure from starting; it blocks no other change, and cannot be set once an erasure has started. There is no Console screen.
- The hold's reason is stored with the organization until release; it is in no audit record. The reason given at release is **not kept**: record it in your own case system.

## 6b. The hosts' database login (G-39)
The web host and the Worker sign in as `synvro_app`. **Whoever takes over a host, or gets that password, can still read and overwrite every organization's data**, also under legal hold. The owner accepted this risk for R1 (2026-12-01, spec 000 section 9); reopen it before hosting organizations that do not trust your hosts. Guard the password and the hosts accordingly.

- **What it cannot delete (FR-FND-009):** accounts, e-mail addresses, password credentials, applications and their credentials, protocol clients and scopes, consumed-event records. It can still delete other data (for example sessions, tokens, roles and MFA factors) and overwrite any account.
- **Upgrade:** run the migrator (core 0003, users 0012, applications 0009, protocol 0008, platform 0003). **Never run a host with the migrator's login:** these limits bind only `synvro_app` and `synvro_platform`. **Review the platform administrators when you upgrade:** rows that already exist get no record and raise no alert. On 2026-12-01 they were tried by hand with a migrator that is not a superuser (`NOBYPASSRLS`, `CREATEROLE`, owner of the database; PostgreSQL 17), as a fresh install and as an upgrade. **Upgrade with the same migrator role as before:** a different one was not tried.
- **Monitoring:** load `deploy/prometheus/platform-admin-alerts.yml`. `PlatformAdminChanged` fires for 7 days after any platform administrator is added or changed, also for intended changes and first-run setup. Check the platform audit trail (`platform.admin.change_recorded`) against what you intended. **It does not see an existing administrator taken over** by overwriting that user's password hash or e-mail address.
- **Required before production (owner decision 2026-12-01):** point-in-time recovery of PostgreSQL to storage that the hosts cannot write or delete, and one restore drill recorded. See `backup-recovery-dr.md`. The repository sets up neither.

## 7. Hardening checklist
Non-root containers; read-only filesystems; no default credentials (ADR-016); OpenBao sealed on boot with documented unseal; firewall only 80/443 public; separate networks for data stores; automatic security updates for the host; log shipping off-host; time sync enabled.
