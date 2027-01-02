# Feature Specification: OIDC / OAuth 2.0 protocol layer

**Spec ID**: `007-oidc-protocol`  
**Release**: R1  
**Status**: Accepted, implementation-ready (spike S1 passed 2026-11-21; ADR-003 Accepted)  
**BRS sources**: §5.7, SEC-005..007/015/019, BR-008/009/011/016/017/022, AC-004..009, AC-019  
**Depends on**: 001, 004, 006, 008, 011, 012, 013  
**Last updated**: 2026-11-20

> Behaviour and constraints only; implementation lives in `plan.md`. Terms follow `docs/requirements/glossary.md`; state names follow `docs/architecture/state-machines.md`.

## 1. Purpose and boundary
OpenIddict-based protocol endpoints per organization, flows, token issuance and validation, revocation and introspection, claims mapping, token storage and the resource-server validation helper.

- **Owns:** protocol
- **Does not own:** anything assigned to another module in `docs/architecture/modules-and-boundaries.md`.

## 2. User stories
### US1 — SPA signs in with Authorization Code + PKCE (P0)
As an application developer, I want standard OIDC so that I can use any certified client library.
**Independent test:** demonstrable on its own via `quickstart.md` step 1.

### US2 — Service obtains a token with client credentials (P0)
As a service owner, I want machine-to-machine tokens so that backend services authenticate without users.
**Independent test:** demonstrable on its own via `quickstart.md` step 2.

### US3 — Refresh token theft is contained (P0)
As a security administrator, I want rotation and reuse detection so that a stolen refresh token is revoked on reuse.
**Independent test:** demonstrable on its own via `quickstart.md` step 3.

### US4 — API validates tokens (P0)
As an API developer, I want a validation helper so that I check issuer, audience and signature correctly.
**Independent test:** demonstrable on its own via `quickstart.md`.

## 3. Functional requirements
Format: `FR-id` — requirement `⇢ BRS reference`.

- **FR-OID-001** Discovery and JWKS per organization (issuer = organization host), with metadata reflecting only enabled features. ⇢ AC-004
- **FR-OID-002** Authorization Code + PKCE (S256 only), confidential Authorization Code, Client Credentials, Refresh Token with rotation + reuse detection. Implicit and ROPC unavailable. ⇢ §5.7, AC-005–008 *(also ⇢ SEC-019)*
- **FR-OID-003** Endpoints: authorize, token, userinfo, introspection, revocation, end-session in R1; device authorization in R1.1. PAR, mTLS client authentication and token exchange (RFC 8693) are **not** part of R1 or R1.1 (BRS-v1.1 A-09 resolved as deferred); the S1 feature matrix informs their later release. ⇢ §5.7, A-09
- **FR-OID-004** Claims: standard claims by scope, custom claim mappers (user attribute, role, group, static, expression-free), audience from resource indicators. ⇢ §5.7, 5.9
- **FR-OID-005** Per-application and per-organization token configuration within ceilings (F6). ⇢ §5.7 "Token configuration"
- **FR-OID-006** Validation of requests: exact redirect URI, `response_type`/`grant_type` allowed for client, scope allowed for client, `resource` allowed, PKCE for every client unless the application's confidential registration switches it off (FR-APP-010), `iss` response parameter. ⇢ BR-008/009, SEC-005/006/007 *(also ⇢ BR-016)*
- **FR-OID-007** Revocation checks: disabled app (BR-011), suspended user (BR-012), revoked session, consent revoked (BR-022), deny-listed `kid`, and a suspended or revoked device when the session or refresh-token family is device-bound (FR-SES-008). ⇢ BR rules *(also ⇢ BR-011, BR-012, BR-013, BR-017, BR-022, SEC-015)*
- **FR-OID-008** Token storage via OpenIddict stores with organization column, pruning job per retention policy, audit of issue/revoke (hashes/ids only, never token values). ⇢ §5.7, §9.3
- **FR-OID-009** Resource-server helper package `Synvro.ResourceServer` (validation of signature, `iss` allow-list, `aud`, lifetime, with cached JWKS and `kid`-miss refresh), published as a NuGet from the repo. ⇢ AC-009
- **FR-OID-010** Check of a sensitive operation (owner decision 2026-12-06, `docs/requirements/proposal-offline-token-window.md`, option B): the access-token lifetime stays 10 minutes, and a resource server decides which of its operations are sensitive. For those, `Synvro.ResourceServer` asks the introspection endpoint (RFC 7662) and accepts only `active:true` for its own audience. A positive answer may be reused for at most 30 seconds and never past the token's `exp`; a negative answer is never reused. If introspection cannot be reached, the sensitive operation is refused (fail closed); ordinary operations go on with the signature check. No change to the token lifetime or to any contract. ⇢ G-44, ADR-005

