# Spike S3 plan: PostgreSQL RLS with EF Core, Dapper and pooling

> Executes the charter in [`S3.md`](S3.md). **Blocks:** ADR-002, spec 001 and every data module. **Time-box:** 3 working days, one developer. **Status:** Planned (not started). Results go to [`specs/001-organization-tenancy/research.md`](../../../specs/001-organization-tenancy/research.md).
> Values marked *(proposed)* are defaults for the spike, to be confirmed by the owner.

## 1. Goal and decision rule
Decide whether ADR-002 option (c) (shared tables, `organization_id`, EF query filters, Dapper helper and PostgreSQL RLS driven by a per-transaction setting) can be accepted as designed.

- **Accept ADR-002 as written** if E1, E2, E3, E5, E7 and E8 pass and E6 is within NFR-PERF-004 (admin list, 1 M-user organization, page of 50, p95 < 500 ms).
- **E4 (PgBouncer) is not a gate.** PgBouncer is not in the reference topology (`docs/operations/deployment.md`). A failure only means "direct Npgsql pooling only" is documented as the supported configuration.
- **If E6 fails:** try the mitigations in 6 (indexes, query shape, partitioning large organizations). If still failing, stop and escalate to the owner with numbers; do not weaken L4 (RLS) to hit the target.
- **If E1–E3 cannot be made reliable:** stop. The fallback is to keep L1–L3 and L5–L6, drop L4 from the default and record the reduced assurance in ADR-002. That is an owner decision.

## 2. Design under test (what the reference implementation must do)
1. **Context source.** `IOrganizationContext` (BuildingBlocks.Organizations) is the only source of `organization_id`; never a request body.
2. **Setting the organization.** At the start of every database transaction run `SELECT set_config('app.organization_id', @organization_id, true)` (third argument `true` = transaction-local). Use this form, not `SET LOCAL`: `SET LOCAL` cannot take parameters, so it would need string concatenation. Batch it with the first statement (Npgsql batching) to avoid an extra round trip.
3. **Every access runs in a transaction.** EF writes go through the unit-of-work pipeline behaviour (FR-FND-006); Dapper reads go through `IOrganizationQuery`, which opens a short (read-only where possible) transaction, sets the organization, runs the query, commits. No code path reads tenant tables without a transaction.
4. **Policy shape** (per organization-owned table):
   ```sql
   ALTER TABLE t ENABLE ROW LEVEL SECURITY;
   ALTER TABLE t FORCE ROW LEVEL SECURITY;
   CREATE POLICY organization_isolation ON t
     USING      (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)
     WITH CHECK (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid);
   ```
   `NULLIF(…, '')` matters: once a transaction-local custom setting has been used on a connection, later transactions see an empty string rather than NULL, and `''::uuid` raises an error. The NULLIF turns "unset" into NULL, so the predicate is NULL and no rows match or can be written (fail closed, quietly). E2 must test both the never-set and the previously-set cases.
5. **Roles.** `synvro_migrator` owns the schemas and runs migrations (direct connection). `synvro_app` is `NOSUPERUSER NOBYPASSRLS`, does not own tables and has only DML grants (audit: `INSERT, SELECT` only, per ADR-010). `synvro_retention` drops audit partitions. `synvro_platform` is used only by `PlatformScope` (see E7).
6. **EF Core.** Global query filter `e => e.OrganizationId == _ctx.OrganizationId` reads the organization from the DbContext instance, not from a captured value, so it is correct per query.

## 3. Environment and prerequisites
- Single Docker Compose stack (Testcontainers for the tests): PostgreSQL, optionally PgBouncer in transaction mode. The PostgreSQL major version is not locked yet; use the version intended for R1 and record the exact version in the results.
- .NET 10, EF Core, Npgsql, Dapper, xUnit, Testcontainers. All have inventory entries (`docs/compliance/dependency-inventory.md`); PgBouncer was added as *spike tool only, licence to verify*. Load generation: a plain .NET harness is enough (no new dependency); k6 is optional and tool-only.
- Code lives in a throwaway directory `spikes/s3/` (not shipped). Only the reference implementation in section 8 is promoted into `BuildingBlocks.Infrastructure` in M0.
- Seed data: 100 organizations, 1 M users total (generated with `COPY`). Two distributions: uniform (10 k per organization) and skewed (one organization with 500 k users, the rest small). Composite indexes lead with `organization_id`: `(organization_id, id)`, `(organization_id, username)`, `(organization_id, email_normalized)`.

