# Feature Specification (OUTLINE): Kerberos / SPNEGO single sign-on

**Spec ID**: `203-kerberos-spnego` · **Release**: R3 · **Status**: Outline (not yet specified) · **BRS sources**: BRS-v1.1 A-18 (Casdoor-parity extension); §5.5 · **Depends on**: 009, 010, 106

> Outline only. Expand into a full spec (stories, EARS requirements, Given/When/Then scenarios) before the release it belongs to starts. Excluded from completeness checks until Status changes.

## Candidate requirements
- Integrated Windows authentication through SPNEGO/Negotiate for intranet users, per organization, mapped to a local or synced user.
- Keytab handled as a secret; clock-skew and SPN guidance; fall back to normal sign-in when no ticket is presented.

## Open questions
- [NEEDS CLARIFICATION: Linux hosting requires the system Kerberos libraries; confirm packaging and licences.]
- [NEEDS CLARIFICATION: Is this needed for R3, or does LDAP sync plus federation cover the target customers?]
