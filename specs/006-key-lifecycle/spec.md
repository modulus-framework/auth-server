# Feature Specification: Key lifecycle

**Spec ID**: `006-key-lifecycle`  
**Release**: R1  
**Status**: Accepted, implementation-ready (spike S2 passed 2026-11-21; ADR-006 Accepted)  
**BRS sources**: §5.14, §10.5, RLM-015/016, PLT-010, BR-018, AC-018, AC-019, AC-023  
**Depends on**: 001 (event contracts only)  
**Last updated**: 2026-11-20

> Behaviour and constraints only; implementation lives in `plan.md`. Terms follow `docs/requirements/glossary.md`; state names follow `docs/architecture/state-machines.md`.

## 1. Purpose and boundary
Per-organization signing and encryption key generation, storage in OpenBao, rotation with overlap, emergency revocation, JWKS publication, usage audit, data-protection key ring and recovery procedures.

- **Owns:** keys
- **Does not own:** anything assigned to another module in `docs/architecture/modules-and-boundaries.md`.

## 2. User stories
### US1 — Keys rotate without outage (P0)
As a security administrator, I want automatic rotation with overlap so that no client sees authentication failures.
**Independent test:** demonstrable on its own via `quickstart.md` step 1.

### US2 — Emergency revocation (P0)
As a security administrator, I want to revoke a compromised key immediately so that forged tokens are rejected.
**Independent test:** demonstrable on its own via `quickstart.md` step 2.

## 3. Functional requirements
Format: `FR-id` — requirement `⇢ BRS reference`.

- **FR-KEY-001** Generate signing keys (ES256/RS256/EdDSA) and encryption keys per organization, per F3, with private material held in OpenBao (per ADR-006 outcome). Public JWK stored in DB. ⇢ §5.14, RLM-015/016 *(also ⇢ SEC-014)*
- **FR-KEY-002** `Publish` active + retiring public keys at `/{organization}/.well-known/jwks` (`Cache-Control` max-age ≤ 5 min, `kid` stable). Private keys are never returned by any API or log (BR-018). ⇢ §5.14 *(also ⇢ BR-018)*
- **FR-KEY-003** Automated rotation by policy (age or schedule), with overlap, manual rotation on demand, scheduled activation/expiry dates. Rotation is an idempotent, resumable job. ⇢ §10.5, PLT-010
- **FR-KEY-004** Emergency revocation: immediate state change to `Revoked`, JWKS update, `kid` deny-list in Valkey, invalidation of dependent sessions/tokens (option), security event and notification, runbook link. Requires step-up and a reason; **platform-level keys additionally need a second distinct approver** (since 2026-12-06, owner decision: both the requester and the approver are platform owners, two different people; the approver confirms with step-up within 15 minutes of the request; the request, the approver, the key, the reason and the time are recorded, and one open request exists per key). Organization-level key revocation needs only step-up and a reason from one administrator, so an emergency is never blocked. ⇢ §10.5, AB-13
- **FR-KEY-005** Key usage audit (sign counts, last used, failures) and key report. ⇢ §5.14, §12
- **FR-KEY-006** *(Not needed for Release 1: owner, 2027-01-02. The BFF seals its cookies with its own configured key, so there is no ASP.NET Data Protection key ring to keep.)* Data-protection keys (ASP.NET Data Protection key ring) persisted to PostgreSQL, encrypted by OpenBao Transit. ⇢ §5.14
- **FR-KEY-007** Backup/recovery documented and tested (OpenBao raft snapshot + unseal share ceremony, PostgreSQL backup). ⇢ AC-023

## 4. Acceptance scenarios (Given / When / Then)
Every FR is referenced by at least one scenario (enforced by `scripts/check-spec-completeness.ps1`). Each becomes an automated test, tagged with its FR id, before implementation (Constitution VI).

