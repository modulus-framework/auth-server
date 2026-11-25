# Tasks: Reporting and dashboards

**Spec**: `spec.md` · **Plan**: `plan.md` · **Regenerated** 2026-11-20 from the accepted spec and plan; re-validate with `/speckit.tasks` if the spec changes. Conventions: `docs/quality/spec-conventions.md` (test before implementation, `[P]` = parallel-safe, each task keeps the build green).

## Phase 1 — Setup
- [ ] T001 Create module projects `Synvro.Modules.ReportingDashboards.{Contracts,Domain,Application,Infrastructure,Api}` from the module template and register in the host. *Done-check:* `dotnet build` and `dotnet test tests/Architecture.Tests`
- [ ] T002 Add schema `audit` migration skeleton, application-role grants and RLS policy template. *Done-check:* migrations apply on a clean database
- [ ] T003 [P] Add Contracts: commands/queries DTOs, integration events from `contracts/contracts.md`. *Done-check:* build

## Phase 2 — Foundational
- [ ] T004 Test: RLS returns zero rows when `app.organization_id` is unset and rows of another organization are never visible. *Done-check:* `dotnet test --filter Category=Isolation`
- [ ] T005 Implement entity configurations, repositories and organization-context interceptor wiring. *Done-check:* isolation test passes

## Phase 3 — Requirements (ordered; each FR = test task then implementation task)
- [ ] T006 [P] Test: AS-RPT-01 `[FR-RPT-001]`. *Done-check:* tests exist, tagged `FR=FR-RPT-001`, and fail for the right reason
- [ ] T007 Implement `FR-RPT-001`: Pre-aggregated counters (users, active users, logins by outcome, MFA adoption, tokens issued/revoked, regis... *Done-check:* `dotnet test --filter "FR=FR-RPT-001"` green
- [ ] T008 [P] Test: AS-RPT-02 `[FR-RPT-002]`. *Done-check:* tests exist, tagged `FR=FR-RPT-002`, and fail for the right reason
- [ ] T009 Implement `FR-RPT-002`: Reports in §12 as CSV/JSON in R1 and PDF in R1.1, async with download link, authorized and audited. *Done-check:* `dotnet test --filter "FR=FR-RPT-002"` green

## Final phase — Hardening and checkpoint
- [ ] T010 OpenAPI for this module complete in `contracts/openapi.yaml`; contract tests and breaking-change diff green
- [ ] T011 Add every new organization-scoped endpoint to `Isolation.Tests`
- [ ] T012 Extend redaction canary corpus; verify audit and metrics for every privileged command
- [ ] T013 Run `quickstart.md` end to end on a clean Compose stack (checkpoint)
- [ ] T014 Update `docs/requirements/traceability.csv` status to verified and the dependency inventory
