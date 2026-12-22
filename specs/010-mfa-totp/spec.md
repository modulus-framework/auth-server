# Feature Specification: MFA / TOTP and recovery codes

**Spec ID**: `010-mfa-totp`  
**Release**: R1  
**Status**: Accepted, implementation-ready  
**BRS sources**: §5.6 (TOTP part), BR-015, AC-012  
**Depends on**: 004, 003  
**Last updated**: 2026-11-20

> Behaviour and constraints only; implementation lives in `plan.md`. Terms follow `docs/requirements/glossary.md`; state names follow `docs/architecture/state-machines.md`.

## 1. Purpose and boundary
TOTP enrolment and verification, recovery codes, MFA enforcement by organization/application/group, administrator reset, trusted-browser tokens and the IAuthenticator extension point for later factors.

- **Owns:** mfa (authenticators, recovery_codes, trusted browsers)
- **Does not own:** anything assigned to another module in `docs/architecture/modules-and-boundaries.md`.

## 2. User stories
### US1 — Enrol an authenticator app (P0)
As an end user, I want to scan a QR code and confirm a code so that my account is protected by MFA.
**Independent test:** demonstrable on its own via `quickstart.md` step 1.

### US2 — Use a recovery code (P0)
As an end user, I want recovery codes so that I can sign in if I lose my device.
**Independent test:** demonstrable on its own via `quickstart.md` step 2.

### US3 — Admin resets MFA (P1)
As an organization administrator, I want to reset a user's MFA after identity verification so that locked-out users can recover.
**Independent test:** demonstrable on its own via `quickstart.md` step 3.

## 3. Functional requirements
Format: `FR-id` — requirement `⇢ BRS reference`.

- **FR-MFA-001** TOTP enrollment (RFC 6238, SHA-1/6 digits/30 s default for app compatibility, window ±1), QR via `otpauth://` URI generated server-side, confirmation required before activation. Secret encrypted at rest. ⇢ §5.6
- **FR-MFA-002** Replay protection: a TOTP time-step is accepted once per user. Failed attempts rate-limited per account with the progressive lockout of module 004 (5th consecutive failure locks 15 minutes, doubling per further five, at most 24 hours, reset by a success, always ends by itself; one central policy, no per-organization setting yet); a code is only checked after a successful password authentication. ⇢ AB-11
- **FR-MFA-003** Recovery codes: 10 single-use codes shown once, regenerate invalidates old, each use audited and notified. ⇢ §5.6, AC-012
- **FR-MFA-004** Enforcement by organization, application and group. Admin reset (step-up, audited, user notified). Removal requires re-auth. **Follow-up (owner decision):** administrator-assisted recovery for a user who lost both the authenticator and the recovery codes, including ending an active lock, through the same step-up, audited and notified reset. ⇢ §5.6
- **FR-MFA-005** Trusted-device ("remember this browser") using **server-issued signed token bound to session policy and user**, max 30 d **(proposed)**, revocable, and not treated as proof of ownership of a device (per §5.11 note). ⇢ §5.6, 5.11
- **FR-MFA-006** Email OTP (R1.1) as secondary factor with rate limits. Other methods (SMS and voice OTP, passkeys, security keys, mobile push) plug in through the authenticator contract of FR-MFA-008. ⇢ §5.6
- **FR-MFA-007** MFA audit history. ⇢ §5.6
- **FR-MFA-008** Authenticator contract (stable at R1). Every authentication method, including TOTP and recovery codes, is an `IAuthenticator` registered with a capability descriptor: `method_id`, factor type, roles (`primary`, `secondary`, `recovery`), ceremonies (enroll, verify, remove, rename), assurance properties (`phishing_resistant`, `device_bound`, `user_verification`, `restricted`), the RFC 8176 `amr` values it emits, and its rate-limit and audit hooks. The 009 pipeline and policy choose and order methods by capabilities, never by method name, so adding a method needs no change in 009. ⇢ §5.5, §5.6, A-16

## 4. Acceptance scenarios (Given / When / Then)
Every FR is referenced by at least one scenario (enforced by `scripts/check-spec-completeness.ps1`). Each becomes an automated test, tagged with its FR id, before implementation (Constitution VI).

