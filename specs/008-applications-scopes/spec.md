# Feature Specification: Applications and scopes/resources

**Spec ID**: `008-applications-scopes`  
**Release**: R1  
**Status**: Accepted, implementation-ready  
**BRS sources**: §5.8, §5.9, §10.2, BR-007/009/010/011  
**Depends on**: 001  
**Last updated**: 2026-11-20

> Behaviour and constraints only; implementation lives in `plan.md`. Terms follow `docs/requirements/glossary.md`; state names follow `docs/architecture/state-machines.md`.

## 1. Purpose and boundary
Application (client) registration and credentials, redirect/logout URIs and CORS, per-app policies, scopes, resources/audiences and their mapping to the protocol layer.

- **Owns:** apps
- **Does not own:** anything assigned to another module in `docs/architecture/modules-and-boundaries.md`.

## 2. User stories
### US1 — Register an application (P0)
As an application administrator, I want to register an app by type so that safe defaults apply and I get a client id (and secret once).
**Independent test:** demonstrable on its own via `quickstart.md` step 1.

### US2 — Rotate a client secret (P0)
As an application administrator, I want to rotate a secret with overlap so that deployments do not break.
**Independent test:** demonstrable on its own via `quickstart.md` step 2.

### US3 — Define scopes and resources (P0)
As an organization administrator, I want to define scopes and map them to audiences so that tokens target the right APIs.
**Independent test:** demonstrable on its own via `quickstart.md` step 3.

## 3. Functional requirements
Format: `FR-id` — requirement `⇢ BRS reference`.

- **FR-APP-001** Register/edit/delete/activate/deactivate apps by type (web, SPA, native, mobile, M2M, service, API/resource) with type-based defaults and locked-down options (SPA/native cannot have secrets, M2M cannot use user flows). ⇢ §5.8, §10.2 *(also ⇢ BR-007)*
- **FR-APP-002** Client credentials: secret (shown once; HMAC stored), `private_key_jwt` (registered JWKS or JWKS URI with SSRF-safe fetch), rotation with overlap, expiry, revocation. mTLS only if S1 confirms support. ⇢ §5.8, BR-010
- **FR-APP-003** Redirect URIs, post-logout URIs, allowed CORS origins: validated (https only except loopback/native schemes), no wildcards, per-organization. CORS is evaluated per application from `Origin`. ⇢ SEC-005, RLM-017 *(also ⇢ BR-009)*
- **FR-APP-004** Per-application policies: MFA required, allowed auth methods, token lifetimes (≤ organization ceilings), consent mode, session limits, group/role access requirement ("assignment required"). ⇢ §5.8, BR-015
- **FR-APP-005** Scopes: CRUD, display names/descriptions (localized), consent-required flag, claim mappings, scope-to-permission and resource/audience mapping. Built-in scopes protected. ⇢ §5.9
- **FR-APP-006** Application usage and authentication history views. ⇢ §5.8
- **FR-APP-007** Synchronization between `apps` and OpenIddict rows is transactional and verified by a reconciliation job. ⇢ §7.3
- **FR-APP-008** *(owner decision 2026-11-25)* Only a client that the platform provisions may receive the `admin` scope when a person signs in. No administrator operation may give the `admin` scope to an application that uses the authorization code or refresh token grant, or change such a platform client's addresses, grants or scopes. The authorization and token endpoints refuse the scope in a user sign-in for every other client, whatever is stored. A machine client (client credentials) may have the scope: it acts only as itself, with the roles assigned to it. The platform's admin sign-in client cannot be deactivated. ⇢ SEC-016, AB-14
- **FR-APP-008 (tenant administration)** *(architect decision, 2026-11-25, delegated by the owner; gap G-23)* "The platform's admin sign-in client" is one **per organization**, each provisioned by the platform and held in that organization only. The Platform Organization gets its own at first-run setup (FR-PLT-002). Every other organization gets one while it is provisioned, when the installation serves the Identity Console over https: confidential, authorization code only, with the one redirect address `/bff/callback` on the organization's registered hostname (scheme and port of the installation's Console address), its secret in the vault at `organizations/{id}/console-client`. A token is valid only in the organization that issued it, and what it may do is decided by the roles held there. **Signing in through an admin sign-in client always needs a second factor** (security baseline: MFA mandatory for all admin roles), whatever is stored, and no administrator can turn that off.
- **FR-APP-009** (accepted by the owner on 2026-12-03; gaps G-07, G-21): a platform owner, with step-up, can replace the secret of one organization's platform-managed `console` or `account-portal` client (permission `platform.client_secret.rotate`). The server generates it, writes it to the vault and then commits the new credential and audit record; no response, log or event holds it. The old secret keeps working for 24 hours by default, or stops at once with `overlapHours: 0`. A failed commit after the vault write is repaired by running the command again. An application's own administrator still cannot change these clients. A backend-for-frontend whose secret is refused reads it again and, if the vault holds a different one, repeats that sign-in once, so the person sees no error (accepted by the owner on 2026-12-05).
- **FR-APP-010** *(owner decision 2026-12-25, G-49)* Each application has `requirePkce` (default true) and `idTokenSigningAlg` (`ES256` default, or `RS256`), set at registration or by patch. Only a confidential web application of the organization may switch PKCE off; public clients and the platform's own clients always need it.

