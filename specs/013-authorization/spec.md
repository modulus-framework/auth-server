# Feature Specification: Authorization: RBAC and basic ABAC

**Spec ID**: `013-authorization`  
**Release**: R1  
**Status**: Accepted, implementation-ready  
**BRS sources**: §5.10, SEC-016, BR-019, AC-014, AC-015  
**Depends on**: 001, 004, 005  
**Last updated**: 2026-11-20

> Behaviour and constraints only; implementation lives in `plan.md`. Terms follow `docs/requirements/glossary.md`; state names follow `docs/architecture/state-machines.md`.

## 1. Purpose and boundary
Roles, permissions, hierarchy and assignments; control-plane authorisation catalogue and built-in roles; versioned ABAC policy engine with test/publish/rollback and decision logging; evaluation API for resource servers.

- **Owns:** authz
- **Does not own:** anything assigned to another module in `docs/architecture/modules-and-boundaries.md`.

## 2. User stories
### US1 — Administrators are limited by role (P0)
As the platform owner, I want fixed built-in roles with a grant ceiling so that no admin can escalate privileges.
**Independent test:** demonstrable on its own via `quickstart.md` step 1.

### US2 — Application roles in tokens (P0)
As an application developer, I want roles and permissions in tokens so that my API can authorise requests.
**Independent test:** demonstrable on its own via `quickstart.md` step 2.

### US3 — Author, test and publish a policy (P1)
As a security administrator, I want to test a policy against fixtures before publishing so that I do not break access.
**Independent test:** demonstrable on its own via `quickstart.md` step 3.

## 3. Functional requirements
Format: `FR-id` — requirement `⇢ BRS reference`.

- **FR-AZ-001** Roles, permissions, hierarchy, assignments (user/group, scoped organization/org/app), resolution API for token claims (`roles`, `permissions` claims with size guard, and a `groups` claim option). ⇢ §5.10
- **FR-AZ-002** Control-plane authorization (admin catalogue, built-in roles, grant-ceiling rule) enforced in the application-layer pipeline for every command and query. ⇢ SEC-016, BR-019, AB-14
- **FR-AZ-003** ABAC engine per F5: validated schema, deterministic evaluation, time budget, versioned lifecycle (draft/test/publish/rollback), simulation endpoint, decision log. ⇢ §5.10
- **FR-AZ-004** `evaluate` API for resource servers, authenticated with client credentials and an `authz.evaluate` scope, organization-bound, rate-limited. ⇢ §5.10
- **FR-AZ-005** Policies are organization-isolated, and no policy can reference another organization's attributes (validated at publish). ⇢ §5.10 "Prevent cross-organization policy leakage"
- **FR-AZ-006** Application permissions: an organization registers permissions named `<resource>.<action>` (for example `orders.read`) that its applications and roles use. A custom role may hold one; RBAC answers for it as for a catalogue permission, and the grant ceiling applies. An unregistered name held by a role grants nothing. ⇢ §5.10; the contract's permission routes (owner decision 2026-12-27: register resource permissions)

## 4. Acceptance scenarios (Given / When / Then)
Every FR is referenced by at least one scenario (enforced by `scripts/check-spec-completeness.ps1`). Each becomes an automated test, tagged with its FR id, before implementation (Constitution VI).

