# Feature Specification: Audit and security events

**Spec ID**: `015-audit-security-events`  
**Release**: R1  
**Status**: Accepted, implementation-ready  
**BRS sources**: §5.17, §9.3, §12, BR-014/025, SEC-017, AC-020  
**Depends on**: 001 (consumes events from all modules)  
**Last updated**: 2026-11-20

> Behaviour and constraints only; implementation lives in `plan.md`. Terms follow `docs/requirements/glossary.md`; state names follow `docs/architecture/state-machines.md`.

## 1. Purpose and boundary
Append-only, hash-chained audit trail written atomically with changes; search, export and retention; security event catalogue with severity and notifications (rules beyond thresholds are R2).

- **Owns:** audit
- **Does not own:** anything assigned to another module in `docs/architecture/modules-and-boundaries.md`.

## 2. User stories
### US1 — Every admin action is traceable (P0)
As an auditor, I want a tamper-evident record of who did what so that I can investigate and prove compliance.
**Independent test:** demonstrable on its own via `quickstart.md` step 1.

### US2 — Search and export (P0)
As a security administrator, I want to filter and export audit records so that I can investigate incidents.
**Independent test:** demonstrable on its own via `quickstart.md` step 2.

## 3. Functional requirements
Format: `FR-id` — requirement `⇢ BRS reference`.

- **FR-AUD-001** Audit every event class in BRS 5.17, with actor, target, organization, outcome, IP, UA hash, correlation id, redacted data. Written in the same transaction as the change (outbox-backed for async handlers). ⇢ BR-014, SEC-017
- **FR-AUD-002** Integrity per F7 and verify endpoint `POST /audit/v1/verify?from&to` returning chain status. ⇢ §5.17
- **FR-AUD-003** Search/filter by user, application, event, outcome, time, correlation id with cursor paging. Export CSV/JSON (async, authorized, audited). ⇢ §5.17, §12 *(also ⇢ PLT-007)*
- **FR-AUD-004** Retention by class with legal-hold override, partition-drop job, and per-organization configuration within platform floors. ⇢ §9.3
- **FR-AUD-005** Security events (failed login bursts, refresh reuse, key events, admin anomalies) with severity, and surfaced in Console. Notifications to organization security admins. Detection rules beyond basic thresholds are in R2. ⇢ §5.17
- **FR-AUD-006** Redaction corpus tests (NFR-SEC-003, BR-025). ⇢ BR-025

## 4. Acceptance scenarios (Given / When / Then)
Every FR is referenced by at least one scenario (enforced by `scripts/check-spec-completeness.ps1`). Each becomes an automated test, tagged with its FR id, before implementation (Constitution VI).

- AS-AUD-01 [FR-AUD-001] Given any privileged command, when it commits, then exactly one audit event exists with actor, target, organization, outcome, IP, correlation id; when it rolls back, then none exists.
- AS-AUD-10 [FR-AUD-001] Given a signed-in caller and a command that is refused (no permission, platform-only, no step-up, or a rule such as the grant ceiling), when the request is answered, then nothing changes, the caller gets the refusal, and one record with outcome `denied` names the caller, the action, the reason code and, when the request already identifies it, the target; beyond 10 refusals a minute for one caller in one organization no more are stored, and they are counted instead.
- AS-AUD-02 [FR-AUD-001] Given login success and failure, logout and a token revocation, when they occur, then each is audited with outcome and without credentials or token values.
- AS-AUD-03 [FR-AUD-002] Given a stored chain, when one record is modified in the test database, then the verify endpoint reports the first broken link and the daily anchor mismatches.
- AS-AUD-04 [FR-AUD-002] Given the application database role, when attempting UPDATE or DELETE on audit_events, then the database refuses.
- AS-AUD-05 [FR-AUD-003] Given filters by user, application, event, outcome and time, when searching 10 M events, then results are cursor-paged and organization-scoped; an export is async, authorised and itself audited.
- AS-AUD-06 [FR-AUD-004] Given a retention policy of 90 days with a legal hold on one organization, when the retention job runs, then expired partitions of other organizations are dropped and the held organization is untouched; the policy cannot go below the platform floor.
- AS-AUD-07 [FR-AUD-005] Given 20 failed logins for an account in 5 min or a refresh-token reuse, when detected, then a security event with severity is raised, shown in the Console and notified to organization security administrators.
- AS-AUD-08 [FR-AUD-006] Given canary secrets (password, bearer token, PEM header, recovery code) passed through all modules, when logs, traces and audit are searched, then none appear (BR-025).
- AS-AUD-09 [FR-AUD-003] Given an auditor of organization A, when reading organization B events, then 404; the auditor role has no write permission anywhere.

