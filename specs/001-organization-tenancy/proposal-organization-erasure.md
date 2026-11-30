# Proposal: erasing a deleted organization

**Status:** **Accepted** by the owner on 2026-11-30 with every recommended answer. Kept as the record of what was found and of the questions; the requirements are FR-RLM-010 to FR-RLM-012 in `spec.md`, which govern.
**Covers:** gap G-36, AS-RLM-07, the organization part of ADR-018. **Not covered:** deleting one user (FR-USR-009, not built) and retention schedules of living organizations (FR-AUD-004, NFR-DATA-001).

## 1. Already decided
| Decision | Source |
|---|---|
| `PendingDeletion` has a grace period (30 days) with restore possible; then a job removes data, **keys last**, and writes a tombstone. The slug stays reserved (365 days) | `state-machines.md`; both periods confirmed in `spec.md` section 9 |
| Given the grace period has elapsed, data and keys are destroyed, a tombstone remains and the slug stays reserved | AS-RLM-07 |
| The purge runs from the Worker, **off by default** | Owner, 2026-11-29. Given before the second finding of section 2 was known |
| Audit records refer to ids, not personal data; legal hold overrides deletion | ADR-018, A-11 |
| Deleting a Transit key "is an **operator-only step** (`deletion_allowed`), irreversible and audited" | ADR-006. See Q3: `state-machines.md` has the job destroy keys |

## 2. What exists today
Read from the code, migrations and OpenBao policies on 2026-11-30. Database privileges come from the migration files, **not** from querying a running database.

- `OrganizationPurgeJob` is called by tests only.
- The purge writes the tombstone, publishes `organization.deleted` and removes module 001's rows (`organizations`, `organization_domains`, `provisioning_runs`, `owner_invitations`, `owner_recoveries`).
- **No module consumes `organization.deleted`.** Everything else would stay, belonging to an organization that no longer exists.
- Legal hold is not built (`audit.retention_policies` is only in the data model).
- The Worker's OpenBao policy cannot delete anything. Neither can the web host's.

### 2.1 Inventory
"Can delete today" means a database role holds `DELETE`, directly or through a cascading foreign key.

| Where | What it holds | Can delete today | Proposed |
|---|---|---|---|
| `organizations`: the five tables above | Name, hostnames, settings; **owner and recovery email addresses**, recovery reason and ticket | Yes (platform role) | Erase |
| `organizations.organization_tombstones`, `reserved_slugs` | Id, slug, hostnames, dates | n/a | Keep (Q6) |
| `users.users`, `user_emails`, `password_credentials`, `known_browsers`, `password_history`, `lockout_notices` | **Personal data, password hashes** | Yes (the last three by cascade or grant) | Erase |
| `users.password_reset_tokens`, `invitation_tokens`, `registration_tokens` | Token hashes, **email addresses** | **No.** Their foreign key to `users` does not cascade, so they also block deleting the users | Erase |
| `mfa` (3 tables) | **Sealed authenticator secrets**, recovery code hashes, challenges | Yes | Erase |
| `sessions.sessions` | Session token hashes | **No** | Erase |
| `bff.sessions` | Console sessions, with their payload | Yes | Erase |
| `apps` (5 tables) | Clients, secret hashes, addresses | Yes (some by cascade) | Erase |
| `protocol.oidc_*` (4), `backchannel_logout_deliveries` | Authorizations, token entries and payloads, signed logout tokens | Yes | Erase |
| `protocol.consumed_tokens` | Used token ids | **No** | Erase |
| `authz` (3 tables) | Roles and assignments | Yes | Erase |
| `notify` (4 tables) | SMTP settings, templates, delivery history, **sealed unsent messages** | **No** | Erase |
| `keys.key_versions`, `key_events` | Public keys, wrapped data keys, key history | **No** | Erase, after the OpenBao keys (Q3) |
| `core.outbox_messages` | Event payloads, **including a copy of audit records** | Retention role only; no job uses it for this | Erase the organization's delivered rows (Q9) |
| `core.idempotency_keys` | Stored responses of commands | Retention role only | Erase |
| `core.consumed_events` | Event and consumer ids; no organization column | Yes | Keep: ids only |
| `audit.audit_events`, `chain_heads`, `anchors` | The organization's hash chain: actor and target ids, role names, outcomes. The trigger copies no other free data except the reason of a platform-scope entry | **No**, by design | Keep (Q1) |
| `audit.event_addresses` | **Client addresses** | Retention role; after 90 days anyway | Q1 |
| `platform.*` | Platform administrators. The Platform Organization cannot be deleted (AS-RLM-17) | n/a | Not touched |
| OpenBao Transit `<organization>-<kid>` | Signing and wrapping keys | **No service** | Destroy (Q3) |
| OpenBao KV `organizations/<id>/account-portal-client`, `…/console-client` | Client secrets, written by the web host | **No service** | Destroy (Q3) |
| OpenBao KV `synvro/organizations/<id>/smtp` | SMTP password, put there by the operator | **No service** | Destroy (Q3) |
| Valkey; memory of running hosts | Rate limit counters with client addresses; cached keys and settings | Expire by themselves | Leave to expire |
| Backups, logs, anchors off-host, mail already sent | Copies of the above | Outside the product | Q7 |

