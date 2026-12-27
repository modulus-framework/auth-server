# Tasks: Management API and platform services

**Spec**: `spec.md` · **Plan**: `plan.md` · **Regenerated** 2026-11-20 from the accepted spec and plan; re-validate with `/speckit.tasks` if the spec changes. Conventions: `docs/quality/spec-conventions.md` (test before implementation, `[P]` = parallel-safe, each task keeps the build green).

## Phase 1 — Setup
- [x] T001 Create module projects `Synvro.Modules.ManagementApi.{Contracts,Domain,Application,Infrastructure,Api}` from the module template and register in the host. *Done-check:* `dotnet build` and `dotnet test tests/Architecture.Tests`
- [x] T002 Add schema `api` migration skeleton, application-role grants and RLS policy template. *Done-check:* migrations apply on a clean database
- [~] T003 [P] Add Contracts: commands/queries DTOs, integration events from `contracts/contracts.md`. *Done-check:* build

## Phase 2 — Foundational
- [x] T004 Test: RLS returns zero rows when `app.organization_id` is unset and rows of another organization are never visible. *Done-check:* `dotnet test --filter Category=Isolation`
- [ ] T005 Implement entity configurations, repositories and organization-context interceptor wiring. *Done-check:* isolation test passes

## Phase 3 — Requirements (ordered; each FR = test task then implementation task)
- [ ] T006 [P] Test: AS-API-01 `[FR-API-001]`. *Done-check:* tests exist, tagged `FR=FR-API-001`, and fail for the right reason
- [ ] T007 Implement `FR-API-001`: REST + OpenAPI 3.1 documents generated from code and diffed in CI. Versioned by URL (`/v1`). Deprecation he... *Done-check:* `dotnet test --filter "FR=FR-API-001"` green
- [ ] T008 [P] Test: AS-API-02 `[FR-API-002]`. *Done-check:* tests exist, tagged `FR=FR-API-002`, and fail for the right reason
- [ ] T009 Implement `FR-API-002`: Authentication via OIDC bearer tokens (admin API) with scopes + control-plane authorization. API keys are *... *Done-check:* `dotnet test --filter "FR=FR-API-002"` green
- [ ] T010 [P] Test: AS-API-03, AS-API-04 `[FR-API-003]`. *Done-check:* tests exist, tagged `FR=FR-API-003`, and fail for the right reason
- [ ] T011 Implement `FR-API-003`: Cursor pagination, filtering and sorting on allow-listed fields, `Idempotency-Key` on POST create/transitio... *Done-check:* `dotnet test --filter "FR=FR-API-003"` green
- [x] T012 [P] Test: AS-API-05 `[FR-API-004]`. *Done-check:* tests exist, tagged `FR=FR-API-004`, and fail for the right reason
- [x] T013 (per-principal limit and, since 2026-12-21, the organization quota) Implement `FR-API-004`: Rate limiting (F7) with per-principal and per-organization quotas, usage counters exposed as metrics. *Done-check:* `dotnet test --filter "FR=FR-API-004"` green
- [ ] T014 [P] Test: AS-API-06, AS-API-07 `[FR-API-005]`. *Done-check:* tests exist, tagged `FR=FR-API-005`, and fail for the right reason
- [ ] T015 Implement `FR-API-005`: Outbound webhooks: per-organization endpoints, event subscriptions, HMAC-SHA256 signature with timestamp, retry wi... *Done-check:* `dotnet test --filter "FR=FR-API-005"` green
- [ ] T016 [P] Test: AS-API-08 `[FR-API-006]`. *Done-check:* tests exist, tagged `FR=FR-API-006`, and fail for the right reason
- [ ] T017 Implement `FR-API-006`: Config export/import contract and platform feature flags API. *Done-check:* `dotnet test --filter "FR=FR-API-006"` green
- [ ] T018 [P] Test: AS-API-09 `[FR-API-007]`. *Done-check:* tests exist, tagged `FR=FR-API-007`, and fail for the right reason
- [ ] T019 Implement `FR-API-007`: Reporting endpoints and CSV/JSON export, with PDF via a headless-free .NET PDF library chosen by license re... *Done-check:* `dotnet test --filter "FR=FR-API-007"` green

## Final phase — Hardening and checkpoint
- [ ] T020 OpenAPI for this module complete in `contracts/openapi.yaml`; contract tests and breaking-change diff green
- [ ] T021 Add every new organization-scoped endpoint to `Isolation.Tests`
- [ ] T022 Extend redaction canary corpus; verify audit and metrics for every privileged command
- [ ] T023 Run `quickstart.md` end to end on a clean Compose stack (checkpoint)
- [ ] T024 Update `docs/requirements/traceability.csv` status to verified and the dependency inventory

