# Tasks: Operations

**Spec**: `spec.md` · **Plan**: `plan.md` · **Regenerated** 2026-11-20 from the accepted spec and plan; re-validate with `/speckit.tasks` if the spec changes. Conventions: `docs/quality/spec-conventions.md` (test before implementation, `[P]` = parallel-safe, each task keeps the build green).

## Phase 1 — Setup
- [ ] T001 Create the `deploy/` layout (compose, proxy, otel, prometheus, grafana, openbao) and a `scripts/` area for backup and restore drills; no .NET module projects. *Done-check:* `docker compose config` validates.
- [ ] T002 [P] Add the Compose definition for the single-VPS reference topology (docs/operations/deployment.md). *Done-check:* `docker compose up` reaches healthy.
- [ ] T003 [P] Test: AS-OPS-01 `[FR-OPS-001]`. *Done-check:* tests exist, tagged `FR=FR-OPS-001`, and fail for the right reason
- [ ] T004 Implement `FR-OPS-001`: Deployment guides for single-VPS Compose and Dokploy, with HAProxy/Nginx examples (TLS, trusted proxies, HS... *Done-check:* `dotnet test --filter "FR=FR-OPS-001"` green
- [ ] T005 [P] Test: AS-OPS-02 `[FR-OPS-002]`. *Done-check:* tests exist, tagged `FR=FR-OPS-002`, and fail for the right reason
- [ ] T006 Implement `FR-OPS-002`: PostgreSQL backup (base backup + WAL archiving), OpenBao raft snapshots, Valkey persistence guidance, **res... *Done-check:* `dotnet test --filter "FR=FR-OPS-002"` green
- [ ] T007 [P] Test: AS-OPS-03 `[FR-OPS-003]`. *Done-check:* tests exist, tagged `FR=FR-OPS-003`, and fail for the right reason
- [ ] T008 Implement `FR-OPS-003`: Observability pack: OTel collector config, Prometheus scrape and alert rules (auth failure spike, refresh-r... *Done-check:* `dotnet test --filter "FR=FR-OPS-003"` green
- [ ] T009 [P] Test: AS-OPS-04 `[FR-OPS-004]`. *Done-check:* tests exist, tagged `FR=FR-OPS-004`, and fail for the right reason
- [ ] T010 Implement `FR-OPS-004`: Runbooks: key compromise, organization restore, OpenBao sealed, Valkey outage, PostgreSQL failover, mass lockout, ... *Done-check:* `dotnet test --filter "FR=FR-OPS-004"` green
- [ ] T011 [P] Test: AS-OPS-05 `[FR-OPS-005]`. *Done-check:* tests exist, tagged `FR=FR-OPS-005`, and fail for the right reason
- [ ] T012 Implement `FR-OPS-005`: Multi-instance verification: three web instances plus a worker passing the full integration suite (AC-024). *Done-check:* `dotnet test --filter "FR=FR-OPS-005"` green

## Final phase — Hardening and checkpoint
- [ ] T013 Extend redaction canary corpus; verify audit and metrics for every privileged command
- [ ] T014 Run `quickstart.md` end to end on a clean Compose stack (checkpoint)
- [ ] T015 Update `docs/requirements/traceability.csv` status to verified and the dependency inventory
