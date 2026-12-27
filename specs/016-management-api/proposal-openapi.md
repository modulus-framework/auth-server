# Proposal: OpenAPI generated from the code (FR-API-001, AS-API-01)

**Status:** Proposed 2026-12-27. Steps 1 to 4 built (the owner said to continue; to be confirmed), except `/docs` and the deprecation headers.

## 1. What is asked
- FR-API-001: OpenAPI 3.1 documents **generated from code** and diffed in CI; versioned by URL (`/v1`); deprecation headers and a documented policy.
- AS-API-01: a code change that alters a response schema fails CI unless the version is raised.
- `contracts.md`: `GET /admin/v1/openapi.json` and `GET /docs`.

`plan.md` section 5 says something else: CI merges the hand-written module contracts and serves the result. A merge of hand-written files cannot meet AS-API-01, because a change to the code does not change them. This proposal follows the spec.

## 2. Where we are (measured 2026-12-27)
The routes of the real web host (Development settings, Account Portal off), compared by method and path with `specs/*/contracts/openapi.yaml`:

| | `/admin/*` | `/account/*` |
|---|---|---|
| Served | 177 | 26 |
| Served and in a contract | 177 | 26 |
| Served, in no contract | 0 | 0 |
| In a contract, not served | 41 | 1 |
| Declares a response type | 0 | 0 |
| Declares a request body type | 74 | 8 |

- **No code change can fail CI today.** The gate compares a pull request's contracts with its base branch. Nothing compares the contracts with the code.
- Every admin and account route is already written down, so the contracts are a usable reference to compare a generated document with.
- The 41 and 1 are operations of requirements that are not built (by module: 002: 10, 008: 8, 004: 6, 011: 4, 006: 3, 019: 3, 020: 3, 010: 2, 016: 2, 018: 1).
- 17 operations are declared by two modules. An aggregate has to pick one, so they are to be settled first.
- No route declares a response type: handlers return `Results.Ok(...)` and similar, some with anonymous objects. A document generated now would have no response schemas, and AS-API-01 would have nothing to compare.

## 3. Proposal
Each step stands on its own and leaves the build green.

1. **Route check (no new package).** A test with the real web host fails when an `/admin` or `/account` route is in no contract. It holds today, so it only has to stay true.
2. **Declare the types.** Module by module, each route states its response and body types (`.Produces<T>()`, `.Accepts<T>()`); anonymous response objects become named records. No behaviour changes. A test lists the routes still without a type, and the list may only shrink. This is most of the work: 203 routes.
3. **Generate and gate.** Add `Microsoft.AspNetCore.OpenApi` (and what it brings, `Microsoft.OpenApi`) after their inventory entries and licence check; neither licence has been checked yet. The generated document is committed under `docs/architecture/api/generated/`; a test fails when the code no longer produces it, and the existing breaking-change gate runs on it in CI. AS-API-01 is met here.
4. **Serve it.** `GET /admin/v1/openapi.json` returns the generated document to a signed-in caller with `api.read`, which the permission catalogue already has. `GET /docs` needs a page renderer, which is another dependency: proposed to wait.

**Deprecation:** write the policy now (how long a deprecated operation stays, and that it is announced with the `Deprecation` and `Sunset` response headers). Build the headers with the first deprecation; nothing is deprecated today.

The hand-written contracts stay as the design surface: a new operation is written there first (Constitution VII). The generated document records what is served.

## 4. To decide
1. **Generated from code, or amend FR-API-001?** Steps 2 and 3 are a change in every module. The cheaper choice is step 1 plus contract tests of the response bodies against the hand-written files, which catches the same breakage only for the responses a test produces. **Recommended:** generate, as the spec says; the cheaper choice leaves an integrator's client at the mercy of test coverage.
2. **Who reads the served document?** **Recommended:** signed-in callers with `api.read`, not anonymous.
3. **`/docs`:** **Recommended:** later.

## 5. Not covered
The protocol endpoints (`/connect/*`, discovery) follow their own standards; the sign-in pages are HTML. Neither belongs in this document.

## Steps 1 and 2 done (2026-12-27)
`RouteContractTests`: every served `/admin` and `/account` route is in a module contract, and declares its success status and body type. The second test is strict: no list of exceptions was needed. The account API routes are no longer marked `ExcludeFromDescription` (the commit of step 2 said so but had removed nothing; it was done with step 3). `.Produces<T>()` is not checked by the compiler, so the declared property names were compared once with the contract schemas (top level only, not nested types, formats or required fields; request bodies not compared).

### Where code and contract differ (for the owner; step 3 will show these and more)
| Route or type | Code | Contract |
|---|---|---|
| `POST /setup/owner` | no `ownerId` | has `ownerId` |
| organization | has `statusReason`, no `settingsVersion` | the reverse |
| organization settings | no `issuer` | has `issuer` |
| device | no `userAgent` | has `userAgent` |
| `POST .../mfa/totp:begin` | no `enrollmentId`, `qrSvg` | has both |
| unit policy | no `allowedAuthMethods`, `sessionMaxMinutes` in the answer | has both |
| credential `:revoke` | `createdAt`, no `secret` | the reverse |
| key version | has `createdAt`, `retiredAt` | neither |
| unit, group, identity provider, email settings | have `rowVersion` (or `createdAt`) | not declared |
| unit and group member add | has `created` | not declared |
| `POST .../users` with `sendInvitation` | answers the user plus `invitation`; the route declares the user only | check in step 3 |

Fields the contract has and the code lacks are either unbuilt behaviour or a contract to correct; neither was changed here.

## Step 3 done (2026-12-27)
`Microsoft.AspNetCore.OpenApi` 10.0.16 (with `Microsoft.OpenApi` 2.13.0, both MIT) in the web host; nothing serves the document yet. It is committed at `docs/architecture/api/generated/openapi.yaml` (203 operations).

What the document does **not** say, so the gate cannot see a change to it: request headers read by hand (`Idempotency-Key`, `If-Match`) and response headers (`ETag`); error responses; permissions and authentication; query values read by hand. The `invitation` part of a created user is missing. Enum-like strings are plain strings.

## Step 4 done (2026-12-27)
`GET /admin/v1/openapi.json` (web host), `api.read`, `ETag`; it describes what this installation serves. Policy: `docs/architecture/api/deprecation-policy.md`, with two open questions (notice period; whether it applies before 1.0). Not built: `GET /docs` (the contract declares it without sign-in; a page needs a renderer, so another package or hand-written HTML) and the deprecation headers (nothing is deprecated).
