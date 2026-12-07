# Runbook: Restore one organization's rows from a backup

- **Trigger:** one organization lost data (a mistaken bulk deletion, a bad import, an administrator's error) and its state is fine, so `organization-restore.md` does not apply. Rolling back every tenant is not acceptable.
- **Status:** owner decision of 2026-12-06 (G-44): a runbook first. **No script and no product command exists, and this has never been rehearsed.** An automated restore is a separate future requirement (`docs/requirements/proposal-restore-one-organization.md`, options B and C). Treat the steps as a procedure to write the script from and to rehearse in a game day, not as a tested tool.
- **Roles:** a platform owner decides and approves; a database operator with the migrator login performs it; a second person reviews the row counts before the commit.
- **Not restored, by design:** sessions, refresh tokens and authorization codes (people sign in again), secrets and keys (they live in OpenBao and are not in the database backup), the outbox, and the audit trail (see 6).

## Procedure
1. **Decide and record.** Write down the organization id, what was lost, the time just before the loss, and who approved. Suspend nothing unless the cause is still active.
2. **Restore the backup beside the live system, never over it.** Follow `../backup-recovery-dr.md` (2.1, the PostgreSQL part) into an **empty data directory** of a separate instance, with recovery stopped at the time chosen in 1. The live database is not touched.
3. **Find the tables.** In the scratch database list every table that has an `organization_id`:
   ```sql
   SELECT n.nspname || '.' || k.relname
   FROM pg_attribute a JOIN pg_class k ON k.oid = a.attrelid JOIN pg_namespace n ON n.oid = k.relnamespace
   WHERE a.attname = 'organization_id' AND NOT a.attisdropped AND k.relkind IN ('r','p') AND NOT k.relispartition
     AND n.nspname NOT IN ('pg_catalog','information_schema') ORDER BY 1;
   ```
   Decide for **each** table whether it is restored: configuration and people (organizations, users and their credentials, roles and assignments, applications and their redirect lists, settings, templates) yes, if they were lost; rows that are secrets or derived from them (sessions, tokens, codes, key records, MFA challenges), the outbox and the audit chain, no.
4. **Copy by organization id, in dependency order, in one transaction** as the migrator login on the live database, only the rows that no longer exist (`INSERT … SELECT … ON CONFLICT DO NOTHING` from the scratch data, via `postgres_fdw`, `dblink` or a `COPY` of one table at a time). Row-level security does not apply to the owner login, so **every statement must name the organization id**. Never copy rows of another organization.
5. **Check before committing.** Per table: row count in scratch for the organization at the chosen time, rows now, rows inserted. A second person reads these numbers. Roll back when they do not match what was expected.
6. **The audit trail.** Rows are never copied into the live chain: its hash chain would not verify. Write the restore as an incident record (who, what, when, the counts) in the timeline, and read history from the scratch database when needed. Run the audit verification (`POST /admin/v1/audit:verify`) after the commit and keep the answer.
7. **Afterwards.** Ask people of the organization to sign in again; rotate any secret that was not restored (client secrets of applications created in the lost period); destroy the scratch database, which holds personal data and credentials, once the review is closed.

## Verification
The organization's users, roles and applications are as at the chosen time; sign-in works for a restored user; the audit verification passes; no other organization's row count changed.

## What is missing before this is a tool
A per-table list of what is restored and its order (a registry that the Architecture tests keep complete, as the erasure steps are), the script, and a rehearsal on the Compose stack with a deliberately damaged tenant.
