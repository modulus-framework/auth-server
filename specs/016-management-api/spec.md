# Feature Specification: Management API and platform services

**Spec ID**: `016-management-api`  
**Release**: R1  
**Status**: Accepted, implementation-ready  
**BRS sources**: §5.20, SEC-012, PLT-014..016  
**Depends on**: 001, 013, 015  
**Last updated**: 2026-11-20

> Behaviour and constraints only; implementation lives in `plan.md`. Terms follow `docs/requirements/glossary.md`; state names follow `docs/architecture/state-machines.md`.

## 1. Purpose and boundary
Cross-cutting API conventions and services: OpenAPI generation and diffing, versioning, authentication and authorisation of the management API, pagination/filter/sort, idempotency, rate limiting, signed webhooks, config export/import contract and report exports.

- **Owns:** api (webhooks, webhook deliveries, idempotency keys, report jobs). Feature flags are stored and served by 002 (`platform.feature_flags`, `/admin/v1/platform/feature-flags`); FR-API-006 and AS-API-08 verify the flag contract end to end but 016 does not write to `platform`.
- **Does not own:** anything assigned to another module in `docs/architecture/modules-and-boundaries.md`.

## 2. User stories
### US1 — Integrate via the API (P0)
As an integrator, I want a documented, versioned REST API authenticated with OAuth so that I can automate administration.
**Independent test:** demonstrable on its own via `quickstart.md` step 1.

### US2 — Receive signed webhooks (P0)
As an integrator, I want signed, retried webhooks so that I can react to identity events reliably.
**Independent test:** demonstrable on its own via `quickstart.md` step 2.

## 3. Functional requirements
Format: `FR-id` — requirement `⇢ BRS reference`.