## 5. Non-functional requirements
Applicable (see `docs/requirements/nfr-catalogue.md`): NFR-SEC-001, NFR-SEC-003, NFR-SEC-004, NFR-OBS-001, NFR-MAINT-001, NFR-DATA-001.

## 6. Security and abuse cases
| Abuse case | Description | Primary controls |
|---|---|---|
| AB-15 | Audit tampering or deletion | Append-only role, hash chain, daily anchor, separate retention role |
| AB-19 | Tenant resource exhaustion (noisy neighbor) | Per-organization rate and quota limits, bounded queries, job fairness |

## 7. Edge cases and design notes
- privileged action produces exactly one audit event, in the same transaction (rollback removes it); tamper test flips a byte and verify reports the chain break; auditor role is read-only and organization-scoped.

## 8. Out of scope
- Capabilities assigned to other modules, and R2/R3 items listed in `docs/requirements/release-roadmap.md`.

## 9. Open questions
- **Decided 2026-11-26 (owner), IP address:** found the same day: FR-AUD-001 asks for the address, which is personal data, while ADR-018 removes or pseudonymises personal data on erasure and the hash chain forbids changing a record. The address is stored **apart from the chain**; the chain covers a digest of the address and a random value of that record; deleting the two erases the address and the chain still verifies. A kept address that does not match is a verification failure; a missing one is not.
- **Decided 2026-11-27 on the owner's behalf ("decide for me"; reversible), how long client addresses are kept:** **90 days** from the time of the record, then the address and its random value are deleted; the record stays and the chain still verifies. One platform-wide setting may change the period within **30 to 365 days**; without the setting 90 days apply, and a value outside the range stops the host. Not part of this: periods per organization and legal hold (FR-AUD-004). Until legal hold exists, the only way to keep addresses longer is that setting, for the whole platform. 90 days is an engineering default, not a legal finding. **Built 2026-11-27:** the Worker deletes them at start and then hourly, through its own `synvro_retention` connection, and does not start without it. (Not asked: the job writes no audit record, as the hourly check writes none; the count is logged and counted in a metric. Alert rules fire after a day without a complete run.) Copies in database backups and write-ahead logs last as long as those are kept.
- **Open (not decidable here):** whoever handles privacy still has to confirm the 90 days, and that what remains after erasure (the record with its digest) is acceptable.
- **(found 2026-11-26)** Audit records written before the store existed stay in the outbox only. Is that acceptable for every installation that exists? (Assumed yes, with decision 2 of 2026-11-25: no installation has to be kept.)
- **Decided 2026-11-27 (owner), where the daily anchors go:** into a folder the operator configures and mounts from other storage that blocks changes and deletion. The Worker writes it; the web host reads it back. The software cannot tell whether that storage really is elsewhere or protected: that is the operator's duty (`docs/operations/deployment.md`).
- **Decided 2026-11-27 (owner), which chain `audit:verify` checks:** the chain of the organization of the request. A platform caller may choose the platform chain instead (`chain=platform`).
- **Decided 2026-11-27 (owner), the automatic check:** the Worker checks every chain **whole**, **every hour**; a failure is reported by a **critical log entry and Worker metrics**, with Prometheus alert rules that also fire when checks stop. Synvro sends no message by itself: delivery is the operator's monitoring. (Not asked: the job writes no audit record, because nobody requested the check and an hourly record would grow the chains it checks. It runs at the Worker's start too.)
- **Decided 2026-11-28 (owner), refused commands:** recorded are **attempted changes** refused for access: missing permission, a platform-only or system-only command, missing step-up, and any other rule that answers 403 (the grant ceiling). Not recorded: refused reads, invalid input, conflicts and "not found". At most **10 records a minute per caller and organization**, counted in Valkey (half per instance without it, ADR-009); further requests are still refused and only counted in a metric and the log. (Not asked: a refusal changes nothing, so a record that cannot be stored does not turn the 403 into another answer; it is logged and counted. A refused record has no roles, and its target holds only an id the request already carries in a checked form, never text a person typed; a command that creates something names none. The two user invitation commands have no audit action of their own, so their record carries the permission name and no target. A caller without an id (anonymous, system jobs) is not recorded; the admin API answers 401 to a request without a token before any command.)
- **Decided 2026-11-28 (owner), searching by user and application:** two separate filters, `actor` (who did it) and `target` (what it was done to), each one id. (Not asked: the correlation id is a filter too, as FR-AUD-003 says, though the contract lacked it. Newest first; every filter must match and compares whole values; both times of a range count; a filter that cannot be applied is refused with 422, never left out; 50 records a page, at most 200. The client address is returned where it is still kept, as the contract's `ip` says. Searches are not themselves audited: the spec asks that of exports. A refused search is not recorded, being a read. The platform chain cannot be searched: the contract's only route names an organization.)
- **Decided 2026-12-25 on the owner's behalf (reversible), security events (FR-AUD-005):** raised by the database from the audit record. Built: `login_failure_burst` (**medium**; the 20th failed sign-in of one account within 5 minutes, one event while the burst lasts), `refresh_reuse_detected` (**high**; one per person within 5 minutes), `key_revoked` (**high**; each revocation). The thresholds are AS-AUD-07's; the severities and the type name `login_failure_burst` are this decision. Events are read with `audit.read`, hold ids and counts only, and are **kept after an organization is erased**, like the audit records they come from.
- **Decided 2026-12-25 on the owner's behalf (reversible), who is told of a security event:** the users holding `security-admin`, and the organization's owners when nobody does; direct assignments only. A user without a verified email gets nothing. At most one mail of a type per person in a clock hour, so an attack cannot flood mail; every event stays listed. The mail names no id and holds no link.
- **Decided 2026-12-25 on the owner's behalf (reversible), export (FR-AUD-003):** permission `audit.export`, no step-up (the contract asks none). The Worker builds CSV or JSON for one time range with the search's filters; a filter that cannot be applied is refused. At most **100,000 records** (more fails the job, never a partial file), **5 unexpired exports per organization**, the file kept **24 hours**. Requesting and downloading are audited. CSV cells that a spreadsheet would read as a formula are prefixed. The contract gained the two operations to read a job and fetch its file. Exports are **erased** with their organization.
- **Decided by the owner 2026-12-25, retention (FR-AUD-004):** records are **kept until the organization sets a period**, at least **365 days**; there is no default that deletes. The platform's legal hold on an organization stops deletion, and the organization has **its own hold** besides; neither lifts the other.
- **Decided 2026-12-25 on the owner's behalf (reversible), how that is built:** two classes, `audit` (with authentication history, which is part of the same chain) and `security_events`; the other classes of BRS §9.3 belong to other modules and are refused here. Partitions are shared by all organizations, so deletion is **by record**, not by dropping partitions (AS-AUD-06 holds in effect). Audit records leave **only from the start of the chain**, so an old record behind a newer one waits for it; the chain then begins after the last removed record (`audit.chain_starts`), which the check honours, and anchors of removed records no longer count. A chain that does not verify keeps everything. Each run that removes something writes `audit.retention.apply` into the organization's trail. The database decides what may go (`audit.apply_retention`); the Worker's role cannot delete a record. Both holds also stop the deleting of client addresses. The organization's hold does **not** stop the erasure of the organization itself; the platform's does. Replacing the policy needs step-up and `If-Match`. The platform's hold is not shown to the organization.
- [NEEDS CLARIFICATION] FR-AUD-005 names "admin anomalies" without a threshold or a list. Nothing is raised for them.
- FR-AUD-002 writes the path `/audit/v1/verify`; the contract, which is what is built, says `/admin/v1/audit:verify`.

## 10. BRS coverage
| FR | BRS reference |
|---|---|
| FR-AUD-001 | BR-014, SEC-017 |
| FR-AUD-002 | §5.17 |
| FR-AUD-003 | §5.17, §12; PLT-007 |
| FR-AUD-004 | §9.3 |
| FR-AUD-005 | §5.17 |
| FR-AUD-006 | BR-025 |
