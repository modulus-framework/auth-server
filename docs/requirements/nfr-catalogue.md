# Non-functional requirements catalogue

> **Status:** Baseline · **Last updated:** 2026-11-19 · **Source:** spec-pack-plan.md, Part F8
> Values marked *(proposed)* are recommended defaults awaiting owner confirmation (see `docs/requirements/open-questions.md`).

| ID | Requirement | Target **(proposed)** | Verified by |
|---|---|---|---|
| NFR-PERF-001 | Password login (authorize + password verification, no MFA) | p95 < 300 ms server time at **25 logins/s** on the reference sizing (3 web × 4 vCPU) | k6 load |
| NFR-PERF-002 | Token endpoint (code, refresh, client_credentials) | p95 < 150 ms at 200 req/s | k6 |
| NFR-PERF-003 | Local JWT validation (resource-server library) | p95 < 5 ms; < 50 ms incl. cold JWKS fetch | benchmark |
| NFR-PERF-004 | Admin list endpoints, 1 M-user organization, paged 50 | p95 < 500 ms | k6 + seeded DB |
| NFR-PERF-005 | Organization resolution overhead | < 1 ms p95 (cache hit) | micro-benchmark |
| NFR-PERF-006 | SSO authorize (existing session, no password verification) | p95 < 300 ms server time at 100 req/s | k6 load |
| NFR-PERF-007 | Device-lock gate (ADR-019) | p95 < 10 ms with a cache hit; p95 < 30 ms reading PostgreSQL when Valkey is down | micro-benchmark + fault injection |
| NFR-SCAL-001 | Reference capacity | 100 organizations / 1 M users total / 200 token-endpoint req/s sustained (with the login and SSO rates of NFR-PERF-001 and 006 inside that load) / 1 000 token validations/s | load test report |
| NFR-SCAL-002 | Horizontal scaling | N=3 web instances behind proxy, zero shared in-proc state, linear ±20 % | AC-024 |
| NFR-AVAIL-001 | Auth-path availability | 99.9 % monthly on documented HA topology | SLO dashboards |
| NFR-AVAIL-002 | Degraded modes | Valkey down: logins still work (rate-limit fail-closed per ADR-009 limited to strict mode), OpenBao down or sealed: **token issuance stops immediately with 503** (signing keys live only in OpenBao Transit, ADR-006); validation of existing tokens and JWKS never depend on OpenBao | chaos tests |
| NFR-DR-001 | RPO | ≤ 5 min (continuous WAL archiving) | restore drill |
| NFR-DR-002 | RTO | ≤ 1 h full-platform restore incl. OpenBao snapshot | restore drill |
| NFR-DR-003 | Key recovery | Verified quarterly with documented Shamir/unseal ceremony | AC-023 |
| NFR-SEC-001 | ASVS | L2 across the platform, L3 for token/key/session modules | ASVS checklist review |
| NFR-SEC-002 | Dependencies | 0 known critical/high vulns at release, scan on every PR | OSV/Trivy |
| NFR-SEC-003 | Secrets in repo/logs | 0 detections | gitleaks + redaction tests |
| NFR-SEC-004 | Cross-organization | 0 successful cross-organization reads/writes in isolation suite | Isolation.Tests |
| NFR-A11Y-001 | Auth and Account portals | WCAG 2.2 AA | axe-core + manual audit |
| NFR-I18N-001 | Locale support | en at R1, message catalogs and RTL-ready layout, templates per locale | i18n tests |
| NFR-OBS-001 | Telemetry | Every request has trace id + organization id + correlation id, RED metrics per endpoint and organization | dashboard checks |
| NFR-MAINT-001 | Code health | ≥ 80 % line coverage on Domain/Application, 100 % of spec scenarios automated, arch tests green | CI gate |
| NFR-OPS-001 | Upgrade | Zero-downtime rolling deploy with expand/contract migrations, rollback tested | release checklist |
| NFR-LIC-001 | Licenses | 100 % of dependencies on allow-list, SBOM published per release | CI license gate |
| NFR-DATA-001 | Retention | All classes in BRS 9.3 have configurable default and enforced job | integration tests |

Each NFR is verified by the method listed. Targets were confirmed by the owner on 2026-11-20 (D2); NFR-AVAIL-002 was reworded and confirmed on 2026-11-21 after spike S2; BRS §6.2 states its figures are targets, not guarantees. Targets are *(proposed)* until confirmed; BRS §6.2 states its figures are targets, not guarantees.
