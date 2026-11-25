# Synvro Identity Constitution

Version 1.0.0 · Ratified 2026-11-19 · Applies to every spec, plan, task and pull request.

These principles are **non-negotiable**. A plan that violates one must either change or record a justified, time-boxed exception in its `plan.md` "Constitution Check" table (and in `docs/architecture/adr/`).

Keywords **MUST / MUST NOT / SHOULD** follow RFC 2119.

---

## I. Organization isolation is enforced below the business logic
Organization (tenant) isolation MUST be enforced by layers that handlers cannot forget: request-scoped `IOrganizationContext`, EF global query filters, a Dapper helper that injects `organization_id`, and PostgreSQL row-level security, all failing **closed** when the context is missing. No handler, endpoint or job MAY read an organization identifier from a request body.
**Checked by:** `Isolation.Tests` (every organization-scoped endpoint replayed cross-organization), architecture test forbidding `IgnoreQueryFilters` outside `PlatformScope`, RLS zero-rows test. *(AB-01..03, 19; BRS §4, BR-004..006, SEC-011)*

## II. Deny by default
Authorization, redirect URIs, CORS origins, scopes, grant types, audiences, federation linking and egress MUST be denied unless explicitly allowed. Absence of data (attribute, policy, registration) MUST yield *deny*. Policies may only tighten what the platform ceiling allows.
**Checked by:** negative-path scenarios required in every spec; policy-engine property tests.

## III. OpenIddict is the protocol engine; Synvro is the IAM platform
OAuth 2.0/OIDC protocol mechanics belong to OpenIddict. Users, organizations, units, authorization, MFA, sessions, federation, audit and key *lifecycle* belong to Synvro. OpenIddict entities MUST NOT become the user or unit model, and OpenIddict packages MUST be referenced only from the Protocol module's Infrastructure project.
**Checked by:** architecture tests (package-reference rules). *(BRS Boundary 1/2, §7.3)*

## IV. Secrets never leave their vault in cleartext
Signing/encryption private keys, client secrets, recovery codes, TOTP seeds, refresh/access tokens and passwords MUST NOT be returned by APIs, written to logs, traces, audit records, exceptions or notification history. Client secrets are shown exactly once. Sensitive types are marked `[Sensitive]` and redacted centrally.
**Checked by:** redaction canary-corpus tests in logs/audit/traces, gitleaks in CI, API contract tests asserting no secret fields in responses. *(BR-010, BR-018, BR-025)*

## V. Every privileged action is audited — atomically
Any state change reachable through the admin or account plane, and every security-relevant authentication event, MUST write an audit event in the **same transaction** as the change (transactional outbox for downstream effects). Audit rows are append-only and hash-chained.
**Checked by:** per-command audit test (exactly one event; rollback removes it); audit verify endpoint. *(BR-014, SEC-017)*

## VI. Tests come from the spec, and come first
Every Given/When/Then acceptance scenario in `spec.md` MUST have an automated test written before the implementation it verifies. A feature is not done while any of its scenarios is untested.
**Checked by:** `scripts/check-spec-completeness.ps1` (FR→scenario) and CI test-tag coverage (`[Trait("FR","FR-…")]`).

## VII. Contract-first APIs
HTTP APIs are defined in `specs/NNN/contracts/` (OpenAPI 3.1) before implementation. Errors use RFC 9457 problem details. Breaking changes are detected in CI and need a version bump.
**Checked by:** OpenAPI lint + breaking-change diff + contract tests.

## VIII. Modular monolith, enforced
A module MAY depend only on another module's `Contracts` assembly. Each module owns its PostgreSQL schema; no cross-schema foreign keys; cross-module side effects use integration events via the outbox, never in-transaction calls.
**Checked by:** ArchUnitNET/NetArchTest suite in `tests/Architecture.Tests`. *(BRS §7.1)*

## IX. License gate
No dependency MAY be added without an approved entry in `docs/compliance/dependency-inventory.md` and a license on the allow-list in `docs/compliance/license-policy.md`. No feature MAY require a commercial component. Copyleft components (e.g. AGPL Grafana) run as separate, unmodified services only.
**Checked by:** CI license gate + SBOM (CycloneDX) per build. *(BRS §2, AC-025)*

## X. Simplicity and traceability
No abstraction, setting, option or table without a requirement ID that needs it. Every requirement traces BRS-ID → FR-ID → scenario → test (`docs/requirements/traceability.csv`). Speculative generality is a defect.
**Checked by:** traceability script; review checklist.

## XI. Fail safe, degrade explicitly
Dependencies fail in documented ways (ADR-009, NFR-AVAIL-002): security counters fail closed, read caches fail open, key operations never fall back to weaker crypto. Every failure mode of a module is listed in its `plan.md`.
**Checked by:** chaos/fault-injection integration tests for Valkey, OpenBao, SMTP and PostgreSQL outage.

## XII. Observable by default
Every request carries trace id, correlation id and organization id; RED metrics exist per endpoint and per organization; security-relevant events are structured and alertable.
**Checked by:** observability integration test; dashboard/alert rules reviewed in PR.

---

## Governance

- **Amendments:** by ADR + version bump of this file; all open `plan.md` files re-run their Constitution Check.
- **Exceptions:** allowed only with a written rationale, an owner and an expiry date, recorded in the plan's "Complexity & Exceptions" table.
- **Precedence:** Constitution > ADRs > `docs/architecture/*` > module `plan.md` > `tasks.md`. If a spec conflicts with a higher document, the higher document wins and the spec is fixed.
