# Test strategy

## 1. Principles
- **Spec-derived:** every `AS-…` scenario in a spec is an automated test, tagged with its requirement (`[Trait("FR","FR-RLM-001")]`, `[Trait("AS","AS-RLM-01")]`). A scenario without a test blocks the module's Definition of Done.
- **Test first:** test tasks precede implementation tasks in `tasks.md`.
- **Real dependencies:** integration tests use Testcontainers (PostgreSQL, Valkey, OpenBao, a mail catcher). No in-memory database substitutes for RLS or migrations.
- **Negative paths are first-class:** deny-by-default behaviour, cross-organization access and abuse cases (AB-nn) have dedicated tests.

## 2. Test layers

| Layer | Scope | Tooling | Runs |
|---|---|---|---|
| Unit | Domain rules, state machines, policy engine, validators | xUnit, FluentAssertions-style asserts (licence-checked), property tests for the policy engine | every commit |
| Architecture | Module boundaries, OpenIddict reference rule, `IgnoreQueryFilters` rule, no secrets in logging | NetArchTest or ArchUnitNET | every commit |
| Integration | Handlers, EF/Dapper, RLS, outbox, jobs, OpenBao/Valkey interaction | xUnit + Testcontainers | every commit |
| Contract | OpenAPI conformance of every endpoint; breaking-change diff | Schemathesis-style fuzz or generated contract tests; OpenAPI diff tool | every PR |
| Isolation | Every organization-scoped endpoint replayed with organization B credentials against organization A resources | custom `Isolation.Tests` fixture | every PR (gate) |
| Redaction | Canary secrets through all modules; assert absent from logs, traces, audit, notifications | custom corpus test | every PR (gate) |
| Conformance | OpenID Foundation suite (Basic OP, Config OP), test SPA and confidential client; SCIM (R2); SAML (R3) | OIDF conformance suite, Playwright | nightly + release |
| End-to-end | Console, Account Portal, auth pages | Playwright, axe-core | nightly + release |
| Performance | NFR-PERF/SCAL targets | k6 or NBomber | weekly + release |
| Resilience | Valkey, OpenBao, PostgreSQL, SMTP outages; instance kill | fault injection in Compose | nightly + release |
| Security | SAST, dependency/vuln scan, secret scan, DAST baseline, ASVS review, pen-test | CodeQL or equivalent OSS SAST, OSV/Trivy, gitleaks, OWASP ZAP baseline | PR / weekly / release |

## 3. Acceptance criteria mapping (BRS §13)

| AC | Verified by | Gate |
|---|---|---|
| AC-001 | AS-RLM-01, 03, 05 | M1 |
| AC-002 | `Isolation.Tests`, AS-RLM-14 | M1 (continuous) |
| AC-003 | AS-RLM-08 | M1 |
| AC-004–009 | AS-OID-01, 02, 13, 14, 04, 12 + OIDF suite | M3 |
| AC-010, 011 | AS-USR-03/04, 07/08 | M2 |
| AC-012 | AS-MFA-01…04 | M4 |
| AC-013 | passkey spec (R2) | R2 |
| AC-014, 015 | AS-AZ-03/04, 05/06 | M5 |
| AC-016 | AS-SES-04 | M4 |
| AC-017 | AS-FED-02/04 + live tests against Google, Entra ID, second Synvro | M6 |
| AC-018 | AS-KEY-03 under load | M3 |
| AC-019 | AS-OID-10, AS-KEY-05 | M3 |
| AC-020 | AS-AUD-01 across all privileged commands (generated from the command catalogue) | M2 (continuous) |
| AC-021 | SCIM spec (R2) | R2 |
| AC-022 | SAML spec (R3) | R3 |
| AC-023 | AS-KEY-09, AS-OPS-02 drills | M8 |
| AC-024 | AS-OPS-05 | M8 |
| AC-025 | AS-FND-08 + dependency inventory review | M0 (continuous) |

## 4. The isolation suite (design)
- A registry enumerates every route tagged organization-scoped (from OpenAPI + endpoint metadata). CI fails if an organization-scoped route is not in the registry.
- Fixture creates organizations A and B with equivalent data. For each route the suite calls it as a legitimate admin of B targeting A's resource ids, as an end user of B, and with B's service credentials. Expected: 404 (preferred) or 403, and no side effects.
- A second pass removes the organization context deliberately (jobs and handlers) to verify fail-closed behaviour.

## 5. Test data and environments
- Seed builders create organizations, users, apps and policies; no shared mutable fixtures across tests; unique organization per test class.
- Environments: local Compose; CI ephemeral; staging mirroring HA topology for performance, resilience and DR drills.
- Time is injected (`IClock`) for expiry tests; no sleeps.

## 6. Quality gates
CI blocks merge on: build, unit, arch, integration, contract, isolation, redaction, licence gate, vuln scan, secret scan, OpenAPI diff, spec-completeness script. Coverage target ≥ 80 % line coverage on Domain/Application (NFR-MAINT-001) and 100 % of scenarios automated.

## 7. Flaky tests
A test that fails nondeterministically is quarantined within one day with an owner and a fix date; quarantined tests never cover security gates.