## 4. Acceptance scenarios (Given / When / Then)
Every FR is referenced by at least one scenario (enforced by `scripts/check-spec-completeness.ps1`). Each becomes an automated test, tagged with its FR id, before implementation (Constitution VI).

- AS-APP-01 [FR-APP-001] Given application type SPA or native, when requesting a client secret, then refused; given M2M type, when enabling user flows, then refused.
- AS-APP-02 [FR-APP-002] Given a created confidential app, when the secret is read later through any API, then it is never returned; only a hash/HMAC is stored.
- AS-APP-03 [FR-APP-002] Given a rotation with a 24 h overlap, when authenticating with the old then the new secret, then both succeed until expiry and then only the new one.
- AS-APP-40 [FR-APP-002] Given a private or secret key, an RSA key under 2048 bits or a curve other than P-256, when it is registered, then it is refused and nothing is stored.
- AS-APP-41 [FR-APP-002] Given a registered public key, when the client presents an assertion signed with it at the token, introspection or revocation endpoint, then the client is authenticated; a second use of the same assertion, an assertion without `jti`, with more than 5 minutes to live, of another type, audience or signer, or beside a secret, is refused.
- AS-APP-42 [FR-APP-002] Given a revoked key, when an assertion signed with it is presented, then it is refused at once.
- AS-APP-04 [FR-APP-002] Given a private_key_jwt client with a JWKS URI resolving to a private address, when registering, then rejected by the SSRF-safe fetcher.
- AS-APP-43 [FR-APP-002] Given a client key set address that answers with a usable public key, when the client presents an assertion signed with that key, then it is authenticated; once the address is removed it is refused.
- AS-APP-05 [FR-APP-003] Given a wildcard, http (non-loopback) or fragment redirect URI, when saved, then 422; given a loopback native URI with port, then accepted.
- AS-APP-06 [FR-APP-003] Given a request Origin not registered for the app, when a CORS preflight arrives, then no CORS headers are returned.
- AS-APP-07 [FR-APP-004] Given an app requiring MFA while the organization does not, when a user logs in for that app, then an MFA step is enforced.
- AS-APP-08 [FR-APP-004] Given 'assignment required' on an app, when an unassigned user authorises, then access_denied.
- AS-APP-09 [FR-APP-005] Given a built-in scope (openid), when deleting, then rejected; given a scope with consent-required, then consent is requested at authorisation.
- AS-APP-10 [FR-APP-006] Given authentications for an app, when viewing usage and history, then counts and recent events are shown for that app only.
- AS-APP-11 [FR-APP-007] Given a failure between the apps write and the protocol write, when the reconciliation job runs, then rows are repaired or the operation is rolled back, with an alert on drift.
- AS-APP-12 [FR-APP-001] Given the same client_id in two organizations, when created, then both are allowed; within one organization, a duplicate is rejected (F-02).
- AS-APP-13 [FR-APP-008] Given any administrator, including one holding every application permission, when an application that signs people in is created with the `admin` scope, or an existing one is given the scope or the authorization code grant while it has it, then 422 `application.admin_scope_reserved` and nothing changes; a machine client with the scope is accepted.
- AS-APP-14 [FR-APP-008] Given a stored first-party application other than the platform's admin sign-in client that allows the `admin` scope, when a signed-in person's browser is sent to authorise it, then no code is issued, and a code or refresh token carrying the scope is not exchanged; for the admin sign-in client both succeed. Deactivating that client is refused.
- AS-APP-15 [FR-APP-008] Given any admin sign-in client, including one stored without the requirement, when someone signs in through it, then a second factor is required (a user without an authenticator enrols first) and a password-only session gets no code; when an administrator tries to turn the requirement off, then 409 `application.system_managed` and nothing changes.
- AS-APP-16 [FR-APP-008] Given the Console served over https, when an organization is provisioned, then it gets exactly one admin sign-in client with the redirect address on its own hostname, and its secret is in the vault at `organizations/{id}/console-client` before the client is committed (a vault failure creates nothing and the organization stays `Provisioning`); a repeated event changes nothing. Without the Console, or with an http Console address, no such client is created.
- AS-APP-17 [FR-APP-008] *(spec 004, FR-USR-003)* Given any client but the organization's Account Portal client, when it asks for the `account` scope in a user sign-in or as a service client, or an administrator tries to give it that scope, then it is refused.
- AS-APP-18 [FR-APP-003] Given an application with post-logout addresses or a back-channel registration, when it is read or listed, then the addresses and the session-required flag are returned as stored.
- AS-APP-19 [FR-APP-009] Given a platform owner with step-up, when they replace an organization's Console or Account Portal secret, then the new one is in the vault and works, the old one works only for the overlap, and the organization's audit trail records it.
- AS-APP-20 [FR-APP-009] Given any other caller, an unknown client, an overlap over 24 hours or an unavailable vault, when the replacement is asked for, then nothing changes.
- AS-APP-21 [FR-APP-009] Given a web host that still holds the replaced secret, when someone signs in after it stopped working, then the sign-in succeeds at the first attempt; a refusal for any other reason, or with an unchanged secret, is not repeated.
- AS-APP-22 [FR-APP-005] Given an administrator with `resource.*`, when they create, list, read, update (with `If-Match`; 422 without, 412 stale) and delete a resource, then each change is audited in the same transaction and the resource's `identifier`, `name`, `scopes` and `introspectionClientId` are returned; another organization's resource is 404 by route and by host.
- AS-APP-23 [FR-APP-005] Given a reserved scope (`openid`, `profile`, `email`, `phone`, `address`, `offline_access`, `admin`, `account`), a scope another resource owns, a changed `identifier`, an identifier that is not an absolute `https` or `urn` URI without query or fragment, an `identifier` already used, `sensitive: true`, or an `introspectionClientId` that is not a confidential application of the organization, when a resource is created or updated, then 422 `resource.scope_reserved`, 409 `resource.scope_taken`, 422 `resource.identifier_immutable`, 422 `resource.identifier_invalid`, 409 `resource.identifier_taken`, 422 `resource.sensitive_unsupported` or 422 `resource.introspection_client_invalid`, and nothing is stored.
- AS-APP-24 [FR-APP-001] Given an application administrator, when they register an application with a `clientId` of 1 to 128 letters, digits and `-` `.` `_` `~`, then that id is stored; without one (or with an empty one) the server generates it. Another character or a longer value is 422 `application.client_id_invalid`; an id starting with `synvro` (any case) or having the form of a UUID is 422 `application.client_id_reserved`; an id already used in the organization is 409 `application.client_id_taken`; in all three nothing is stored.
- AS-APP-28 [FR-APP-001] Given a disabled application and an administrator with `app.delete` who signed in recently, when they delete it, then it is marked deleted, its secrets are revoked, its tokens are revoked and the deletion is audited in the same transaction.
- AS-APP-29 [FR-APP-001] Given an active application, when it is deleted, then 409 `application.active` and nothing changes; a client the platform manages is 409 `application.system_managed`.
- AS-APP-30 [FR-APP-001] Given a deleted application, when it is asked for, then it is not found by any admin call, is in no list or report, cannot be reactivated, and its `clientId` stays taken; another organization gets 404.
- AS-APP-25 [FR-APP-010] Given a new application, then `requirePkce` is true and `idTokenSigningAlg` is `ES256`; given a confidential web application, when an administrator switches PKCE off or selects `RS256`, then it is stored, returned and audited.
- AS-APP-26 [FR-APP-010] Given a public or machine application, when PKCE is switched off, then 422 `application.pkce_required`; given any other algorithm, then 422 `application.signing_alg_invalid`; the platform's own applications cannot be changed.
- AS-APP-31 [FR-APP-005] Given an administrator with `scope.*`, when they create, list, read, update (with `If-Match`; 422 without, 412 stale) and delete a scope, then each change is audited in the same transaction, built-in scopes are listed as `builtIn` and cannot be created, changed or deleted, and another organization's scope is not found.
- AS-APP-32 [FR-APP-005] Given a scope name that is neither built in nor registered, when it is newly given to an application or a resource, then 422 `application.scope_unknown` or `resource.scope_unknown` and nothing changes; given a scope an application or resource holds, when it is deleted, then 409 `scope.in_use`; given names held before the upgrade, then they are registered by the migration.
- AS-APP-34 [FR-APP-005] Given a scope with claim mappings (a user attribute, a constant), when a person is granted it, then the access token, the ID token and userinfo carry the claims with their types, read at every issue; an attribute the person lacks gives no claim, and a scope that was not granted adds nothing.
- AS-APP-35 [FR-APP-005] Given a machine client granted a scope with mappings, when its token is issued, then the constant claims are added and the attribute claims are not.
- AS-APP-36 [FR-APP-005] Given a claim name the product or the protocol uses (or one starting `synvro` or `oi_`), a claim another scope of the organization holds, an 11th claim of a scope or a 31st of the organization, or a malformed mapping, when a scope is saved, then 422 `scope.claim_reserved`, 409 `scope.claim_taken`, 422 `scope.claim_limit` or 422 `scope.claim_invalid`, and nothing is stored.
- AS-APP-37 [FR-APP-005] Given an administrator without a recent sign-in, when they create a scope with claim mappings or change its mappings, then 403 `auth.step_up_required`; the change is audited with the claim and attribute names, never values; an edit that leaves the mappings alone needs no recent sign-in.
- AS-APP-38 [FR-APP-005] Given a scope that names required permissions, when a person who holds none of them is authorized or refreshes, then the tokens are issued without the scope, its claims and its audience, and the person is not asked to consent to it; with one of them it is granted; machine clients are not checked.
- AS-APP-39 [FR-APP-005] Given an administrator of the organization, when a scope is saved with a permission the organization has not registered, or with more than 20, then 422 `scope.permission_unknown` or `scope.permissions_invalid`, and nothing is stored.
- AS-APP-33 [FR-APP-005] Given a registered scope with a display name and description, when a person is asked to consent to it, then the screen shows them; without them it shows the name.

