# Deployment guide (design)

## 1. Topologies

| Topology | Components | Use |
|---|---|---|
| **Dev** | Compose: web, worker, PostgreSQL, Valkey, OpenBao (dev mode), Mailpit, OTel collector | Local development, CI |
| **Single VPS** (R1 reference) | Proxy, 2× web, worker, PostgreSQL, Valkey, OpenBao (file/raft, initialised and sealed with Shamir keys), OTel collector, Prometheus | Small installations |
| **HA** | Proxy pair, ≥ 3× web, ≥ 1× worker (leader-elected jobs), PostgreSQL primary + replica with WAL archiving, Valkey with replica, OpenBao raft ×3 | Production with NFR-AVAIL-001 |
| **Dokploy** | Same Compose definition; secrets as Dokploy environment variables or mounted files | Managed single-host deployments |

Kubernetes is not required (BRS §7.4).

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
- Request size and header limits; slow-request timeouts; per-IP connection limits; health-check path `/health/ready`.
- Do not terminate or rewrite `Host` for organization routing; pass it through.
- Separate internal listener for `/metrics` (not exposed on the public interface).

## 3a. Compose services (reference)
`proxy`, `web` (replicas), `worker`, `postgres`, `valkey`, `openbao`, `otel-collector`, `prometheus`, optional `grafana` (separate, unmodified image, AGPL — see licence policy), `mailpit` (dev only). Images are pinned by digest; containers run as non-root with read-only root filesystems where possible.

## 4. Configuration
Layered: defaults → `appsettings.*.json` → environment → OpenBao references. Startup validation fails fast. Required settings include: database connection (separate migration and application roles), Valkey endpoint, OpenBao address and auth method, `TrustedProxies`, base domain, SMTP defaults, setup-token behaviour. Secrets are never stored in files committed to the repository.

### First-run setup token
Set `Platform:SetupTokenDirectory` on the web host to a directory that only its service account can open and that **no backup includes**: an in-memory file system where possible. While setup is open, a start writes the token there (`setup-token`, mode `0600`, directory `0700`) and logs only the location. Read it once, as the same account, with `dotnet Synvro.Host.Web.dll setup-token` (for Compose: `docker compose exec web ...`); this prints it and removes the file. Do not run that command where its output is recorded. Give the token to the first owner over an approved channel within 30 minutes. An unread file is never overwritten: read or remove it, then restart, to get a new token. With several web replicas, only the token of the replica that started last is valid, so complete setup with one replica. Without the setting no token is issued. The host needs Unix file modes (Linux) outside the Development environment.

## 5. Capacity guidance (to be validated by load tests, NFR-SCAL-001)
| Load | Web | PostgreSQL | Valkey | OpenBao |
|---|---|---|---|---|
| ≤ 50 auth req/s, ≤ 100 k users | 2 × 2 vCPU/2 GB | 4 vCPU/8 GB, SSD | 1 GB | 1 vCPU/1 GB |
| ≤ 200 auth req/s, ≤ 1 M users | 3 × 4 vCPU/4 GB | 8 vCPU/32 GB, NVMe, replica | 2 GB replica | raft ×3 |

Password hashing (Argon2id, tuned for ≈ 100 ms) is CPU- and memory-heavy: password-login capacity is roughly `cores ÷ hash time` (12 cores ÷ 0.1 s ≈ 120/s theoretical, 4 cores ≈ 40/s), so plan for at most about 50 % of that (≈ 60/s on 3 × 4 vCPU, ≈ 20/s on 2 × 2 vCPU) and enforce concurrency limits on hashing. SSO authorize and token requests do not hash passwords. Guidance only; validated by load tests (NFR-PERF-001, NFR-PERF-006).

## 6. Upgrade procedure
1. Take a verified backup (database + OpenBao snapshot).
2. Apply **expand** migrations (backward compatible) via the migration role.
3. Rolling-restart web and worker instances.
4. Run smoke tests (`quickstart` suites).
5. Apply **contract** migrations in a later release once no old instance runs.
Rollback: redeploy the previous image; expand-only migrations keep it compatible. Destructive migrations require a restore-based rollback plan.

## 7. Hardening checklist
Non-root containers; read-only filesystems; no default credentials (ADR-016); OpenBao sealed on boot with documented unseal; firewall only 80/443 public; separate networks for data stores; automatic security updates for the host; log shipping off-host; time sync enabled.