- AS-MFA-01 [FR-MFA-001] Given an enrolment in progress, when a valid code is not yet confirmed, then the factor is not active; after confirmation it is active; the stored secret is encrypted and never re-displayed.
- AS-MFA-02 [FR-MFA-002] Given a valid TOTP code already accepted in its time-step, when replayed, then rejected.
- AS-MFA-03 [FR-MFA-002] Given 5 consecutive wrong codes, when another attempt is made, then it is refused until the lock (15 minutes, doubling per further five failures, at most 24 hours) ends by itself and a security event is raised; a successful code resets the counter.
- AS-MFA-04 [FR-MFA-003] Given 10 generated recovery codes, when one is used, then it is consumed, audited and the user notified; reuse fails; regenerating invalidates all old codes.
- AS-MFA-05 [FR-MFA-004] Given MFA required by app group policy, when a user in that group logs in, then MFA is required; an admin reset requires step-up, is audited and notifies the user.
- AS-MFA-06 [FR-MFA-004] Given MFA removal, when requested without recent re-authentication, then refused.
- AS-MFA-07 [FR-MFA-005] Given 'remember this browser' accepted, when the same browser returns within 30 days, then MFA is skipped; after revoking the trusted browser or password change, MFA is required again; a copied token on another browser is rejected.
- AS-MFA-08 [FR-MFA-006] Given Email OTP enabled (R1.1), when used as a second factor, then codes are single-use, expire in 10 min and are rate-limited.
- AS-MFA-09 [FR-MFA-008] Given a test authenticator registered with a capability descriptor and no change to 009, when a user enrols and signs in with it, then it appears in enrollment and challenge steps, emits its declared `amr`, is rate-limited and audited, and TOTP and recovery codes are delivered through the same contract.
- AS-MFA-10 [FR-MFA-007] Given MFA events, when the audit history is read, then enrolment, removal, reset, failures and recovery use appear with actor and outcome.

## 5. Non-functional requirements
Applicable (see `docs/requirements/nfr-catalogue.md`): NFR-SEC-001, NFR-SEC-003, NFR-SEC-004, NFR-OBS-001, NFR-MAINT-001.

## 6. Security and abuse cases
| Abuse case | Description | Primary controls |
|---|---|---|
| AB-10 | Credential stuffing / brute force | Progressive lockout, IP and account counters, breached password check |
| AB-11 | MFA fatigue / OTP brute force / recovery code abuse | OTP rate limit, single-use, notifications on MFA events, recovery reuse blocked |

## 7. Edge cases and design notes
- See scenarios above; add edge cases found during clarification.

## 8. Out of scope
- Capabilities assigned to other modules, and R2/R3 items listed in `docs/requirements/release-roadmap.md`.

## 9. Open questions
- **Decided 2026-11-27 (owner):** the user is told by email when the second step's lock starts (spec 004, FR-USR-004, AS-USR-27 to 29).
- **Built 2026-12-22 (FR-MFA-007, AS-MFA-10):** the history (`GET .../users/{userId}/mfa-history`) shows `enrolled`, `removed`, `reset`, `challenge_failed` and `recovery_code_used`, from the audit records `user.mfa.enroll`, `user.mfa.remove`, `user.mfa.reset`, `user.mfa.verify` and `user.mfa.recovery_code.use` (target: the user).
- **[NEEDS CLARIFICATION]** (2026-12-22): should regenerating recovery codes (`/account/v1/mfa/recovery-codes:regenerate`) be audited and shown in the history? AS-MFA-10 lists enrolment, removal, reset, failures and recovery use, not regeneration, so nothing records it today. Recommendation: yes, `user.mfa.recovery_codes.regenerate` by the user, event `recovery_codes_regenerated`, because it replaces what lets a person past the second step.

## 10. BRS coverage
| FR | BRS reference |
|---|---|
| FR-MFA-001 | §5.6 |
| FR-MFA-002 | AB-11 |
| FR-MFA-003 | §5.6, AC-012 |
| FR-MFA-004 | §5.6 |
| FR-MFA-005 | §5.6, 5.11 |
| FR-MFA-006 | §5.6 |
| FR-MFA-007 | §5.6 |
| FR-MFA-008 | §5.5, §5.6; A-16 |

## Planned extension (R1.1), not yet specified
- **Magic link (email-link) sign-in.** Email-link sign-in as an authenticator behind the FR-MFA-008 contract: single-use, short-lived, bound to the requesting browser session, rate limited, never usable for step-up above its assurance class (BRS-v1.1 A-18).
