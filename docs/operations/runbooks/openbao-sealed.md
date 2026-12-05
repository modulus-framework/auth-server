# Runbook: OpenBao sealed or unavailable

- **Trigger:** alert `ReadinessFailing` with `component="openbao"`; token requests answer 5xx.
- **Roles:** operator; the custodians of the unseal shares.
- **Last reviewed:** 2026-12-05. The commands marked ✓ run in `scripts/compose-runbook-check.py` on the development stack. Not exercised by a person; validate in a game day before R1.

## What to expect
No token is issued ✓. Published keys are still served ✓, so resource servers go on checking tokens already issued. Readiness names `openbao` ✓. **OpenBao is sealed after every restart of it or its machine**: this is the usual cause.

## Procedure
1. `bao status` and the OpenBao log: sealed, unreachable, or a storage fault?
2. If sealed: three of the five custodians each run `bao operator unseal` and type their own share when asked ✓ (the development stack has one key). Never put a share on a command line, in a file or in a ticket.
3. If unreachable: check the container, disk space and the internal network. If the web log shows refused access instead, the AppRole secret id may be wrong or revoked (`../deployment.md`, "OpenBao access").
4. If its storage is lost: restore the latest Raft snapshot (`../backup-recovery-dr.md` 2.1). Keys created after the snapshot are gone: rotate the affected organizations' keys.
5. No restart of web or worker is needed once it is unsealed ✓.

## Verification
Readiness is green; the token endpoint answers 200 ✓; `ReadinessFailing` has cleared.

## Escalation
If the procedure does not restore service within the RTO, escalate to the platform owner and open a full-platform recovery (see `../backup-recovery-dr.md`).
