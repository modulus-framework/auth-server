# Tasks: [MODULE NAME]

**Spec**: `specs/NNN-slug/spec.md` · **Plan**: `plan.md`

Conventions
- `T###` sequential IDs. `[P]` = safe to run in parallel with other `[P]` tasks (different files, no shared state).
- Each task names the **files/projects** it touches, the **FR/AS ids** it serves, and a **done-check** (a command that must pass).
- **Test task precedes implementation task.** The solution compiles and all tests pass after every task.
- Max ≈ half a day of work per task. Split otherwise.

## Phase 1 — Setup
- [ ] T001 …

## Phase 2 — Foundational (blocks all stories)
- [ ] T0xx …

## Phase 3 — US1 (P0): [title]
- [ ] T0xx Test: AS-… 
- [ ] T0xx Implement: FR-…
**Checkpoint:** `quickstart.md` step N works.

## Final phase — Hardening
- [ ] Isolation tests cover all new endpoints
- [ ] Redaction corpus extended
- [ ] Runbook / docs updated
- [ ] `traceability.csv` rows → verified
