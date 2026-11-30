# Proposal: stop the web database login from forcing an erasure

> **Status: accepted by the owner 2026-11-30, every recommendation (Q1 to Q4: P1, P2, P3, P5, P4 with 7 days; G-39 documented now, examined separately).** The requirement is FR-RLM-013 in `spec.md`; tasks E010 to E012. Concerns gap G-36 and the new gap G-39.

## 1. What was tested
2026-11-30, a PostgreSQL migrated by the real migrator (development stack, PostgreSQL and migrator only), signed in as `synvro_app`, the login of the web host **and of the worker**. It may enter `synvro_platform`.

| | Statement tried | Result |
|---|---|---|
| A | Set an `Active` organization to `PendingDeletion` with `delete_after` in the past | **Accepted** (committed). With erasure on, the Worker would start it within about a minute; read from the job's code, the erasure itself was not run |
| B | Set a legal hold, clear it, set `erasure_started_at` | **Accepted** (rolled back; on the row of A) |
| C | Delete a user of an organization under legal hold, after setting `app.organization_id` to it | **Accepted** (rolled back). No erasure needed |
| D | Delete the organization's row | **Accepted** (rolled back) |

`synvro_app` itself also has `DELETE` on tables of users, MFA, applications, roles, protocol tokens and Console sessions.

**This corrects what was said before** (task E002 note, handover): the risk is not only the hold and start columns. Restricting those two alone would have stopped **neither A, C nor D**.

## 2. What can and cannot be protected
- **Can:** the erasure path. Only the erasure removes everything, the sealed and append-only rows included, and leads the operator to destroy the keys.
- **Cannot, by this proposal:** direct deletion or reading of tenant data by whoever holds the web login (C). A legal hold is **not** protection against that. It follows from one database login serving every organization (ADR-002: row-level security separates organizations by a setting the login chooses itself). Backups are the recovery. This is gap **G-39**.
- **Already protected:** OpenBao keys and secrets need the operator's own token. But the operator is asked to destroy them by the very erasure an attacker may have forged.

So this is defence in depth: it keeps a forged request from becoming an automatic, complete and irreversible erasure. It does not make a compromised host harmless.

## 3. Design (enforced by the database, for `synvro_app` and `synvro_platform`)
| | Rule | Stops | Changes behaviour? |
|---|---|---|---|
| P1 | Only `synvro_eraser` starts an erasure, through a database function that takes the organization's id, applies the checks of today's trigger and P4, and writes the platform audit record itself (as step records are written, migration 0009). The platform role loses the right to update `erasure_started_at` | B (start) | No. The Worker starts through the eraser connection, which it has only where erasure is on |
| P2 | The database, not the host, stamps a deletion's times. `PendingDeletion` is entered only from `Archived`, never by inserting a row; `pending_deletion_at` is the database's clock; `delete_after` is at least 30 days later; neither changes while pending. The database writes a platform audit record of each entry | A: at least 30 days pass before anything can start | No for the product (30 days already). A shorter configured grace period becomes impossible |
| P3 | The platform role may delete an organization's row only once its erasure has started | D | No. Completion is the only delete in the code |
| P4 | Releasing a hold: the database stamps the release time, which the host cannot write or clear; an erasure starts only 7 days after the last release. The database writes the audit record, and the Worker reports each release in a metric with an alert | A release followed by an immediate start | **Yes:** changes the architect's detail of FR-RLM-011 ("due at once") |
| P5 | Before `erase-secrets`, the operator matches the organization against a deletion ticket held **outside** the installation, and the dates against the 30 days (runbook) | Destroying keys for a forged erasure | Runbook only |

Notes:
- The rules apply by database role, so the migrator (and the Compose checks that move times with SQL) is unaffected. Tests that backdate as an application role must change.
- An attacker with the login can still walk `Active → Suspended → Archived → PendingDeletion` at once. P2 only guarantees the 30 days. The owner notice does not help here: the attacker can forge or delete the queued message. The signal that counts is the database-written record and an alert read by the **Worker from the database**. An attacker holding the same login can add false audit events but, as built, cannot change or remove stored ones.
- The Worker shares the web login, but also holds the eraser's. **A compromised Worker is not covered.**

### Alternative to P4
**P4-B:** the web login can set a hold but never clear it; release becomes an operator command with the operator's database credential. It prevents a forged release outright instead of delaying a start, but removes `POST …/legal-hold:release` (a **breaking** contract change that needs a version bump) and loses step-up and the product's authorization for the release.

## 4. Draft requirement
**FR-RLM-013 (proposed)** The identity the hosts use for ordinary work cannot bring an erasure forward. Whatever a host sends: (1) only the erasing identity starts an erasure; (2) a deletion is entered only from `Archived`, and nothing is erased earlier than 30 days after it, by the database's clock; (3) an organization's record is not removed before its erasure has started; (4) after a legal hold is released, nothing starts for 7 days; (5) the platform's trail records each deletion request and hold release independently of the host. It does not protect stored data against direct deletion by that identity (G-39). ⇢ BR-020

- AS-RLM-44 [FR-RLM-013] Given the hosts' database identity, when it tries to start an erasure, then it is refused; the erasing identity starts a due, unheld one.
- AS-RLM-45 [FR-RLM-013] Given that identity, when it enters a deletion from another state, inserts one, back-dates it, shortens it or moves its times, then it is refused or the database's own times apply.
- AS-RLM-46 [FR-RLM-013] Given an organization whose erasure has not started, when that identity deletes its record, then it is refused.
- AS-RLM-47 [FR-RLM-013] Given a hold released less than 7 days ago, when an erasure is started, then it is refused, and that identity cannot write or clear the release time.
- AS-RLM-48 [FR-RLM-013] Given a deletion entered or a hold released by SQL alone, then the platform's trail has a record of it.

**Correction while building (2026-11-30):** P3 and the table's "completion is the only delete" were wrong: compensation of a failed provisioning also removes the record (found by an existing test). As built, a record may also be removed while still `Provisioning`, and the hosts cannot take any organization back to that state. FR-RLM-013 in `spec.md` is the text that holds.

## 5. Questions for the owner
| # | Question | Recommended |
|---|---|---|
| Q1 | Build P1, P2, P3 and P5 before erasure may be switched on? | **Yes.** No product behaviour changes |
| Q2 | A hold release: P4 (7 day wait), P4-B (operator only), or leave "due at once"? | **P4.** No contract change. Choose P4-B if a hold must never depend on someone reading an alert in time |
| Q3 | Is 7 days the right wait? | **7 days** |
| Q4 | Accept G-39 (the web login can delete tenant data directly) as a known limit for R1, to be examined separately? | **Document it now and examine it separately** (narrower grants or separate logins). It matters more than this proposal, as it needs no erasure and no waiting |
