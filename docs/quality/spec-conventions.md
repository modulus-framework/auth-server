# Spec conventions (EARS, plan, tasks)

> **Status:** Baseline · **Last updated:** 2026-11-19 · **Source:** spec-pack-plan.md, Parts C2-C4
> Values marked *(proposed)* are recommended defaults awaiting owner confirmation (see `docs/requirements/open-questions.md`).

- Functional requirements are written in **EARS** form ("When …, the system shall …"), IDs `FR-<MODULE>-NNN`, each mapped to the BRS ID(s) it satisfies.
- User stories have priority, an independent test, and **Given/When/Then** acceptance scenarios.
- NFRs are `NFR-<AREA>-NNN` with a metric, target, measuring method and environment.
- Each module's `spec.md` ends with: edge cases, abuse cases (from the threat model), out-of-scope, open questions (`[NEEDS CLARIFICATION]` markers, which must reach zero before `plan.md` is accepted).

Technical context, constitution check, module boundary (public API, events published or consumed), data model and migrations, key algorithms, security considerations, observability (metrics, log events, audit events), failure modes, rollout and rollback, and a test strategy mapped to spec scenarios.

- IDs `T001…`, grouped by user story, with `[P]` for safe parallelism.
- Each task: ≤ ~half a day, touches a named file set, cites FR IDs, **test task before implementation task**, and has a done-check (command to run).
- Order keeps the solution green after every task (compiles, tests pass, migrations apply).
- Every module ends with a **vertical-slice demo task** (curl or Playwright script in `quickstart.md`).
