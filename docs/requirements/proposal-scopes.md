# Proposal: scope management (FR-APP-005, the rest)

**Status:** **Accepted 2026-12-28 as written:** the owner answered "decide the best decision", so the recommendations below are taken on the owner's behalf and can be reversed. Spec 008 FR-APP-005 and AS-APP-09, 31 to 33; spec 012 FR-CNS-001, FR-CNS-002; spec 004 FR-USR-005; spec 007 FR-OID-004.

## Already decided by the owner (2026-12-28)
- A scope flagged "consent required" is put to the person **even when the application's consent mode is `implicit`**.
- Claim mappings and scope-to-permission mapping are proposed here, together with the rest.
- Whether a scope must exist before it is used: "decide based on current apps like Casdoor, Keycloak". Point 2 applies that; it is part of what is to be accepted.

## Today
- An application's allowed scopes are free text (letters, digits, `. _ : -`, at most 64). A request for a scope the application is not allowed is already refused with `invalid_scope`.
- A resource owns scope names the same way. There is no scope record, so the consent screen shows a custom scope by its bare name.
- Users have custom attributes, set only by administrators. Nothing puts them into a token.
- The permissions `scope.create`, `.read`, `.update`, `.delete` are in the catalogue with nothing behind them.

## What the two products do
| | Keycloak | Casdoor |
|---|---|---|
| Scope must be defined | Yes: in the realm, then assigned to the client; otherwise `invalid_scope` | Per application; an application with no custom scopes accepts any value, one with some accepts only those |
| Consent text | Set on the client scope | Display name and description per scope |
| Claims | Protocol mappers (user attribute, user property, fixed value and others) | User fields chosen in the token settings |

Sources: [Keycloak server administration](https://www.keycloak.org/docs/latest/server_admin/), [Keycloak on strict scope validation](https://groups.google.com/g/keycloak-dev/c/HnkPTMLCN3g), [Casdoor custom scopes](https://casdoor.ai/docs/application/scopes). Read through search summaries, not tested against either product.

## Proposed behaviour

### 1. A scope record
Per organization: `name` (cannot be changed), `displayName` (at most 100), `description` (at most 500), `consentRequired` (default false), `claims` (point 5), `requiredPermissions` (point 6). One text each, no translations (localisation stays open). Built-in scopes (`openid`, `profile`, `email`, `offline_access`, `roles`, `permissions`, `groups`, `admin`, `account`, `authz.evaluate`) are listed as `builtIn: true` and cannot be created, changed or deleted; `phone` and `address` stay reserved.

### 2. A scope must be registered before it is given to an application or resource
The Keycloak rule. It matches "deny by default", and a typing mistake is refused instead of becoming a new scope.
- Creating or changing an application or resource with a name that is neither built in nor registered: 422 `application.scope_unknown` / `resource.scope_unknown`.
- **Nothing existing breaks:** the migration creates a record (name only) for every name an application or resource already holds.
- **What changes for automation:** a script that invents a scope while creating an application must create the scope first.
- At the authorization and token endpoints nothing changes.

*Alternative:* records stay optional and any name is accepted. Nothing changes for automation, and typing mistakes stay silent.

### 3. Deleting
Refused with 409 `scope.in_use` while an application or resource holds the scope. *(Keycloak removes it from its clients instead; refusing makes the effect on each application explicit.)*

### 4. Consent
- The screen shows `displayName` and `description`, or the name when there is neither.
- A `consentRequired` scope is asked for once, then remembered like any consent, also for first-party and `implicit` applications. The person may refuse it: tokens are issued without it. With `prompt=none` and no approval the answer is `consent_required`.
- A consent that `implicit` mode recorded silently does **not** count as approval. The consent record therefore has to say which scopes the person approved on the screen.
- Setting the flag takes effect at the next authorization request. Refresh tokens already issued go on until they end; an administrator revokes consents to force it sooner.
- Platform system clients and client credentials are unaffected.

### 5. Claim mappings
A scope may add claims to the access token, ID token and userinfo, as the role claims do.

| Kind | Value | For a machine client |
|---|---|---|
| `attribute` | a user attribute, keeping its type (string, number, boolean); absent when the user has none | nothing |
| `constant` | a fixed string, number or boolean | added |

- A claim name is lower-case letters, digits, `_`, at most 64. Every claim the product itself issues and every name starting `synvro` is refused (422 `scope.claim_reserved`), so a mapping can never forge identity, lifetime, organization, roles or permissions.
- One claim name belongs to one scope of the organization (409 `scope.claim_taken`).
- At most 10 per scope and 30 per organization, so tokens stay small.
- **Privacy and privilege:** a mapping releases personal data to applications, and `app-admin` holds `scope.update`. Creating or changing mappings therefore needs a recent sign-in and is audited with the attribute and claim names (never values).
- When users can edit some attributes themselves (the rest of FR-USR-005), only attributes they **cannot** edit may be mapped.

### 6. Scope-to-permission
`requiredPermissions`: a list of at most 20 permission keys. When it is not empty, a person is granted the scope only if they hold at least one of them; otherwise the scope is left out of the grant, with its claims and its audience. Checked at every issue and refresh, so losing the permission removes the scope. Machine clients are not checked: what they may ask for is what an administrator gave the application. This limits which tokens carry a scope; the API still decides what a request may do.

### 7. API, isolation, audit
`GET` and `POST /admin/v1/organizations/{id}/scopes`; `GET`, `PATCH` (with `If-Match`) and `DELETE .../scopes/{name}`. The draft contract has no `GET`; adding it and the new fields is additive. New tables under RLS, erased with the organization, every change audited in the same transaction.

## Order of building
1. Records, registration rule, API, text on the consent screen.
2. The consent flag.
3. Claim mappings.
4. Required permissions.
5. Console screen.

## Decisions needed from the owner
1. Point 2: registration required (recommended), or optional records?
2. Points 5 and 6 as written? In particular: only `attribute` and `constant` kinds, and `requiredPermissions` meaning "at least one".
3. Accept the rest (1, 3, 4, 7) and the order?