## 4. Schedule (3 days)
| Day | Work | Output |
|---|---|---|
| 1 | Harness, schema and roles, policy shape. E5 (roles), E1 (interceptor and `IOrganizationQuery`), first E2 run | Reference code skeleton; E1, E5 results |
| 2 | E2 at scale, E3 (pool reuse and failure paths), E4 (PgBouncer), E7 (`PlatformScope`), E8 (analyzer) | E2, E3, E4, E7, E8 results |
| 3 | E6 (performance), consolidate, write results into `research.md`, draft ADR-002 acceptance and the spec 001 update | Results, ADR-002 proposal |

Stop rule: at the end of day 3 write down whatever is unfinished as an explicit open item; do not extend the time-box without the owner.

## 5. Experiments in detail
Each experiment lists the method, the pass criterion (from the charter) and what to record.

### E1: Interceptor sets the organization per transaction
- **Method:** implement a transaction-start hook (EF `DbTransactionInterceptor` for `SaveChanges` and explicit transactions) plus `IOrganizationQuery` for Dapper. Check three paths: EF `SaveChanges` (implicit transaction), an explicit `BeginTransaction`, and a Dapper read. Verify the setting inside each transaction with `current_setting('app.organization_id', true)`.
- **Extra checks:** (a) `AddDbContextPool` reuses DbContext instances, so confirm the organization is reset when a context is leased and cannot carry over; (b) a read attempted outside a transaction is refused by the helper; (c) the batched `set_config` + query is one round trip.
- **Pass:** the setting is correct and transaction-local on all three paths; no tenant-table access without it.
- **Record:** which Npgsql and EF hooks were needed; round-trip count; any case where EF opens a transaction late.

### E2: Missing context fails closed, no cross-organization visibility
- **Method:** randomised load test of 10 000 requests at 64–256 concurrency across 100 organizations, with Npgsql `Max Pool Size` small (for example 8) to force connection reuse. Each row carries its organization; every response row must belong to the request's organization. Mix in deliberately bad requests: no context, empty-string context (previously-set connection), context for a non-existent organization, exception before commit, cancellation mid-transaction, rollback, and a killed backend connection.
- **Also test writes:** an `INSERT`/`UPDATE` that sets another organization's `organization_id` is rejected by `WITH CHECK`; an update that would move a row to another organization is rejected.
- **Pass:** zero cross-organization rows in any response; no-context reads return zero rows; no-context writes fail; no unexpected errors from the unset-versus-empty-string case.
- **Record:** counts of each bad-request type and outcomes; PostgreSQL log lines for rejected writes.

### E3: Pool reuse never leaks
- **Method:** pin `Max Pool Size=1` so every request reuses the same physical connection (assert equal `pg_backend_pid()`). Run organization A then organization B, A then a no-context request, and A with a failure (exception, cancellation, rollback) followed by B. Repeat with Npgsql's reset-on-close both on and off, and through PgBouncer with and without `server_reset_query`.
- **Pass:** a request never observes the previous request's organization, in any ordering or failure path; only the transaction-local form is used.
- **Record:** the exact Npgsql connection-string options and PgBouncer settings that were tested.

### E4: PgBouncer transaction pooling (informative, not a gate)
- **Method:** repeat E1–E3 through PgBouncer in transaction mode. Exercise prepared statements and Npgsql batching with the PgBouncer version used (record it), and `No Reset On Close`-style options.
- **Document:** what does not work in transaction pooling (session-level `SET`, `LISTEN/NOTIFY`, advisory locks, session-scoped prepared statements unless supported by the version). Migrations must use a direct connection, because EF migrations take an advisory lock.
- **Pass:** `set_config(..., true)` works within transactions through PgBouncer, or the incompatibility is documented with the supported configuration.

### E5: Application role privileges
- **Method:** create the four roles in 2.5. Confirm `synvro_app` cannot `ALTER TABLE`, `DISABLE ROW LEVEL SECURITY`, `SET ROLE` to the owner, or bypass policies; confirm `FORCE ROW LEVEL SECURITY` makes the policy apply even to the owner role in a negative test; confirm `synvro_app` has only `INSERT, SELECT` on the audit table.
- **Pass:** none of the bypass attempts succeed; migration role separation works with EF migrations running as `synvro_migrator`.
- **Record:** the grant script, to be reused by module 000 and in `docs/operations/deployment.md` (separate migration and app roles).