## 4. Acceptance scenarios (Given / When / Then)
Every FR is referenced by at least one scenario (enforced by `scripts/check-spec-completeness.ps1`). Each becomes an automated test, tagged with its FR id, before implementation (Constitution VI).

- AS-OID-01 [FR-OID-001] Given organization acme, when GET its discovery document, then issuer equals the organization issuer exactly, endpoints are on the organization host, and only enabled grants and algorithms are advertised.
- AS-OID-02 [FR-OID-002] Given a public client, or a confidential client that has not switched PKCE off (FR-APP-010), when authorize is called without PKCE or with plain, then error invalid_request; with S256 the code flow completes and the code is single-use.
- AS-OID-03 [FR-OID-002] Given a request using response_type=token or grant_type=password, when sent, then rejected as unsupported for every client.
- AS-OID-04 [FR-OID-002] Given a refresh token, when used twice, then the second use revokes the whole family and the linked session and emits refresh_token.reuse_detected.
- AS-OID-05 [FR-OID-003] Given a revoked token, when introspected or used at userinfo, then active=false / 401.
- AS-OID-06 [FR-OID-004] Given a claim mapper for department and a scope without profile, when issuing tokens, then the claim appears only if its scope is granted.
- AS-OID-07 [FR-OID-005] Given an app-level access token lifetime above the organization ceiling, when saved, then rejected; within ceiling, tokens carry the configured exp.
- AS-OID-08 [FR-OID-006] Given redirect_uri differing by a trailing slash or case, when authorize, then refused without redirecting; given a resource not allowed for the client, then invalid_target.
- AS-OID-09 [FR-OID-006] Given an authorization response, when inspected, then it contains the iss parameter (RFC 9207).
- AS-OID-10 [FR-OID-007] Given a disabled application, a suspended user, a revoked session or a revoked consent, when obtaining or refreshing tokens, then each is refused (BR-011/012/013/022).
- AS-OID-11 [FR-OID-008] Given token issuance, when audit and logs are inspected, then only token ids/hashes appear and never token values; expired tokens are pruned per retention.
- AS-OID-12 [FR-OID-009] Given a token signed for organization A presented to an API configured for organization B (or wrong aud, expired, bad signature), when validated with Synvro.ResourceServer, then each is rejected; an unknown kid triggers one JWKS refresh.
- AS-OID-13 [FR-OID-001] Given the OpenID Foundation conformance suite (Basic OP, Config OP), when run against a test organization, then all required tests pass.
- AS-OID-14 [FR-OID-002] Given the client credentials grant, when the client is authorised for scope orders.read only, then a token requesting orders.write is refused.
- AS-OID-15 [FR-OID-007] Given a refresh-token family bound to a device, when the device is suspended or revoked, then the next refresh, introspection and userinfo calls fail (`active=false` / 401) even if Valkey is unavailable.
- AS-OID-16 [FR-OID-002] Given a confidential client whose secret was verified in 60 token requests within a minute, from any addresses, when it asks again, then 429 with `Retry-After`; requests with a wrong secret use up none of that allowance. A public client has 60 a minute for each address, and a refused request does not use up its code or refresh token.
- AS-OID-17 [FR-OID-002] Given 120 authorization requests from one address within a minute, valid or not, when another arrives, then 429 with `Retry-After` and no redirect; other addresses and other organizations are unaffected.
- AS-OID-18 [FR-OID-010] Given a token whose session, family, user or application was ended after it was issued (and, separately, after a sign-out of everyone, before any sweep), when a sensitive operation of a resource server using `RevocationCheck: Introspect` receives it before `exp`, then the operation is refused; the same token passes the ordinary signature check.
- AS-OID-19 [FR-OID-010] Given a positive introspection answer, when the same token is presented again within 30 seconds, then no second call is made; after 30 seconds, or at `exp` if sooner, a new call is made; a negative answer is not kept.
- AS-OID-20 [FR-OID-010] Given introspection that times out, answers 5xx or 429, when a sensitive operation is attempted, then it is refused (fail closed) and a stale positive answer older than 30 seconds is not used; ordinary operations are not affected.
- AS-OID-21 [FR-OID-010] Given a token for organization A or another audience presented to a sensitive operation of a server configured for organization B, when checked, then it is refused without a call to B's introspection endpoint.
- AS-OID-22 [FR-OID-003] Given a confidential client whose secret was verified in 600 introspection requests within a minute, from any addresses, when it asks again, then 429 with `Retry-After` and `temporarily_unavailable`; wrong secrets use up none of that allowance; the token endpoint, revocation, other clients and other organizations are unaffected; the refusal is counted in `synvro.rate_limit.refused.total` with limit `introspection`.
- AS-OID-23 [FR-OID-004] Given resource `https://orders.example` owning scope `orders.read`, when a person's code exchange, a refresh or a client-credentials request grants `orders.read`, then the access token's `aud` is `https://orders.example` (an admin token keeps `synvro-admin` only, a token with no resource scope has no `aud`); once the resource is deleted the next refreshed token has no such `aud`; a request that sends `resource` at authorize or token is refused `invalid_target`.
- AS-OID-24 [FR-OID-003] Given a person's access token issued to one application with `aud` `https://orders.example`, when the confidential client linked to that resource (`introspectionClientId`) introspects it, then `active:true` with the token's `sub`, `aud` and `scope`; an unlinked confidential client and the linked client of another resource get `active:false`; once the link is cleared, `active:false`; the token's own client still gets `active:true`.
- AS-OID-25 [FR-OID-003] *(owner decision 2026-12-20)* Given a person's access token with no `aud`, when a confidential client of the organization other than the one it was issued to introspects it, then `active:false` and nothing about the person; its own client still gets `active:true`.
- AS-OID-26 [FR-OID-006] *(owner decision 2026-12-25)* Given a confidential application with PKCE switched off, when it authorizes without `code_challenge` and exchanges the code with its secret, then tokens are issued; if it sends a challenge the verifier is still required, a verifier for a code that had no challenge is refused, and `plain` stays refused.
- AS-OID-27 [FR-OID-001] *(owner decision 2026-12-25)* Given an organization, when its discovery document and JWKS are read, then `RS256` and `ES256` are both listed with a key each; an application set to `RS256` receives ID tokens and logout tokens signed with it, every other one `ES256`; access tokens stay `ES256`.