- AS-AZ-01 [FR-AZ-001] Given role R1 inherits R2 and a group holds R1, when a member requests a token, then permissions of both appear (with size guard) and removal from the group removes them.
- AS-AZ-02 [FR-AZ-001] Given a role hierarchy cycle or depth > 5, when saved, then rejected.
- AS-AZ-03 [FR-AZ-002] Given an organization administrator without user.suspend, when suspending a user, then 403 and the denial is audited.
- AS-AZ-04 [FR-AZ-002] Given an admin holding role R, when granting a permission they do not hold themselves, then rejected (grant ceiling); built-in roles cannot be edited.
- AS-AZ-05 [FR-AZ-003] Given a policy allowing orders.read when subject.department_id equals resource.department_id, when evaluating same-department, then allow; different department, then deny; attribute absent, then deny.
- AS-AZ-06 [FR-AZ-003] Given an explicit deny policy and an allow policy both matching, when evaluated, then deny wins.
- AS-AZ-07 [FR-AZ-003] Given a draft policy failing its fixture tests, when publish is requested, then rejected; after publishing v2 and rolling back, v1 behaviour returns as a new published version and history is immutable.
- AS-AZ-08 [FR-AZ-003] Given a policy exceeding depth/size/time budget, when submitted, then rejected or aborted with deny.
- AS-AZ-09 [FR-AZ-004] Given a resource server token without scope authz.evaluate, when calling evaluate, then 403; a request exceeding the rate limit gets 429.
- AS-AZ-10 [FR-AZ-005] Given a policy referencing a resource attribute marked organization B while evaluated in organization A, when published or evaluated, then it is rejected or ignored and no cross-organization data is used.
- AS-AZ-11 [FR-AZ-001] Given 100 concurrent decision requests after a publish, when the policy-set version changes, then no request uses the superseded policy after the cache TTL (≤ 5 s).
- AS-AZ-12 [FR-AZ-001] Given two holders of `organization-owner` of whom one is not `Active`, when the role is removed from the other, then 409 `owner.last_owner`.
- AS-AZ-14 [FR-AZ-006] Given an administrator with `permission.manage`, when they register `orders.read` and give it to a custom role that a user holds, then the user is allowed `orders.read`; when the role loses it, the user is not; when the key is registered twice, then 409 `permission.key_taken` and nothing is stored.
- AS-AZ-15 [FR-AZ-006] Given a key that is a catalogue permission, a key not of the form `<resource>.<action>`, or `authz.evaluate`, when registered, then 422 `permission.key_invalid` and nothing is stored; a role given a key not registered is refused (422 `role.unknown_permission`); an administrator cannot give a registered key they do not hold (grant ceiling, AS-AZ-04). The organization owner holds every registered key, as it holds every catalogue permission.
- AS-AZ-16 [FR-AZ-006] Given a registered key held by a custom role, when it is deleted, then 409 `permission.in_use` until the role gives it up; after that deletion stores nothing else and the key is refused everywhere.
- AS-AZ-17 [FR-AZ-004] Given an application with scope `authz.evaluate` and a subject holding `orders.read` through a role, when a published policy allows same-department reads and the request names another department, then `deny`; the same department, `allow`; the decision is listed in the decision log with its policy version; the 601st call in a minute gets 429.
- AS-AZ-13 [FR-AZ-001] Given two administrators who read a subject's roles, when both replace them, then the first is stored and the second gets 412 and changes nothing; without `If-Match` 422. An empty set with the subject named removes every role, except an organization's last owner.

- AS-AZ-18 [FR-AZ-001] Given an application allowed the scopes `roles`, `permissions` and `groups`, and a person holding custom role R1 (whose parent is R2) directly and custom role R3 through a group inside another group, when a token with those scopes is issued, then `roles` names R1, R2 and R3, `groups` names both groups, and `permissions` holds only the registered application permissions of those roles.
- AS-AZ-19 [FR-AZ-001] Given a person holding built-in roles or admin catalogue permissions, when a token is issued, then no built-in role name and no catalogue permission appears; an owner's `permissions` holds the registered application permissions, as RBAC answers for them.
- AS-AZ-20 [FR-AZ-001] Given more than 100 values for one of these claims, when a token is issued, then that claim is absent and `claims_omitted` names it; the other claims and the sign-in are unaffected.
- AS-AZ-21 [FR-AZ-001] Given a scope among `roles`, `permissions` and `groups` that was not granted, when a token is issued, then its claim is absent; given the person lost a role or left a group, when the token is refreshed or userinfo is read, then the change is seen.

## 5. Non-functional requirements
Applicable (see `docs/requirements/nfr-catalogue.md`): NFR-SEC-001, NFR-SEC-003, NFR-SEC-004, NFR-OBS-001, NFR-MAINT-001, NFR-PERF-003.

## 6. Security and abuse cases
| Abuse case | Description | Primary controls |
|---|---|---|
| AB-14 | Privilege escalation in admin plane (role self-grant, organization-admin to platform) | Fixed catalogue, grant-ceiling rule (cannot grant more than you hold), built-in roles immutable, step-up |
| AB-02 | Cross-organization token replay (token from organization A accepted by B) | `iss` per organization, audience validation, `kid` organization-bound JWKS, resource-server lib checks `iss` allow-list |

## 7. Edge cases and design notes
- same-department read allowed, different-department denied, absence of attribute denies, explicit deny overrides allow, rollback restores previous behaviour, cross-organization resource attribute ignored.

## 8. Out of scope
- Capabilities assigned to other modules, and R2/R3 items listed in `docs/requirements/release-roadmap.md`.

