# Feature Specification: OIDC federation

**Spec ID**: `014-oidc-federation`  
**Release**: R1  
**Status**: Accepted, implementation-ready  
**BRS sources**: §5.12, BR-023, AC-017  
**Depends on**: 004, 009  
**Last updated**: 2026-11-20

> Behaviour and constraints only; implementation lives in `plan.md`. Terms follow `docs/requirements/glossary.md`; state names follow `docs/architecture/state-machines.md`.

## 1. Purpose and boundary
Synvro as relying party to external OIDC providers (Google, Microsoft Entra ID, generic OIDC, another Synvro): provider registration, login, claim mapping, safe account linking and unlinking.

- **Owns:** federation
- **Does not own:** anything assigned to another module in `docs/architecture/modules-and-boundaries.md`.

## 2. User stories
### US1 — Sign in with Google or Entra ID (P0)
As an end user, I want to use my existing account so that I do not manage another password.
**Independent test:** demonstrable on its own via `quickstart.md` step 1.

### US2 — Safe account linking (P0)
As a security administrator, I want linking only after verified ownership so that federation cannot be used for account takeover.
**Independent test:** demonstrable on its own via `quickstart.md` step 2.

## 3. Functional requirements
Format: `FR-id` — requirement `⇢ BRS reference`.

- **FR-FED-001** Register external OIDC IdP (discovery or manual), client auth `client_secret_basic|post` or `private_key_jwt`, scopes, PKCE, claim/attribute mappers, default role/group mapping. Templates for Google, Microsoft Entra ID, generic OIDC, another Synvro. ⇢ §5.12 *(also ⇢ RLM-014)*
- **FR-FED-002** Login via IdP (authorization code + PKCE, `state`/`nonce`, issuer and `aud` validation, signature via cached JWKS, `iss` param check). ⇢ §5.12, AB-07
- **FR-FED-003** First-login handling per organization policy: `link-existing-after-verified-email` (requires local verification or re-auth), `create`, `deny`. Never auto-link on an unverified claim. ⇢ BR-023, AB-08
- **FR-FED-004** Link/unlink external accounts (user and admin), refuse unlink of the last credential. ⇢ §5.12
- **FR-FED-005** Federation outbound HTTP through the SSRF-safe fetcher with timeouts and size caps. ⇢ AB-16
- **FR-FED-006** Identity-provider-initiated claims never override protected local attributes unless mapped explicitly. ⇢ §5.12

## 4. Acceptance scenarios (Given / When / Then)
Every FR is referenced by at least one scenario (enforced by `scripts/check-spec-completeness.ps1`). Each becomes an automated test, tagged with its FR id, before implementation (Constitution VI).

- AS-FED-01 [FR-FED-001] Given discovery metadata for a provider, when registering, then endpoints and JWKS are fetched via the SSRF-safe fetcher and the client secret is stored by reference only.
- AS-FED-02 [FR-FED-002] Given a callback with a replayed or mismatched state/nonce, an issuer not equal to the configured one, or a wrong aud, when processed, then rejected with a uniform error.
- AS-FED-03 [FR-FED-002] Given the provider rotated its signing key, when the next login occurs, then the JWKS is refreshed once and login succeeds.
- AS-FED-04 [FR-FED-003] Given a first login whose email claim is unverified, when policy is link-existing-after-verified-email, then no link occurs and the user must verify ownership or re-authenticate locally.
- AS-FED-05 [FR-FED-003] Given policy create and a new subject, when first login completes, then a user is created with mapped attributes and default roles.
- AS-FED-06 [FR-FED-004] Given a user whose only credential is an external account, when unlinking, then refused; with another credential, unlinking succeeds and is audited.
- AS-FED-07 [FR-FED-005] Given a provider endpoint resolving to a private or link-local address, when fetched, then blocked; responses over the size cap or timeout are aborted.
- AS-FED-08 [FR-FED-006] Given an external claim mapped to a protected local attribute without explicit mapping, when logging in, then the local value is unchanged.
- AS-FED-09 [FR-FED-002] Given the provider is down, when the user opens the login page, then a localised error is shown for that button only and local login still works.