## 3. Proposed requirement
**FR-RLM-010 (proposed) Erasure of a deleted organization.** When the grace period of an organization in `PendingDeletion` has elapsed, the system erases it **(Q4: only where the operator switched erasure on)**, unless it is under legal hold **(Q2)**.

1. **Start.** Starting the erasure is recorded and cannot be undone: from then on, restore is refused. The organization stays in `PendingDeletion` until the erasure is complete.
2. **No new data.** From the start, no request, job or late event creates data or keys for the organization. Unsent mail and logout notices are dropped, not delivered.
3. **What goes.** Everything section 2.1 marks "Erase" or "Destroy", personal data and secrets included. What stays is only what it marks "Keep" **(Q1, Q6)**.
4. **Order.** Stored data first, OpenBao secrets next, **keys last** **(Q3)**.
5. **Completion.** Only when every step has succeeded and a check finds nothing of the organization left in any store marked "Erase" does the organization become `Deleted`, with its tombstone, slug reservation and `organization.deleted`. A partial erasure is never reported as complete.
6. **Failure.** A failed step is retried; repeating a completed step is harmless. One organization's failure holds up no other. A failing or waiting erasure is visible to the operator and raises an alert **(Q8)**.
7. **Isolation.** No step changes anything of another organization.
8. **Evidence.** The platform's audit trail records the start, each completed step with the number of items removed, and the completion. No record, event, metric or log of the erasure holds an address, name, secret or key material.

**The Platform Organization is never erased** (AS-RLM-17). **Compensation of a failed provisioning is a different path** and keeps its own rules (AS-RLM-03).

### Scenarios (proposed)
- AS-RLM-31 [FR-RLM-010] Given erasure is off, when the grace period elapses, then the organization stays in `PendingDeletion` and nothing is removed.
- AS-RLM-32 [FR-RLM-010] Given an organization with data in every store of the inventory and a second organization with the same kinds of data, when the first is erased, then nothing marked "Erase" or "Destroy" remains of the first, and every row, secret and key of the second is unchanged.
- AS-RLM-33 [FR-RLM-010] Given a new table with an organization column that the erasure does not name, when the tests run, then they fail.
- AS-RLM-34 [FR-RLM-010] Given the grace period has not elapsed, or a legal hold is set, when the job runs, then nothing is removed.
- AS-RLM-35 [FR-RLM-010] Given a started erasure, when anyone tries to restore the organization, then it is refused.
- AS-RLM-36 [FR-RLM-010] Given a started erasure, when a queued event or a scheduled job (key rotation included) handles the organization, then it creates nothing.
- AS-RLM-37 [FR-RLM-010] Given a step fails or the Worker stops in the middle, when the job runs again, then it continues, ends in the same result, and the organization was not `Deleted` in between.
- AS-RLM-38 [FR-RLM-010] Given one organization's erasure keeps failing, when others are due, then they are erased, and after 24 hours the failing one raises an alert.
- AS-RLM-39 [FR-RLM-010] Given stored data is erased and the OpenBao material not yet destroyed, when the operator has not acted, then the organization is not `Deleted` and the wait is visible and alerted.
- AS-RLM-40 [FR-RLM-010] Given a completed erasure, when the platform trail, events and logs are searched for the organization's addresses, names and secrets, then none is found, the organization's audit chain still verifies, its hostname answers 421 and its slug is refused until the reservation ends.

AS-RLM-07 stays; FR-RLM-010 says how it is met.

## 4. Abuse cases to cover
| Case | Control |
|---|---|
| A compromised or rogue platform administrator destroys a tenant | Existing: archive, then delete, each with a reason and step-up; 30 days to restore. Added: legal hold; with Q3-B, keys also need the operator. **Not covered: nothing today tells the tenant's owners that deletion was requested** (Q10) |
| A wrong identifier erases another tenant | AS-RLM-32; every statement names the organization even where row-level security applies |
| Whoever takes over the erasing identity deletes everything | A separate database role used by the Worker alone (Q5); no destroy right in OpenBao for any service (Q3-B) |
| Data comes back from a backup | Q7 |
| Erasure used to destroy evidence of an attack | Audit chain kept (Q1); legal hold (Q2) |