**Conformance:** OpenID Foundation conformance suite (Basic OP, Config OP, Dynamic-less), plus a test SPA and a confidential web app in `tests/Conformance.Tests`.

## 5. Non-functional requirements
Applicable (see `docs/requirements/nfr-catalogue.md`): NFR-SEC-001, NFR-SEC-003, NFR-SEC-004, NFR-OBS-001, NFR-MAINT-001, NFR-PERF-002, NFR-PERF-003.

## 6. Security and abuse cases
| Abuse case | Description | Primary controls |
|---|---|---|
| AB-02 | Cross-organization token replay (token from organization A accepted by B) | `iss` per organization, audience validation, `kid` organization-bound JWKS, resource-server lib checks `iss` allow-list |
| AB-04 | Open redirect / redirect-URI confusion | Exact match, no wildcards, `iss` parameter in responses (RFC 9207), logout URI validation |
| AB-05 | Authorization code interception / injection | PKCE `S256` mandatory (per-application exception for confidential clients, FR-APP-010), single-use short code, bound to client and redirect URI |
| AB-06 | Refresh token theft and replay | Rotation, reuse detection revokes family and session, sender constraint optional (R2 DPoP) |

## 7. Edge cases and design notes
- See scenarios above; add edge cases found during clarification.

## 8. Out of scope
- Capabilities assigned to other modules, and R2/R3 items listed in `docs/requirements/release-roadmap.md`.

## 9. Open questions
- **Token lifetimes of an organization and an application (FR-OID-005, FR-APP-004, AS-OID-07; 2027-01-02).** **Owner decision:** they can only shorten what the platform issues: access and ID tokens 1 to 10 minutes, refresh tokens 60 to 43200 minutes (30 days). **Implementation choices, reversible:** the organization's are `settings.tokens`, the application's `PUT .../applications/{appId}/token-policy` (permission `app.policy.manage`); an application value above the organization's is refused when saved, and when the organization goes lower afterwards the shorter one holds. A change applies at the next issue at the token endpoint, refresh included; tokens already issued keep their lifetime. Nothing chosen: 10 minutes, 30 days, and OpenIddict's default for the ID token. An administrator's access token is never lengthened past the limit of AS-SES-20.
- **Audience of access tokens and introspection by an API (FR-OID-004, FR-OID-009, FR-OID-010; 2026-12-08).** User access tokens carry no `aud`, so an API cannot check one was meant for it, introspection gives it no scopes, and any confidential client of the organization is told whether such a token is live. **Decided 2026-12-08 (owner, "accept all"),** `docs/requirements/proposal-resource-audiences.md`: `aud` from the scopes a resource owns; `resource` parameter refused (`invalid_target`) in R1; the resource's linked confidential client may introspect and gets the scopes. AS-OID-23, AS-OID-24. **Not decided, not changed:** a token with no `aud` is answered to any confidential client of the organization (OpenIddict's default).
- **Decided 2026-12-20 (owner), a token without `aud`:** introspection answers it only to the client it was issued to (AS-OID-25), replacing OpenIddict's default of answering any confidential client. An API that relied on the default must register a resource with a linked client.
- **Decided 2026-11-28, request limits** (security baseline, "Rate limits"; gap G-33), per organization, answered 429 with `Retry-After`:
  - **Token endpoint, 60 a minute (owner decision on how a client is counted):** a **confidential** client has one allowance, counted only after its secret is verified, so that nobody who merely knows the id can use it up; a **public** client has one for each address. The baseline says "per client".
  - **Authorization endpoint:** 120 a minute for one address (baseline). **Admin API:** 600 a minute for one principal, wherever it calls from (baseline; AS-API-05).
  - **Implementation choices, not owner decisions:** fixed one-minute windows like the other limits, although the baseline says "token bucket", so up to twice a limit can pass around the edge of a window. A token request is counted once the client is authenticated, so requests refused earlier by the protocol checks (for example an unknown or reused code) are not counted. Without Valkey each instance allows half. A refused request is not audited; it raises `synvro_rate_limit_refused_total` by limit and organization. The numbers are fixed, not configurable.
  - **Already covered:** password reset, 5 emails an hour per account (module 004). One-time codes: the baseline's "5 per 10 minutes per account" is taken to be met by the stricter second-step lock after 5 failures in a row (module 010); successful codes are not limited. Reverse this if the limit must count every attempt.
