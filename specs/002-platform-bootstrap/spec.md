# Feature Specification: Platform bootstrap and administrators

**Spec ID**: `002-platform-bootstrap`  
**Release**: R1  
**Status**: Accepted, implementation-ready  
**BRS sources**: §5.1, §3, BR-019, F-04, F-09  
**Depends on**: 001, 004, 013  
**Last updated**: 2026-11-20

> Behaviour and constraints only; implementation lives in `plan.md`. Terms follow `docs/requirements/glossary.md`; state names follow `docs/architecture/state-machines.md`.

## 1. Purpose and boundary
First-run setup, the Platform Organization, platform administrators and their roles, global settings and ceilings, maintenance mode, feature flags, health view and break-glass.

- **Owns:** platform (settings, administrators, feature flags, break-glass)
- **Does not own:** anything assigned to another module in `docs/architecture/modules-and-boundaries.md`.

## 2. User stories
### US1 — First-run setup (P0)
As the installer, I want a one-time setup token to create the platform owner so that a fresh installation cannot be claimed by a stranger.
**Independent test:** demonstrable on its own via `quickstart.md` step 1.

### US2 — Manage platform administrators (P0)
As the platform owner, I want to invite and assign roles to platform administrators so that duties are separated.
**Independent test:** demonstrable on its own via `quickstart.md` step 2.

### US3 — Break-glass access (P1)
As a platform owner, I want a time-boxed, dual-approved, audited grant to an organization's user data so that support access is controlled.
**Independent test:** demonstrable on its own via `quickstart.md` step 3.

## 3. Functional requirements
Format: `FR-id` — requirement `⇢ BRS reference`.

- **FR-PLT-001** On first start with an empty database the system shall enter *setup mode*, emit a one-time setup token to the console/log (not stored in plaintext), and accept exactly one platform-owner creation request. Afterwards setup mode is permanently disabled. ⇢ PLT-001/004, F-04
- **FR-PLT-002** The Platform Organization shall be created automatically, with the Identity Console registered as its confidential OIDC client (BFF). ⇢ §4.1
- **FR-PLT-003** Platform administrators: invite, role-assign (owner/admin/security/auditor), disable. Platform owner count ≥ 1 at all times. MFA required. ⇢ PLT-004, SEC-016
- **FR-PLT-004** Global settings, security policy ceilings, maintenance mode (read-only API + banner; auth continues unless `hard` mode), feature flags. ⇢ PLT-005/006/012/014
- **FR-PLT-005** System health and component status view. ⇢ PLT-013
- **FR-PLT-006** Platform dashboard statistics. ⇢ PLT-002
- **FR-PLT-007** Break-glass: a platform administrator may request time-boxed access to **one organization's user data** with a mandatory reason and ticket reference. It needs approval by **two distinct approvers, neither the requester, at least one a platform owner**; requester and approvers must have recent step-up authentication (and a phishing-resistant method once spec 106 ships). The grant lasts at most 4 h *(proposed)* and can be extended only by a new request. Organization owners are notified at grant and can revoke it at once; affected users are notified; every record read is audited. Password hashes, MFA secrets, recovery codes, tokens and key material are never accessible, even under a grant. An installation with fewer than two eligible approvers cannot grant break-glass (it uses the documented offline recovery procedure). ⇢ F-09, A-10

## 4. Acceptance scenarios (Given / When / Then)
Every FR is referenced by at least one scenario (enforced by `scripts/check-spec-completeness.ps1`). Each becomes an automated test, tagged with its FR id, before implementation (Constitution VI).