## 5. Questions for the owner
| # | Question | Recommended answer and reason |
|---|---|---|
| Q1 | What of the audit trail stays? | **The whole chain, unchanged**: it holds ids, and removing records breaks verification. It has no expiry until audit retention (FR-AUD-004) exists, so it stays **indefinitely**. Client addresses keep the 90 day rule: they are evidence if the deletion was an attack. Alternative: delete the addresses at erasure. Whoever handles privacy must confirm both (spec 015 section 9 is already open) |
| Q2 | Legal hold is required by ADR-018 and not built. Must it exist first? | **Yes, a small one:** per organization, set and released by a platform owner with step-up and a reason, audited; it blocks the start of erasure but not the state changes before it. The retention classes of FR-AUD-004 stay out. Alternative: no hold, and say the operator leaves erasure off while any hold applies; that stops it for all organizations |
| Q3 | Who destroys the OpenBao keys and secrets? ADR-006 says an operator; `state-machines.md` has the job do it. | **(B) The operator**, with their own OpenBao credential: the job erases the database, then waits; an operator command destroys the listed keys and secrets, and the job completes once it can confirm they are gone. Keeps ADR-006 and gives no running service a destroy right. **Cost:** erasure never completes by itself, and how the Worker confirms destruction without broad read rights must be settled in the plan. **(A)** The Worker destroys them under a new policy. Automatic, but until per-organization identities exist (G-02) that policy can destroy **every** organization's keys and amends ADR-006 |
| Q4 | Is "off by default" still wanted, and what does off mean? | **Yes** (your decision of 2026-11-29). One setting; off means organizations wait in `PendingDeletion`, and a metric counts those past their grace period so the wait is not silent |
| Q5 | Which database identity deletes? Many tables have no `DELETE` for anyone. | **A new role** used only by the Worker for erasure, with `DELETE` on the "Erase" tables only, never on the audit chain. Alternative: grant `DELETE` to the application role, which gives the web host the power to remove them too |
| Q6 | What does the tombstone keep? | As specified today: id, slug, hostnames, dates; kept for good; the slug is free after 365 days. A slug or hostname can name a person (a sole trader): confirm with whoever handles privacy |
| Q7 | Erased data stays in backups (PostgreSQL 30 days, OpenBao snapshots 14, both only *proposed*). What is promised? | **State it, promise no more:** erased from the running system at completion, gone from backups when they expire. After a restore, the operator must erase again before reopening traffic. A restored database may not know it was erased, so the operator **keeps a list of erased ids outside the backups**; the restore runbook gets this step |
| Q8 | When is someone told of a stuck erasure? | **After 24 hours** without completion, whether failing or waiting for the operator, like the existing retention alert. As with all alerts, only an operator with monitoring hears it |
| Q9 | What of events not yet delivered? | Wait for them to be handled (AS-RLM-36 makes that harmless), except mail and logout notices, which are dropped. A **dead-lettered** event of the organization does not block erasure and is removed with it |
| Q10 | Should the owners be mailed when deletion is requested? | **Yes**, at the request, with the date of erasure, sent through the **platform's** mail settings because the organization is no longer active. They cannot cancel (deletion is platform-only, BR-019) but can object. This is a **new requirement**; leave it out if you prefer |
| Q11 | Must the organization's data be exportable first? ADR-018 asks for data-subject export, which is not built; configuration export has no users. | **Not part of this.** Whoever is responsible for the data must obtain what they need during the grace period, and today the product gives no way to export users. Say so in the operator guide |

## 6. For the plan, not decided here
- `organization.deleted` is published at **completion** under this proposal. Modules therefore cannot learn of the erasure from it: each needs an erasure step the job calls through its `Contracts`. Today's purge command, which removes module 001's rows and publishes the event in one step, is replaced.
- Progress needs a stored record per organization and step. No new organization state is proposed.
- Applied migrations are immutable, so grants and any cascade come in new migrations.
- Consumers that create data on events (for example the portal client provisioning) need the AS-RLM-36 check.
- Large organizations: delete in batches; how long a transaction holds the platform audit chain's lock is unmeasured.

## 7. Documents to change on acceptance
`spec.md` (FR-RLM-010, scenarios, BRS coverage, section 9), `plan.md`, `tasks.md`, `data-model.md`, `state-machines.md` (the purge and Q3), ADR-006 if Q3-A, ADR-018 (what it means for a whole organization), the permission catalogue and a contract change if legal hold gets an endpoint, `deploy/openbao` and `deployment.md`, `backup-recovery-dr.md` (Q7), alert rules, gap G-36.
