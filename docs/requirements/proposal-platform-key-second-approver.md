# Proposal: a second approver for keys of the Platform Organization

**Status:** Accepted by the owner on 2026-12-06 ("two distinct platform owners; the initiator cannot approve their own request; record both identities, the target key, the operation, timestamps and the result"). Not built yet; to be written into spec 006 and built.

## Problem
A platform owner can revoke a tenant's signing key alone (AS-KEY-12). Revoking a key of the **Platform Organization** is refused today, because one compromised or mistaken platform owner could then sign out every platform administrator and the Console, with nobody else involved. The same one-person risk applies to anything else that can end the platform's own access. The incident runbook for a leaked platform key therefore has no product path; it falls back to SQL outside the audit trail.

## Requirement (proposed FR-KEY-0xx)
Revoking a signing or encryption key of the Platform Organization needs the request of one platform owner and the approval of a **different** platform owner, each with step-up, within a limited time. Nothing changes until the approval.

## Scenarios (proposed)
- AS-KEY-14: given a request by owner A, when owner B (not A) approves with step-up inside the window, then the key is revoked in one transaction with the event and an audit record in the platform trail naming both.
- AS-KEY-15: given owner A approves their own request, or the request has expired, or it was cancelled, then 403 or 409 and the key is unchanged.
- AS-KEY-16: given only one platform owner exists, then the request cannot be approved and the response says why (no bypass).
- AS-KEY-17: every step (request, approval, cancel, expiry) leaves one audit record; owners are mailed on request, as for owner recovery.

## Questions, with a recommendation
| # | Question | Recommendation |
|---|---|---|
| 1 | Reuse the owner-recovery machinery (FR-RLM-009: request, two approvals, expiry job, notices)? | Yes. Same table shape (`pending_approvals` generalised or a sibling table), same Worker expiry job, same mail. One pattern for "dangerous platform action". |
| 2 | Time window | 24 hours, then expired. No 72 h wait: a leaked key is urgent, unlike owner loss. |
| 3 | Who may approve | Any other active platform owner. No delegation. |
| 4 | Sole owner | Cannot be done through the product; the runbook states the SQL fallback and that it is audited by hand. Do not add a bypass flag. |
| 5 | Other platform actions needing it later | Out of scope; the pattern is meant to be reused, not applied now. |

## Comparison (from memory, **not verified against current docs**)
Keycloak and Casdoor have no built-in four-eyes approval; an administrator with the realm role can rotate or delete keys alone. This is stronger than both; the owner rule on comparisons says privacy, scope and irreversible choices still go to the owner, and this is one.

## Cost
A contract change (new request and approve routes, additive), one migration, about the size of owner recovery R003 to R005.
