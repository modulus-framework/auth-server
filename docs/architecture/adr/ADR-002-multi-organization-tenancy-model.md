# ADR-002: Multi-organization tenancy model

- **Status:** Accepted 2026-11-21, with the amendments below (spike S3: E1, E2, E3, E5, E6, E7, E8 pass; results in specs/001-organization-tenancy/research.md)
- **Date:** 2026-11-19
- **Deciders:** project owner (pending review)

## Context
BRS §4 requires strict isolation with a shared database permitted initially. Isolation must not depend on every developer remembering a filter.

## Options considered
(a) Database per organization. (b) Schema per organization. (c) Shared tables with organization_id, EF query filters and PostgreSQL RLS.

## Decision
Option (c): every tenant-owned table has organization_id; EF global query filters, a Dapper helper and RLS (SET LOCAL app.organization_id per transaction, non-owner app role) all fail closed. Organization resolved from Host before authentication; no fallback. Caches and vault paths are organization-prefixed. A cross-organization isolation test suite replays every endpoint.

## Consequences
Cheap to operate and easy to scale to thousands of organizations. Noisy-neighbour risk handled by per-organization quotas. Organization-level restore needs tooling (export/import) rather than a DB restore. 
Spike S3 confirmed the design under Npgsql pooling (PostgreSQL 17.12, Npgsql 10.0.4, EF Core 10.0.15, Dapper 2.1.100) and adds these binding constraints:
1. The organization is set with `set_config('app.organization_id', @organization, true)` at the start of every transaction; policies use `NULLIF(current_setting('app.organization_id', true), '')::uuid` so an unset or previously-set connection returns zero rows and rejects writes.
2. Every access runs in an explicit transaction. EF Core opens no implicit transaction for a single-statement `SaveChanges`, so the unit-of-work behaviour (FR-FND-006) always opens one; Dapper reads go through `IOrganizationQuery`.
3. A pooled `DbContext` keeps custom state across leases, so the organization-aware factory assigns `OrganizationId` on every lease (null when there is no context).
4. The EF query filter and an explicit `organization_id` predicate stay even though RLS enforces isolation: RLS alone made a count on a 500 k-user organization about 7x slower.
5. `synvro_app` is `NOSUPERUSER NOBYPASSRLS`, a non-owner, with `FORCE ROW LEVEL SECURITY`; audit tables grant `INSERT, SELECT` only. Cross-organization jobs use `PlatformScope` (`SET LOCAL ROLE synvro_platform`, a non-inheriting role with explicit per-table `SELECT` policies, audited in the same transaction).
6. Query-filter bypass (`IgnoreQueryFilters`, raw SQL through EF, Dapper outside `IOrganizationQuery`) fails the architecture tests unless the file is on the reviewed allow-list.
7. PgBouncer was not tested and is not in the reference topology; the supported configuration is direct Npgsql pooling.
