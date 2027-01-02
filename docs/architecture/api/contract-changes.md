# Contract change record

Intentional changes to `specs/*/contracts/openapi.yaml` that the owner has accepted. The breaking-change gate (`tools/Synvro.Gates openapi-diff-dir`) is never suppressed: CI compares a pull request with its base branch, and an accepted breaking change is recorded here with the gate's output.

## 2027-01-02: module 008, client key set address (additive; FR-APP-002, AS-APP-04, AS-APP-43)
- **Added:** `PUT .../applications/{appId}/jwks-uri` (`putClientJwksUri`, step-up, body and response `ClientJwksUri`); `jwksUri` on `Application`. New 422 codes: `application.jwks_uri_invalid`, `application.jwks_uri_unreachable`, `application.jwks_uri_no_keys`, `application.key_is_private`. **Behaviour:** nothing changes until an address is set.

## 2027-01-02: module 008, required permissions of scopes (FR-APP-005): additive
- `Scope.requiredPermissions` and `ScopeWrite.requiredPermissions`. New codes on `createScope` and `updateScope`: 422 `scope.permission_unknown`, `scope.permissions_invalid`.
- **Behaviour:** a person who holds none of the listed permissions gets tokens without the scope. Only for scopes an administrator restricts. Accepted with `docs/requirements/proposal-scopes.md`, point 6.

## 2026-12-31: module 008, claim mappings of scopes (FR-APP-005): additive; two operations can now ask for step-up
- `Scope.claims` and `ScopeWrite.claims`, schema `ScopeClaim`. New codes on `createScope` and `updateScope`: 409 `scope.claim_taken`; 422 `scope.claim_reserved`, `scope.claim_invalid`, `scope.claim_limit`.
- **Behaviour:** a request that gives or changes mappings answers 403 `auth.step_up_required` without a recent sign-in (`x-step-up` with `when`). A request without `claims` is as before. Accepted with `docs/requirements/proposal-scopes.md`, point 5.

## 2026-12-28: module 008, registered scopes (FR-APP-005): the scope routes are served; one change of behaviour
- The scope routes of the draft are served for the first time, with `getScope` (new) and `Scope.id`. Additive in the description.
- **Behaviour:** `createApplication`, `updateApplication`, `createResource` and `updateResource` now answer 422 `application.scope_unknown` / `resource.scope_unknown` for a scope that is neither built in nor registered. Names already held were registered by migration `apps/0016`. The gate does not see this. Accepted with `docs/requirements/proposal-scopes.md` (owner: "decide the best decision").

## 2026-12-27: module 016, description generated from the code (FR-API-001)

New: `docs/architecture/api/generated/openapi.yaml`, every `/admin` and `/account` route as the code describes it, kept equal to the code by a test (`SYNVRO_UPDATE_API_DOCUMENT=1` writes it again) and compared with the base branch by the same gate. The hand-written contracts are unchanged. A breaking change accepted there is recorded here like any other. The gate now compares type lists and looks behind a nullable `oneOf`, which the generated document uses.

## 2026-12-27: module 016, reports (FR-API-007): additive only

New: `downloadReport` (`GET .../reports/{reportId}/content`), which the draft's `downloadUrl` needs; `requestReport` accepts `Idempotency-Key`. `pdf` stays in the format list and is refused (`422 report.format_unsupported`) until R1.1.

## 2026-12-23: module 005, unit policy (FR-ORG-005): additive; two declared fields are refused

New: `getUnitPolicy`; `putUnitPolicy` is now served and needs a fresh sign-in with MFA. Only `mfaRequired` is supported: `sessionMaxMinutes` and `allowedAuthMethods` are refused (`422 unit.policy_not_supported`) rather than stored and not enforced.

## 2026-12-23: module 005, unit invitations (FR-ORG-002, AS-ORG-03): additive; one declared operation is not what is served

New: `revokeUnitInvitation`; `InvitationResult.notificationQueued`. `inviteToUnit` is now served. **Not as declared:** `acceptInvitation` (`POST /auth/accept-invitation`, a token alone) is not built for units; that path is module 004's account invitation page. A unit invitation is accepted on the page `/auth/accept-unit-invitation`, signed in. The declared operation is left in the file: removing it is a breaking finding, for the owner to decide.

## 2026-12-23: modules 005 and 008, application assignment (FR-APP-004, FR-ORG-004, AS-APP-08): additive only

New: `getGroupApplicationAssignments`; `putAssignmentPolicy` (module 008). `putGroupApplicationAssignments`, declared before and never served, is now served; it gains an optional `If-Match` header, a 412 and an `ETag`. No breaking finding expected from the gate.

## 2026-12-23: module 005, group role assignments (FR-ORG-004, AS-ORG-06): **one breaking finding, accepted 2026-12-23** (owner: "decide for me")
- New `GET .../groups/{groupId}/role-assignments` (`role.read`, ETag). `putGroupRoleAssignments` is served for the first time: body and answer are `RoleRefList` (`ids` are role names and custom role ids, not only uuids; at most 50), 412 when stale.
- **Gate:** FAILED with one violation, `PUT .../role-assignments`: new required parameter `If-Match`. The operation was in the draft and never served, so no client sends it without. Required because of two saves from one version the later would silently win (the fault of G-41). Not suppressed.

## 2026-12-23: module 005, groups: `getGroup`, `listGroupMembers`, `GroupPatch`, `Group.depth` (additive; gate OK)
- **Decided** under the owner's rule of 2026-12-22 ("choose for me"; FR-ORG-003, AS-ORG-05). New `GET .../groups/{groupId}` (ETag) and `GET .../groups/{groupId}/members` (paged); `updateGroup` takes `GroupPatch` (`name`, `parentId`, where `null` moves the group to the top level), with `If-Match` as for units; `Group.depth`; `addGroupMember` answers 201 for a new membership and 200 when the person was in the group already. A group inside another has the scope of its parent (`unitId` may be sent only if it is the parent's; 422 `group.scope_mismatch`), at most 5 levels (`group.too_deep`), a move into itself or a group inside it is 409 `group.cycle`, a sibling name is unique in its scope ignoring case (409 `group.name_taken`), and a group with groups inside it is not deleted (409 `group.has_children`), and a unit with groups in it is not deleted (409 `unit.has_groups`). **Nesting is always on:** the spec's "when enabled in organization settings" needs the organization settings of module 003 to carry the switch; until then it is not a switch (to be settled with the owner). **Not built:** role and application assignment (`putGroupRoleAssignments`, `putGroupApplicationAssignments`, FR-ORG-004).