- AS-PLT-01 [FR-PLT-001] Given an empty database, when the host starts, then setup mode is active and a one-time token is emitted but only its hash is stored.
- AS-PLT-02 [FR-PLT-001] Given setup already completed, when POST /setup/owner is called again, then 409 and setup mode stays permanently disabled.
- AS-PLT-03 [FR-PLT-001] Given an expired setup token (>15 min), when used, then 401 and a new token requires a restart.
- AS-PLT-04 [FR-PLT-002] Given setup completion, when the platform organization is inspected, then it exists, is Active, and the Console client is registered as a confidential client with a BFF redirect URI.
- AS-PLT-05 [FR-PLT-003] Given exactly one platform owner, when that owner is demoted or disabled, then 409 owner.last_owner.
- AS-PLT-06 [FR-PLT-003] Given a platform admin without MFA, when logging in, then MFA enrollment is forced before access.
- AS-PLT-07 [FR-PLT-004] Given an organization administrator token, when calling any /admin/v1/platform endpoint, then 403 (BR-019).
- AS-PLT-08 [FR-PLT-004] Given maintenance mode enabled, when a write API is called, then 503 with Retry-After while authentication continues unless hard mode is set.
- AS-PLT-09 [FR-PLT-005] Given OpenBao unreachable, when viewing system health, then the component is shown degraded with last-success time.
- AS-PLT-10 [FR-PLT-006] Given platform admin, when viewing the dashboard, then counts are returned without exposing organization end-user personal data.
- AS-PLT-11 [FR-PLT-007] Given a break-glass request approved by one approver only, when the requester tries to access organization data, then denied; with two distinct approvers it is allowed until expiry, the user is notified, and every access is audited.
- AS-PLT-12 [FR-PLT-007] Given a break-glass request, when the requester approves it, or the same person approves twice, or both approvers are not platform owners, then it stays ungranted; with two distinct non-requester approvers of whom one is a platform owner it is granted.
- AS-PLT-13 [FR-PLT-007] Given a grant, when 4 h pass, then access ends automatically and extension needs a new request; when the organization owner revokes it, then access ends immediately and the organization owner was notified at grant time.
- AS-PLT-14 [FR-PLT-007] Given an active grant, when organization data is read, then each read is audited with record ids, credentials, MFA secrets, recovery codes, tokens and key material are never returned, and on an installation with fewer than two eligible approvers a request is refused.

## 5. Non-functional requirements
Applicable (see `docs/requirements/nfr-catalogue.md`): NFR-SEC-001, NFR-SEC-003, NFR-SEC-004, NFR-OBS-001, NFR-MAINT-001.

## 6. Security and abuse cases
| Abuse case | Description | Primary controls |
|---|---|---|
| AB-14 | Privilege escalation in admin plane (role self-grant, organization-admin to platform) | Fixed catalogue, grant-ceiling rule (cannot grant more than you hold), built-in roles immutable, step-up |
| AB-21 | Break-glass abuse | Two distinct non-requester approvers (one a platform owner), mandatory reason and ticket, step-up, 4 h limit, organization-owner notification and revoke, credentials never exposed, every read audited, user notification |
| AB-22 | Backup theft | Encrypted backups, OpenBao unseal keys separate from data backups |

## 7. Edge cases and design notes
- second setup attempt rejected; token expires 15 min; removing last owner rejected; organization admin cannot call platform endpoints (BR-019).

## 8. Out of scope
- Capabilities assigned to other modules, and R2/R3 items listed in `docs/requirements/release-roadmap.md`.

## 9. Open questions
- Break-glass policy confirmed by the owner on 2026-11-20 (D4).
- [NEEDS CLARIFICATION: how does the first person get an organization role? Every permission to administer an organization's users, applications and roles, including `role.assign`, belongs to organization roles. First-run setup gives the owner only `platform-owner`; the only holder of `organization-owner` is the bootstrap `m2m` client, which can never satisfy step-up. So no role can be assigned, and no step-up action of an organization can be performed, through the API. Gap G-11.]

## 10. BRS coverage
| FR | BRS reference |
|---|---|
| FR-PLT-001 | PLT-001/004, F-04 |
| FR-PLT-002 | §4.1 |
| FR-PLT-003 | PLT-004, SEC-016 |
| FR-PLT-004 | PLT-005/006/012/014 |
| FR-PLT-005 | PLT-013 |
| FR-PLT-006 | PLT-002 |
| FR-PLT-007 | F-09 |
