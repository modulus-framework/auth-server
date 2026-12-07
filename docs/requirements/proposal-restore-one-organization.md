# Proposal: restore one organization's data

**Status:** Option A (runbook and script) accepted by the owner on 2026-12-06. Selective database restoration is **not** part of G-44; an automated organization restore is a separate future requirement with its own design. Options B and C stay proposals.

## Problem
The only restore is of the whole PostgreSQL and OpenBao (`compose-restore-check.py`, point in time). If one tenant loses data (wrong bulk deletion, a bad import, an administrator's mistake) the choices are to roll back every tenant or to do nothing. The product's `restore` of an organization (archive or delete undone, FR-RLM) restores a **state**, not rows.

## Options
| Option | What it is | Cost / risk |
|---|---|---|
| A. Runbook only | Restore the backup into a scratch database, then copy one organization's rows by `organization_id` with a reviewed script. | No product code. Needs a script per table, tested against every new migration; copies bypass the audit chain, whose per-organization hash chain breaks if rows are inserted out of sequence. |
| B. Product command | `restore-organization <id> --from <backup> --operator <user>` in the Worker image: reads a scratch restore, replays one organization's tables inside one transaction, writes an audit event, re-seals secrets with the live keys. | Largest. Every module must declare its tables (a registry the Architecture tests enforce), and secrets sealed under revoked keys cannot be restored. |
| C. Export and import | An organization export (Keycloak partial export, Casdoor import/export of JSON) plus an import into an empty or existing organization. | Medium. Gives migration between installations too, but excludes secrets, sessions and audit by design, so it restores configuration, not history. |

## Recommendation
Do **A now** (a tested runbook and script, with the audit-chain consequence written down and the chain re-anchored by a recorded event), and specify **C** as the product feature because it is also what Keycloak and Casdoor offer (from memory, **not verified against current docs**). Leave B until a customer needs history restored. Audit history is never restored into a live chain: it is read from the scratch database.

## Questions for the owner
1. Accept A first, then C? 2. Is losing sessions, tokens and secrets on restore acceptable (they are re-issued)? 3. May an organization owner trigger an import, or only a platform owner?
