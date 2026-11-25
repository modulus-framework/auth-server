# Feature Specification (OUTLINE): LDAP and Active Directory sync and read-only LDAP facade

**Spec ID**: `107-ldap-directory-sync` · **Release**: R2 · **Status**: Outline (not yet specified) · **BRS sources**: BRS-v1.1 A-18 (Casdoor-parity extension); §5.16 · **Depends on**: 004, 005, 013, 015, 101

> Outline only. Expand into a full spec (stories, EARS requirements, Given/When/Then scenarios) before the release it belongs to starts. Excluded from completeness checks until Status changes.

## Candidate requirements
- Per-organization LDAP/AD connection (LDAPS/StartTLS only), bind credentials kept as secrets, scheduled and on-demand sync of users and groups into the organization.
- Attribute mapping, filters, deletion policy (disable versus remove), conflict rules with locally created users; dry-run report before the first sync.
- Optional password verification against the directory (pass-through bind) without storing the directory password.
- Optional read-only LDAP facade so legacy apps can bind and search an organization (bind through the authentication pipeline, rate limited, no writes).
- Sync runs write audit events and expose counts, never attribute values, in logs.

## Open questions
- [NEEDS CLARIFICATION: LDAP client library and its licence (an MIT client is preferred; GPL/LGPL libraries only as a separate service).]
- [NEEDS CLARIFICATION: Is the LDAP facade in scope for R2, or sync only?]
