# Tenancy and organization resolution

> **Status:** Baseline · **Last updated:** 2026-11-19 · **Source:** spec-pack-plan.md, Part F2
> Values marked *(proposed)* are recommended defaults awaiting owner confirmation (see `docs/requirements/open-questions.md`).

**Resolution pipeline (first middleware, before auth, CORS and routing to organization endpoints):**
1. Take the `Host` from the request. Behind a trusted proxy use `X-Forwarded-Host` **only if** the peer IP is in `TrustedProxies`. Otherwise ignore.
2. Normalize (lowercase, strip port, IDNA/punycode, reject non-LDH).
3. Look up `organization_domains(hostname)` in an in-memory cache backed by Valkey and PostgreSQL. A negative result is cached briefly.
4. Unknown host: `421 Misdirected Request` (HTML or problem+json by `Accept`). **No fallback organization.**
5. Organization status not `Active` (Suspended/Archived/PendingDeletion): `403` organization-unavailable page. Authentication endpoints refuse.
6. Populate scoped `IOrganizationContext { OrganizationId, Slug, Issuer, Settings(version) }`.
7. The platform admin API is served on the platform-organization host. Organization-scoped admin routes are `/admin/v1/organizations/{organizationId}/…` and are authorized against `organizationId` in the path **and** the caller's grants, never against any body field.

**Isolation layers (defence in depth, all required):**
| Layer | Mechanism | Fails |
|---|---|---|
| L1 request | `IOrganizationContext` required by every organization-scoped handler (pipeline behaviour throws if absent) | closed |
| L2 EF | Global query filter `e => e.OrganizationId == ctx.OrganizationId` on every `IOrganizationOwned` entity. `IgnoreQueryFilters` forbidden outside an allow-listed `PlatformScope` (arch-test) | closed |
| L3 Dapper | All read queries go through `IOrganizationQuery` helper that injects `organization_id = @organizationId`. Raw SQL review rule + analyzer | closed |
| L4 PostgreSQL | RLS policy `USING (organization_id = current_setting('app.organization_id')::uuid)`. App role is not table owner. `SET LOCAL app.organization_id` is issued by a connection/transaction interceptor. A missing setting yields zero rows | closed |
| L5 cache/keys | Valkey keys prefixed `r:{organizationId}:`. OpenBao paths `organizations/{organizationId}/…` with per-organization policies | closed |
| L6 tests | `Isolation.Tests` replays every organization-scoped endpoint with organization B's token against organization A's resources, expects 404/403 | gate |

Background jobs carry `organization_id` in the job payload and establish `IOrganizationContext` explicitly. A job without it is rejected. Platform-wide jobs run in `PlatformScope` and iterate organizations.
