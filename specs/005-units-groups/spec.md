# Feature Specification: Units and groups

**Spec ID**: `005-units-groups`  
**Release**: R1  
**Status**: Accepted, implementation-ready  
**BRS sources**: §5.4  
**Depends on**: 004  
**Last updated**: 2026-11-20

> Behaviour and constraints only; implementation lives in `plan.md`. Terms follow `docs/requirements/glossary.md`; state names follow `docs/architecture/state-machines.md`.

## 1. Purpose and boundary
Unit hierarchy within an organization, membership and invitations, groups (nested when enabled), group-based role/application assignment and unit-level policies.

- **Owns:** units
- **Does not own:** anything assigned to another module in `docs/architecture/modules-and-boundaries.md`.

## 2. User stories
### US1 — Unit administrator manages members (P0)
As a unit administrator, I want to invite and remove members and manage groups so that I run my own part of the organization.
**Independent test:** demonstrable on its own via `quickstart.md` step 1.

### US2 — Group-based access (P1)
As an organization administrator, I want to assign roles and applications to groups so that access follows team membership.
**Independent test:** demonstrable on its own via `quickstart.md` step 2.

## 3. Functional requirements
Format: `FR-id` — requirement `⇢ BRS reference`.

- **FR-ORG-001** CRUD units with parent hierarchy (max depth 5 **(proposed)**, acyclic), status, unit administrators. ⇢ §5.4
- **FR-ORG-002** Membership with roles, invitations (email, single-use, expiring, bound to email), removal. A user may belong to multiple units in one organization subject to unit policy. ⇢ §5.4
- **FR-ORG-003** Groups (organization- or unit-scoped), nested groups when enabled in organization settings (cycle prevention, depth ≤ 5), membership resolution cached with invalidation. ⇢ §5.4
- **FR-ORG-004** Group-based role and application assignment. ⇢ §5.4
- **FR-ORG-005** Unit-level security policies (stricter MFA, allowed auth methods) that can only **tighten** organization policy. ⇢ §5.4

## 4. Acceptance scenarios (Given / When / Then)
Every FR is referenced by at least one scenario (enforced by `scripts/check-spec-completeness.ps1`). Each becomes an automated test, tagged with its FR id, before implementation (Constitution VI).

- AS-ORG-01 [FR-ORG-001] Given a hierarchy of depth 5, when creating a 6th level or a cycle, then rejected.
- AS-ORG-02 [FR-ORG-001] Given a unit admin of unit X, when reading unit Y members, then 404.
- AS-ORG-03 [FR-ORG-002] Given an invitation bound to email a@x, when accepted by an account with email b@x, then rejected; a valid invitation is single-use and expires.
- AS-ORG-04 [FR-ORG-002] Given a user in two units of one organization, when unit policies differ, then each unit's policy applies only within that unit.
- AS-ORG-05 [FR-ORG-003] Given nested groups enabled, when group A contains B contains A, then the cycle is rejected; membership resolution is cached and invalidated on change.
- AS-ORG-06 [FR-ORG-004] Given a role assigned to a group, when a user is added or removed, then their effective roles change on the next token and decision.
- AS-ORG-07 [FR-ORG-005] Given an organization policy requiring MFA, when a unit policy tries to disable it, then rejected; a stricter unit policy is accepted and enforced.
- AS-ORG-08 [FR-ORG-001] Given a unit with members, when deleting with strategy block, then 409; with reassign, then members move to the chosen unit.

## 5. Non-functional requirements
Applicable (see `docs/requirements/nfr-catalogue.md`): NFR-SEC-001, NFR-SEC-003, NFR-SEC-004, NFR-OBS-001, NFR-MAINT-001.

## 6. Security and abuse cases
| Abuse case | Description | Primary controls |
|---|---|---|
| AB-03 | IDOR across organizations through admin API IDs | Organization in path, L2/L4 isolation, 404 not 403 for foreign ids |
| AB-14 | Privilege escalation in admin plane (role self-grant, organization-admin to platform) | Fixed catalogue, grant-ceiling rule (cannot grant more than you hold), built-in roles immutable, step-up |

