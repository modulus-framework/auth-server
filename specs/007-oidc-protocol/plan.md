# Implementation Plan: OIDC / OAuth 2.0 protocol layer

**Spec**: `specs/007-oidc-protocol/spec.md` · **Status**: Accepted (conditional on spike S1) · **Last updated**: 2026-11-20

## 1. Technical context
.NET 10 / ASP.NET Core minimal APIs, EF Core (writes) + Dapper (reads), PostgreSQL, Valkey, OpenBao, Serilog/OpenTelemetry. Tests: xUnit, Testcontainers, Architecture.Tests, Isolation.Tests. Every package must have an approved entry in `docs/compliance/dependency-inventory.md`.

## 2. Constitution check
| Principle | Compliant? | How / Exception |
|---|---|---|
| I Organization isolation | Compliant (design) | Planned: all tables carry `organization_id` with RLS; handlers resolve `IOrganizationContext`; isolation tests cover every endpoint. |
| II Deny by default | Compliant (design) | Negative-path scenarios exist for every authorisation decision in this module. |
| III OpenIddict boundary | Compliant (design) | OpenIddict packages referenced only by the Protocol module Infrastructure project. |
| IV Secrets | Compliant (design) | Sensitive fields marked `[Sensitive]`; redaction canary tests extended for this module. |
| V Audit atomicity | Compliant (design) | Privileged commands write audit + outbox rows in the same transaction. |
| VI Tests first | Compliant (design) | One tagged test per AS-id; tasks order tests before implementation. |
| VII Contract-first | Compliant (design) | `contracts/` reviewed before implementation. |
| VIII Module boundaries | Compliant (design) | Depends only on Contracts of: 001, 004, 006, 008, 011, 012, 013. |
| IX License gate | Compliant (design) | New packages recorded in the inventory before use. |
| X Simplicity | Compliant (design) | No setting or table without an FR. |
| XI Fail safe | Compliant (design) | Failure-mode table below is tested. |
| XII Observable | Compliant (design) | RED metrics and structured events listed in section 7. |

## 3. Module boundary
- Owned schema: protocol
- Depends on (Contracts): 001, 004, 006, 008, 011, 012, 013 (`IClaimsResolver` for role/group/permission claims, FR-OID-004)
- Events published: `token.issued (ids only)`, `token.revoked`, `refresh_token.reuse_detected`, `authorization.revoked`
- Public contract surface: see `contracts/contracts.md`.

## 4. Data model and migrations
See `data-model.md`. Forward-only expand/contract migrations in the module's own history table.

## 5. Key design decisions
State machines: `docs/architecture/state-machines.md`. ADRs that bind this module: 003, 005
- **Seam:** `IOrganizationProtocolConfiguration` supplies issuer, credentials and endpoints per request from `IOrganizationContext`; its Infrastructure implementation depends on spike S1 (single instance with handlers vs per-organization container).
- **Stores:** custom OpenIddict entities with `organization_id`, composite unique `(organization_id, client_id)`, global filter plus RLS; entity caching disabled or organization-keyed; the pruning job runs per organization.
- **Tokens:** ES256 signed JWT access tokens (no encryption), 10 min default; refresh rotation with reuse detection revoking the family and its session; reference tokens for resources flagged sensitive.
- **Revocation checks (FR-OID-007):** at authorize, token, refresh, userinfo and introspection: application status, user status, session (011 `ISessionReader`), consent (012), device (011), `kid` state; PostgreSQL is read when Valkey is down.
- **Claims (FR-OID-004):** standard claims by scope; role/group/permission claims from `IClaimsResolver` (013) with the size guard; mappers are expression-free.
- **Resource-server helper (FR-OID-009):** `Synvro.ResourceServer` validates with an issuer allow-list, caches JWKS per issuer, and offers `RevocationCheck: None 
- **Sensitive-operation check (FR-OID-010):** `RevocationCheck.Introspect` is implemented; `SessionFeed` is **not** built in R1 (option C of the proposal, an R2 candidate), and the option throws at configuration time rather than silently doing nothing. The helper takes the application's own client credentials, calls `/connect/introspect` on the issuer from its allow-list, requires `active` and the configured `aud`, keeps a positive answer at most 30 seconds and never past `exp` (keyed by a hash of the token, never the token), fails closed on timeout, 5xx or 429. Server side nothing new is built: introspection already refuses ended tokens (tests in step 1 of the proposal, `SignOutGateOnTokens`); open there are a revoked signing key, a suspended organization and a suspended device on the Compose stack. The per-client allowance for introspection is the open clarification in spec section 9.| Introspect | SessionFeed`.

## 6. Security considerations
Abuse cases: AB-02, AB-04, AB-05, AB-06. Step-up and audit requirements follow the spec; secrets handling per Constitution IV.

## 7. Observability
RED metrics per endpoint and organization; structured log events for each state transition; audit events for each privileged command; alert candidates listed in `docs/operations/observability.md`.

## 8. Failure modes
| Condition | Required behaviour | Test |
|---|---|---|
| PostgreSQL unavailable | Readiness fails; requests return 503 problem+json; no partial writes | integration |
| Valkey unavailable | Per ADR-009 (security counters fail closed, read caches fail open) | fault-injection |
| OpenBao unavailable | Cached material until TTL, then 503; never weaker crypto | fault-injection |

## 9. Rollout and rollback
Feature flag for any risky behaviour change; expand/contract migrations so the previous release keeps working during rollout.

## 10. Test strategy
Scenarios `AS-OID-nn` map to tests as follows: domain rules → unit; persistence, RLS and pipelines → integration (Testcontainers); endpoints → contract tests; organization-scoped endpoints → also `Isolation.Tests`; UI → Playwright/axe where applicable. Conformance: OpenID Foundation conformance suite (Basic OP, Config OP, Dynamic-less), plus a test SPA and a confidential web app in `tests/Conformance.Tests`.

## 11. Complexity and exceptions
None recorded.
