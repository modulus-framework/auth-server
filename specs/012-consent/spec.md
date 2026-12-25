# Feature Specification: Consent

**Spec ID**: `012-consent`  
**Release**: R1  
**Status**: Accepted, implementation-ready  
**BRS sources**: §5.15, BR-022  
**Depends on**: 004, 008  
**Last updated**: 2026-12-03

> Behaviour and constraints only; implementation lives in `plan.md`. Terms follow `docs/requirements/glossary.md`; state names follow `docs/architecture/state-machines.md`.

## 1. Purpose and boundary
Capture, remember, expire and revoke user consent per application and scope; distinguish requested from granted permissions.

- **Owns:** consent
- **Does not own:** anything assigned to another module in `docs/architecture/modules-and-boundaries.md`.

## 2. User stories
### US1 — Approve what an app requests (P0)
As an end user, I want to see requested scopes and approve or deny them so that I control my data.
**Independent test:** demonstrable on its own via `quickstart.md` step 1.

### US2 — Revoke consent (P0)
As an end user, I want to revoke an application so that it loses access immediately.
**Independent test:** demonstrable on its own via `quickstart.md` step 2.

## 3. Functional requirements
Format: `FR-id` — requirement `⇢ BRS reference`.

- **FR-CNS-001** Consent screen listing requested scopes with localized descriptions. Records **granted** scopes, distinct from requested. ⇢ §5.15
- **FR-CNS-002** Modes per app: `implicit` (first-party), `required`, `explicit-every-time`; remembered with expiry. Incremental consent for newly requested scopes only. ⇢ §5.15
- **FR-CNS-003** User view/revoke consent in Account Portal and admin review/revoke. Revocation revokes dependent refresh tokens and authorizations (BR-022). ⇢ §5.15 *(also ⇢ BR-022)*
- **FR-CNS-004** Consent reports by app and by user. ⇢ §5.15

## 4. Acceptance scenarios (Given / When / Then)
Every FR is referenced by at least one scenario (enforced by `scripts/check-spec-completeness.ps1`). Each becomes an automated test, tagged with its FR id, before implementation (Constitution VI).

- AS-CNS-01 [FR-CNS-001] Given requested scopes openid, profile, orders.read, when the user approves only profile, then the granted set is stored and the token contains only granted scopes.
- AS-CNS-02 [FR-CNS-002] Given implicit consent for a first-party app, when authorising, then no screen is shown but consent is recorded; given explicit-every-time, then the screen shows on each authorisation.
- AS-CNS-03 [FR-CNS-002] Given remembered consent for scopes A and B, when the app later requests A, B and C, then only C is asked (incremental) and remembered consent expires per policy.
- AS-CNS-04 [FR-CNS-003] Given revoked consent, when the app refreshes or re-authorises, then refresh tokens and authorisations are revoked and the consent screen reappears (BR-022).
- AS-CNS-05 [FR-CNS-004] Given consent records, when an admin runs the consent report by app or by user, then results are organization-scoped and the export is audited.

## 5. Non-functional requirements
Applicable (see `docs/requirements/nfr-catalogue.md`): NFR-SEC-001, NFR-SEC-003, NFR-SEC-004, NFR-OBS-001, NFR-MAINT-001.

## 6. Security and abuse cases
| Abuse case | Description | Primary controls |
|---|---|---|
| AB-04 | Open redirect / redirect-URI confusion | Exact match, no wildcards, `iss` parameter in responses (RFC 9207), logout URI validation |

## 7. Edge cases and design notes
- See scenarios above; add edge cases found during clarification.

Clarified by the owner, 2026-12-03:
- A recorded consent lasts **365 days** (one platform default, no setting). After it the person is asked again.
- **System clients** (the Account Portal and the admin sign-in client) never show a screen and are never recorded. Every other application, first-party ones included, is recorded.
- Until the scope catalogue (FR-APP-005) exists, the screen describes the built-in scopes (`openid`, `profile`, `email`, `offline_access`) with fixed English text and shows any other scope by name. **Localization stays open.**
- `consentMode` is settable on an application (spec 008): `implicit` only for a first-party application; the default is `implicit` for first-party and `required` otherwise.

**Decided 2026-12-25 under the owner's delegation (reversible):**
- **Every refresh and code exchange asks whether the consent still stands** (live, and holding every scope of the grant), so an expired or revoked consent ends the grant even where no token was revoked. Keycloak also checks consent at refresh, as far as known; not re-checked. System clients are excepted.
- The administrator's list shows live consents only, with the person's id. Revoking needs `consent.revoke` and no step-up (the contract asks none); it may be repeated while nothing newer replaced the consent.
- The report is by application or by person, at most 1,000 lines, and taking it is audited (AS-CNS-05).
- `consent.granted` and `consent.revoked` are queued with the change. **`consent.expired` is not published:** expiry is checked when used, and no job marks it.

## 8. Out of scope
- Capabilities assigned to other modules, and R2/R3 items listed in `docs/requirements/release-roadmap.md`.

## 9. Open questions
- None at drafting time.

## 10. BRS coverage
| FR | BRS reference |
|---|---|
| FR-CNS-001 | §5.15 |
| FR-CNS-002 | §5.15 |
| FR-CNS-003 | §5.15; BR-022 |
| FR-CNS-004 | §5.15 |
