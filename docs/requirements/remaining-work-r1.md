# Release 1: what is left

Made 2026-12-28 by comparing each Release 1 requirement with test tags and source searches. **No test or Compose check was run for this list.** "Not built" means no code was found for it. It is a list of work, not an order the owner has accepted.

## 1. Integration gaps (what an application notices)
| Requirement | Missing |
|---|---|
| FR-OID-004 | No custom claim mappers (role, permission and group claims were built 2026-12-28) |
| FR-SES-001 | A session stores no `acr`; it is derived from `amr` when a token is issued (`login_hint`, `acr_values` and `acr` were built 2026-12-28) |
| FR-OID-005, FR-APP-004 | No per-application or per-organization token lifetimes; no per-application sign-in methods, consent mode or session limits |
| FR-APP-005 | Scopes are registered and described (built 2026-12-28) and can require consent (built 2026-12-31); no claim mappings or required permissions (`proposal-scopes.md`); one text per scope, not localised |
| FR-APP-001, FR-APP-002 | No `private_key_jwt` (deleting was built 2026-12-28, API and Console) |

## 2. Requirements not built
| Module | Requirements |
|---|---|
| 002 platform | FR-PLT-004 settings, ceilings and maintenance mode (feature flags only); FR-PLT-005 health view; FR-PLT-006 statistics; FR-PLT-007 break-glass |
| 004 users | FR-USR-006 email or phone change; FR-USR-007 import and export; FR-USR-008 bulk operations |
| 006 keys | FR-KEY-005 usage report; FR-KEY-006 Data Protection key ring (the BFF seals with its own configured key: **owner to say whether this requirement still applies**) |
| 008 applications | FR-APP-006 usage and history; FR-APP-007 reconciliation job |
| 009, 011 | FR-AUT-006 and FR-SES-004 new-device or unusual sign-in notice |
| 010 MFA | FR-MFA-005 trusted browser. FR-MFA-006 email code is R1.1 |
| 017 Console | FR-CON-003 organization switcher (each organization has its own host: **owner to say whether this is still wanted**) |

## 3. Built in part
| Requirement | Missing |
|---|---|
| FR-USR-001 | Search and filters on the user list |
| FR-USR-002 | Registration approval |
| FR-USR-005 | Attribute schema, types, visibility |
| FR-USR-010 | Administrator view of one person's activity |
| FR-ORG-003 | Membership cache; organization setting for nesting |
| FR-ORG-005 | Allowed methods and session length per unit |
| FR-KEY-001, 003 | EdDSA; scheduled activation and expiry |
| FR-KEY-004 | No Valkey deny-list: the database is asked on each request (**deviation to accept**) |
| FR-KEY-007 | Restore tried on the development stack only |
| FR-AUT-002, FR-MFA-004 | Group MFA policy |
| FR-AUT-005, FR-CNS-001, FR-CON-005 | Localisation (English only); theming (019, R1.1) |
| FR-AUT-007, FR-ACC-002 | Recent authentication (`max_age`) in the Account Portal |
| FR-SES-002, 003 | Remember-me; device, browser and location of a session |
| FR-SES-006 | Device policy per unit, group, application or person |
| FR-AUD-001, 004, 005 | User-agent hash; retention by class and partitions; administrator anomalies |
| FR-AUD-003 | Search speed at 10 million records not measured |
| FR-API-003, 006, 007 | Sorting and filters; configuration export and import; other reports and PDF |
| FR-CON-004 | Screens for scopes, policies, devices, consent, platform settings, health |
| FR-CON-006 | Browser suite does not cover every flow of AS-CON-07 |
| FR-FED-001, 003 | Default role and group mapping, `private_key_jwt`, setup without discovery |
| FR-OPS-001 to 005 | A real server, Dokploy, real backup storage, game days (`security-integration-gaps.md`) |

## 4. Not covered by this pass
- The closing tasks of each module (contract complete, isolation tests for every endpoint, redaction corpus, quickstart, traceability status) were left as they were.
- Ticks that were already there (000 to 003, 014, 018, 021) were not re-checked.
- Scenario ids with no tagged test although the feature seems built: AS-AUT-09, 10, 12, 13; AS-OID-09, 15; AS-CON-02, 03, 04, 07; AS-SES-01, 11. They need tags or tests.
- `check-spec-completeness` reports duplicate AS-SES-29 to 31 in spec 011.
