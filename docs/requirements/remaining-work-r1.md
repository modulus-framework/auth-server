# Release 1: what is left

Made 2026-12-28 by comparing each Release 1 requirement with test tags and source searches. **No test or Compose check was run for this list.** "Not built" means no code was found for it. It is a list of work, not an order the owner has accepted.

## 0. Start here: CI is not green (stopped by the owner, 2027-01-02)
GitHub run `53286368556` (commit `763bdf4`, attempt 2). `build-test`, `web`, `alert-rules`, `secret-scan` and `openapi-lint` pass. In `compose`, every step before **Identity Console in Chromium** passes; that one fails and the later steps are skipped.

1. **Failing:** `web/e2e/console.e2e.mjs`, step "the tenant owner creates, renames and deletes a resource": the cell `Orders API` never appears. The browser logged a **422** on `/console/#resources`, so the create was probably refused. Cause not investigated: find out whether the script or the product is wrong. Read the log with `gh run view 53286368556 --log-failed`.
2. **Not run since these changes:** the rest of that script, then Device lock in Chromium, Approval from another device, the proxy checks, the production installation, three web instances, runbooks and alert delivery. Expect further failures, one at a time.
3. The browser check reaches the failing step only with Playwright on the Compose stack (`python3 scripts/compose-console-check.py --browser`). The Windows machine used on 2027-01-02 did not have the memory to build the stack.

Also open from the same day: administrators are not mailed when a registration waits for approval (FR-USR-002).

## 1. Integration gaps (what an application notices)
| Requirement | Missing |
|---|---|
| FR-SES-001 | A session stores no `acr`; it is derived from `amr` when a token is issued (`login_hint`, `acr_values` and `acr` were built 2026-12-28) |
| FR-OID-005, FR-APP-004 | Token lifetimes were built 2027-01-02; no per-application sign-in methods or session limits (consent mode per application exists) |
| FR-APP-005 | Scopes are registered and described (built 2026-12-28) and can require consent and map claims (built 2026-12-31) and require permissions (built 2027-01-02); one text per scope, not localised |
| FR-APP-001, FR-APP-002 | `private_key_jwt` with registered keys was built 2027-01-02; a JWKS URI (SSRF-safe fetch, AS-APP-04) was not (deleting was built 2026-12-28, API and Console) |

## 2. Requirements not built
FR-KEY-006 (Data Protection key ring) and FR-CON-003 (organization switcher) are **not needed for Release 1** (owner, 2027-01-02); the reasons are in their specs.

| Module | Requirements |
|---|---|
| 002 platform | FR-PLT-004 settings, ceilings and maintenance mode (feature flags only); FR-PLT-005 health view; FR-PLT-006 statistics; FR-PLT-007 break-glass |
| 004 users | FR-USR-006 email or phone change; FR-USR-007 import and export; FR-USR-008 bulk operations |
| 006 keys | FR-KEY-005 usage report |
| 008 applications | FR-APP-006 usage and history; FR-APP-007 reconciliation job |
| 010 MFA | FR-MFA-005 trusted browser. FR-MFA-006 email code is R1.1 |

## 3. Built in part
| Requirement | Missing |
|---|---|
| FR-USR-001 | Attribute filters on the user list; the 1 M user load target (AS-USR-01) is not measured (search by name, email and status built 2027-01-02) |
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
