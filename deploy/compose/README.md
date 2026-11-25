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
| `otel-collector` | OpenTelemetry collector | prints OTLP data; exporters come with the observability pack (module 021) |
| `migrate` | one-shot migrator (`Synvro.Host.Migrator`) | creates schemas `core` and `quartz`, the application roles, the outbox; exits 0 |
| `web` | `Synvro.Host.Web` | the only published port (`SYNVRO_WEB_PORT`, default 18080); `/health/live`, `/health/ready` |
| `worker` | `Synvro.Host.Worker` | placeholder loop until modules add jobs |

Hardening applied to the .NET containers: non-root user, read-only root filesystem, all capabilities dropped, `no-new-privileges`.

## Known development-only differences from production
- The migrator connects as the image's bootstrap user, which is a **superuser** in the PostgreSQL image. Production creates a non-superuser owner role (spike S3 plan, section 2) and never runs the application as the owner.
- OpenBao runs in dev mode. Production uses raft storage initialised with Shamir shares (`docs/operations/deployment.md`).
- Images use tags. Release builds pin every image by digest and sign them (`docs/operations/deployment.md` section 7).
- Role passwords in `.env.example` are placeholders: never reuse them.
- The migrator prints a harmless Kerberos library message when probing GSS encryption; it does not affect the result.
