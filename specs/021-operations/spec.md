# Feature Specification: Operations

**Spec ID**: `021-operations`  
**Release**: R1  
**Status**: Accepted, implementation-ready  
**BRS sources**: §6.3, §6.4, §7.4, SEC-018/020, AC-023, AC-024, AC-025  
**Depends on**: none  
**Last updated**: 2026-11-20

> Behaviour and constraints only; implementation lives in `plan.md`. Terms follow `docs/requirements/glossary.md`; state names follow `docs/architecture/state-machines.md`.

## 1. Purpose and boundary
Deployment topologies, backup/restore and disaster recovery, observability pack, runbooks and multi-instance verification.

- **Owns:** (none)
- **Does not own:** anything assigned to another module in `docs/architecture/modules-and-boundaries.md`.

## 2. User stories
### US1 — Restore after disaster (P0)
As an operator, I want a tested restore procedure with known RPO/RTO so that I can recover the platform.
**Independent test:** demonstrable on its own via `quickstart.md` step 1.

### US2 — Run three instances (P0)
As an operator, I want to scale web instances horizontally so that I can meet availability targets.
**Independent test:** demonstrable on its own via `quickstart.md` step 2.

## 3. Functional requirements
Format: `FR-id` — requirement `⇢ BRS reference`.

- **FR-OPS-001** Deployment guides for single-VPS Compose and Dokploy, with HAProxy/Nginx examples (TLS, trusted proxies, HSTS, request limits). ⇢ §7.4 *(also ⇢ SEC-001)*
- **FR-OPS-002** PostgreSQL backup (base backup + WAL archiving), OpenBao raft snapshots, Valkey persistence guidance, **restore drill script**, and documented RPO/RTO. ⇢ AC-023
- **FR-OPS-003** Observability pack: OTel collector config, Prometheus scrape and alert rules (auth failure spike, refresh-reuse, key age, outbox lag, DLQ depth, readiness), optional Grafana dashboards as JSON. ⇢ §6.3
- **FR-OPS-004** Runbooks: key compromise, organization restore, OpenBao sealed, Valkey outage, PostgreSQL failover, mass lockout, device lock rollout and recovery, DLQ drain, upgrade/rollback. ⇢ SEC-018/020
- **FR-OPS-005** Multi-instance verification: three web instances plus a worker passing the full integration suite (AC-024). ⇢ AC-024

## 4. Acceptance scenarios (Given / When / Then)
Every FR is referenced by at least one scenario (enforced by `scripts/check-spec-completeness.ps1`). Each becomes an automated test, tagged with its FR id, before implementation (Constitution VI).

- AS-OPS-01 [FR-OPS-001] Given the deployment guide, when followed on a fresh Linux VPS and with Dokploy, then the platform runs behind HAProxy or Nginx with TLS, trusted-proxy settings and HSTS.
- AS-OPS-02 [FR-OPS-002] Given a restore drill, when PostgreSQL base backup plus WAL and an OpenBao snapshot are restored, then data loss is ≤ 5 min and recovery completes within 1 h, recorded in the drill log.
- AS-OPS-03 [FR-OPS-003] Given the observability pack, when a failure-injection test raises auth failures, refresh reuse, outbox lag or key age, then the corresponding alert fires.
- AS-OPS-04 [FR-OPS-004] Given each runbook, when executed in a game day (key compromise, OpenBao sealed, Valkey outage, PostgreSQL failover, mass lockout, device lock rollout and recovery), then steps are accurate and recorded.
- AS-OPS-05 [FR-OPS-005] Given three web instances and one worker, when the full integration suite runs through the proxy, then all tests pass with no instance-local state (AC-024).
- AS-OPS-06 [FR-OPS-003] Given events that no component subscribes to (the audit records among them), when the dispatcher runs after a 2 minute grace period, then they are marked `Dispatched`, so that the outbox lag and its alert measure a real backlog only.

## 5. Non-functional requirements
Applicable (see `docs/requirements/nfr-catalogue.md`): NFR-SEC-001, NFR-SEC-003, NFR-SEC-004, NFR-OBS-001, NFR-MAINT-001, NFR-AVAIL-001, NFR-DR-001, NFR-DR-002, NFR-OPS-001.

## 6. Security and abuse cases
| Abuse case | Description | Primary controls |
|---|---|---|
| AB-19 | Tenant resource exhaustion (noisy neighbor) | Per-organization rate and quota limits, bounded queries, job fairness |
| AB-22 | Backup theft | Encrypted backups, OpenBao unseal keys separate from data backups |

## 7. Edge cases and design notes
- See scenarios above; add edge cases found during clarification.

## 8. Out of scope
- Capabilities assigned to other modules, and R2/R3 items listed in `docs/requirements/release-roadmap.md`.

## 9. Open questions
- None at drafting time.

## 10. BRS coverage
| FR | BRS reference |
|---|---|
| FR-OPS-001 | §7.4; SEC-001 |
| FR-OPS-002 | AC-023 |
| FR-OPS-003 | §6.3 |
| FR-OPS-004 | SEC-018/020 |
| FR-OPS-005 | AC-024 |

## Planned extension (R2), not yet specified
- **Helm chart (optional).** An optional Helm chart and Kubernetes guidance; Kubernetes stays optional (BRS §15) and Compose remains the reference topology (BRS-v1.1 A-18).