### E6: Performance at 1 M users (NFR-PERF-004)
- **Method:** for the seeded data, compare (i) no RLS and no EF filter, (ii) EF filter only, (iii) RLS only, (iv) both (the real design). Queries: admin list page of 50 with cursor paging, lookup by username, lookup by verified email, prefix search, count. Use the uniform and the skewed distribution, warm cache, 20 concurrent clients, report p50/p95/p99 and `EXPLAIN (ANALYZE, BUFFERS)` plans.
- **Watch for:** the RLS predicate must be index-usable (`current_setting` is stable, so the planner can use it as a constant); non-leakproof functions or operators in user queries (for example `ILIKE`, custom collations) may not be pushed below the RLS qual and can turn index scans into filtered scans; generic versus custom plans with prepared statements.
- **Pass:** variant (iv) p95 < 500 ms for the admin list page of 50 and the other admin queries; record the RLS overhead against variant (i).
- **Mitigations if it fails:** adjust composite indexes, rewrite prefix search to an indexable form, partition the largest tables by hash of `organization_id`, or isolate very large organizations; never remove the policy.

### E7: Platform-scope operations
- **Method:** implement `PlatformScope` as `SET LOCAL ROLE synvro_platform` inside a transaction, where `synvro_app` is a member of `synvro_platform` without inheriting it and `synvro_platform` has explicit, per-table policies (read for the allow-listed cross-organization jobs, not `BYPASSRLS`). Entering the scope writes an audit event in the same transaction. An architecture test restricts which assemblies and call sites may use it.
- **Pass:** cross-organization jobs (retention, rollups, organization listing for platform admins) work; the same code path without the scope sees nothing; writes through the scope are limited to the allow-listed tables; every entry is audited.
- **Record:** the allow-list mechanism and the audit event shape (ids only).

### E8: Query-filter bypass detection
- **Method:** an in-repository Roslyn analyzer (no third-party dependency) that reports `IgnoreQueryFilters`, `FromSqlRaw`/`FromSql` and Dapper calls that do not go through `IOrganizationQuery`, plus an architecture test that allows these only in an allow-listed set of types (`PlatformScope`, migrations). Seed the analyzer with a corpus of 10+ good and bad snippets.
- **Pass:** every bad snippet fails the build; every good snippet passes; allow-list is explicit and reviewed.

## 6. Risks and known pitfalls to confirm during the spike
- Unset-versus-empty-string setting after first use on a connection (handled by `NULLIF`; test it).
- `SET LOCAL` outside a transaction is a no-op (hence the transaction-only rule).
- Table owners and superusers bypass RLS unless `FORCE` is used and the app role is non-owner and `NOBYPASSRLS`.
- Foreign keys and unique constraints are checked outside RLS; a unique index must include `organization_id` where uniqueness is per organization, to avoid cross-organization information leaks through constraint errors.
- DbContext pooling and captured filter parameters.
- Non-leakproof functions defeating index use under RLS.
- Partitioned tables (audit, decision log): verify policies apply per partition.

## 7. Results template (copy into `specs/001-organization-tenancy/research.md`)
| Date | Experiment | Setup (PostgreSQL, Npgsql, EF, PgBouncer versions; settings) | Result (pass/fail, numbers) | Evidence (link to test or plan) |
|---|---|---|---|---|

Decision record: ADR-002 outcome (accepted / accepted with changes / reduced assurance), what changed in spec 001 and `docs/architecture/tenancy.md`, and the proposed supported configuration for PgBouncer.

## 8. Deliverables and follow-ups
1. Reference implementation promoted into `src/BuildingBlocks/Synvro.BuildingBlocks.Infrastructure/` (transaction interceptor, `IOrganizationQuery`, `PlatformScope`, role and policy scripts, analyzer), built under module 000 tasks.
2. Test fixtures for `tests/Isolation.Tests` (two-organization fixture, concurrency harness) reused by every data module.
3. ADR-002 moved to Accepted (or amended); `docs/architecture/tenancy.md` L4 updated with the final policy text.
4. Spec 001: remove the S3 `[NEEDS CLARIFICATION]` and the matching line in `docs/requirements/open-questions.md`; link the results.
5. Deployment docs: record the role split and the supported pooling configuration.
6. Dependency inventory: lock versions for the packages used; verify PgBouncer's licence or drop it from the plan.