- **Decided 2026-11-27 (owner), limit on failed client authentication** (security baseline, "Abuse limits", gave no numbers), at the token, introspection and revocation endpoints, one allowance for the three, per organization:
  - **One client id from one address:** 10 failures a minute **and** 30 in 10 minutes. **One address, whatever it names:** 30 a minute **and** 90 in 10 minutes.
  - **No limit on a client id alone**, although the baseline says "per client and per IP": client ids are not secret, so anyone could stop an application by sending wrong secrets. Guesses spread over many addresses are therefore not limited for one client.
  - Only failures count. A used-up limit answers **429** with `Retry-After` to every request it covers, the right secret included.
  - Without Valkey each instance allows half, as for the sign-in limits (spec 009 section 9).
- **Implementation choices, not owner decisions:** a failure is an `invalid_client` answer, so unknown client ids count. Each failure that was checked is audited as `client.authentication` (`failure`), with the application when the id names an active one and never with a presented value; refused requests are counted in a metric and not audited. So that requests arriving together cannot all pass, at most 50 for one client from one address, and 150 for one address, may be waiting for their outcome: a failure limit can be passed by at most that many, less one, and more requests than that at once are refused even when all would succeed.
- **Decided 2026-12-07 (owner), introspection allowance** (proposal-offline-token-window.md; resolves the question of how much load resource servers may put on introspection, FR-OID-010): **600 successful-authentication introspection requests a minute for one confidential client**, wherever they come from, counted only after its secret is verified (so a wrong secret costs nothing) and per organization. Fixed one-minute window; over it: `429` with `Retry-After`, error `temporarily_unavailable`. Shared between instances through Valkey; without Valkey each instance allows half, so the total across instances varies with their number (as for every limit here). **Separate** from the token endpoint's 60 a minute, from revocation (not limited here) and from the limit on failed client authentication (AB-10), which is unchanged. No per-application override for now (deferred). The helper treats `429` as unreachable and fails closed (AS-OID-20); the 10-minute lifetime and the helper are unchanged. Observability: the counter `synvro.rate_limit.refused.total` (limit `introspection`, organization) and a structured warning log (organization, client id, retry-after; never a token, a secret or an address). A refusal is not audited, like the other request limits. *Implementation choice, not an owner decision:* the warning is logged for each refused request.
- Otherwise none open. Spike S1 passed (2026-11-21): the single-instance design (ADR-003 option a) is confirmed; results and residual verification are in `research.md` and ADR-003.
- **Role, permission and group claims (FR-OID-004, G-54; owner decisions 2026-12-28):** rules and scenarios are in spec 013 (section 9, AS-AZ-18 to AS-AZ-21). Custom claim mappers were built 2026-12-31 as the claim mappings of a scope (user attribute and fixed value; spec 008, AS-APP-34 to 37); there are no mappers set per application.

## 10. BRS coverage
| FR | BRS reference |
|---|---|
| FR-OID-001 | AC-004 |
| FR-OID-002 | §5.7, AC-005–008; SEC-019 |
| FR-OID-003 | §5.7 |
| FR-OID-004 | §5.7, 5.9 |
| FR-OID-005 | §5.7 "Token configuration" |
| FR-OID-006 | BR-008/009, SEC-005/006/007; BR-016 |
| FR-OID-007 | BR rules; BR-011, BR-012, BR-013, BR-017, BR-022, SEC-015 |
| FR-OID-008 | §5.7, §9.3 |
| FR-OID-009 | AC-009 |
| FR-OID-010 | G-44; ADR-005 |
