# Tasks: OIDC federation

**Spec**: `spec.md` · **Plan**: `plan.md` · **Regenerated** 2026-11-20 from the accepted spec and plan; re-validate with `/speckit.tasks` if the spec changes. Conventions: `docs/quality/spec-conventions.md` (test before implementation, `[P]` = parallel-safe, each task keeps the build green).

## Phase 1 — Setup
- [x] T001 Create module projects `Synvro.Modules.OidcFederation.{Contracts,Domain,Application,Infrastructure,Api}` from the module template and register in the host. *Done-check:* `dotnet build` and `dotnet test tests/Architecture.Tests`
- [x] T002 Add schema `federation` migration skeleton, application-role grants and RLS policy template. *Done-check:* migrations apply on a clean database
- [~] T003 [P] Add Contracts: commands/queries DTOs, integration events from `contracts/contracts.md`. *Done-check:* build

## Phase 2 — Foundational
- [x] T004 Test: RLS returns zero rows when `app.organization_id` is unset and rows of another organization are never visible. *Done-check:* `dotnet test --filter Category=Isolation`
- [x] T005 Implement entity configurations, repositories and organization-context interceptor wiring. *Done-check:* isolation test passes

## Phase 3 — Requirements (ordered; each FR = test task then implementation task)
- [x] T006 [P] Test: AS-FED-01 `[FR-FED-001]`. *Done-check:* tests exist, tagged `FR=FR-FED-001`, and fail for the right reason
- [~] T007 Implement `FR-FED-001`: Register external OIDC IdP (discovery or manual), client auth `client_secret_basic|post` or `private_key_jw... *Done-check:* `dotnet test --filter "FR=FR-FED-001"` green
- [x] T008 [P] Test: AS-FED-02, AS-FED-03, AS-FED-09 `[FR-FED-002]`. *Done-check:* tests exist, tagged `FR=FR-FED-002`, and fail for the right reason
- [x] T009 Implement `FR-FED-002`: Login via IdP (authorization code + PKCE, `state`/`nonce`, issuer and `aud` validation, signature via cache... *Done-check:* `dotnet test --filter "FR=FR-FED-002"` green
- [x] T010 [P] Test: AS-FED-04, AS-FED-05 `[FR-FED-003]`. *Done-check:* tests exist, tagged `FR=FR-FED-003`, and fail for the right reason
- [~] T011 Implement `FR-FED-003`: First-login handling per organization policy: `link-existing-after-verified-email` (requires local verification or... *Done-check:* `dotnet test --filter "FR=FR-FED-003"` green
- [x] T012 [P] Test: AS-FED-06 `[FR-FED-004]`. *Done-check:* tests exist, tagged `FR=FR-FED-004`, and fail for the right reason
- [x] T013 Implement `FR-FED-004`: Link/unlink external accounts (user and admin), refuse unlink of the last credential. *Done-check:* `dotnet test --filter "FR=FR-FED-004"` green
- [x] T014 [P] Test: AS-FED-07 `[FR-FED-005]`. *Done-check:* tests exist, tagged `FR=FR-FED-005`, and fail for the right reason
- [x] T015 Implement `FR-FED-005`: Federation outbound HTTP through the SSRF-safe fetcher with timeouts and size caps. *Done-check:* `dotnet test --filter "FR=FR-FED-005"` green
- [x] T016 [P] Test: AS-FED-08 `[FR-FED-006]`. *Done-check:* tests exist, tagged `FR=FR-FED-006`, and fail for the right reason
- [x] T017 Implement `FR-FED-006`: Identity-provider-initiated claims never override protected local attributes unless mapped explicitly. *Done-check:* `dotnet test --filter "FR=FR-FED-006"` green

## Final phase — Hardening and checkpoint
- [x] T018 OpenAPI for this module complete in `contracts/openapi.yaml`; contract tests and breaking-change diff green
- [x] T019 Add every new organization-scoped endpoint to `Isolation.Tests`
- [~] T020 Extend redaction canary corpus; verify audit and metrics for every privileged command
- [~] T021 Run `quickstart.md` end to end on a clean Compose stack (checkpoint)
- [ ] T022 Update `docs/requirements/traceability.csv` status to verified and the dependency inventory

## Slices

**Slice 1 (2026-12-23): providers can be registered; nobody can sign in with one yet.** Domain rules, schema `federation.identity_providers` with RLS and erasure, admin API (create, read, list, update, delete, `:discover`) with audit and step-up, discovery through the guarded fetcher, client secrets in OpenBao under the organization's folder. Decisions: `spec.md` section 9.

Open at the time of slice 1 (later slices closed some):
- T001: no `Contracts` project yet (nothing outside the module needs one until sign-in).
- T007: `private_key_jwt`, manual configuration, claim mappers and default role or group mapping.
- T014, T015: discovery only; the token and key requests of sign-in come with it.
- T018, T019: mappers and sign-in endpoints are declared and not served.

**Slice 2 (2026-12-23): people can sign in with a registered provider.** `/auth/federation/{alias}/start|callback` (code flow with PKCE, state, nonce, `iss`), ID token checks with cached keys, first-login policy, linking after local sign-in, this organization's second step, linked accounts for the person (`/account/v1/linked-accounts`) and for an administrator, erasure and personal-data steps, the Console's Identity providers page and user tab, the Account Portal's Linked accounts section.

Open:
- T003: the Contracts project holds what the sign-in pages and the account API use; the integration events of `contracts/contracts.md` are not published (nothing consumes them).
- T007: `private_key_jwt`, manual configuration without discovery, and default role or group mapping. FR-FED-001 stays partial.
- T011: a created account gets its address, name and mapped attributes, and no default roles (AS-FED-05 partial).
- T020: audit is covered; the redaction canary corpus has no federation case yet.
- T021: not run. The Compose stack is plain HTTP on a private address, and a provider must be HTTPS; the quickstart needs the TLS setup of `deploy/production`. The sign-in is tested in `Isolation.Tests` against an in-memory provider that signs real tokens.

**Slice 4 (2026-12-24): a real provider.** `scripts/compose-federation-check.py` runs the sign-in against Keycloak over TLS with the outbound guard on, and fixed the reachability probe, which read the key cache and so missed a provider that had just stopped. T021 stays partial: the provider was Keycloak, not a second Synvro organization as `quickstart.md` step 1 says.

T020, 2026-12-24: the redaction case is added (`Nothing_secret_of_a_provider_sign_in_reaches_logs_records_or_pages`; it fails when the client is made to log the ID token). Metrics per command were not checked, so T020 stays partial.

**Slice 3 (2026-12-24): claim mappers.** `GET` and `PUT .../mappers`, schema `federation.idp_mappers`, applied at account creation and at sign-in, Console editor. The Console's Identity providers menu link opened nothing (route id and path differed); fixed, with a test over every route, and the browser check now visits the page.