## 5. Non-functional requirements
Applicable (see `docs/requirements/nfr-catalogue.md`): NFR-SEC-001, NFR-SEC-003, NFR-SEC-004, NFR-OBS-001, NFR-MAINT-001.

## 6. Security and abuse cases
| Abuse case | Description | Primary controls |
|---|---|---|
| AB-07 | Federation mix-up and CSRF on callback | `state` and `nonce` bound to browser session, per-IdP callback URL, issuer check |
| AB-08 | Account takeover via external account linking | Link only after verified ownership (BR-023), no auto-link on unverified email, re-auth to link |
| AB-16 | SSRF through federation discovery, webhooks, logo URLs | Egress allow-list/deny private ranges, DNS-rebinding-safe fetcher, size/time caps |

## 7. Edge cases and design notes
- replayed callback rejected; email-claim unverified → no link; IdP key rotation handled via JWKS refresh; IdP outage shows localized error and local login still works.

## 8. Out of scope
- Capabilities assigned to other modules, and R2/R3 items listed in `docs/requirements/release-roadmap.md`.

## 9. Open questions
- None open. The points the text above left open are decided below (2026-12-23). The owner delegated them ("implement all"); each can be reversed.

### Decisions
1. **ID tokens** are validated with `Microsoft.IdentityModel.JsonWebTokens` (already in the dependency inventory). `alg=none` and HMAC algorithms are refused.
2. **Client authentication:** `client_secret_basic`, or `client_secret_post` where the provider offers only that. `private_key_jwt` (FR-FED-001) is not built, and the accepted contract has no field to ask for it; FR-FED-001 stays partial until then. Manual configuration without discovery is not built either, for the same reason.
3. **No linking on an email match**, whether the provider says the address is verified or not. A link is made only after the person signs in here (password and second step). This reads FR-FED-003 strictly (re-authentication, not an emailed proof alone).
4. **Policy `create`:** a user is created only when the provider says the address is verified and no user of the organization holds it. A held address is treated as linking (decision 3). Never a second account for one address.
5. **Second step:** this organization's two-step rules apply after a federated sign-in as after a password; what the provider says about its own is not trusted.
6. **The Platform Organization has no identity providers.**
7. **Templates:** `google` (issuer `https://accounts.google.com`), `entra` (a tenant's own issuer; `common` and `organizations` are refused), `synvro`, `oidc`.
8. **Client secrets** are written to the secret store and only referenced in the database; removing a provider, or erasing the organization, removes them.
9. **Outbound:** HTTPS only, private and link-local addresses refused (FR-FED-005). A development setting may allow private addresses; production refuses to start with it.
10. **Step-up:** registering, changing and removing a provider each need a recent strong sign-in (the contract asked it of removal only).
11. **What cannot change:** the alias, type and issuer of a provider. A change of its token address needs the client secret again, so that a stored secret is never sent to a new address.

## 10. BRS coverage
| FR | BRS reference |
|---|---|
| FR-FED-001 | §5.12; RLM-014 |
| FR-FED-002 | §5.12, AB-07 |
| FR-FED-003 | BR-023, AB-08 |
| FR-FED-004 | §5.12 |
| FR-FED-005 | AB-16 |
| FR-FED-006 | §5.12 |
12. **A provider that is down** (AS-FED-09) is said so when its button is used, before the browser leaves, with the password form still on the page. The login page itself calls no provider: that would make every sign-in wait on every provider. The pages are not localised yet, as the other sign-in messages are not.
13. **A provider sign-in never replaces a password.** A password change that is waiting applies to the next sign-in with the password, not to one through a provider.
14. **A fresh sign-in asked by an application** (`prompt=login`, `max_age`) sends `prompt=login` to the provider. Synvro does not check that the provider obeyed. Step-up still needs a second step taken just now, at Synvro.
15. **Claim mappers** write custom attributes only, at most 20 per provider, `import` (when the account is made) or `sync-on-login`. Names of the account itself or of its access (`username`, `email`, `status`, `roles`, `groups` and the like) are refused as targets. A claim that is absent leaves the attribute; values over the attribute limits are not written and the person still signs in. Default role and group mapping is not built: a provider's claim must not grant access until there is a rule for who may configure that.
