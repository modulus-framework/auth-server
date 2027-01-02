# Feature Specification: Authentication flows and Auth Portal

**Spec ID**: `009-authentication-flows`  
**Release**: R1  
**Status**: Accepted, implementation-ready (spike S4 passed 2026-11-21; ADR-007 Accepted)  
**BRS sources**: §5.5, §8.2, BR-015, SEC-004/008/009  
**Depends on**: 004, 007, 010, 011, 013  
**Last updated**: 2026-11-20

> Behaviour and constraints only; implementation lives in `plan.md`. Terms follow `docs/requirements/glossary.md`; state names follow `docs/architecture/state-machines.md`.

## 1. Purpose and boundary
Interactive authentication: login, step pipeline (primary → MFA → step-up), SSO, logout (RP-initiated and back-channel), registration/recovery/consent pages, login notifications and re-authentication. Server-rendered auth pages under strict CSP (ADR-007).

- **Owns:** authn (login_attempts, login_challenges)
- **Does not own:** anything assigned to another module in `docs/architecture/modules-and-boundaries.md`.

## 2. User stories
### US1 — User signs in with password and MFA (P0)
As an end user, I want to log in once and be challenged for MFA when policy requires.
**Independent test:** demonstrable on its own via `quickstart.md` step 1.

### US2 — Single sign-on and logout (P0)
As an end user, I want SSO across applications and a logout that ends my sessions.
**Independent test:** demonstrable on its own via `quickstart.md` step 2.

### US3 — Step-up for sensitive actions (P1)
As an application, I want to request a stronger authentication so that sensitive actions need recent MFA.
**Independent test:** demonstrable on its own via `quickstart.md` step 3.

## 3. Functional requirements
Format: `FR-id` — requirement `⇢ BRS reference`.

- **FR-AUT-001** Login by username or email + password with organization policy; generic errors; progressive lockout (004). ⇢ §5.5 *(also ⇢ SEC-004)*
- **FR-AUT-002** Authentication pipeline as ordered, policy-driven steps (primary → MFA → step-up) producing `acr`/`amr`. Step requirements come from organization, unit, app and group policy (strictest wins). ⇢ BR-015, §5.5
- **FR-AUT-003** SSO via organization session cookie, `prompt`, `max_age`, `login_hint`, `acr_values` handling per OIDC Core. ⇢ §5.5
- **FR-AUT-004** Logout: RP-initiated, back-channel logout (OIDC Back-Channel Logout 1.0, R1), front-channel optional; global logout revokes organization session and linked refresh tokens. ⇢ §5.5, 5.11
- **FR-AUT-005** Registration, forgot/reset password, verify email, consent and error pages: server-rendered, localized, accessible, strict CSP, per-organization theme tokens (colors, logo) applied via CSS variables only. ⇢ §8.2, 5.19 *(also ⇢ SEC-009)*
- **FR-AUT-006** Login notifications for new device/location, and anomaly flag for later R2/R3 scoring. ⇢ §5.5
- **FR-AUT-007** Re-authentication and step-up endpoint for Console and Account portal sensitive actions. ⇢ §5.5
- **FR-AUT-008** External IdP buttons rendered from 014. Phone/SMS OTP are not in R1. ⇢ §5.5
- **FR-AUT-009** Device gate step: after primary credentials and MFA the pipeline calls `IDeviceGate` (011). `Allowed` continues and binds the session to the device; `EnrollmentRequired` ends the challenge in an enrollment-request page that creates no session; `Denied` returns the generic `device_not_authorized`. The page script that signs the server challenge with the device key is first-party, nonce-protected and never tenant-supplied. ⇢ A-15, AB-23

## 4. Acceptance scenarios (Given / When / Then)
Every FR is referenced by at least one scenario (enforced by `scripts/check-spec-completeness.ps1`). Each becomes an automated test, tagged with its FR id, before implementation (Constitution VI).

