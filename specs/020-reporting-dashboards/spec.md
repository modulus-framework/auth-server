# Feature Specification: Reporting and dashboards

**Spec ID**: `020-reporting-dashboards`  
**Release**: R1  
**Status**: Accepted, implementation-ready  
**BRS sources**: §5.21, §12, PLT-002/008/009, RLM-019  
**Depends on**: 015  
**Last updated**: 2026-11-20

> Behaviour and constraints only; implementation lives in `plan.md`. Terms follow `docs/requirements/glossary.md`; state names follow `docs/architecture/state-machines.md`.

## 1. Purpose and boundary
Pre-aggregated counters and the downloadable reports of BRS §12.

- **Owns:** reporting (hourly counters). Report jobs are owned by 016 (`api.report_jobs`); 020 supplies report generators through the `IReportGenerator` contract. Reads audit data only through 015 Contracts (read model / events), never by querying `audit`.
- **Does not own:** anything assigned to another module in `docs/architecture/modules-and-boundaries.md`.

## 2. User stories
### US1 — See platform and organization health at a glance (P0)
As an administrator, I want dashboards with users, logins, MFA adoption and token volume so that I can monitor usage.
**Independent test:** demonstrable on its own via `quickstart.md` step 1.

## 3. Functional requirements
Format: `FR-id` — requirement `⇢ BRS reference`.

- **FR-RPT-001** Pre-aggregated counters (users, active users, logins by outcome, MFA adoption, tokens issued/revoked, registrations) via hourly rollups and organization-scoped queries. ⇢ §5.21 *(also ⇢ PLT-008)*
- **FR-RPT-002** Reports in §12 as CSV/JSON in R1 and PDF in R1.1, async with download link, authorized and audited. ⇢ §12

## 4. Acceptance scenarios (Given / When / Then)
Every FR is referenced by at least one scenario (enforced by `scripts/check-spec-completeness.ps1`). Each becomes an automated test, tagged with its FR id, before implementation (Constitution VI).

- AS-RPT-01 [FR-RPT-001] Given activity in two organizations, when each organization admin views counters, then only their organization is counted; hourly rollups are within one hour of real time and the platform view aggregates without exposing personal data.
- AS-RPT-02 [FR-RPT-002] Given any report type from BRS §12, when requested with its filters, then CSV and JSON are produced asynchronously, authorised, audited and downloadable once; PDF follows in R1.1.

## 5. Non-functional requirements
Applicable (see `docs/requirements/nfr-catalogue.md`): NFR-SEC-001, NFR-SEC-003, NFR-SEC-004, NFR-OBS-001, NFR-MAINT-001.

## 6. Security and abuse cases
| Abuse case | Description | Primary controls |
|---|---|---|
| AB-19 | Tenant resource exhaustion (noisy neighbor) | Per-organization rate and quota limits, bounded queries, job fairness |

## 7. Edge cases and design notes
- See scenarios above; add edge cases found during clarification.

## 8. Out of scope
- Capabilities assigned to other modules, and R2/R3 items listed in `docs/requirements/release-roadmap.md`.

## 9. Open questions
- None at drafting time.

## 10. BRS coverage
| FR | BRS reference |
|---|---|
| FR-RPT-001 | §5.21; PLT-008 |
| FR-RPT-002 | §12 |
