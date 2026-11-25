# Security test plan

Satisfies BRS §13.1. Owner: Security lead · Reviewed at M8 and before every release.

## 1. Production-approval checklist (BRS §13.1)

| Item | Method | Evidence | Milestone |
|---|---|---|---|
| Threat modelling | STRIDE per boundary; abuse cases AB-01…22 mapped to tests | `docs/architecture/threat-model.md`, spec coverage report | M0, refreshed per release |
| OWASP ASVS review | ASVS 4.0.3 L2 (L3 for tokens, keys, sessions); chapter checklist below | Signed checklist | M8 |
| OAuth/OIDC security testing | RFC 9700 (OAuth Security BCP) checklist; OIDF conformance; mix-up, PKCE downgrade, redirect, code/refresh replay tests | Test reports | M3, M8 |
| Cross-tenant penetration test | External or structured attack log: host spoofing, IDOR, token replay across organizations, cache and key-path crossing | Pen-test report, isolation suite results | M8 |
| Dependency vulnerability scanning | OSV/Trivy on every PR; zero critical/high at release | CI reports, SBOM | continuous |
| Secret scanning | gitleaks on every PR and on history | CI reports | continuous |
| Key recovery testing | Quarterly drill using runbook | Drill log | M3, M8 |
| Session and cookie security | Cookie attribute tests, fixation, CSRF, logout propagation | Test report | M4 |
| Rate-limit and brute-force testing | Lockout, OTP, token, reset limits; enumeration timing | Test report | M2, M8 |
| Disaster recovery testing | Full restore drill, RPO/RTO measured | Drill log | M8 |

## 2. ASVS chapter map (where each chapter is satisfied)

| ASVS chapter | Primary controls | Specs |
|---|---|---|
| V1 Architecture | Threat model, module boundaries, ADRs | 000 |
| V2 Authentication | Argon2id, NIST policy, lockout, MFA, recovery | 004, 009, 010 |
| V3 Session management | Server-side sessions, cookie policy, revocation | 011, 009 |
| V4 Access control | Organization guard, RBAC/ABAC, deny by default, admin catalogue | 001, 013 |
| V5 Validation, sanitisation | Input validation, template sandbox, output encoding, CSP | 009, 019 |
| V6 Cryptography | Algorithm allow-list, OpenBao, key lifecycle | 006 |
| V7 Error handling and logging | Problem details, redaction, audit | 000, 015 |
| V8 Data protection | Secrets handling, retention, erasure | 004, 015, ADR-018 |
| V9 Communications | TLS, HSTS, trusted proxies | 021 |
| V10 Malicious code | Supply chain, SBOM, signed images | 000 |
| V11 Business logic | Lifecycle state machines, idempotency, rate limits | all |
| V12 Files and resources | Upload validation, SSRF-safe fetcher | 019, 014, 016 |
| V13 API | OpenAPI, auth on every route, rate limits | 016 |
| V14 Configuration | Fail-fast config, hardening, headers | 000, 021 |

## 3. Cross-tenant penetration scope
- Hostname handling: Host/X-Forwarded-Host spoofing, absolute-URI requests, port and case tricks, IDN homographs, trailing dots.
- Identifiers: all UUID path/query/body ids across every admin and account route; batch and import/export endpoints; webhook and report download ids.
- Tokens: organization A token to organization B resource servers, introspection, userinfo, logout and device endpoints.
- Data paths: cache keys, outbox/job payloads, audit export, OpenBao paths, asset URLs.

## 4. Reporting and remediation
Findings carry severity (CVSS) and an owner; critical/high block release; medium needs an accepted-risk record with expiry; every fix adds a regression test tagged with the abuse case or CVE id.