- AS-KEY-01 [FR-KEY-001] Given a new organization, when provisioned, then one active signing key and one encryption key exist, private material lives only in OpenBao, and no API returns it.
- AS-KEY-02 [FR-KEY-002] Given an active and a retiring key, when GET jwks, then both public keys are returned with stable kid and Cache-Control max-age ≤ 300; a retired key is absent.
- AS-KEY-03 [FR-KEY-003] Given rotation under 1 000 req/s of validations, when the new key activates, then zero tokens fail validation and tokens by the retiring key remain valid until max lifetime + skew.
- AS-KEY-04 [FR-KEY-003] Given a rotation job interrupted after key generation, when restarted, then it resumes idempotently without creating a second Active key.
- AS-KEY-05 [FR-KEY-004] Given a key revoked with step-up and reason, when tokens signed by it are presented, then rejected within the JWKS TTL and immediately via introspection; a security event and notification are emitted.
- AS-KEY-06 [FR-KEY-004] Given a platform-level key revocation with a single approver, when executed, then denied until a second distinct approver confirms.
- AS-KEY-14 [FR-KEY-004] Given a caller acting on the platform, when they revoke a key of the Platform Organization through the ordinary route without an approval, then a request is created (202 with `approvalId` and `expiresAt`), nothing is revoked, and an audit record `key.revoke_request` exists; a caller who is not a platform owner gets 403.
- AS-KEY-15 [FR-KEY-004] Given an open request, when a different platform owner repeats the call with its `approvalId` and step-up inside 15 minutes, then the key is revoked as for an organization (fresh key, security event) in one transaction with the approval and the audit record `key.revoke`; the reason and the sign-out option are those of the request.
- AS-KEY-16 [FR-KEY-004] Given an open request, when the requester approves their own request, or the request has expired, or is for another key, or was already used, or the approver is not a platform owner, then 403 `approval.same_person`, 409 `approval.expired`, 404 `approval.not_found`, 409 `approval.not_pending` or 403, and the key is unchanged.
- AS-KEY-17 [FR-KEY-004] Given only one platform owner, when they ask for a Platform Organization key's revocation, then no approval is possible and nothing bypasses it; the runbook states the audited manual fallback.
- AS-KEY-18 [FR-KEY-004] Given a request to revoke a key of the Platform Organization, when it is opened, then every other active platform owner with a verified address is mailed in the same unit of work as an event (key id, request id, expiry; no reason, no link, nothing that decides anything: approving needs a signed-in session with step-up), the requester is not mailed, and an owner without an address is skipped.
- AS-KEY-19 [FR-KEY-004] Given an open request to revoke a platform key, when any platform owner (the requester or another) cancels it with step-up (`DELETE …/keys/{kid}/revocation-requests/{approvalId}`), then it is `Cancelled`, nothing is revoked, one audit record `key.revoke_cancel` names who; a request that is not open (approved, lapsed, cancelled), another key's id or an unknown id gives 409 `approval.not_pending` or 404 `approval.not_found`, and a caller who is not a platform owner 403.
- AS-KEY-20 [FR-KEY-004] Given open requests to revoke platform keys, when a platform owner lists them (`GET …/keys/revocation-requests`), then each open one that they did not open themselves (Pending and not lapsed; the requester cannot approve their own, so it is left out) is shown with its id, key, who asked (a user id, no address and no reason) and when it lapses, so the second owner need not be given the id by hand; anyone who is not a platform owner gets 403 and any other organization 404.
- AS-KEY-21 [FR-KEY-004] Given a platform owner holding `key.read_tenant`, when they list another organization's keys (`GET /admin/v1/platform/organizations/{id}/keys`, optional `purpose` and `state`), then they see each key's `kid`, purpose, algorithm, state and the activation, retirement, creation and revocation times, and never a revocation reason, vault reference or key material; the platform's trail and the organization's trail each record the call; a platform caller without the permission or who is not a platform owner is refused (403) and the refusal is recorded; anyone not acting on the platform gets 404 and nothing is chained (a counter moves); the organization-scoped route still answers 404 for another organization. (Owner decision 2026-12-06.)
- AS-KEY-22 [FR-KEY-001] *(owner decision 2026-12-25)* Given an organization, then it has one Active `ES256` and one Active `RS256` signing key (one created when missing, also for existing organizations); rotating or revoking the key of one algorithm leaves the other as it was, and a revoked Active key is replaced by one of its own algorithm.
- AS-KEY-11 [FR-KEY-004] Given a key revoked with `signOutEveryone` true, when the revocation commits, then every person of that organization is signed out and their token families are revoked (FR-SES-013) before the key changes; without the flag, sessions and refresh tokens are left alone. If the sign-out fails, the key is not revoked and the caller may retry.
- AS-KEY-12 [FR-KEY-004] Given a caller acting on the platform who holds platform-owner now, when they revoke a signing key of another organization with step-up and a reason, then it is revoked as for the organization itself (a fresh key takes over, security event and notification), the record goes into the platform trail and the organization's, and anyone else naming that organization is told it does not exist. Keys of the Platform Organization keep the second approver rule and are refused on this route.
- AS-KEY-13 [FR-KEY-004] Given an organization's encryption (data) key that is exposed, when an administrator revokes it with step-up and a reason, then it is Revoked at once, a fresh one takes over in the same transaction, and what the old key sealed (authorization codes, refresh tokens) can no longer be opened: the people concerned sign in again. A security event is emitted.
- AS-KEY-07 [FR-KEY-005] Given signing operations, when viewing key usage, then sign counts, last-used and failures are reported per kid.
- AS-KEY-08 [FR-KEY-006] Given an application restart, when the data-protection key ring loads, then it is read from PostgreSQL decrypted via OpenBao Transit and cookies issued before restart remain valid.
- AS-KEY-09 [FR-KEY-007] Given a documented restore drill, when OpenBao snapshot and PostgreSQL backup are restored on a clean host, then signing resumes with the same kids and issued tokens validate.
- AS-KEY-10 [FR-KEY-002] Given OpenBao unavailable or sealed, when issuing tokens, then issuance returns 503 immediately with no weaker fallback, and validation of existing tokens and JWKS keep working.

