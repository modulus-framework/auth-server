# Definition of Done

> **Status:** Baseline · **Last updated:** 2026-11-19 · **Source:** spec-pack-plan.md, Part K
> Values marked *(proposed)* are recommended defaults awaiting owner confirmation (see `docs/requirements/open-questions.md`).

**Task DoD:** failing test written first and now passing, code reviewed against the constitution checklist, no new analyzer warnings, no secrets in logs (redaction tests), migrations forward-only and reversible by expand/contract, OpenAPI updated and diff-checked, audit and metrics added for privileged operations.

**Module DoD:** every FR has an automated scenario, isolation suite covers all organization-scoped endpoints, threat-model abuse cases cited by the module have tests, `quickstart.md` runs end to end on a clean Compose stack, runbook notes added, `traceability.csv` rows set to *verified*, dependency inventory updated.

**Release DoD (R1):** all §18 criteria, NFR targets met in a load-test report, ASVS L2 checklist signed off, independent isolation verification (external or structured self-review with a documented attack log), key-recovery and restore drills recorded, SBOM and signed images published, administrator, developer and operations documentation complete.
