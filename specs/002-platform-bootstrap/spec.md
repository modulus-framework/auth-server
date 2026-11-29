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

- **FR-PLT-001** *(amended by owner decisions of 2026-11-25)* On first start with an empty database the system shall enter *setup mode* and issue a setup token: cryptographically random, single-use, valid 30 minutes, usable only to enrol the first owner, stored only as a hash. It accepts exactly one platform-owner creation request; afterwards setup mode is permanently disabled. That request, in one transaction, creates the first human owner with **both** `platform-owner` and `organization-owner` of the Platform Organization. This one-time grant needs no `role.assign`, is audited, is idempotent, and is refused if another user already holds `organization-owner`. The setup token is never logged. It is delivered in a file of mode `0600` in a directory of mode `0700`, never overwriting an existing file; an operator command prints it once and removes the file, and the operator passes it to the first owner over an approved out-of-band channel. The file is kept out of backups. There is no bootstrap client and no bootstrap secret: setup creates no machine credential. Setup is refused, with nothing created and the token kept, while the installation has no valid redirect address for the admin sign-in client. ⇢ PLT-001/004, F-04
- **FR-PLT-002** *(amended by owner decision of 2026-11-25)* The Platform Organization shall be created automatically. Setup completion provisions its admin sign-in client (FR-APP-008): client id `synvro-admin-console`, first-party, authorization code with PKCE, with the redirect addresses set in the installation's configuration (exact; https, or http on loopback only). Until the Identity Console and its BFF exist, this client is public. ⇢ §4.1
- **FR-PLT-003** Platform administrators: invite, role-assign (owner/admin/security/auditor), disable. Platform owner count ≥ 1 at all times. MFA required: an active platform administrator without an authenticator must enrol one to sign in, and sensitive operations need step-up. A machine client never gets a platform role, never acts as a person and never satisfies step-up. *(owner decision 2026-11-29)* Inviting mails a link to the address given; the administrator is `Invited`, with no platform role, until that link is accepted, which activates the account and the role in one audited transaction. No other invitation activates or replaces it. The invitation can be sent again, only to the same address, with what inviting needs; disabling ends it. The address is kept only while `Invited` and is put in no event or audit record. ⇢ PLT-004, SEC-016
- **FR-PLT-004** Global settings, security policy ceilings, maintenance mode (read-only API + banner; auth continues unless `hard` mode), feature flags. ⇢ PLT-005/006/012/014
- **FR-PLT-005** System health and component status view. ⇢ PLT-013
- **FR-PLT-006** Platform dashboard statistics. ⇢ PLT-002
- **FR-PLT-007** Break-glass: a platform administrator may request time-boxed access to **one organization's user data** with a mandatory reason and ticket reference. It needs approval by **two distinct approvers, neither the requester, at least one a platform owner**; requester and approvers must have recent step-up authentication (and a phishing-resistant method once spec 106 ships). The grant lasts at most 4 h *(proposed)* and can be extended only by a new request. Organization owners are notified at grant and can revoke it at once; affected users are notified; every record read is audited. Password hashes, MFA secrets, recovery codes, tokens and key material are never accessible, even under a grant. An installation with fewer than two eligible approvers cannot grant break-glass (it uses the documented offline recovery procedure). ⇢ F-09, A-10

## 4. Acceptance scenarios (Given / When / Then)
Every FR is referenced by at least one scenario (enforced by `scripts/check-spec-completeness.ps1`). Each becomes an automated test, tagged with its FR id, before implementation (Constitution VI).

- AS-PLT-01 [FR-PLT-001] Given an empty database, when the host starts, then setup mode is active and a one-time token is emitted but only its hash is stored.
- AS-PLT-02 [FR-PLT-001] Given setup already completed, when POST /setup/owner is called again, then 409 and setup mode stays permanently disabled.
- AS-PLT-03 [FR-PLT-001] Given a setup token older than 30 minutes, when used, then 401 and a new token requires a restart.
- AS-PLT-04 [FR-PLT-002] Given setup completion, when the platform organization is inspected, then it exists, becomes Active, has exactly the admin sign-in client with the configured redirect addresses and no credential, and no role assignment for any client; a repeated setup event changes nothing.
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

