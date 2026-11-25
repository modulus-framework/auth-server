# Feature Specification (OUTLINE): CAS 3.0 server

**Spec ID**: `204-cas-server` · **Release**: R3 · **Status**: Outline (not yet specified) · **BRS sources**: BRS-v1.1 A-18 (Casdoor-parity extension) · **Depends on**: 007, 008, 009, 011

> Outline only. Expand into a full spec (stories, EARS requirements, Given/When/Then scenarios) before the release it belongs to starts. Excluded from completeness checks until Status changes.

## Candidate requirements
- CAS protocol endpoints (login, validate, serviceValidate, proxy) so legacy CAS clients can use an organization as identity provider.
- Service registry per organization with exact-match service URLs (no wildcards); single logout; attribute release limited to the application scopes.
- Tickets are single-use, short-lived and bound to the service; ticket values never logged.

## Open questions
- [NEEDS CLARIFICATION: Demand check: which target customers still use CAS clients.]
- [NEEDS CLARIFICATION: Own implementation versus an existing library (licence check first).]