## 5. Non-functional requirements
Applicable (see `docs/requirements/nfr-catalogue.md`): NFR-SEC-001, NFR-SEC-003, NFR-SEC-004, NFR-OBS-001, NFR-MAINT-001, NFR-AVAIL-002, NFR-DR-003.

## 6. Security and abuse cases
| Abuse case | Description | Primary controls |
|---|---|---|
| AB-13 | Signing key compromise | Emergency revocation runbook, JWKS removal, session and token invalidation, key-use audit |
| AB-22 | Backup theft | Encrypted backups, OpenBao unseal keys separate from data backups |

## 7. Edge cases and design notes
- rotate while 1 000 requests/s — zero failed validations; tokens signed by `Retiring` key still validate; after revoke, tokens by that key are rejected within JWKS TTL and by introspection immediately; OpenBao unavailable → cached signing keys used up to TTL, then issuance returns 503 (no weak fallback).

## 8. Out of scope
- Capabilities assigned to other modules, and R2/R3 items listed in `docs/requirements/release-roadmap.md`.

## 9. Open questions
- None open. Spike S2 passed (2026-11-21): signing uses OpenBao Transit behind an `IKeySigner` abstraction (ADR-006); NFR-AVAIL-002 reworded: OpenBao down stops issuance immediately. Results in `research.md`.
- Platform-level key revocation approval mechanics: decided in FR-KEY-004 *(decided by owner delegation 2026-11-20)*.
## 10. BRS coverage
| FR | BRS reference |
|---|---|
| FR-KEY-001 | §5.14, RLM-015/016; SEC-014 |
| FR-KEY-002 | §5.14; BR-018 |
| FR-KEY-003 | §10.5, PLT-010 |
| FR-KEY-004 | §10.5, AB-13 |
| FR-KEY-005 | §5.14, §12 |
| FR-KEY-006 | §5.14 |
| FR-KEY-007 | AC-023 |
