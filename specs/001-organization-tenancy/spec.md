# Feature Specification: Organization and tenancy

**Spec ID**: `001-organization-tenancy`  
**Release**: R1  
**Status**: Accepted, implementation-ready (spike S3 passed 2026-11-21; ADR-002 Accepted)  
**BRS sources**: §4, §5.2, BR-001..006, BR-020, BR-021, AC-001..003  
**Depends on**: none (provisioning completes via 001's own `organization.provisioning_step_completed` event; no reference to 006 or 013)  
**Last updated**: 2026-11-20

> Behaviour and constraints only; implementation lives in `plan.md`. Terms follow `docs/requirements/glossary.md`; state names follow `docs/architecture/state-machines.md`.

## 1. Purpose and boundary
Organization identity, hostname-based resolution, lifecycle state machine, per-organization settings, isolation context and the cross-cutting organization guard used by every other module.

- **Owns:** organizations
- **Does not own:** anything assigned to another module in `docs/architecture/modules-and-boundaries.md`.

## 2. User stories
### US1 — Platform admin creates an organization (P0)
As a platform administrator, I want to create an organization with its own hostname and default policies so that a customer gets an isolated identity environment.
**Independent test:** demonstrable on its own via `quickstart.md` step 1.

### US2 — Unknown or disabled organization is refused (P0)
As the platform owner, I want requests for unknown or non-active organizations rejected before any authentication so that no data can leak across organizations.
**Independent test:** demonstrable on its own via `quickstart.md` step 2.

### US3 — Export and import organization configuration (P1)
As a platform administrator, I want to export an organization configuration and import it elsewhere so that environments are reproducible.
**Independent test:** demonstrable on its own via `quickstart.md` step 3.

## 3. Functional requirements
Format: `FR-id` — requirement `⇢ BRS reference`.

- **FR-RLM-001** Create organization with `name`, `slug` (`^[a-z][a-z0-9-]{2,30}[a-z0-9]$`), hostname, template of default policies; slug and hostname must be unique and not reserved or tombstoned. *(Owner decision 2026-11-25)* Creating a normal organization requires `ownerEmail` (not the Platform Organization, whose owner comes from first-run setup). It creates an invitation to that address in the new organization. The person becomes its `organization-owner` only by accepting the invitation, which proves control of that verified address; nothing is granted before. While no owner has accepted, a platform administrator allowed to create organizations may resend the invitation or replace the address; each is audited and ends earlier links. This gives platform administrators no access to the organization's users, roles or data. The address is never put in an event or a log. ⇢ RLM-001/006/021/022, BR-002/003/021 *(also ⇢ RLM-002)*
- **FR-RLM-002** Provisioning shall be an idempotent saga (create rows → keys → defaults → roles → verify → Active) with compensation. ⇢ §10.1
- **FR-RLM-003** Lifecycle transitions per F3, each requiring a reason and step-up, each audited, each triggering session/token invalidation where specified. ⇢ RLM-003/004/005, BR-020 *(also ⇢ PLT-003, RLM-022)*
- **FR-RLM-004** Organization resolution per F2, with negative-lookup caching, unknown host `421`, non-Active refusal. ⇢ §4.3, BR-004/005, AC-003 *(also ⇢ BR-001, BR-006, SEC-011)*
- **FR-RLM-005** Per-organization settings (password, MFA, session, registration, recovery, allowed origins, issuer, email) with schema version, validation against platform ceilings, optimistic concurrency, change audit with before/after diff (secrets redacted). ⇢ RLM-007/010/011/012/013/017/018 *(also ⇢ RLM-002)*
- **FR-RLM-006** Export/import of organization configuration as a versioned JSON/YAML document (no secrets, no users by default), with dry-run diff. ⇢ RLM-020, PLT-015/016
- **FR-RLM-007** Organization statistics read model. ⇢ RLM-019
- **FR-RLM-008** Reserved slug list (platform, admin, api, auth, www, static, health, scim, saml, …) is configurable by platform owner only. ⇢ RLM-021
- **FR-RLM-009** *(owner decision 2026-11-29)* Owner recovery. A platform administrator may request owner recovery for one organization that has had an owner accept (before that, the resend and replace operations of FR-RLM-001 apply), naming the new owner's address, a reason and a ticket reference. The request stays pending until two distinct platform administrators other than the requester, at least one a platform owner, approve it. Request and each approval need recent step-up; each approval is for exactly the address and organization shown, which cannot be edited. After the second approval and a waiting period of 72 hours, which cannot be shortened, one invitation is sent to that address in that organization; its acceptance grants `organization-owner` there and nowhere else. Nothing is granted before acceptance. Every owner of the organization at the time of the request is told by email at request time and when the invitation is sent. A current owner can cancel the recovery until it is accepted, from a signed-in session with step-up, never by a mail link alone. Acceptance changes nothing about earlier owners. A request not approved within 7 days expires. At most one recovery per organization is open at a time. Each step, including refusal, cancellation and expiry, is audited in the same transaction, in the platform's and the organization's trails. Addresses are put in no event or log. Platform administrators get no access to the organization's users, roles or data, and no response tells them whether an address already belongs to a user there. Only an `Active` organization qualifies, never the Platform Organization, and a state change ends an open recovery. It needs a requester and two other eligible approvers; with fewer, the product offers no recovery. The permissions are `organization.owner_recovery.request` and `organization.owner_recovery.approve` (platform-owner, platform-admin) and, for cancelling, `organization.owner_recovery.cancel` (organization-owner). ⇢ RLM-003, BR-019

## 4. Acceptance scenarios (Given / When / Then)
Every FR is referenced by at least one scenario (enforced by `scripts/check-spec-completeness.ps1`). Each becomes an automated test, tagged with its FR id, before implementation (Constitution VI).

- AS-RLM-01 [FR-RLM-001] Given a slug in the reserved list, when a platform admin creates the organization, then 422 with code organization.slug_reserved and nothing persisted.
- AS-RLM-02 [FR-RLM-001] Given a hostname already bound to another organization (or a tombstoned slug), when creating, then 409 with a stable error code.
- AS-RLM-03 [FR-RLM-002] Given key creation fails mid-provisioning, when the saga retries or compensates, then the organization never becomes Active with missing keys and no orphan rows remain after rollback.
- AS-RLM-04 [FR-RLM-002] Given the same create request replayed with the same Idempotency-Key, when processed, then one organization exists.
- AS-RLM-05 [FR-RLM-003] Given an Active organization, when suspended with a reason after step-up, then auth, token, introspection and userinfo are refused within 5 s and an audit event is written; when re-activated, then service resumes.
- AS-RLM-06 [FR-RLM-003] Given an organization admin of organization A, when attempting to delete organization A or any organization, then 403 (platform-only transition, BR-019).
- AS-RLM-07 [FR-RLM-003] Given an organization in PendingDeletion, when the grace period elapses, then data and keys are destroyed, a tombstone remains and the slug stays reserved for the configured period.
- AS-RLM-08 [FR-RLM-004] Given an unknown Host header, when any request arrives, then 421 and no organization fallback occurs.
- AS-RLM-09 [FR-RLM-004] Given X-Forwarded-Host from an untrusted peer, when processed, then the header is ignored and the real Host is used.
- AS-RLM-10 [FR-RLM-005] Given an MFA policy weaker than the platform ceiling, when saved, then 422; given a concurrent edit with stale row_version, then 409; the audit diff redacts secrets.
- AS-RLM-11 [FR-RLM-006] Given an exported configuration, when imported in dry-run into a new organization, then a diff is returned without changes; exported files contain no secrets or users.
- AS-RLM-12 [FR-RLM-007] Given activity in organization A, when an organization-A admin views statistics, then only organization-A counts are returned.
- AS-RLM-13 [FR-RLM-008] Given a non-owner platform admin, when editing the reserved slug list, then 403.
- AS-RLM-14 [FR-RLM-004] Given a token or id from organization B used in a path for organization A, when the request is made, then 404 and the Isolation suite records zero leaks.

- AS-RLM-15 [FR-RLM-001] Given a create request without `ownerEmail`, then 422; given one with it, when the organization is Active, then an invitation is sent to that address and no role is held; when it is accepted, then exactly that user holds `organization-owner` of that organization and of no other.
- AS-RLM-16 [FR-RLM-001] Given an unaccepted owner invitation, when it is resent or the address replaced, then earlier links stop working and the change is audited; given an accepted one, then both are refused; at no point can a platform administrator read or change the organization's users, roles or data. Replacing the address requires step-up; resending does not (owner decision 2026-11-25).
- AS-RLM-17 [FR-RLM-003] Given the Platform Organization, when anyone suspends, archives or deletes it, then 409 `organization.platform_protected` and nothing changes: nobody could sign in to undo it, so the whole installation would be locked out (architect decision, 2026-11-25, found while testing the Console).
- AS-RLM-18 [FR-RLM-005] Given a setting that nothing enforces (`allowedOrigins`, a recovery rule, email settings, `issuer`, `registration.enabled`, or any unknown name), when it is saved or imported with a value other than its default, then 422 `settings.invalid` names it (`settings.not_supported` or `settings.unknown_setting`) and nothing is stored.
- AS-RLM-19 [FR-RLM-009] Given a pending request, when the requester approves it, one person approves twice, or neither approver is a platform owner, then no invitation is sent. With two distinct other approvers, one a platform owner, it is approved.
- AS-RLM-20 [FR-RLM-009] Given a requester or approver without recent step-up, or a machine client, when they request or approve, then the action is refused and nothing changes.
- AS-RLM-21 [FR-RLM-009] Given an organization where no owner has ever accepted, when a recovery is requested, then it is refused and points to resend or replace; and given the Platform Organization, then it is refused too.
- AS-RLM-22 [FR-RLM-009] Given an open recovery, when a second one is requested, then it is refused.
- AS-RLM-23 [FR-RLM-009] Given an organization with owners, when a recovery is requested, then every current owner is mailed at once; and when 72 hours have not passed since the second approval, then no invitation exists.
- AS-RLM-24 [FR-RLM-009] Given an open recovery, when a current owner cancels it before acceptance, then it ends, any sent link stops working and nothing was granted.
- AS-RLM-25 [FR-RLM-009] Given a pending request, when 7 days pass without approval, then it expires and cannot be approved.
- AS-RLM-26 [FR-RLM-009] Given a sent recovery invitation, when it is accepted, then that user holds `organization-owner` of that organization only, and earlier owners are changed in no way.
- AS-RLM-27 [FR-RLM-009] Given an open or new recovery, when any step is taken, then exactly one audit record per trail is written with it, a failed write leaves nothing changed, and no event or log holds an address.
- AS-RLM-28 [FR-RLM-009] Given any platform administrator, when they try before or after recovery to read or change the organization's users, roles or data, then it is refused; and responses are the same whether or not the address belongs to a user there.
- AS-RLM-29 [FR-RLM-009] Given the new owner's address has an `Active` account, when the mailed link is opened, then the link alone grants nothing: only that account, signed in after the link was sent, can confirm, and the login returns to no address but that page; a cancelled or expired recovery refuses it.
- AS-RLM-30 [FR-RLM-009] Given the address has an account that is neither `Active` nor `Pending`, when the invitation is due, then that account is unchanged, gets no role and no link, its holder is mailed why, and the recovery reads as any other invited one.

## 5. Non-functional requirements
Applicable (see `docs/requirements/nfr-catalogue.md`): NFR-SEC-001, NFR-SEC-003, NFR-SEC-004, NFR-OBS-001, NFR-MAINT-001, NFR-PERF-005, NFR-AVAIL-002.

## 6. Security and abuse cases
| Abuse case | Description | Primary controls |
|---|---|---|
| AB-01 | Host header spoofing to reach another organization | Trusted-proxy rule, strict host match, 421 on unknown, no fallback |
| AB-02 | Cross-organization token replay (token from organization A accepted by B) | `iss` per organization, audience validation, `kid` organization-bound JWKS, resource-server lib checks `iss` allow-list |
| AB-03 | IDOR across organizations through admin API IDs | Organization in path, L2/L4 isolation, 404 not 403 for foreign ids |
| AB-19 | Tenant resource exhaustion (noisy neighbor) | Per-organization rate and quota limits, bounded queries, job fairness |

## 7. Edge cases and design notes
- reserved slug rejected; duplicate hostname rejected; suspend blocks login and token endpoint within cache TTL ≤ 5 s (push invalidation via Valkey pub/sub); cross-organization admin attempt returns 404; delete → slug reserved for configured period.

## 8. Out of scope
- Capabilities assigned to other modules, and R2/R3 items listed in `docs/requirements/release-roadmap.md`.

## 9. Open questions
- **Decided 2026-11-29 (owner), settings nothing enforces** (gap G-26): they are **refused with 422** until the change that enforces them. Accepted: `password.minLength` and `historyCount`, `mfa.required`, `session.absoluteLifetimeMinutes`, `registration.selfRegistration` and `invitationLifetimeDays`. Of the rest, only what chooses nothing passes: `allowedOrigins` empty, `recovery` absent, empty or `{"enabled": true}`, `email` absent or empty, `registration.enabled` absent or `false`. `issuer`, an unknown name in a section and an unknown part of the document are refused too. The same applies to configuration import. Values stored earlier stay and are returned on reading; the next save must reset them. FR-RLM-005 is therefore only partly met: its `allowedOrigins`, `recovery`, `email` and `issuer` cannot be set.
- None open. Spike S3 passed (2026-11-21): the RLS design (`set_config(..., true)` per transaction, `NULLIF` policy, non-owner role) is confirmed; the constraints it added are in ADR-002 and `research.md`.
- Slug reservation 365 days and PendingDeletion grace 30 days: **confirmed** *(decided by owner delegation 2026-11-20)*.
- Recovering an organization whose only owner lost access *(architect decision, 2026-11-25, delegated by the owner; direction only, not specified in detail or built)*: it follows the break-glass pattern of owner decision D4. Two distinct platform approvers who are not the requester, one of them a platform owner, with step-up, issue a new owner invitation. It is audited, the previous owner address is told, and platform administrators get no access to the tenant. It needs its own requirements and scenarios before it is built. **Specified 2026-11-29** as FR-RLM-009 (the owner accepted the recommended answers to Q1 to Q8 of `proposal-owner-recovery.md`).
- **Decided 2026-11-29 (owner), owner recovery Q9**, what happens when the new owner's address already has a user: if nobody has it, or a `Pending` user does, they choose a password through the link. An `Active` account signs in through the mailed link (a sign-in made after the link was sent, with whatever the sign-in asks for) and confirms, and then gets the role; no password is set. Any other account is left as it is, gets no role, and its holder is mailed why. So are addresses that cannot be told apart (several accounts that are not `Pending` and no verified holder) or that are only a username. A verified address decides whose it is. Platform administrators see the same in every case.
## 10. BRS coverage
| FR | BRS reference |
|---|---|
| FR-RLM-001 | RLM-001/006/021/022, BR-002/003/021; RLM-002 |
| FR-RLM-002 | §10.1 |
| FR-RLM-003 | RLM-003/004/005, BR-020; PLT-003, RLM-022 |
| FR-RLM-004 | §4.3, BR-004/005, AC-003; BR-001, BR-006, SEC-011 |
| FR-RLM-005 | RLM-007/010/011/012/013/017/018; RLM-002 |
| FR-RLM-006 | RLM-020, PLT-015/016 |
| FR-RLM-007 | RLM-019 |
| FR-RLM-008 | RLM-021 |
| FR-RLM-009 | RLM-003; BR-019 |