## 2026-12-22: module 005, `deleteUnit` takes `strategy` and `reassignTo` (additive query parameters; gate OK)
- **Decided** under the owner's rule of 2026-12-22 ("choose for me"; FR-ORG-001, AS-ORG-08). `DELETE .../units/{unitId}?strategy=block|reassign&reassignTo={unitId}`: `block` (the default) refuses with 409 `unit.has_members` while the unit has members; `reassign` moves them to an enabled unit of the organization (the higher role stays where a person is in both) and deletes the unit in one transaction. A unit with units below it is never deleted (409 `unit.has_children`): Keycloak deletes the subgroups with their parent, which here would also drop their members' places silently, so the caller must move or delete them first. 422 `unit.delete_strategy_invalid` for an unknown strategy or `reassign` without a different target.

## 2026-12-22: module 005, unit members: `listUnitMembers` and a 200 for `addUnitMember` (additive; gate OK)
- **Decided** under the owner's rule of 2026-12-22 ("choose for me"; FR-ORG-002). `GET .../units/{unitId}/members` (`unit.read`, cursor paging, `PageMember`) is new, because nothing else showed who belongs to a unit. `addUnitMember` answers 201 for a new membership and **200** when the person was already a member and only the role was set (one membership per person and unit; the role is `member` or `unit-admin`). `removeUnitMember` succeeds when the person was not a member. Errors: `user.not_found` (404; also for a person of another organization), `unit.member_role_invalid` (422), `unit.disabled` (409), `unit.member_invalid` (422). **Not built:** invitations (`inviteToUnit`, `acceptInvitation`).

## 2026-12-22: module 005, units: `Unit.depth`, a `UnitPatch` body for `updateUnit` (module not served before; gate OK)
- **Decided** under the owner's rule of 2026-12-22 ("choose for me"; FR-ORG-001, AS-ORG-01). Module 005 had a draft contract and no code; the units operations are now built. `Unit` gains `depth` (1 to 5). `updateUnit` takes `UnitPatch` instead of `UnitWrite`: `UnitWrite` requires a name, which a change of status or place alone cannot give. All fields optional; those present change together or not at all; `parentId: null` moves the unit to the top; an empty object is 422 `unit.patch_empty`; `If-Match` is required (422 `unit.if_match_required`, stale 409 `unit.stale_version`). `status` (`Active`/`Disabled`) is new in the write body. **Not built yet:** `deleteUnit`, members, invitations, groups, policy.
- The gate first reported `request.parentId: type changed from string to list` for the nullable form `type: [string, 'null']`; written as `oneOf` of a string and null it passes. No client of the old shape exists.

## 2026-12-22: module 008, CORS origins are stored, read and replaced (additive response property; operation already in the contract)
- **Decided** under the owner's rule of 2026-12-22 ("decide for me"; spec 008 section 9, gap G-47). `PUT .../applications/{appId}/origins` (`putOrigins`) and `allowedOrigins` in `ApplicationCreate` were in the contract and ignored by the server. Now built: 200 with the list, 422 `application.origin_invalid` for anything but a canonical origin (https, or http for loopback; no wildcard, path, query, fragment, credentials or default port), at most 50, 404 for another organization's application. **Added to the contract:** `allowedOrigins` in the `Application` response (required, array of strings): additive for a client that reads. **Gate:** `openapi-diff-dir` OK. CORS handling itself is the next step (G-47).

## 2026-12-22: module 001, `session.absoluteLifetimeMinutes` is at least 5 (behaviour; description only)
- **Decided** under the owner's rule of 2026-12-22 ("decide for me"; spec 011 section 9). The API refused only values below 1; a lifetime of one minute made signing in useless. Saving a value below 5 is now refused with 422 `settings.invalid_value`; a value stored earlier is still read and enforced as stored. **Gate:** `openapi-diff-dir` OK (description only). The Console's field and its check follow (5 to 43200).

## 2026-12-22: module 001, setting `session.idleTimeoutMinutes` (additive; `settings` is an open object)
- **Decided** under the owner's rule of 2026-12-22 ("decide for me"; FR-SES-002, AS-SES-02). Only the description of `settings.session` changed. **New key:** `idleTimeoutMinutes` (optional integer, 5 up to the platform ceiling `MaxSessionLifetimeMinutes`; absent = the host's 60 minutes). Refused with 422 `settings.invalid_value` below 5 or not a whole number, `settings.above_platform_ceiling` above the ceiling. **Behaviour:** read at every judgement, so a shorter value ends idle sessions at once and a longer one also lets a session that was idle past the old limit but within the new one live again, as long as nothing ended it (idle time is counted from last use); session lists show the organization's `idleExpiresAt`. **Gate:** `openapi-diff-dir` OK.

## 2026-12-22: module 001, settings `session.maxConcurrentSessions` and `session.concurrentSessionStrategy` (additive; `settings` is an open object)
- **Decided** under the owner's rule of 2026-12-22 ("decide for me"; the shape follows FR-SES-002 and AS-SES-03). Only the description of `settings.session` changed in the contract. **New keys:** `maxConcurrentSessions` (optional integer 1 to 100; absent = no limit, the default) and `concurrentSessionStrategy` (optional, only with the limit; `evict-oldest` when absent, or `block`). Refused with 422 `settings.invalid_value`: other values, a strategy without a limit. **Behaviour:** counted per person and organization over live sessions; `evict-oldest` ends the oldest (by creation) and revokes their tokens, `block` refuses the new sign-in after the password and second step; the check runs when a session is created (password, second step, enrol-at-login, forced password change). **Gate:** `openapi-diff-dir` OK.

## 2026-12-22: module 010, `GET /account/v1/mfa` lists the enrolled methods (additive)
- **Decided** under the owner's rule of 2026-12-22 ("decide for me which is best"; `proposal-account-mfa-methods.md`, question 1). **Added:** response property `methods` (required; array of `MyMfaMethod`: `methodId`, `role` = `secondary` or `recovery`), the person's enrolled methods strongest first, from the authenticator registry (FR-MFA-008). `totpEnabled` and `recoveryCodesRemaining` are unchanged. The generic enrolment routes are **not** added (wait for the first real second method). **Gate:** `openapi-diff-dir` OK. Web client regenerated; `shared`, `account` and `console` type checks and account tests (41) pass.

## 2026-12-19: the diff gate reports a response property that stops being required (no contract change)
- Until now it reported only the opposite, so four earlier changes passed it unseen: 011 `Session` (`device`, `browser`, `unusual`; 2026-12-06, recorded below), 002 `PlatformAdmin.email` (2026-12-03, its "Gate: OK" below is from the old gate), 004 `User.attributes` (2026-12-03) and 010 `totp:begin` `enrollmentId` (2026-12-02). All four are recorded in their entries; the contracts are unchanged.

## 2026-12-19: module 008, `clientId` at registration is honoured (behaviour; description only)
- **Decided** under the owner's rule of 2026-12-06 (follow Keycloak and Casdoor); **accepted by the owner, 2026-12-19** ("keep it", after review). `ApplicationCreate.clientId` was in the contract and silently ignored. It is now stored (AS-APP-24). Only a description was added to the schema. **Behaviour change:** a caller that already sent an unusable or used value was answered 201 with another id, and is now answered 422 or 409.