- AS-AUT-01 [FR-AUT-001] Given an unknown user and a known user with a wrong password, when logging in, then identical response body, status and timing within tolerance.
- AS-AUT-02 [FR-AUT-002] Given organization MFA off, app MFA on and unit MFA off, when logging in to the app, then MFA is required (strictest policy wins) and acr/amr reflect it.
- AS-AUT-03 [FR-AUT-002] Given a user lacking an enrolled factor when MFA is required, when logging in, then enrollment is forced before token issuance.
- AS-AUT-04 [FR-AUT-003] Given an existing SSO session, when authorize is called with prompt=none, then a code is issued silently; without a session then login_required; with max_age exceeded then re-authentication is requested.
- AS-AUT-05 [FR-AUT-004] Given a session shared by two apps, when one initiates RP logout, then the organization session and linked refresh tokens are revoked and back-channel logout tokens are delivered to the other app with retry.
- AS-AUT-06 [FR-AUT-005] Given any auth page, when responses are inspected, then CSP, HSTS, no inline script without nonce, and no tenant JavaScript are present; organization theme applies only via CSS variables.
- AS-AUT-07 [FR-AUT-005] Given an axe-core scan, when run against login, register, reset and consent pages, then there are no AA violations.
- *(As built 2027-01-02, choices reversible: "new device" is a browser the account has not completed a sign-in with in the last 90 days; "network" is the IPv4 /24 or IPv6 /48; either one is enough, as AS-AUT-08 says, which also covers AS-SES-06; the account's first sign-in is silent; only hashes are kept; no location.)*
- AS-AUT-08 [FR-AUT-006] Given login from a new device or network, when it succeeds, then a notification email is queued and an audit event flags new_device.
- AS-AUT-09 [FR-AUT-007] Given an action requiring max_age=300, when the last authentication is older, then the Console or Account Portal demands re-authentication before proceeding.
- AS-AUT-10 [FR-AUT-008] Given an external IdP enabled for the organization, when the login page renders, then its button appears; with none enabled, no button appears.
- AS-AUT-11 [FR-AUT-001] Given a session cookie, when inspected, then it is __Host- prefixed, Secure, HttpOnly, SameSite=Lax and is rotated at authentication (no session fixation).
- AS-AUT-12 [FR-AUT-009] Given device lock `enforce` and an `Approved` device, when the user completes credentials and MFA, then the page signs the challenge, the session is created bound to that device, and `acr`/`amr` are unchanged.
- AS-AUT-13 [FR-AUT-009] Given device lock `enforce` and an unenrolled browser, when credentials and MFA succeed, then no session or code exists and the enrollment-request page is shown; the response never reveals whether a wrong password or an unauthorized device caused an earlier failure.
- AS-AUT-14 [FR-AUT-003] Given an authorization request with `login_hint`, when the sign-in page is shown, then the username field holds the hint as plain text; a hint longer than 254 characters or with control characters is ignored; the person can change it and nothing is decided from it.
- AS-AUT-15 [FR-AUT-003] Given a session with one factor, when a request's `acr_values` prefers `urn:synvro:acr:mfa` (or `phr`), then the person goes back to the sign-in (with `prompt=none`, `login_required`); when it prefers `sf` or names nothing known, the session is enough.
- AS-AUT-16 [FR-AUT-002] Given a sign-in, when tokens are issued, then `acr` in the access and ID token is `urn:synvro:acr:mfa` if a second factor was passed and `urn:synvro:acr:sf` otherwise; `phr` is never claimed in R1.
- AS-AUT-17 [FR-AUT-003] Given a person without a second factor who is asked for one through `acr_values`, when they give their password, then they enrol one before a session exists.

## 5. Non-functional requirements
Applicable (see `docs/requirements/nfr-catalogue.md`): NFR-SEC-001, NFR-SEC-003, NFR-SEC-004, NFR-OBS-001, NFR-MAINT-001, NFR-PERF-001, NFR-A11Y-001, NFR-I18N-001.

## 6. Security and abuse cases
| Abuse case | Description | Primary controls |
|---|---|---|
| AB-09 | User enumeration (login, reset, registration) | Uniform responses and timing, rate limits |
| AB-10 | Credential stuffing / brute force | Progressive lockout, IP and account counters, breached password check |
| AB-12 | Stored XSS via tenant branding/templates/profile fields | Sandboxed templates, sanitizer, strict CSP, no tenant JS |
| AB-18 | Session fixation / CSRF on session endpoints | Session id rotation on auth, antiforgery, `SameSite`, origin checks |

## 7. Edge cases and design notes
- MFA required by app but not organization → challenge shown; uniform failure for unknown user; `prompt=none` without session returns `login_required`; back-channel logout delivered with retry.

## 8. Out of scope
- Capabilities assigned to other modules, and R2/R3 items listed in `docs/requirements/release-roadmap.md`.

## 9. Open questions
- **Decided 2026-11-27 (owner), shared limits on the sign-in pages (ADR-009):** one address, per organization, may submit **10 times a minute and 30 times in 10 minutes**, both. The counters are shared between instances in Valkey. While Valkey cannot be used, each instance counts by itself and allows **half** of each limit, **the pending places of a failure budget included** (2026-12-21: left whole, each instance admitted all of them by itself; owner accepted the recommendation; tests tagged AB-09 and AB-10); nothing becomes unlimited. This step covers the limits that existed (the sign-in pages, and Console sign-in at 60 in 10 minutes); the other limits of the security baseline are not built (gap G-33).
- **[NEEDS CLARIFICATION: ADR-009 and the runbooks speak of a "strict mode" in which an organization refuses logins while Valkey is unavailable; no spec says how it is switched on. Not built.]**
- Otherwise none open. Spike S4 passed (2026-11-21): server-rendered authentication pages with a nonce CSP, Fluid as the shared template engine behind a whitelist model, and the Console and Account Portal as SPAs behind a BFF (ADR-007 option b). Results and residual browser checks are in `research.md`.
## 10. BRS coverage
| FR | BRS reference |
|---|---|
| FR-AUT-001 | §5.5; SEC-004 |
| FR-AUT-002 | BR-015, §5.5 |
| FR-AUT-003 | §5.5 |
| FR-AUT-004 | §5.5, 5.11 |
| FR-AUT-005 | §8.2, 5.19; SEC-009 |
| FR-AUT-006 | §5.5 |
| FR-AUT-007 | §5.5 |
| FR-AUT-008 | §5.5 |
| FR-AUT-009 | A-15; AB-23 |

## Planned extension (R1.1), not yet specified
- **Captcha provider interface.** A captcha provider interface (challenge, verify) used by sign-up, password reset and lockout paths, configurable per organization; vendor adapters come later. Fails closed when the provider is unreachable and the policy requires it (BRS-v1.1 A-18).
