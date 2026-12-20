# Tasks: Operations

**Spec**: `spec.md` · **Plan**: `plan.md` · **Regenerated** 2026-11-20 from the accepted spec and plan; re-validate with `/speckit.tasks` if the spec changes. Conventions: `docs/quality/spec-conventions.md` (test before implementation, `[P]` = parallel-safe, each task keeps the build green).

## Phase 1 — Setup
- [~] T001 Create the `deploy/` layout (compose, proxy, otel, prometheus, grafana, openbao) and a `scripts/` area for backup and restore drills; no .NET module projects. *Done-check:* `docker compose config` validates.
- [~] T002 [P] Add the Compose definition for the single-VPS reference topology (docs/operations/deployment.md). *Done-check:* `docker compose up` reaches healthy.
- [~] T003 [P] Test: AS-OPS-01 `[FR-OPS-001]`. *Done-check:* tests exist, tagged `FR=FR-OPS-001`, and fail for the right reason
- [~] T004 Implement `FR-OPS-001`: Deployment guides for single-VPS Compose and Dokploy, with HAProxy/Nginx examples (TLS, trusted proxies, HS... *Done-check:* `dotnet test --filter "FR=FR-OPS-001"` green
- [~] T005 [P] Test: AS-OPS-02 `[FR-OPS-002]`. *Done-check:* tests exist, tagged `FR=FR-OPS-002`, and fail for the right reason
- [~] T006 Implement `FR-OPS-002`: PostgreSQL backup (base backup + WAL archiving), OpenBao raft snapshots, Valkey persistence guidance, **res... *Done-check:* `dotnet test --filter "FR=FR-OPS-002"` green
- [~] T007 [P] Test: AS-OPS-03 `[FR-OPS-003]`. *Done-check:* tests exist, tagged `FR=FR-OPS-003`, and fail for the right reason
- [~] T008 Implement `FR-OPS-003`: Observability pack: OTel collector config, Prometheus scrape and alert rules (auth failure spike, refresh-r... *Done-check:* `dotnet test --filter "FR=FR-OPS-003"` green
- [~] T009 [P] Test: AS-OPS-04 `[FR-OPS-004]`. *Done-check:* tests exist, tagged `FR=FR-OPS-004`, and fail for the right reason
- [~] T010 Implement `FR-OPS-004`: Runbooks: key compromise, organization restore, OpenBao sealed, Valkey outage, PostgreSQL failover, mass lockout, ... *Done-check:* `dotnet test --filter "FR=FR-OPS-004"` green
- [~] T011 [P] Test: AS-OPS-05 `[FR-OPS-005]`. *Done-check:* tests exist, tagged `FR=FR-OPS-005`, and fail for the right reason
- [~] T012 Implement `FR-OPS-005`: Multi-instance verification: three web instances plus a worker passing the full integration suite (AC-024). *Done-check:* `dotnet test --filter "FR=FR-OPS-005"` green

**Backup and restore slice (2026-12-05).** `scripts/ops/` (`archive-wal.sh`, `backup.sh`, `restore.sh`), the OpenBao policy `synvro-backup-operator.hcl`, `deploy/compose/compose.backup.yaml` and the drill `scripts/compose-restore-check.py` (the AS-OPS-02 test, a Compose script rather than a `dotnet test`; also in CI). Documented: configuration keys, snapshot frequency, Valkey, what a restore undoes (`backup-recovery-dr.md`). Passed on rootless Podman. **Left:** AS-OPS-02's own measures (loss ≤ 5 min, recovery within 1 h) are not shown on real data and nothing is recorded in a drill log; no scheduling, off-host or immutable storage, encryption of base backups and WAL, retention or backup alerts; the operator policy has not been tried with a token of its own.

**Backup shipping slice (2026-12-15, gap G-39).** `ship.sh`, `prune.sh`, `backup-status.sh`, `scripts/ops/test-ops.sh` (18 checks, in CI) and `deploy/prometheus/backup-alerts.yml` with its `promtool` test: only shipped backups count toward the age alerts. **Left:** the write-protected store, scheduling, encryption, alert routing and the recorded drill, which need a real installation.

**Reverse proxy slice (2026-12-05).** `deploy/proxy/` (HAProxy, Nginx), `compose.haproxy.yaml`, `compose.nginx.yaml`, `compose-proxy-check.py`, guide section 3. Both passed with the Console scenario on rootless Podman. **Left:** the guides for a single VPS and Dokploy, followed on a fresh server (AS-OPS-01); the Account Portal behind a proxy.

**Single-server slice (2026-12-05).** `deploy/production/` (Compose definition, generated secrets, internal certificate, non-superuser database owner, OpenBao Raft, README) and `compose-production-check.py`, which passed on rootless Podman. It found two defects before any installation existed: the internal certificate must name every organization's host, and HAProxy disabled for good an instance it could not resolve at start. **Left:** an installation on a real server by the README (AS-OPS-01) with Docker; Dokploy; Prometheus, Alertmanager and the OTel collector in the definition; Grafana; images by digest.

**Alert slice (2026-12-05).** `operations-alerts.yml` with `promtool` tests; new metrics for password sign-in outcomes, refresh token reuse, key age, outbox and readiness, with tests (`FR=FR-OPS-003`); the delivery check shows OutboxLag and ReadinessFailing arriving. **Left:** AS-OPS-03 by failure injection for sign-in failures, refresh reuse and key age (tested on made-up series only); second factor failures; Grafana dashboards; OTel pipeline; the other metrics of `observability.md`; thresholds measured on real traffic.

**Runbook slice (2026-12-05).** Runbooks rewritten against the product: the drafts relied on a dead letter retry command, maintenance mode, per-organization rate tightening, "strict mode", a key usage report, session ending on key revocation, a tool restoring one organization and cache invalidation over pub/sub, **none of which exist**. `scripts/compose-runbook-check.py` (the scripted part of the AS-OPS-04 test) performs six runbooks' steps with real faults; passed on rootless Podman. Device lock is not built, so its runbook cannot be performed. **Left:** game days by people (AS-OPS-04); a failover, an upgrade and a rollback have never been rehearsed.

**Multi-instance slice (2026-12-05).** `compose.scale.yaml` (three web replicas behind HAProxy), `compose-multi-instance-check.py` and the Console scenario on them (`SCALE=3`), both passed on rootless Podman; two-instance tests tagged `FR=FR-OPS-005`. **It found a security defect**, fixed the same day (G-45): other instances kept using a revoked key. **Left:** AS-OPS-05 asks for the *full integration suite* through the proxy: the .NET suite runs against one in-process host and cannot; the other Compose checks have not run on three instances; an instance failing mid-flow and load are untested.

## Final phase — Hardening and checkpoint
- [ ] T013 Extend redaction canary corpus; verify audit and metrics for every privileged command
- [ ] T014 Run `quickstart.md` end to end on a clean Compose stack (checkpoint)
- [ ] T015 Update `docs/requirements/traceability.csv` status to verified and the dependency inventory

**Slice 2026-12-06 (FR-OPS-004, G-44): discard.** `discard-dead-letter` (`OutboxRequeue.DiscardAsync`): state `Discarded`, payload emptied, audit `outbox.dead_letter.discard`, erasure includes it; AS-OPS-DLQ-08..10.

**Slice 2026-12-06 (FR-OPS-004, G-44): dead letters.** `requeue-dead-letter <event-id>` of the Worker image (`OutboxRequeue`, `RequeueDeadLetterCli`) puts one dead-lettered outbox event back and audits it in the same transaction (action `outbox.dead_letter.requeue`, actor the operator by user id, target the event id; AS-OPS-DLQ-07). Tests `OutboxRequeueTests` (AS-OPS-DLQ-01..06, real PostgreSQL), mutation-checked for the state guard and the audit call. The runbook `dlq-drain.md` and `compose-runbook-check.py` use the command; the check was **not run**. Not built: naming the operator in the record, removing a dead letter, a retry of given-up mail (by design its content is erased).

**Follow-up (2026-12-17).** `deploy/compose/alerts/prometheus.yml` now loads `backup-alerts.yml` (the CI alert check had failed; passes on rootless Podman) and `deployment.md` names the file and the source of its metrics.

**Slice (2026-12-20): the outbox-lag alert measures a real backlog (FR-OPS-003, AS-OPS-06).** Events nobody subscribes to, the audit records among them, stayed `Pending` for ever, so `OutboxLag` fired for good on any installation older than a few minutes. The dispatcher closes them after 2 minutes.