## 5. Non-functional requirements
Applicable (see `docs/requirements/nfr-catalogue.md`): NFR-SEC-001, NFR-SEC-003, NFR-SEC-004, NFR-OBS-001, NFR-MAINT-001.

## 6. Security and abuse cases
| Abuse case | Description | Primary controls |
|---|---|---|
| AB-04 | Open redirect / redirect-URI confusion | Exact match, no wildcards, `iss` parameter in responses (RFC 9207), logout URI validation |
| AB-14 | An application collects an administrator's token | `admin` in a user sign-in only for the platform's own client (FR-APP-008) |
| AB-16 | SSRF through federation discovery, webhooks, logo URLs | Egress allow-list/deny private ranges, DNS-rebinding-safe fetcher, size/time caps |

## 7. Edge cases and design notes
- secret never retrievable after creation; rotation allows both for overlap; disabled app cannot obtain tokens (incl. refresh); redirect URI with trailing-slash difference rejected.

## 8. Out of scope
- Capabilities assigned to other modules, and R2/R3 items listed in `docs/requirements/release-roadmap.md`.

## 9. Open questions
- **Client keys, `private_key_jwt` (FR-APP-002, AS-APP-40 to 42; 2027-01-02). Implementation choices, reversible:** public keys are registered one by one (`POST .../keys`, permission `app.secret.rotate`, step-up; RSA 2048 to 8192 bits or P-256; at most 5 usable), beside any secret; only applications that may hold a secret. The assertion needs `typ` `client-authentication+jwt` (what OpenIddict 7 accepts; a plain `JWT` type is refused), `aud` the issuer, `iss` and `sub` the client id, a `jti` accepted once per client, and at most 5 minutes left to live (1 minute skew). A key is ended with the credential revoke route; there is no `:rotate` for keys (register the new one, then revoke the old). **Not built:** key expiry dates.
- **Client key set address (FR-APP-002, AS-APP-04, AS-APP-43; 2027-01-02). Implementation choices, reversible:** one https address per application (`PUT .../jwks-uri`, permission `app.secret.rotate`, step-up), used beside any registered key. It is read when set (refused if unreachable or without a usable key) through the outbound guard: no redirect, no proxy, private addresses refused (allowed only by `Federation:AllowPrivateNetworks`, Development), 64 KiB, 5 s, the first 10 usable keys; a set holding a private key is refused. At sign-in a good answer is kept 5 minutes and a failed one 30 seconds, per instance, so a key the client replaces is accepted after at most 5 minutes: publish the new key before signing with it.
- **Decided 2026-12-28, scope management (FR-APP-005, AS-APP-31 to 33):** the owner asked the architect to decide; `docs/requirements/proposal-scopes.md` is taken as written (reversible). A scope must be registered before it is given to an application or resource; a scope in use cannot be deleted; a consent-required scope is asked for even in `implicit` mode (decided by the owner); claim mappings (`attribute`, `constant`) and `requiredPermissions` follow in later slices and get their scenarios then.
- **Decided 2026-12-28 (owner), deleting an application (FR-APP-001, AS-APP-28 to 30):** a soft delete: the row stays with status `Deleted`, so the client id is never reused and records stay readable (names still resolve, for example in a person's consents); only erasing the organization removes it. The application must be disabled first. The hosts still hold no right to delete the row (FR-FND-009).
- **Decided 2026-12-08 (owner, "accept all"), resources (audiences) and who may introspect for them (FR-APP-005):** `docs/requirements/proposal-resource-audiences.md` points 1 to 9: identifier immutable; one resource per scope; reserved scopes refused; `sensitive` refused until reference tokens exist; optional `introspectionClientId` (additive contract change, with `GET .../resources/{id}` so a client can read the `ETag`); the Console screen after the resource-server helper. AS-APP-22, AS-APP-23.
- **Decided 2026-12-19, caller-chosen `clientId` (FR-APP-001, AS-APP-24; accepted by the owner the same day, the character set and reserved forms included):** honoured, as Keycloak and Casdoor do (owner's rule of 2026-12-06 for such choices; Keycloak `ClientsResource.createClient` keeps the caller's id and answers a duplicate as a conflict, Casdoor `AddApplication` generates one only when empty and refuses a used one). The contract already offered the field. Added by the implementer, not taken from either product: the character set, and refusing the `synvro` prefix (the admin sign-in client's fixed id) and UUID forms (a machine token's `sub` is its client id, RFC 9068 section 5).
- **Decided 2026-12-22 (owner: "decide for me", by the rule to follow Keycloak and Casdoor), CORS origins (FR-APP-003, AS-APP-06, gap G-47):** an origin is exactly `scheme://host[:port]` in lower case: https, or http only for a loopback host; no path, query, fragment, credentials or wildcard; at most 50 per application. A CORS preflight carries no client, so, as in Keycloak, an origin is **allowed when any active application of the organization lists it**; the answer names that origin (never `*`), sets `Vary: Origin`, allows no credentials, and covers only the endpoints a browser application needs: discovery, keys, `/connect/token`, `/connect/userinfo`, `/connect/revoke`. Not introspection (a server-to-server call) and not the admin API. An origin nobody lists gets no CORS headers at all. A disabled application's origins do not count. `PUT .../origins` replaces the list under `app.update`, as for redirect URIs (no step-up), audited in the same transaction; creation takes `allowedOrigins` too, and an application's `allowedOrigins` is returned when it is read.
- Who may receive the `admin` scope in a user sign-in: decided by the owner on 2026-11-25, see FR-APP-008. A tenant's own *approved admin application* (a client a tenant chooses itself) is not part of R1. The earlier decision that tenants "administer through the platform's applications" was **wrong and is withdrawn** (2026-11-25): nothing allowed it. Instead each organization has a platform-provisioned admin sign-in client (see FR-APP-008 above). [NEEDS CLARIFICATION: how organizations created before this get their client (there is no upgrade path), and how an installation without the Console lets tenant administrators use the admin API.]

### Claim mappings (2026-12-31)
Choices where `proposal-scopes.md` point 5 is silent (reversible):
- Refused names, besides the claims the product issues and the `synvro` prefix: the prefix `oi_` (the protocol library's own claims), the members of an introspection answer, and `cnf`, `act`, `may_act`, `events` and similar claims that other standards give authority to (list in `ScopeClaim`).
- In an update, absent `claims` leaves the mappings; a list replaces them. Removing them this way needs a recent sign-in too. Deleting the whole scope does not: it releases less.
- An attribute that is missing, empty or not a text, number or boolean gives no claim.
- The audit record holds `claim=attribute:<key>` or `claim=constant`.
- A consent already recorded is **not** asked again when a mapping is added to a scope; the Console says so.

### Required permissions (2027-01-02)
Choices where `proposal-scopes.md` point 6 is silent (reversible):
- The keys are the organization's registered application permissions (FR-AZ-006). Catalogue permissions of the control plane cannot be named. A key already on a scope stays when the permission is later removed; nobody holds it, so the scope is not granted.
- A scope left out at a refresh leaves the grant: getting the permission back takes a new authorization.
- Changing the list needs no recent sign-in (only claim mappings do).
- An access token already issued keeps the scope until it expires (10 minutes).

## 10. BRS coverage
| FR | BRS reference |
|---|---|
| FR-APP-001 | §5.8, §10.2; BR-007 |
| FR-APP-002 | §5.8, BR-010 |
| FR-APP-003 | SEC-005, RLM-017; BR-009 |
| FR-APP-004 | §5.8, BR-015 |
| FR-APP-005 | §5.9 |
| FR-APP-006 | §5.8 |
| FR-APP-007 | §7.3 |
| FR-APP-008 | SEC-016, AB-14 |
