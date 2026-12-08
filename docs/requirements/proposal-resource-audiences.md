# Proposal: resources (audiences) so that an API can check a token by introspection

**Status:** **Accepted by the owner on 2026-12-08** ("accept all": points 1 to 9, the contract change, Console screen after the helper). Owner direction the same day: "resources first", then the resource-server helper. Gap G-44 (last item, option B of `proposal-offline-token-window.md`); spec 008 FR-APP-005, spec 007 FR-OID-004, FR-OID-009, FR-OID-010.

## Why this comes first
- Access tokens issued to people carry **no `aud`** today; only admin tokens do (`synvro-admin`). Client-credentials tokens without the `admin` scope have none either.
- OpenIddict's introspection (7.9.0, `ValidateAuthorizedParty`, still active here) refuses a caller only when the access token **has** an audience and the caller is neither in it nor the presenter (the client that obtained the token). *Corrected 2026-12-08: an earlier version of this page said an API always gets `active:false`; it does not.* A token with **no** `aud` is answered `active:true` to **any** confidential client of the organization, with `sub`, `exp` and `client_id` but no `scope` (scopes and other claims go only to a caller listed in `aud`, `AttachApplicationClaims`).
- So today an API cannot tell whether a token was meant for it (AS-OID-21 asks it to refuse another audience), gets no scopes, and every confidential client of the organization can learn whether any of its people's tokens is live. Once tokens carry the resource's URI as `aud`, OpenIddict compares it with the caller's `client_id` literally, so the API's own client would be refused: hence point 5 below.
- Contract 008 already has the resources API (`/admin/v1/organizations/{id}/resources`, create, list, update, delete; `identifier`, `name`, `scopes`, `sensitive`) and the permissions `resource.*` are in the catalogue. Nothing behind them is built, and nothing says how an API proves it is the audience when it introspects.

## Proposed behaviour (FR-APP-005 resource part; FR-OID-004 audience part)
1. **A resource is an API of the organization.** `identifier` is an absolute URI (`https` or `urn`), no fragment, no query, at most 200 characters, unique in the organization, and it is the token's `aud`. **It cannot be changed after creation** (422 `resource.identifier_immutable`): changing it would silently change what every issued token means. `name` is for display.
2. **A resource owns scopes.** Scope names follow the existing rule (letters, digits, `. _ : -`, at most 64). **A scope belongs to at most one resource of the organization** (409 `resource.scope_taken`), so a token's audience follows from its scopes without ambiguity. The reserved scopes `openid`, `profile`, `email`, `phone`, `address`, `offline_access`, `admin` and `account` cannot be a resource's (422). At most 50 scopes per resource.
3. **`aud` in tokens.** At every issue (code exchange, refresh, client credentials) the access token's `aud` is the identifier of every resource that owns one of the token's scopes, read at that moment. So a deleted resource leaves future tokens at the next refresh, and a scope added to a resource reaches tokens at the next refresh. Admin tokens are unchanged (`synvro-admin` only, as `admin` cannot be a resource scope). A token with no resource scope has no `aud`, as today. The ID token is unchanged.
4. **The `resource` parameter (RFC 8707) in R1: refused.** A request that sends `resource` at authorize or token is answered `invalid_target`. The audience comes from the scopes only. *(Alternative: accept it to narrow the audience. More work, more tests, and no user story asks for it yet.)*
5. **Who may introspect for a resource.** A resource has an optional **`introspectionClientId`**: the `client_id` of a **confidential** application of the same organization. When introspection is called, the caller is answered if it is a presenter of the token (as today) **or** it is the `introspectionClientId` of a resource whose identifier is in the token's `aud`. Anyone else gets `active:false` for a token that has an `aud` (a token without one is answered as OpenIddict does today, unchanged here). A caller answered through the link also gets the token's scopes, as an audience caller does. One application may serve several resources. Our step replaces OpenIddict's `ValidateAuthorizedParty` for introspection only and keeps its rules for refresh tokens and presenters. Changing or clearing the link takes effect on the next introspection call.
6. **`sensitive` is refused for now** (422 `resource.sensitive_unsupported` when `true`). The data model ties it to reference tokens (ADR-005), which are not built, and since G-26 nothing stores a setting that has no effect.
7. **Deleting a resource** is allowed (204, audited). Its scopes stay on applications as ordinary scopes; its linked client can no longer introspect at once; tokens already issued keep their `aud` until they expire (10 minutes at most for access tokens).
8. **Audit, isolation, erasure:** create, update and delete are audited in the same transaction (Constitution V); RLS like the other `apps` tables; resources are erased with the organization (spec 001 FR-RLM-011). Updates need `If-Match` as the contract says.
9. **Console:** a Resources screen (list, create, edit, delete, link the introspection client). Same slice or the next.

## Then the helper (FR-OID-009, FR-OID-010), unchanged in substance
An API is configured with its issuer (allow-list), its resource `identifier` as audience, and the `client_id` and secret of its linked client. Ordinary operations: signature, issuer, audience, lifetime, `typ` `at+jwt`. Sensitive operations: introspection as already decided (30 s positive cache capped at `exp`, fail closed on timeout, 5xx and 429, issuer and audience checked before any call).

## Contract change (additive, to accept)
Module 008: `Resource` and `ResourceWrite` gain `introspectionClientId` (string or null). New problem codes: `resource.identifier_immutable`, `resource.scope_taken`, `resource.scope_reserved`, `resource.sensitive_unsupported`. Module 007: discovery stays as it is; `invalid_target` is a standard error. Recorded in `contract-changes.md` once accepted.

## New acceptance scenarios (proposed)
- AS-APP-22 [FR-APP-005]: create, list, update (with `If-Match`) and delete a resource; each change audited; another organization's resource is 404.
- AS-APP-23 [FR-APP-005]: a reserved scope, a scope already owned by another resource, a changed identifier or `sensitive:true` is refused with its code and nothing is stored.
- AS-OID-23 [FR-OID-004]: a token granted `orders.read` (owned by resource `https://orders.example`) carries `aud` `https://orders.example`; after the resource is deleted, the next refreshed token has no such `aud`; a request with `resource` is `invalid_target`.
- AS-OID-24 [FR-OID-003]: the resource's linked confidential client introspects a person's token issued to another application and gets `active:true` with the token's `aud`; an unlinked client and the linked client of another resource get `active:false`; once the link is cleared, `active:false`.

## Found, not part of this proposal (open)
A token with no `aud` (any token without a resource scope) is still answered `active:true`, with `sub`, to any confidential client of the organization: OpenIddict's default. Limiting it to the token's own client would close that, and could break a caller relying on it (none in the product). For the owner to decide; nothing changed.

## Contract detail added when building
`GET /admin/v1/organizations/{id}/resources/{resourceId}` (additive): the update needs `If-Match`, and nothing else gives a client the `ETag`.

## Decisions needed from the owner (answered 2026-12-08: accept all)
1. Accept 1 to 9 (or name the point to change). In particular: identifier immutable (1), one resource per scope (2), `resource` parameter refused in R1 (4), `sensitive` refused until reference tokens exist (6).
2. Accept the additive contract change `introspectionClientId`.
3. Console screen in the same slice, or after the helper.
