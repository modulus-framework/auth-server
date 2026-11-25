# Tasks: Branding and templates

**Spec**: `spec.md` · **Plan**: `plan.md` · **Regenerated** 2026-11-20 from the accepted spec and plan; re-validate with `/speckit.tasks` if the spec changes. Conventions: `docs/quality/spec-conventions.md` (test before implementation, `[P]` = parallel-safe, each task keeps the build green).

## Phase 1 — Setup
- [ ] T001 Create module projects `Synvro.Modules.BrandingTemplates.{Contracts,Domain,Application,Infrastructure,Api}` from the module template and register in the host. *Done-check:* `dotnet build` and `dotnet test tests/Architecture.Tests`
- [ ] T002 Add schema `organizations` migration skeleton, application-role grants and RLS policy template. *Done-check:* migrations apply on a clean database
- [ ] T003 [P] Add Contracts: commands/queries DTOs, integration events from `contracts/contracts.md`. *Done-check:* build

## Phase 2 — Foundational
- [ ] T004 Test: RLS returns zero rows when `app.organization_id` is unset and rows of another organization are never visible. *Done-check:* `dotnet test --filter Category=Isolation`
- [ ] T005 Implement entity configurations, repositories and organization-context interceptor wiring. *Done-check:* isolation test passes

## Phase 3 — Requirements (ordered; each FR = test task then implementation task)
- [ ] T006 [P] Test: AS-BRD-01 `[FR-BRD-001]`. *Done-check:* tests exist, tagged `FR=FR-BRD-001`, and fail for the right reason
- [ ] T007 Implement `FR-BRD-001`: Theme tokens (colors, font from an allow-list or self-hosted upload, logo, favicon, background), terms/priv... *Done-check:* `dotnet test --filter "FR=FR-BRD-001"` green
- [ ] T008 [P] Test: AS-BRD-02 `[FR-BRD-002]`. *Done-check:* tests exist, tagged `FR=FR-BRD-002`, and fail for the right reason
- [ ] T009 Implement `FR-BRD-002`: Email template editing with preview, sandboxed rendering, sanitizer, per-organization asset storage (path-scoped, ... *Done-check:* `dotnet test --filter "FR=FR-BRD-002"` green
- [ ] T010 [P] Test: AS-BRD-03 `[FR-BRD-003]`. *Done-check:* tests exist, tagged `FR=FR-BRD-003`, and fail for the right reason
- [ ] T011 Implement `FR-BRD-003`: No tenant JavaScript, ever. CSP is not relaxable per organization. *Done-check:* `dotnet test --filter "FR=FR-BRD-003"` green

## Final phase — Hardening and checkpoint
- [ ] T012 OpenAPI for this module complete in `contracts/openapi.yaml`; contract tests and breaking-change diff green
- [ ] T013 Add every new organization-scoped endpoint to `Isolation.Tests`
- [ ] T014 Extend redaction canary corpus; verify audit and metrics for every privileged command
- [ ] T015 Run `quickstart.md` end to end on a clean Compose stack (checkpoint)
- [ ] T016 Update `docs/requirements/traceability.csv` status to verified and the dependency inventory