**Slice: bearer authentication (FR-API-002, AS-API-02), built in module 007's Infrastructure (the only place OpenIddict may live).** `/admin/*` requests carrying a bearer token are shown to the OpenIddict server as userinfo requests (`UseProtocol` rewrites the path before authentication and restores it after), so the token is checked against this organization's keys and the token store: forged, expired, revoked or foreign tokens are 401. A valid token needs scope `admin` and audience `synvro-admin` (owner decision, 2026-11-22), a user subject and `auth_time`; otherwise 404. `IAdminCallerAccessor` (Protocol.Contracts) exposes the caller; the Web host turns it into the `ICurrentActor` (`platform_admin` for an active platform administrator in the Platform Organization, otherwise `user`); `BearerStepUpVerifier` replaces the deny-all step-up (amr `mfa`, `auth_time` within 300 s). Access tokens now carry `auth_time` and `amr`. Open: client-credentials callers (integration clients), the HTTP endpoints of 008, 004, 013 and 010, OpenAPI generation, rate limits, idempotency store, webhooks.

**Slice (2026-11-22): client-credentials callers.** A client-credentials token with scope `admin` gets audience `synvro-admin` and a private `synvro_app` claim (application id); the bearer middleware makes it an `AdminCaller` with `IsClient`, the host actor has type `client`, and RBAC reads `subject_type = 'client'` assignments (migration `authz/0002`). Step-up is never satisfied for clients. Test in `AuthorizationCodeTests` (FR-API-002, AS-API-02).

**Slice (2026-11-28): per-principal limit of the admin API (FR-API-004, AS-API-05).** After the bearer token is accepted, `UseAdminBearer` allows one principal (user or client application) 600 requests a minute in an organization, whatever its address; then 429 `rate_limit.exceeded` with `Retry-After` and `synvro_rate_limit_refused_total{limit="admin",organization}`. Requests through the Console's BFF count as the signed-in user. **Open:** per-organization quota, usage counters other than refusals (alert on refusals added 2026-11-29); requests refused with 401 are not limited here.

**Slice (2026-12-21): per-organization quota of the admin API (FR-API-004, AS-API-10).** 3,000 requests a minute for the organization, all principals together, counted after the principal's own 600 (a request refused there is not counted against the organization); `RequestLimits.AdminOrganizationAsync`, called by `UseAdminBearer`; the number is `ProtocolOptions.AdminOrganizationPerMinute`, read from `Protocol:AdminRequestsPerOrganizationPerMinute` (1 to 1,000,000, anything else stops the web host); metric `synvro.rate_limit.refused.total` with `limit="admin_organization"`. Owner accepted the architect's recommendation (spec 016 section 9). Tests: two scenario tests and one options test in `AuthorizationCodeTests.RequestLimits.cs` (the test host sets 700), 4 start-up cases in `HostStartupKeyTests`; swapping the order of the two checks fails the second scenario. **Open:** usage counters other than refusals; the 3,000 is not measured under load (NFR-PERF); requests refused with 401 are not limited here.

**Slice (2026-12-27): foundations of webhooks (T001 to T004, AS-API-06).** Module projects `Synvro.Modules.ManagementApi.*`, registered in the three hosts (the Api project has no endpoint yet). Migration `api/0001`: `api.webhooks` and `api.webhook_deliveries` with forced RLS, a delivery bound to a webhook of its own organization, erasure step `webhooks`. The schema is `api`, as the spec and data model say, not the `platform` of T002's wording. No `api.idempotency_keys`: idempotency is already `core.idempotency_keys` (module 000); `api.report_jobs` comes with the reports. `WebhookSignature` signs and verifies (AS-API-06); **nothing delivers a webhook yet**. T003: event type names only, the commands and DTOs come with the endpoints. T005 open. The management endpoints wait for the event catalogue (spec 9).

**Slice (2026-12-27): webhook management (FR-API-005, part).** Admin API `.../webhooks`: create (secret shown once, `Idempotency-Key`), list (cursor, limit 1 to 200), get (ETag), update (`If-Match`), delete, `:rotate-secret` (step-up); permissions `webhook.read` and `webhook.manage`; audit `webhook.create|update|delete|rotate_secret`. Secrets in OpenBao (`organizations/{id}/webhooks/{wid}`; `synvro-web.hcl` gained `create`, `update` and `delete`). Tests: `WebhookRulesTests`, `WebhookApiTests`. **Open:** delivery, retries and dead letter (T015), `:test`, delivery list and replay (none of these routes exist); the Worker policy needs `read` on the secrets then; contract tests of the bodies (T020); Console screen.

**Slice (2026-12-27): webhook delivery (FR-API-005, AS-API-06, AS-API-07).** The web host's outbox consumer queues one delivery per subscribed, enabled webhook (migration `api` 0002); the Worker signs and sends them through the outbound guard, with retries and dead letter; `:test`, delivery history and `:replay`. The Worker policy gained `read` on the webhook secrets. Tests: `WebhookDeliveryTests`, one more in `WebhookApiTests`, and `scripts/compose-webhook-check.py` on the stack. **Open:** contract tests of the bodies (T020), Console screen, a metric and alert for dead letters, a per-organization delivery quota (AB-19: today a batch of 10 per organization per pass).