- AS-PLT-15 [FR-PLT-001] Given a successful first-run setup, when role assignments are inspected, then the first human owner holds `platform-owner` and `organization-owner` of the Platform Organization, granted in the setup transaction with an audit record; given a failure of either grant, then nothing of the setup remains and the token is not consumed.
- AS-PLT-16 [FR-PLT-003] Given a machine client holding `organization-owner`, when it attempts a step-up operation such as assigning a role, then it is refused; given the owner signed in with MFA at most 300 s ago, then it is allowed, and after 300 s it is refused.
- AS-PLT-17 [FR-PLT-001] Given setup mode and setup completion, when all logs and events are searched, then the setup token does not appear; it is in a `0600` file in a `0700` directory, an existing file is not overwritten, and the retrieval command returns it once and removes the file.
- AS-PLT-18 [FR-PLT-001] Given an installation without a valid admin sign-in redirect address, when setup is attempted, then 503 `setup.admin_sign_in_unconfigured`, nothing is created and the token still works; given setup completed, when the used token is presented again, then it is refused.
- AS-PLT-19 [FR-PLT-003] Given one platform owner who can sign in (other platform owners may exist whose user is not `Active`), when that owner's user is suspended, deactivated or archived, or the owner is demoted or disabled as an administrator, then 409 `owner.last_owner` and nothing changes.
- AS-PLT-20 [FR-PLT-001] Given a setup token file that was not retrieved, or no directory in which a token file can be restricted to the service account, when the host starts with setup open, then the file is left as it is, the stored token is not replaced, no token is issued, and the log says what to do without showing a token.
- AS-PLT-21 [FR-PLT-002] Given an installation with the Identity Console enabled, when setup completes, then `synvro-admin-console` is a **confidential** client that may use the authorization code flow only; its secret is written to the vault at `platform/console-client` before the client is committed (a vault failure creates nothing), is returned and logged nowhere, and a repeat does not replace it. The Console signs in only with that secret: without it, sign-in fails (architect decision, 2026-11-25).
- AS-PLT-22 [FR-PLT-003] Given a new invitation, when its mail is sent, then it goes to the address given and the administrator has no platform role; when the link is accepted, then the account and the administrator become `Active` together with one audit record, the stored address is erased, and the link does not work again.
- AS-PLT-23 [FR-PLT-003] Given an administrator who has not accepted, when the ordinary user invitation is sent or revoked, then sending is refused with 409 `invitation.platform_admin` and revoking leaves the link; and given the administrator was disabled, when the link is used, then nothing changes.
- AS-PLT-24 [FR-PLT-003] Given an invited administrator, when the invitation is sent again, then it needs step-up and `platform.admin.manage`, goes to the same address only, and earlier links stop working at once; given any other state, or no recorded address, then it is refused.

## 5. Non-functional requirements
Applicable (see `docs/requirements/nfr-catalogue.md`): NFR-SEC-001, NFR-SEC-003, NFR-SEC-004, NFR-OBS-001, NFR-MAINT-001.

## 6. Security and abuse cases
| Abuse case | Description | Primary controls |
|---|---|---|
| AB-14 | Privilege escalation in admin plane (role self-grant, organization-admin to platform) | Fixed catalogue, grant-ceiling rule (cannot grant more than you hold), built-in roles immutable, step-up |
| AB-21 | Break-glass abuse | Two distinct non-requester approvers (one a platform owner), mandatory reason and ticket, step-up, 4 h limit, organization-owner notification and revoke, credentials never exposed, every read audited, user notification |
| AB-22 | Backup theft | Encrypted backups, OpenBao unseal keys separate from data backups |

## 7. Edge cases and design notes
- second setup attempt rejected; token expires 30 min; removing last owner rejected; organization admin cannot call platform endpoints (BR-019).

## 8. Out of scope
- Capabilities assigned to other modules, and R2/R3 items listed in `docs/requirements/release-roadmap.md`.

## 9. Open questions
- Break-glass policy confirmed by the owner on 2026-11-20 (D4).
- Administration deadlock (gap G-11): resolved by the owner on 2026-11-25, see FR-PLT-001.
- Bootstrap client and bootstrap secret: removed by the owner on 2026-11-25 (gaps G-13, G-15), which also settles when replacement is enforced. See FR-PLT-001/002 and FR-APP-008.
- The Identity Console *(architect decision, 2026-11-25, delegated by the owner)*: when it exists, its confidential BFF client **replaces** the public `synvro-admin-console` client; its secret is kept in OpenBao and read by the console BFF role only. Until then the public client with PKCE stays and cannot be deactivated.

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