## 9. Open questions
- None at drafting time.
- **Rules settled while building the engine (2026-12-26), to be confirmed or changed:**
  1. A missing attribute, or one of another type, makes a condition unknown. An `allow` policy applies only when its condition is true; a `deny` policy applies unless it is false, so leaving an attribute out never helps the caller (also through `not` and `ne`).
  2. ABAC narrows RBAC and never widens it. When no policy targets the permission and resource type, the RBAC answer stands; when `allow` policies target them and none applies, the answer is deny.
  3. Limits: depth 8, 100 condition parts, 100 values in a list, 16 KiB, 50 ms. `within` includes its start and not its end, and may cross midnight.
- **As built 2026-12-26 (policy lifecycle), to be confirmed or changed:** a definition's `id` is the policy's key, and the key does not change. A test fixture has the shape of an `evaluate` request plus `name` and `expect` (`allow`, `deny`, `notApplicable`); a failing test returns a `Tested` version to `Draft`. A version is published only from `Tested`; rollback takes a version that was published before. Deleting a policy, with its history, needs step-up.
- **Gap:** the accepted contract has no route that reads a version's definition back.
- **Owner decision 2026-12-27 (asked; option "register resource permissions"):** a resource server's permissions are application permissions registered in this organization (FR-AZ-006) and given to roles, groups or people, so RBAC decides first and ABAC only narrows it, as rule 2 above assumes. Choices made under that decision, **to be confirmed**: a key must not be a catalogue permission, `authz.evaluate` or `*`, is at most 100 characters, and has exactly one dot, and each side starts with a lower-case letter and then holds lower-case letters, digits, `_` or `-`; at most 200 per organization; `applicationId` is optional and is a label only for now: it is not yet checked against the applications module (no contract to check it through); a deletion is refused while a custom role holds the key, so no role keeps a dangling grant; an unregistered name held by a role grants nothing (fail closed).
- **Evaluate (FR-AZ-004), choices to be confirmed (2026-12-27):** the caller is an application of the organization, authenticated by client credentials, whose token carries scope `authz.evaluate` (an ordinary scope the application is given) and audience `synvro-authz`. A token without the scope is 403 `authz.scope_required`; a user's token, or one for another audience, is 403 too; an invalid token is 401. The limit is 600 calls a minute per calling application, counted like the admin API's, refused with 429 and `Retry-After`. The answer is: `deny` when the subject's RBAC permission (`action`) is not held or is unknown; otherwise the published policies decide (deny wins; an allow policy that targets the permission and resource type but does not apply denies; when no policy targets them the RBAC answer stands, rule 2). Every decision is written to the decision log with the subject, action, decision, reasons, policy versions and calling application; no request body or token is kept. **Not built:** sampling of allows (the model's rule); every decision is logged for now.
- **Evaluate's subject (for the `evaluate` API, to be confirmed):** `subject.id` names a person of the organization; its permissions are those of its roles (direct and through groups). An unknown or foreign id has none, so the answer is deny.
- **[NEEDS CLARIFICATION]:** the baseline example orders assurance levels (`context.acr >= "mfa"`), and the product defines no levels (it records `amr`). Until they are defined, ordering a name is rejected; `contains` on `context.amr` tests a method.
- **Token claims (FR-AZ-001, FR-OID-004; G-54; owner decisions 2026-12-28):** claims are given by scope: `roles`, `permissions`, `groups`, only to an application allowed the scope and asking for it. They go in the access token, the ID token and userinfo, and are read fresh at every issue. They carry application data only: names of the organization's custom roles the person holds directly, through groups, or as a parent of those; registered application permissions of those and of built-in roles held; names of the groups the person is in and the groups those are inside. No built-in role name and no catalogue permission. More than 100 values: the claim is left out and its name listed in `claims_omitted`. **Chosen by the implementer, to be confirmed:** values are sorted and without duplicates; a claim with no values is left out; machine clients (client credentials) get none of the three; the three names are reserved and cannot be a resource's scope.

## 10. BRS coverage
| FR | BRS reference |
|---|---|
| FR-AZ-001 | §5.10 |
| FR-AZ-002 | SEC-016, BR-019, AB-14 |
| FR-AZ-003 | §5.10 |
| FR-AZ-004 | §5.10 |
| FR-AZ-005 | §5.10 "Prevent cross-organization policy leakage" |
| FR-AZ-006 | §5.10; owner decision 2026-12-27 |