- **FR-API-001** REST + OpenAPI 3.1 documents generated from code and diffed in CI. Versioned by URL (`/v1`). Deprecation headers and a documented policy. ⇢ §5.20
- **FR-API-002** Authentication via OIDC bearer tokens (admin API) with scopes + control-plane authorization. API keys are **not** provided. Integration credentials are OAuth clients. ⇢ §5.20
- **FR-API-003** Cursor pagination, filtering and sorting on allow-listed fields, `Idempotency-Key` on POST create/transition (24 h window, request-hash match). ⇢ §5.20
- **FR-API-004** Rate limiting (F7) with per-principal and per-organization quotas, usage counters exposed as metrics. ⇢ SEC-012 *(also ⇢ SEC-013)*
- **FR-API-005** Outbound webhooks: per-organization endpoints, event subscriptions, HMAC-SHA256 signature with timestamp, retry with backoff, dead-letter and manual replay, SSRF-safe delivery, secret rotation. ⇢ §5.20
- **FR-API-006** Config export/import contract and platform feature flags API. ⇢ PLT-014/015/016
- **FR-API-007** Reporting endpoints and CSV/JSON export, with PDF via a headless-free .NET PDF library chosen by license review (QuestPDF is **community-license, not OSI**, so it's excluded. Prefer PdfSharp/MigraDoc MIT or generate from HTML via an OSS renderer). ⇢ §12

## 4. Acceptance scenarios (Given / When / Then)
Every FR is referenced by at least one scenario (enforced by `scripts/check-spec-completeness.ps1`). Each becomes an automated test, tagged with its FR id, before implementation (Constitution VI).

- AS-API-01 [FR-API-001] Given a code change altering a response schema, when CI runs, then the generated OpenAPI is diffed and a breaking change fails without a version bump.
- AS-API-02 [FR-API-002] Given an API call without a valid bearer token, with a token for the wrong organization or audience, or without the permission, when processed, then 401/404/403 respectively.
- AS-API-03 [FR-API-003] Given a list endpoint, when called with an unknown sort field or a page size over the maximum, then 422; with cursor paging, then stable ordering without duplicates.
- AS-API-04 [FR-API-003] Given a POST with an Idempotency-Key repeated within 24 h with the same body, when processed, then the original response is returned; with a different body, then 422.
- AS-API-05 [FR-API-004] Given more requests than the quota per principal, when exceeded, then 429 with Retry-After and a metric increment per organization.
- AS-API-06 [FR-API-005] Given a webhook delivery, when received, then it carries timestamp and HMAC-SHA256 signature; a signature older than the replay window is rejected by the sample verifier.
- AS-API-07 [FR-API-005] Given a receiver returning 500, when retries run, then exponential backoff is applied, then dead-letter with a manual replay option; a private-address target is refused.
- AS-API-08 [FR-API-006] Given a feature flag toggled, when read through the API, then all instances observe the change within the cache TTL.
- AS-API-09 [FR-API-007] Given a report request, when completed, then CSV and JSON downloads respect the requester's organization and permissions; PDF generation uses only an approved-license library.
- AS-API-10 [FR-API-004] Given several principals of one organization whose requests together pass the organization's quota (3,000 a minute by default, setting `Protocol:AdminRequestsPerOrganizationPerMinute`, 1 to 1,000,000), when one more request arrives, then 429 `rate_limit.exceeded` with `Retry-After` and a metric increment with `limit="admin_organization"`, whichever principal sent it; another organization is not affected; a request refused by its own principal's limit is not counted against the organization.

## 5. Non-functional requirements
Applicable (see `docs/requirements/nfr-catalogue.md`): NFR-SEC-001, NFR-SEC-003, NFR-SEC-004, NFR-OBS-001, NFR-MAINT-001.

## 6. Security and abuse cases
| Abuse case | Description | Primary controls |
|---|---|---|
| AB-16 | SSRF through federation discovery, webhooks, logo URLs | Egress allow-list/deny private ranges, DNS-rebinding-safe fetcher, size/time caps |
| AB-17 | Webhook forgery/replay | HMAC signature with timestamp, per-endpoint secret, replay window |
| AB-19 | Tenant resource exhaustion (noisy neighbor) | Per-organization rate and quota limits, bounded queries, job fairness |

## 7. Edge cases and design notes
- See scenarios above; add edge cases found during clarification.

## 8. Out of scope
- Capabilities assigned to other modules, and R2/R3 items listed in `docs/requirements/release-roadmap.md`.

## 9. Open questions
- PDF library (needed only for R1.1): **PDFsharp with MigraDoc** (MIT, to be verified at selection) is chosen; QuestPDF and AGPL libraries are excluded. R1 ships CSV and JSON only *(decided by owner delegation 2026-11-20)*.
- **Decided 2026-12-21 (owner accepted the architect's recommendation), per-organization quota (FR-API-004, AS-API-10):** 3,000 admin API requests a minute per organization, counted after the token is accepted and after the principal's own 600, shared between instances in Valkey (half per instance without it, as every limit here); the Platform Organization has the same quota; the number is a setting so an operator can change it; 3,000 is the architect's default, not measured under load (NFR-PERF), and is five principals' worth of the per-principal limit.
- **Decided 2026-12-27, to be confirmed (FR-API-005; the architect recommended it and the owner answered "continue"):** a webhook subscribes to exact event names about an organization's own objects: `application.created|updated|secret_rotated|secret_revoked`, `consent.granted|revoked`, `key.rotated|revoked`, `organization.settings_changed|status_changed`, `role.created|updated|deleted|assigned|unassigned`, `user.created|updated|deleted|locked`. No wildcard; no internal event (provisioning, invitations, recovery, mail).
- **Proposed 2026-12-27, to be confirmed (FR-API-005):** the signature is lower-case hex HMAC-SHA256 over `<Unix seconds>.<body>`; the verifier refuses one more than 5 minutes before or after its clock. The header names are proposed as `Synvro-Webhook-Timestamp` and `Synvro-Webhook-Signature`. Removing a webhook removes its delivery history.
- **Proposed 2026-12-27, to be confirmed (FR-API-005), as built:** at most 20 webhooks per organization; the address is https, without credentials or a fragment, at most 2000 characters, not `localhost` and not a non-public IP; the signing secret is 256 random bits as base64url text, and the HMAC key is that text's UTF-8 bytes; rotation replaces it at once, with no overlap.
- **Proposed 2026-12-27, to be confirmed (FR-API-005, AS-API-07), as built:** 8 attempts with backoff from 30 seconds, four times longer each time, at most 6 hours, then `DeadLettered` and `webhook.delivery_failed`; 10 seconds per call, no redirects; the body is kept 30 days for retries and replay; a `reason` typed by an administrator is left out of the data; a disabled webhook queues nothing and what it had queued waits; `webhook.test` sends an event of that name whatever the webhook subscribes to.
- **As built 2026-12-27 (FR-API-003, AS-API-04):** a key is at most 128 characters, stands for its request for 24 hours, and belongs to the caller and the kind of request: another caller's use of it is `idempotency.key_reuse`. Requests with one key that arrive together run one at a time and get one answer.
- **Decided 2026-12-27, to be confirmed (FR-API-003, AS-API-03; the architect recommended it and the owner answered "continue"):** on the admin and account APIs a list takes a `limit` of 1 to 200, the range of the contracts, and refuses anything else with 422 `request.limit_invalid`; any `sort` is 422 `request.sort_unknown`. Lists that stopped at 100 now give up to 200. Sortable or filterable fields are added only when a consumer needs one.
- **Proposed 2026-12-27, to be confirmed (FR-API-006, AS-API-08), as built in module 002:** `GET` and `PUT /admin/v1/platform/feature-flags` as in module 002's contract; `PUT` replaces the whole set and a flag left out is removed. A key is 1 to 64 characters (a lower-case letter, then letters, digits, `.`, `_`, `-`), a description at most 200, at most 100 flags. The contract declares no `If-Match` and no step-up for `PUT`, so there is none: of two replacements the later wins. Nothing is cached, so every instance sees a change at its next read. No part of the product reads a flag yet.
- **Deferred 2026-12-27, to be confirmed (FR-API-006; the architect recommended it and the owner answered "continue"):** export and import of the *platform's* configuration (PLT-015, PLT-016) waits until there are global settings to export (FR-PLT-004); module 003 already exports and imports an organization.
- **Proposed 2026-12-27, to be confirmed (FR-API-007, AS-API-09), as built:** six reports, each with the permission that reads its data: `user-list` (`user.read`; filter `status`; deleted users left out), `application-list` (`app.read`; `type`, `status`), `session` (`session.read`; no filter), `mfa-factors` (`user.read`; `status`; only users who have or started an authenticator), `key-list` (`key.read`, which no organization owner or administrator holds; `purpose`, `state`), `provider-list` (`idp.read`; `type`). Filters take listed values only; the BRS filters by user, date, application, device or unit are not built. Asking needs `report.request` and downloading `report.read`, and both also the permission to read the data, as the caller holds it then. CSV and JSON. A file is kept 24 hours and can be downloaded once; at most 5 reports of an organization wait or can be downloaded at once; more than 100,000 rows fail the job. It is built from the outbox in the web host. `security-admin`, who could ask for a report and not fetch it, was given `report.read` (decided the same day; to be confirmed).

## 10. BRS coverage
| FR | BRS reference |
|---|---|
| FR-API-001 | §5.20 |
| FR-API-002 | §5.20 |
| FR-API-003 | §5.20 |
| FR-API-004 | SEC-012; SEC-013 |
| FR-API-005 | §5.20 |
| FR-API-006 | PLT-014/015/016 |
| FR-API-007 | §12 |
