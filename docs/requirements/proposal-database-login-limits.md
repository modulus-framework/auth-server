# Proposal: limit what the hosts' database login can do (gap G-39)

> **Status: accepted by the owner 2026-12-01, every recommendation (Q1 to Q4).** The requirement is FR-FND-009 in spec 000 (tasks T023 to T025), which is the text that holds. Follows FR-RLM-013, which covers the erasure path only. **Found while building:** taking over an *existing* administrator by overwriting that user's password hash or e-mail address changes no administrator row, so R2 does not record it.

## 1. What was tested (2026-12-01)
A PostgreSQL migrated by the real migrator (development stack), one organization **under legal hold** with one user, signed in as `synvro_app` (web host and worker). Each statement ran in a transaction that was rolled back.

| Tried | Result |
|---|---|
| Read users with no organization chosen | No rows |
| As `synvro_platform`: read every organization's slug, user e-mail and password hash together | **Accepted** |
| Delete the held organization's user, e-mail and password hash | **Accepted** |
| Overwrite its password hash | **Accepted** |
| Insert an `Active` `platform-owner` row into `platform.platform_admins` | **Accepted** |
| Give a user `organization-owner` by inserting the assignment | **Accepted** |
| Delete `organizations.reserved_slugs` (14 rows) and `core.consumed_events` (empty here) | **Accepted** |
| Update pending rows of `core.outbox_messages` (none were pending) | **Accepted** |
| Truncate a table, delete audit records, disable triggers, alter a table | Refused |

From the code, not tried end to end: platform powers are given to a user **of the platform organization** with an `Active` row (`PlatformRepository.RoleOfAsync`, `BearerActor`). Whoever holds the login can also write such a user and its password hash. MFA and the sign-in path were not tried against such a forged account.

None of the accepted statements on users, roles or administrators leaves an audit record: the database writes its own only for deletion requests, hold releases and erasure (FR-RLM-013).

## 2. What can and cannot be done
- **The root cause stays.** One login serves every organization, and it chooses `app.organization_id` itself. Row-level security protects against a query that forgets its organization, not against whoever holds the login. Changing that means a login per organization or an identity the database can verify. Neither is designed; both change ADR-002. **Not proposed for R1.**
- **Reading cannot be prevented** by anything below: signing people in requires reading e-mails and password hashes. Secrets and private keys are in OpenBao; this proposal did not examine what the hosts' OpenBao tokens can read.
- **Destroying by overwriting cannot be prevented**: the product must update users and credentials.
- **Can:** remove permissions nothing uses, make the most serious forgery visible, and make sure data can be recovered.

## 3. Options
| | Change | Gives | Cost and limits |
|---|---|---|---|
| R1 | Revoke `DELETE` from `synvro_app` on `users.users`, `users.user_emails`, `users.password_credentials`, `apps.applications`, `apps.application_credentials`, `protocol.oidc_applications`, `protocol.oidc_scopes`, `core.consumed_events`; and on `core.consumed_events` from `synvro_platform` | Accounts, passwords and applications cannot be removed by this login. Erasure keeps its own login | **Tried:** with exactly these revoked in the test fixture, all 757 isolation tests passed (then reverted). Also no `DELETE` statement for these tables was found in the code outside erasure. Tests that create their own database did not get the revoke. Overwriting stays possible. A later feature that deletes must add the grant back |
| R2 | The database writes a platform audit record of every insert into `platform.platform_admins` and every change of role, status or user (as for hold releases); the Worker reports recent changes as a metric with an alert | A forged administrator is recorded and can be noticed; the login cannot change or remove stored audit records | Detection only. Fires on legitimate changes too. Alert delivery needs the operator's monitoring |
| R3 | Operator requirement before production: continuous WAL archiving (point-in-time recovery) to storage the hosts cannot write or delete, and one restore drill recorded | The answer to deleted or overwritten data | The runbook text exists with *proposed* values. The repository configures no archiving and holds no drill record. Restoring loses later legitimate changes; restoring one organization has no built tool |
| R4 | Separate logins for web and worker | Narrower grants for each | **Not recommended now.** The web host is the exposed one and needs most of the same writes, including the platform role. Judgement from the code's shape: the grants each host needs were **not** measured |
| R5 | A restrictive rule: no `DELETE` at all for an organization under legal hold | The hold would stop remaining direct deletes | **Not recommended.** Overwriting stays possible, so it is no preservation guarantee, and it would block ordinary actions (removing a role or MFA). A legal hold that must survive a compromised host needs a copy outside the database (R3) |

## 4. Draft requirement (to be numbered on acceptance)
The identity the hosts use for ordinary work holds no permission to delete accounts, password credentials or applications. Every creation or change of a platform administrator is recorded in the platform's trail by the database, independently of the host, and recent changes are reported to monitoring. This does not stop that identity from reading or overwriting data.

- Given that identity, when it deletes an account, an e-mail address, a password credential or an application, then it is refused; the erasing identity still erases them for a started erasure.
- Given a platform administrator row inserted or changed by SQL alone, then the platform's trail has a record of it.

## 5. Questions for the owner
| # | Question | Recommended |
|---|---|---|
| Q1 | Build R1? | **Yes.** Small, no product behaviour or contract change |
| Q2 | Build R2? | **Yes.** A forged platform administrator is the most serious thing found here, and today it leaves no record |
| Q3 | Make R3 a condition for production? | **Yes** |
| Q4 | Accept for R1 that this login can still read and overwrite every organization's data, with no change to ADR-002? | **Yes, as a documented risk**, to be reopened before hosting organizations that do not trust the operator's hosts. It is the owner's risk decision |

If accepted: requirement in the foundation spec (000), plan and tasks, tests first, then deployment and gap documents. Upgrading would require running the migrator.
