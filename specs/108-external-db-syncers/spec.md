# Feature Specification (OUTLINE): Outbound external database syncers

**Spec ID**: `108-external-db-syncers` · **Release**: R2 · **Status**: Outline (not yet specified) · **BRS sources**: BRS-v1.1 A-18 (Casdoor-parity extension) · **Depends on**: 004, 101, 015

> Outline only. Expand into a full spec (stories, EARS requirements, Given/When/Then scenarios) before the release it belongs to starts. Excluded from completeness checks until Status changes.

## Candidate requirements
- Per-organization syncer: read users (and optionally groups) from an external SQL database through a configured query and column mapping, on a schedule, into the organization.
- Supported sources decided at spec time (PostgreSQL, MySQL/MariaDB, SQL Server); read-only credentials as secrets; TLS required.
- Idempotent upsert by external id, deletion policy, dry-run, run history with counts; no external values in logs.
- Egress allow-list (AB-16) governs which hosts a syncer may reach.

## Open questions
- [NEEDS CLARIFICATION: Allowed query shape (fixed templates versus free SQL; free SQL against a customer database is an injection and exfiltration risk).]
- [NEEDS CLARIFICATION: Which database drivers pass the licence allow-list.]