## 7. Edge cases and design notes
- unit admin cannot see other units' members; cycle creation rejected; deleting a unit with members requires explicit strategy (`reassign|remove|block`).

**Unit administrators (decided 2026-12-23; owner: "decide for me", "complete full implementation"; the conservative reading, reversible).**
1. The administration of a unit is its `unit-admin` membership. It covers that unit only, **not the units below it**, and none while the unit is disabled.
2. It gives `unit.read`, `unit.update` (the name only; moving and disabling stay with the organization), `unit.member.manage`, `group.read` and `group.member.manage` (groups of that unit; only members of the unit may be put into them; groups with roles still need `role.assign`). An administrator of another unit reading this one is answered 404 (AS-ORG-02).
3. The built-in role `unit-admin` is not assigned for the organization or a group (`role.not_assignable`); an assignment grants nothing.
4. Making someone a unit administrator needs step-up and holding everything it gives.
5. Not yet given: `user.read`, `session.*` and `device.*` of the catalogue's unit-admin row, until they can be limited to the members of the unit.

**Application assignment (decided 2026-12-23; owner: "complete full implementation").**
1. An application that requires an assignment (`assignment-policy`, permission `app.assign`) serves the members of the groups assigned to it and of the groups inside those. People are assigned through groups only; assignment by role is not built.
2. Checked at the authorization request (`access_denied`, before consent) and at every code and refresh exchange (`invalid_grant`). Access tokens already issued work until they expire. Client credentials are not affected.
3. The platform's own sign-in clients cannot require an assignment.
4. Who may change the members of a group is unchanged, so `group.member.manage` on an assigned group gives and takes access; a unit administrator does so only for members of their unit.

**Unit invitations (decided 2026-12-23; owner: "continue implementation").**
1. An invitation is accepted by a signed-in, `Active` account whose **verified** address is the invited one. An invitation creates no account.
2. Only hashes of the token and address are kept (the data model's `email_enc` is not built: nothing is mailed again from a row). It expires after the organization's invitation lifetime; a new one for the same unit and address replaces the earlier, not within 5 minutes; a unit has at most 200 open.
3. The answer to an invite says nothing about whether an account exists. The mail carries nothing an administrator wrote, the unit's name included.
4. Inviting as `unit-admin` asks what adding one asks, at the time of inviting. Accepting as `member` does not take an administration away.

**Unit policy (decided 2026-12-23; owner: "continue").**
1. A sign-in happens in no unit, so the strictest rule applies: MFA is required of a person when any unit they are a member of, or any unit above it, requires it; a disabled unit still does. **Confirmed by the owner 2026-12-23.** **This reads AS-ORG-04 ("each unit's policy applies only within that unit") strictly**: there is no per-unit sign-in to apply it in.
2. Enforced at the password sign-in, at the authorization endpoint (an earlier session without a second factor signs in again) and at every code and refresh exchange. Access tokens already issued last until they expire.
3. Only `mfaRequired` is built. Allowed authentication methods (part of FR-ORG-005) wait for a second way to sign in (module 014).
4. Changing a policy is for `organization-owner` and `organization-admin` and needs step-up. Under an organization that requires MFA, `mfaRequired: false` is refused (AS-ORG-07).

## 8. Out of scope
- Capabilities assigned to other modules, and R2/R3 items listed in `docs/requirements/release-roadmap.md`.

## 9. Open questions
- None at drafting time.

## 10. BRS coverage
| FR | BRS reference |
|---|---|
| FR-ORG-001 | §5.4 |
| FR-ORG-002 | §5.4 |
| FR-ORG-003 | §5.4 |
| FR-ORG-004 | §5.4 |
| FR-ORG-005 | §5.4 |
