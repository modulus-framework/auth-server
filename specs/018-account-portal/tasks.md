# Tasks: Account Portal

**Spec**: `spec.md` · **Plan**: `plan.md` · **Regenerated** 2026-11-20 from the accepted spec and plan; re-validate with `/speckit.tasks` if the spec changes. Conventions: `docs/quality/spec-conventions.md` (test before implementation, `[P]` = parallel-safe, each task keeps the build green).

## Phase 1 — Setup
- [ ] T001 Create the `web/account` React + TypeScript + Vite project and its BFF endpoint group in `Synvro.Host.Web` (no module .NET projects; boundary per ADR-007). *Done-check:* `dotnet build`, `dotnet test tests/Architecture.Tests` and the SPA build pass.
- [ ] T002 [P] Generate the typed API client in `web/shared` from the account OpenAPI. *Done-check:* build and client regeneration is deterministic in CI.
- [ ] T003 [P] Test: AS-ACC-01 `[FR-ACC-001]`. *Done-check:* tests exist, tagged `FR=FR-ACC-001`, and fail for the right reason
- [ ] T004 Implement `FR-ACC-001`: Profile view/edit, change password, MFA management, sessions list/revoke, consents list/revoke, login histo... *Done-check:* `dotnet test --filter "FR=FR-ACC-001"` green
- [ ] T005 [P] Test: AS-ACC-02 `[FR-ACC-002]`. *Done-check:* tests exist, tagged `FR=FR-ACC-002`, and fail for the right reason
- [ ] T006 Implement `FR-ACC-002`: Same BFF and CSP posture as the Console, served on the organization host under `/account`. Sensitive actions requi... *Done-check:* `dotnet test --filter "FR=FR-ACC-002"` green

## Final phase — Hardening and checkpoint
- [ ] T007 OpenAPI for this module complete in `contracts/openapi.yaml`; contract tests and breaking-change diff green
- [ ] T008 Extend redaction canary corpus; verify audit and metrics for every privileged command
- [ ] T009 Run `quickstart.md` end to end on a clean Compose stack (checkpoint)
- [ ] T010 Update `docs/requirements/traceability.csv` status to verified and the dependency inventory