## 2026-12-06: module 006, a platform owner lists another organization's keys (additive)
- **Accepted by the owner, 2026-12-06** (policy direction, then "I accept your recommendation" on the contract in `proposal-platform-tenant-key-list.md`). **Added:** `GET /admin/v1/platform/organizations/{organizationId}/keys` (`listTenantKeys`; optional `purpose`, `state`) with `TenantKeyVersion` (`kid`, `purpose`, `algorithm`, `state`, `activateAt`, `retireAt`, `createdAt`, `revokedAt`) and the **new permission `key.read_tenant`** (platform-owner only; not implied by `key.revoke_tenant` or `key.read`). The organization-scoped `GET .../keys` is unchanged and still answers 404 for another organization. 403 for a platform caller without the permission or not a platform owner, 404 for anyone not acting on the platform and for an unknown organization, 422 for a bad filter. Every call is audited as `key.tenant_list` in the platform trail and the target's; a refusal too. No reason, vault reference or key material is returned. **Deviation from the proposal:** the audit record names the organization and the actor only; it holds no row count or filters (the record holds ids only). OpenAPI diff gate: OK.

## 2026-12-06: module 006, revoking a key of the Platform Organization needs two platform owners (additive)
- **Accepted by:** the owner, 2026-12-06 (G-44: two distinct platform owners, the initiator cannot approve their own request, both identities recorded). The 15-minute window and the use of the existing `approvalId` field are from FR-KEY-004. **Schema accepted by the owner, 2026-12-06** (all fields, error codes and statuses; the approver cannot change the request's `reason` or `signOutEveryone`; the 15-minute window is kept, 24 hours was considered and declined).
- **Added:** response `202` on `revokeKey` with the new schema `PlatformKeyApproval` (`approvalId`, `kid`, `requestedAt`, `expiresAt`). Without `approvalId` a platform owner opens a request (nothing is revoked); a different platform owner repeats the call with `approvalId` and step-up and the key is revoked with the request's reason and `signOutEveryone`. `RevokeRequest.approvalId` was already in the contract (uuid). New error codes: `approval.same_person` (403), `approval.not_found` (404), `approval.expired` and `approval.not_pending` and `approval.already_open` (409). Before this the route let any caller with `key.revoke` revoke a Platform Organization key alone (found 2026-12-06); that is closed. OpenAPI diff gate: OK.

## 2026-12-06: module 006, the open requests to revoke a platform key can be listed (additive)
- **Status:** **accepted by the owner with one change, 2026-12-06** (keep `requestedBy` as a user id; never the reason; pending and unlapsed only; **the caller's own requests are left out**, as they cannot approve them, so the Console shows only actionable requests). Proposed under gap G-44 so that a second owner need not be given the request id by hand. **Added:** `GET /admin/v1/organizations/{organizationId}/keys/revocation-requests` (`listKeyRevocationRequests`; permission `key.revoke` and a platform owner now) with `OpenKeyRevocationRequest` (`approvalId`, `kid`, `requestedBy` user id, `requestedAt`, `expiresAt`, `signOutEveryone`): pending and unlapsed only, and not the caller's own, no reason, no address. 403 for anyone but a platform owner, 404 for any organization but the platform's own. OpenAPI diff gate: OK.

## 2026-12-06: module 006, an open request to revoke a platform key can be cancelled (additive)
- **Status:** **accepted by the owner, 2026-12-06** (any platform owner, the requester included, to correct a mistaken request; step-up; 204/403/404/409 as below). **Added:** `DELETE /admin/v1/organizations/{organizationId}/keys/{kid}/revocation-requests/{approvalId}` (`cancelKeyRevocationRequest`, 204; permission `key.revoke`, step-up). Any platform owner, the requester or another, cancels an open request; 403 for anyone else, 404 for an unknown request or any organization but the platform's own, 409 `approval.not_pending` when it is no longer open. OpenAPI diff gate: OK.

## 2026-12-06: module 006, an encryption key can be revoked (behaviour, no schema change)
- **Status:** proposed under gap G-44; **conditionally approved by the owner on 2026-12-06** (direction approved, exact schema to be reviewed; the owner asked that revoking never destroy). **Revoking only stops the use of a key:** state `Revoked`, the wrapped data key and its vault reference are kept, no `destroyed` event is written (test `Revoking_an_encryption_key_keeps_its_material_and_does_not_destroy_it`). Destruction (state `Destroyed`) is not reachable through this route; it needs its own separately authorized operation and a verified recovery policy, **not built**. `POST .../keys/{kid}:revoke` answered 422 `key.purpose_unsupported` for an encryption key; it now revokes it as for a signing key (a fresh data key takes over in the same transaction). Breaking only for a caller that relied on the 422. What the revoked key sealed becomes unreadable by design.

## 2026-12-06: module 006, a platform owner can revoke another organization's key (no schema change)
- **Status:** proposed under gap G-44; **conditionally approved by the owner on 2026-12-06** (direction; schema unchanged here: request and response are the same). The operation `POST /admin/v1/organizations/{organizationId}/keys/{kid}:revoke` already exists; it now also answers a caller acting on the platform with `platform-owner` for another organization (permission `key.revoke_tenant`, step-up, reason), as `sessions:revoke-all` does. Others still get 404. Request and response unchanged. Keys of the Platform Organization are refused (409 `organization.platform_protected`): their second-approver rule is not built.

## 2026-12-06: module 006, revoking a key can also sign everyone out (additive)
- **Status:** proposed under gap G-44 on the owner's instruction to close the incident gaps; **conditionally approved by the owner on 2026-12-06** (direction approved; the schema is one optional boolean, default false). **Added:** optional `signOutEveryone` (default false) on `RevokeRequest` of `POST .../keys/{kid}:revoke`. FR-KEY-004 already lists "invalidation of dependent sessions/tokens (option)". Needs `session.revoke_all` as well as `key.revoke`. Without the flag nothing changes.

## 2026-12-06: module 011, sign out everyone in an organization (additive)
- **Accepted by:** the owner, 2026-12-06 ("accept", the proposal). **Added:** `POST /admin/v1/organizations/{organizationId}/sessions:revoke-all` (`signOutOrganization`), permission `session.revoke_all`. Gate: OK.

## 2026-12-06: module 011, a user's sessions in the admin API (a response property list relaxed)
- **Accepted by:** the owner delegated the choice on 2026-12-06 ("decide based on Keycloak/Casdoor"). Neither requires device, browser or anomaly fields: Keycloak's `UserSessionRepresentation` requires nothing and carries only the IP address as client context; Casdoor's session carries IP and user agent.
- **Changed:** `Session` no longer requires `device`, `browser` and `unusual` (they are given only when stored, which is not yet). `listUserSessions`, `revokeUserSession` and `revokeAllUserSessions` are described and now built (step-up on the two revocations).
- **Breaking** for a client that relied on those properties; no server ever sent them. **The diff gate answered OK:** it reports a property that becomes required, not one that stops being required.

## 2026-12-03: 008 draft.5, replacing a platform-managed client secret
- **Added (not breaking):** `POST /admin/v1/organizations/{organizationId}/system-clients/{client}:rotate-secret`, permission `platform.client_secret.rotate`. Accepted by the owner on 2026-12-03.

## 2026-12-03: modules 013 and 001, role and reserved-slug saves name the version read (breaking)
- **Accepted by:** the owner, 2026-12-03 ("Required", gap G-41).
- **013** `draft.1` to `draft.2`, **001** `draft.9` to `draft.10`: `If-Match` is required on `PUT role-assignments` and `PUT reserved-slugs` (422 without, 412 when stale); read and save return `ETag`. An empty role set is allowed with `subjectId` in the query.
- **Breaking** for every caller of the two operations. The diff gate answered OK at the time (it missed a header added by `$ref`; fixed as G-43 the same day) and reports it now.

## 2026-12-03: module 008, an application says its sign-out settings (additive)
- **Accepted by:** the owner, 2026-12-03 (gap G-42, "implement first").
- `draft.3` to `draft.4`: `Application` gains `postLogoutUris` and `backchannelLogoutSessionRequired`. Gate: OK.

## 2026-12-03: module 003, the server now enforces `If-Match` on templates (no contract change)
- **Reason:** the contract required it; the server ignored it. **Breaking for a caller that omitted it** (422 now; 412 when stale). The Console already sent it.

## 2026-12-03: module 008, the credential list is described (additive)
- **Accepted by:** the owner, 2026-12-03 (the server had the operation, the contract did not).
- `draft.2` to `draft.3`: `GET .../applications/{appId}/credentials` and `CredentialInfo`, as the server answers (a bare array, never a secret). Gate: OK. No server change.

## 2026-12-03: platform administrators carry a version (002); the key list is the page contract 006 describes
- **Accepted by:** the owner, 2026-12-03.
- **002** (`draft.3` to `draft.4`): `PlatformAdmin` gains `version` (what `If-Match` names); `email` and `createdAt` are sent in the list only and are optional. The server sends all three now. Gate: OK.
- **006:** no contract change. **Server, breaking for a reader of the old answer:** `GET .../keys` answered a bare array and now answers `{items, nextCursor}`.

## 2026-12-03: module 010, `mfa:reset` takes no body
- **Accepted by:** the owner, 2026-12-03. The declared `reason` was never read by the server, and the audit chain holds ids only, so it is not collected.
- `draft` to `draft.1`; request body removed. Gate: OK. No server change.

## 2026-12-03: modules 004 and 013 describe what the server returns; 013 gains reading role assignments
- **Accepted by:** the owner, 2026-12-03 ("yes to all": correct the users and roles contracts, add the read endpoint).
- **004** (`draft.3` to `draft.4`): `User` has no `phone` or `updatedAt`; `email`, `displayName`, `locale`, `timezone`, `attributes` may be null; suspend, activate, deactivate, unlock, restore and archive answer `UserStatus` (`userId`, `status`). Gate: 100 violations, all of these three kinds, not suppressed.
- **013** (`draft` to `draft.1`): `Role` has `parentId` (was `parentRoleId`), no `scope`/`scopeId`, and `id` is not always a UUID; `PUT role-assignments` answers `RoleAssignmentList` (`subjectId`, `roleRef`); request subject types are `user` and `client`. **Added** `GET role-assignments?subjectType&subjectId` (`role.read`). Gate: 16 violations (removed response properties), not suppressed.
- **Server:** only the new GET is a runtime change.
- **Not changed:** `mfa:reset` still declares a `reason` the server does not read (open, `implementation-status.md`).

## 2026-12-03: module 008, the contract now describes what the server returns (breaking in the contract only)
- **Accepted by:** the owner, 2026-12-03 ("Contract follows server").
- **Contract version:** `1.0.0-draft.1` to `1.0.0-draft.2`. No server change: no client could have relied on the removed properties, which were never sent.
- **Changed:** `Application` has `allowedScopes` (was `scopes`), `redirectUris`, `backchannelLogoutUri` and `mfaRequired`, and no `createdAt`/`updatedAt`. `createApplication` answers 201 `CreatedApplication` (`application`, `clientSecret`). `CredentialCreate` takes `overlapHours`; `kind` is no longer required.
- **Gate output** (`openapi-diff`, 26 violations, not suppressed): `response ... property 'scopes' was removed`, `'createdAt'`, `'updatedAt'` on the list, get, patch, activate, deactivate and create responses; on `POST .../applications` 201 also `'id'`, `'clientId'`, `'name'`, `'type'`, `'status'`, `'firstParty'`, `'consentMode'`, `'grantTypes'` (now under `application`). CI comparing a pull request with an older base will report the same.
- **Not checked:** the other response schemas of module 008 against the server.

## 2026-12-03: modules 008 and 012, consent in the authorization flow (additive)
- **Accepted by:** the owner, 2026-12-03 (consent mode on applications; 365 day consent; system clients never recorded).
- **Contract versions:** 008 raised by one draft; 012 `1.0.0-draft` to `1.0.0-draft.1`.
- **Added:** `consentMode` on `ApplicationCreate` (already declared on read and patch, now implemented; 422 `application.consent_mode_invalid`); the `return_url` query parameter and form field of `/auth/consent`, and descriptions.
- **Behaviour without a schema change (module 007):** third-party applications, refused before, now reach a consent screen. `prompt=none` answers `consent_required` when consent is missing.

## 2026-12-01: module 004, the account password operation as built (additive)
- **Accepted by:** the owner, 2026-12-01 (`proposal-password-change.md`, Q2 and Q8).
- **Contract version:** `1.0.0-draft.2` to `1.0.0-draft.3`.
- **Added:** the `403` response of `changePassword`, and its description. The operation had never been implemented.
- **Behaviour without a schema change (module 008):** the scope name `account` is reserved. An application other than an Account Portal client that already has a scope of this name can no longer use it: authorization and token requests for it are refused, and saving the application with it answers 422 `application.account_scope_reserved`.

## 2026-12-01: module 001, password expiry setting (description only)
- **Accepted by:** the owner, 2026-12-01 (`proposal-password-change.md`, spec 004 FR-USR-003).
- **Contract version:** `1.0.0-draft.8` to `1.0.0-draft.9`. The schema is unchanged (`password` already takes additional properties).
- **Behaviour without a schema change:** `settings.password.expiryDays` is accepted (30 to 365) and enforced at password sign-in; it was refused as unknown before. The Platform Organization is refused with `settings.not_supported`. A stored value that is not valid refuses password sign-ins.

## 2026-12-01: module 004, require a password change (additive)
- **Accepted by:** the owner, 2026-12-01 (`proposal-password-change.md`, spec 004 FR-USR-003).
- **Contract version:** `1.0.0-draft.1` to `1.0.0-draft.2`.
- **Added:** `POST .../users/{userId}:require-password-change` (`user.require_password_change`, step-up; 204, 409 `user.no_password`) and the read-only `User.mustChangePassword`.
- **Behaviour without a schema change:** an initial password given at user creation is marked, so the user replaces it at the first sign-in. A client that signs in as such a user with the initial password alone no longer gets a session.

## 2026-11-30: module 001, legal hold (additive)
- **Accepted by:** owner, 2026-11-30 (gap G-36, every recommendation of the erasure proposal; FR-RLM-011).
- **Contract version:** `1.0.0-draft.7` to `1.0.0-draft.8`.
- **Added:** `GET` and `PUT /admin/v1/organizations/{organizationId}/legal-hold` and `POST .../legal-hold:release`, with the schemas `LegalHold` and `LegalHoldChange`. Reading needs `organization.read` **and** a platform caller; setting and releasing need the new permission `organization.legal_hold.manage` (built-in `platform-owner` only), the `platform-owner` role itself and step-up.

## 2026-11-29: module 002, send a platform administrator's invitation again (additive)
- **Accepted by:** owner, 2026-11-29 (gap G-38, the activation fix, which named this operation).
- **Contract version:** `1.0.0-draft.2` to `1.0.0-draft.3`.
- **Added:** `POST /admin/v1/platform/admins/{adminId}/invitation:resend` (`platform.admin.manage`, step-up).
- **Behaviour without a schema change:** `POST .../platform/admins` now mails the invitation, and the administrator becomes `Active` by accepting it. The user invitation operation answers 409 `invitation.platform_admin` for an administrator who has not accepted.

## 2026-11-29: module 001, settings nothing enforces are refused
- **Accepted by:** owner, 2026-11-29 (gap G-26, AS-RLM-18).
- **Contract version:** `1.0.0-draft.6` to `1.0.0-draft.7`. Descriptions only: the schema is unchanged.
- **Behaviour without a schema change, and breaking for a client that used them:** `PUT .../settings` and configuration import answer 422 for a non-default `allowedOrigins`, `recovery`, `email` or `registration.enabled`, for `issuer` (before: silently dropped) and for unknown names (before: stored or dropped).

## 2026-11-28: module 001, password history setting (description only)
- **Accepted by:** owner, 2026-11-28 (the setting and its range, spec 004).
- **Contract version:** `1.0.0-draft.5` to `1.0.0-draft.6`. The schema is unchanged (`password` already takes additional properties).
- **Behaviour without a schema change (module 004):** `settings.password.historyCount` is validated (5 to 24) and enforced. A password chosen anywhere may no longer contain the organization's slug or name (422 `user.password_contains_organization_name`); a reset refuses a recent password. A value stored earlier below 5 counts as 5; one that is not a whole number makes password changes fail until corrected.

## 2026-11-27: module 015, which chain `audit:verify` checks (additive)
- **Accepted by:** owner, 2026-11-27 (their own organization's chain; platform callers may choose the platform chain).
- **Contract version:** `1.0.0-draft` to `1.0.0-draft.1`.
- **Added:** optional query parameter `chain` (`organization`, the default, or `platform`) on `POST /admin/v1/audit:verify`.
- **Described, without a schema change:** how the range is checked, and what `verified`, `anchorMatch` and an absent `firstBrokenEventId` mean.

## 2026-11-26: module 001, what the session lifetime does
- **Accepted by:** owner, 2026-11-26 (both rules of AS-SES-18 and AS-SES-19).
- **Contract version:** `1.0.0-draft.4` to `1.0.0-draft.5`. Description only: the schema is unchanged.
- **Behaviour without a schema change (modules 011 and 007):** `settings.session.absoluteLifetimeMinutes` is now enforced, including for values stored earlier. The token endpoint answers `invalid_grant` for a code or refresh token whose sign-in session is past its lifetime, `offline_access` included. Before, a refresh token worked for 30 days.

## 2026-11-25: module 002, the setup token lasts 30 minutes
- **Accepted by:** owner, 2026-11-25 (FR-PLT-001, AS-PLT-03).
- **Contract version:** `1.0.0-draft.1` to `1.0.0-draft.2`. Description only: the schema is unchanged.

## 2026-11-25: modules 003 and 004, step-up and last-owner protection
- **Accepted by:** owner, 2026-11-25 (G-13 review recommendations).
- **Contract versions:** 003 `1.0.0-draft.2` to `1.0.0-draft.3`; 004 `1.0.0-draft` to `1.0.0-draft.1`.
- **Step-up (300 s) added:** `PUT .../notifications/email`, `PUT .../templates/{key}/{locale}`, `POST .../users/{userId}:deactivate`, `:unlock`, `:archive`. `:suspend` already declared it; the code now enforces it.
- **Behaviour without a schema change:** suspending, deactivating or archiving the last organization owner or platform owner who can sign in is 409 `owner.last_owner`. Removing the owner role or disabling a platform administrator now counts only owners who can sign in.
- **Follow-up for the web agent:** handle the step-up answer on these actions.

## 2026-11-25: module 002, `/setup/owner` may answer 503; behaviour of application registration
- **Accepted by:** owner, 2026-11-25 (G-13 review recommendations).
- **Contract version (002):** `1.0.0-draft` to `1.0.0-draft.1`.
- **Added:** 503 `setup.admin_sign_in_unconfigured` on `POST /setup/owner`.
- **Behaviour without a schema change (modules 008 and 007):** creating or patching an application that signs people in with the `admin` scope is 422 `application.admin_scope_reserved`; deactivating the admin sign-in client is 409 `application.system_managed`; the authorization endpoint answers `invalid_scope`, and the token endpoint `invalid_grant`, for that scope in a user sign-in of any other client (FR-APP-008).
- **Compatibility:** none provided. This removes a way to take over an administrator account.

## 2026-11-25: module 001, replacing the owner address needs step-up
- **Accepted by:** owner, 2026-11-25.
- **Contract version:** `1.0.0-draft.3` to `1.0.0-draft.4`.
- **Change:** `PUT .../organizations/{organizationId}/owner-invitation` has `x-step-up` (300 s); without it the answer is 403 `auth.step_up_required`. `:resend` is unchanged.
- **Follow-up for the web agent:** handle the step-up answer on the replace action.

## 2026-11-25: module 001, `OrganizationCreate.ownerEmail` required; owner-invitation operations (breaking)
- **Accepted by:** owner, 2026-11-25, as the behaviour (FR-RLM-001: creating a normal organization requires `ownerEmail`; resend and replacement until accepted). The shapes below were accepted by the owner the same day.
- **Contract version:** `1.0.0-draft.2` to `1.0.0-draft.3`.
- **Gate output** (previous schema against the current one):
  `POST /admin/v1/organizations request: property 'ownerEmail' became required.`
- **Added:** `PUT .../organizations/{organizationId}/owner-invitation` (body `ownerEmail`) and `POST .../owner-invitation:resend`, both 202 with `OwnerInvitation` (`organizationId`, `status`, `requestedAt`; never the address). `ImportRequest.ownerEmail`, required when `dryRun` is false: a real import creates a normal organization (the gate does not see this rule, because the property is optional in the schema).
- **Compatibility:** none provided. The server answered 422 to `ownerEmail` before, and a creation without it would leave a tenant nobody can administer. The API is a pre-release draft.
- **Follow-up for the web agent:** regenerate the admin-organizations client and add `ownerEmail` to any create or import form.

## 2026-11-25: module 001, `OrganizationCreate.hostname` renamed to `primaryHostname` (breaking)
- **Accepted by:** owner, 2026-11-25. `primaryHostname` is the canonical name; it leaves room for additional hostnames.
- **Contract version:** `1.0.0-draft` to `1.0.0-draft.2`.
- **Gate output** (previous schema against the current one):
  `POST /admin/v1/organizations request: property 'primaryHostname' became required.`
- **Compatibility:** none provided. The server only ever read `primaryHostname`; a request with only `hostname` got 422, so no working client can depend on the old name. The API is a pre-release draft.
- **Follow-up for the web agent (`web/` is theirs, see `AGENTS.md`):** `web/shared/src/api/schema-admin-organizations.ts` and `web/shared/contracts/bundled-admin-organizations.yaml` still say `hostname`; regenerate them. No screen sends the field today.
- **Note:** the Git baseline already contains the new name, so the previous schema is not in history.

## 2026-11-25: module 003, contract corrected to the implementation
- **Accepted by:** owner, 2026-11-25. The OpenAPI body tests keep requests and responses compatible with this file.
- **Contract version:** `1.0.0-draft` to `1.0.0-draft.2`.
- **Changes:** the preview request uses `TemplateWrite` (`PreviewRequest` removed); no `warnings`; `username`, `passwordRef`, `fromName`, `bodyText` nullable; template responses have `isSystem` and `updatedAt` (nullable, not required).
- **Gate output:** not available; the earlier file predates version control.

## 2026-11-25: module 016, report request moved to `POST .../reports` (breaking)
- **Accepted by:** the architect, deciding on the owner's behalf at the owner's request, 2026-11-25.
- **Why:** `POST .../reports/{type}` and `GET .../reports/{reportId}` were the same path template, which the OpenAPI lint rejects.
- **Change:** `POST /admin/v1/organizations/{organizationId}/reports`; `type` moves into `ReportRequest` and is required. `GET .../reports/{reportId}` is unchanged.
- **Contract version:** `1.0.0-draft` to `1.0.0-draft.2`.
- **Compatibility:** none needed: module 016 is not implemented, so no client can call either route.
- **Gate output** (previous schema against the current one):
  `Path /admin/v1/organizations/{organizationId}/reports/{type} was removed.`

## 2026-11-25: module 017, BFF as implemented (additive)
- **Added:** optional query parameter `reauthenticate` on `GET /bff/login` (step-up); response 422 on `GET /bff/callback` (codes `bff.sign_in_invalid`, `bff.sign_in_failed`).
- **Implementation notes:** `GET /bff/user` answers 200 `{"authenticated": false}` without a session; `organization` is the organization id; `capabilities` is not sent (the Console reads `/bff/api/me/capabilities`, FR-CON-002).
- **Module 001:** suspend, archive and delete now answer 409 `organization.platform_protected` for the Platform Organization (the 409 response already exists in the contract).

## 2026-11-25: self-registration (modules 001, 004, 009; additive or relaxing)
- 001: documented the optional setting `registration.selfRegistration` (boolean). Any other type is now refused with `settings.invalid_value`.
- 004: `Register.username` is no longer required: the username of a self-registered user is the email address.
- 009: `/auth/register` and `/auth/verify-email` can answer 404 (registration not allowed).

## 2026-11-25: tenant administration (modules 017, 008, 002, 001; description and behaviour)
- 017: description only: the Console and its BFF are also served, over https, on each tenant's hostname.
- 008: `PUT .../applications/{id}/mfa-policy` with `required: false` on an admin sign-in client answers 409 `application.system_managed`.
- `GET /admin/v1/platform/admins` and `GET /admin/v1/reserved-slugs` now answer 403 `authz.denied` to anyone who is not a platform caller, whatever roles they hold. Both were meant for the platform only.

## 2026-11-26: minimum password length is enforced (modules 001, 004; description and behaviour)
- 001: description only: `OrganizationSettings.password.minLength` is documented as 12 to 128.
- `PUT .../settings` and configuration import with `password.minLength` 10 or 11 now answer 422 `settings.below_platform_ceiling` (they were accepted and had no effect).
- Operations that set a password answer 422 `user.password_too_short` below the organization's minimum, not only below 12.

## 2026-11-28: module 015, audit search as implemented (additive)
- **Accepted by:** the owner, 2026-11-28 (separate `actor` and `target` filters, spec 015 section 9).
- **Added:** optional query parameters `target` and `correlationId` on `GET /admin/v1/organizations/{organizationId}/audit-events` (FR-AUD-003 names the filters; the contract lacked them).
- **Described:** newest first, whole-value filters, 422 for a filter that cannot be applied, no platform records, `ip` absent when unknown or erased; `format: uuid` on `actor` and lengths on the text filters.
- **Contract version:** `1.0.0-draft.1` to `1.0.0-draft.2`.

## 2026-11-29: module 001, owner recovery (additive)
- **Accepted by:** the owner, 2026-11-29 (FR-RLM-009; the operations and field shapes were drafted from it).
- **Added:** `GET`/`POST .../owner-recoveries`, `POST .../owner-recoveries/{recoveryId}:approve`, `GET .../owner-recovery`, `POST .../owner-recovery/{recoveryId}:cancel` and their schemas.
- **Not built yet:** no invitation is sent and no owner is mailed (tasks R005 and R006), so a recovery cannot be completed. *Later the same day R005 was built (owners are mailed at request time; no contract change); R006 is still open.* *R006 and the stack check (R008) were built on 2026-11-29, without a change to these operations.*

## 2026-11-30: module 001, what a hold release does (description and behaviour)
- **Accepted by:** the owner, 2026-11-30 (FR-RLM-013).
- **Described:** after `releaseLegalHold`, nothing of the organization is erased for 7 days (it said: due at once). No path, field or status changed; the OpenAPI diff gate passes.

## 2026-12-02: module 012, the person's own consents through the Account Portal (descriptions only)
- **Accepted by:** the owner asked for all remaining portal sections on 2026-12-02 (FR-CNS-003, AS-CNS-04).
- **Described:** `listMyConsents` and `revokeMyConsent` accept the Account Portal's token. No path, field or status changed. Revoking also ends the application's token families and tokens for that person.
- **Not built:** recording consents from the authorization flow (the consent screen, FR-CNS-001/002), so the list is empty until that slice exists; the admin operations and the report (FR-CNS-003 admin part, FR-CNS-004). Third-party applications are still refused at authorization until then.
- The OpenAPI diff gate reports OK.

## 2026-12-02: module 015, the person's own login history through the Account Portal (additive)
- **Accepted by:** the owner asked for all remaining portal sections on 2026-12-02 (FR-ACC-001, AS-ACC-01); what is shown is **proposed, not yet confirmed**.
- **Added:** `GET /account/v1/login-history` (`listMyLoginHistory`) with `OwnSignIn` and `PageOwnSignIn`: the caller's own `user.sign_in` records, newest first, at most 50, no cursor yet.
- **Proposed rule:** time, outcome, authentication methods and, for a refusal, the fixed reason code. **No client address and no device or place:** the address is personal data with its own retention (module 015) and showing it to the person is a privacy decision the owner has not made.
- The OpenAPI diff gate reports OK.

## 2026-12-02: module 004, the person's own profile through the Account Portal (additive)
- **Accepted by:** the owner asked for all remaining portal sections on 2026-12-02 (FR-ACC-001, AS-ACC-01); which fields a person may edit is **proposed, not yet confirmed**.
- **Added:** `GET /account/v1/profile` (`getMyProfile`) and `PATCH /account/v1/profile` (`updateMyProfile`), with the schemas `OwnProfile` and `OwnProfilePatch`.
- **Proposed rule:** a person edits `displayName`, `locale` and `timezone` only. The username and the email address are shown, not editable: changing an address needs a verification flow the spec does not describe. Any other field is 422 `user.field_unsupported`. No `If-Match`: the service reads the current version and a concurrent change gives 409 `user.stale_version`.
- The OpenAPI diff gate reports OK.

## 2026-12-02: module 010, the person's own authenticator through the Account Portal (additive)
- **Accepted by:** the owner asked for all remaining portal sections on 2026-12-02 (FR-MFA-001, FR-MFA-003, FR-MFA-004); the shape below is **proposed, not yet confirmed**.
- **Added:** `GET /account/v1/mfa` (`getMyMfa`: `totpEnabled`, `recoveryCodesRemaining`, `secondStepPassed`) and `POST /account/v1/mfa/totp:activate` (`activateTotp`: confirm with a code and receive the first ten recovery codes, once). `TotpBegin` also carries `secret` (the key, shown once; the service has no QR library on the approved list yet, so `qrSvg` is not given).
- **Described:** the five existing operations accept the Account Portal's token. `removeTotp` takes the code in an optional body (without one: 422 `mfa.code_invalid`); 403 `account.second_step_required` on remove and regenerate when the session has not passed the second step; 409 `mfa.not_enrolled` on regenerate; 409 `mfa.already_enrolled` on begin.
- **Not as drawn in the draft:** `enrollmentId` is not issued (there is one pending enrolment per person) and so is not required. The first draft response of `confirmTotp` stays 204; the recovery codes come from `activateTotp`, because changing it to 200 is a breaking change.
- The OpenAPI diff gate reports OK.

## 2026-12-02: module 011, the person's own sessions through the Account Portal (additive)
- **Accepted by:** the owner chose sessions as the next portal section on 2026-12-02 (FR-SES-003, AS-SES-04); the 422 `session.current` rule is **proposed, not yet confirmed**.
- **Described:** `listMySessions`, `revokeMySession` and `revokeMyOtherSessions` accept the Account Portal's token (as `changePassword` does). **Added:** 422 `session.current` on `revokeMySession` (the session behind the token cannot be ended there; signing out does that). `device`, `browser`, `location` and `unusual` are not given yet: the module does not store a user agent or address.

## 2026-12-06: module 011, the sign-out of everyone ends token families in the Worker (description only)
- **Accepted by:** the owner, 2026-12-06 (`specs/011-sessions-devices/proposal-sign-out-sweep.md`, compatible alternative).
- **Described:** `signOutOrganization` (and the tenant route): open sessions end at once and back-channel logouts are queued in the request; the token families end within seconds, by the Worker. `tokenFamilies` now counts the families still to be swept when the call returned. No field, status code or type changed. The OpenAPI diff gate reports OK.

## 2026-12-08: module 008, resources link an introspection client; a resource can be read alone (additive)
- **Accepted by:** the owner, 2026-12-08 ("accept all", `docs/requirements/proposal-resource-audiences.md`).
- **Added:** `Resource.introspectionClientId` and `ResourceWrite.introspectionClientId` (string or null); `GET /admin/v1/organizations/{organizationId}/resources/{resourceId}` (`getResource`, `resource.read`, `ETag`), because `updateResource` needs `If-Match` and nothing else gave the version. Descriptions of `identifier`, `scopes` and `sensitive` state the rules (immutable, one resource per scope, reserved scopes, `sensitive` refused). Contract version `1.0.0-draft.6`.
- **Behaviour without a contract change:** `sensitive: true` is answered 422 until reference tokens exist; spec 007: the access token's `aud` comes from the scopes resources own, and `resource` at authorize or token is `invalid_target`.

## 2026-12-14, contract 004: account deletion and data export (accepted with `proposal-account-deletion-export.md`)
Additive: `GET` and `DELETE /account/v1/deletion-request`, `GET /account/v1/data-export/{jobId}`, optional fields `currentPassword` and `code` of `DeletionRequest` (the server requires them), the 202 body `PendingDeletion` and a 422 response.

## 2026-12-23: module 008, an application says whether it requires an assignment (additive)
- **Accepted by:** the owner, 2026-12-23 ("continue and implement all", after the recommendation to accept).
- **Added:** `Application.assignmentRequired` (boolean, always sent). `putAssignmentPolicy` could set it and nothing read it back. No request changed. The OpenAPI diff gate reports OK.

## 2026-12-23: module 005, `acceptInvitation` for units removed (breaking)
- **Accepted by:** the owner, 2026-12-23 ("continue and implement all", after the recommendation to remove it).
- **Removed:** `POST /auth/accept-invitation` (`acceptInvitation`) and its `AcceptInvitation` schema from contract 005. It was never built for units; that path belongs to module 004's account invitation, and unit invitations are accepted on the server-rendered page `/auth/accept-unit-invitation`. No running behaviour changes. The OpenAPI diff gate reports it as breaking; the gate is not suppressed.

## 2026-12-23: module 014, registering and changing an identity provider require step-up
- **Decided by:** the implementation, under the owner's delegation of 014's open points ("implement all"); reversible (`specs/014-oidc-federation/spec.md` section 9).
- **Changed:** `createIdentityProvider` and `updateIdentityProvider` carry `x-step-up` (300 s), as `deleteIdentityProvider` already did. Neither was served before. The OpenAPI diff gate reports OK.

## 2026-12-23: module 014, an administrator sees and removes a user's linked accounts (additive)
- **Decided by:** the implementation, under the owner's delegation of 014's open points; reversible.
- **Added:** `GET /admin/v1/organizations/{organizationId}/users/{userId}/linked-accounts` (`user.read`) and `DELETE .../linked-accounts/{linkId}` (`user.update`, step-up). FR-FED-004 says "user and admin"; the contract had only the account operations.
- **Also added:** `LinkedAccount.displayName`, the provider's name for the screen.

## 2026-12-24: module 014, claim mappers can be read, and replacing them requires step-up
- **Decided by:** the implementation, under the owner's delegation of 014's open points; reversible.
- **Added:** `GET .../identity-providers/{alias}/mappers` (`idp.read`): the contract could replace mappers and not read them. `putIdpMappers` carries `x-step-up` (300 s); it was never served before. A mapper is `{sourceClaim, targetAttribute, mode}`, `mode` being `import` or `sync-on-login`.

## 2026-12-25: module 012, admin consents and report (additive)
- **Decided by:** the implementation, under the owner's delegation; reversible.
- **Added:** `userId` on `Consent` (administrators only; the list could not say whose a consent was), `groupBy` on the consent report, `groupBy` and `truncated` in its response. Report lines are `{id, applicationName?, consents}`.

## 2026-12-26: approval from an existing device (additive, FR-SES-009)
- **Decided by:** the owner's delegation, reviewed 2026-12-26 (`docs/requirements/open-questions.md`, baseline record); reversible.
- **Added:** `POST /account/v1/devices/challenges` (`{deviceId, approverDeviceId}` returns `{challengeId, nonce, expiresAt}`; 60 s, single use) and `POST /account/v1/devices/{deviceId}:approve` (`{approverDeviceId, challengeId, signature}`), both for the caller's own devices. Refusals: `device.approver_invalid` (403), `device.not_found`, `device.proof_invalid`. The signature covers `synvro-device-proof-v1`, `approve`, issuer, person, challenge id, nonce and the target device id, one per line.
- **Not in the OpenAPI document yet:** the routes are `ExcludeFromDescription`, as the other account device routes are. The path `approveFromMyDevice` in `specs/011-sessions-devices/contracts/openapi.yaml` describes a different shape and is to be reconciled before the document is published.

## 2026-12-25: a repeated create does not return the client secret again
- **Decided by:** the implementation, to fix a defect: the client secret was stored in plain text to replay the create for 24 hours (FR-AUD-006, found by the redaction sweep).
- **Changed:** a replay of `POST .../applications` with the same `Idempotency-Key` returns the application with `clientSecret` null. A caller that lost the first response rotates the secret.

## 2026-12-25: module 015, reading and fetching an audit export (additive)
- **Decided by:** the implementation, under the owner's delegation; reversible.
- **Added:** `GET .../audit-events/exports/{jobId}` and `.../content` (`audit.export`). The contract could ask for an export and not collect it.

## 2026-12-25: modules 008 and 006, per-application PKCE and RS256
- **Decided by:** the owner ("add both: per-application PKCE switch and RS256, ES256 default").
- **Added:** `requirePkce` and `idTokenSigningAlg` (`ES256`, `RS256`) on `Application` (both returned, both required in the response), `ApplicationCreate` and `ApplicationPatch`; new codes `application.pkce_required`, `application.signing_alg_invalid`. `keys:rotate` accepts `algorithm: RS256`. Additive.

## 2026-12-26: device approval limited to `existing-device` mode (behaviour), and the challenge route documented (additive)

- **Changed:** `POST /account/v1/devices/challenges` and `.../{deviceId}:approve` answer 403 `device.approval_mode_forbidden` unless the organization's `approvalMode` is `existing-device`. Before, they approved in every mode, against FR-SES-009 ("approval follows `approval_mode`").
- **Changed:** `PUT .../device-policy` accepts `approvalMode: existing-device` (the enum already listed it; it was refused with `device.approval_mode_unavailable`).
- **Added to the document:** `createApprovalChallenge` with `ApprovalChallengeRequest` and `ApprovalChallenge`. This replaces the "Not in the OpenAPI document yet" note above; `approveFromMyDevice` matches what is built.
- **Accepted by:** the owner, 2026-12-26 ("Fix and enable mode").

## 2026-12-26: device readiness report described (FR-SES-011)

- **Changed:** `DeviceReadiness.users` items are now `{userId, username, pendingRequest}` (they were open objects); `total` added, because `users` names at most 1000.
- **Removed:** the `ETag` response header of `getDeviceReadiness`: the report is computed on each call and nothing sends `If-Match` to it. Nothing was built that sent it.

## 2026-12-26: deleting a policy needs step-up (FR-AZ-003)

- **Changed:** `deletePolicy` carries `x-step-up` (300 s), as publishing does: removing a published policy removes an active control. Nothing was built that called it.

## 2027-01-02: module 008, client keys (additive; FR-APP-002, AS-APP-40 to 42)
- **Added:** `POST .../applications/{appId}/keys` (`registerClientKey`, step-up). Keys are listed by `listCredentials` with `kind` `private_key_jwt` and ended by the credential revoke route; `:rotate` does not apply to them. Discovery now lists `private_key_jwt` and its signing algorithms.

## 2027-01-02: modules 001 and 008, token lifetimes (additive; FR-OID-005, FR-APP-004, AS-OID-07)
- **Decided by:** the owner on 2027-01-02: lifetimes can only be shortened.
- **Added:** optional `tokens` on `OrganizationSettings`; `PUT .../applications/{appId}/token-policy` (`putTokenPolicy`, body and response `TokenLifetimes`); `tokenLifetimes` on `Application`. **Behaviour:** nothing changes until a value is set.

## 2026-12-31: module 008, `consentRequired` on a scope (additive; FR-APP-005, AS-APP-09)
- **Decided by:** the accepted scope proposal (`docs/requirements/proposal-scopes.md`, point 4).
- **Added:** `consentRequired` on `Scope` (returned, required in the response) and `ScopeWrite` (optional: absent is false at creation and unchanged at update). **Behaviour:** a flagged scope is put to the person in every consent mode, so an authorization request can now show a screen or answer `consent_required` where it did neither before; only after an administrator sets the flag.

## 2027-01-02: modules 001 and 004, registration approval (additive; FR-USR-002)
- **Added:** `awaitingApproval` on `User`; the description of `registration.requireApproval` in the organization settings. **Behaviour:** nothing changes until an organization switches the setting on.
