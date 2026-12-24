# Rehearsals on Linux after module 014: A4, A5, A7, B and the quota load check (2026-12-24)

Plan: `../rehearsal-plan-rollback-failover.md`. Linux, rootless Podman 6.2.1, `podman-compose` 1.6.0, one machine, tiny data, `COMPOSE_PARALLEL_LIMIT=1` (parallel image builds ran the machine out of memory). Previous release `b041828` (before the three `federation` migrations), current tree `8b79f88`. Each script used its own Compose project and left no container or volume.

## Results
| Run | Result |
|---|---|
| A4, incompatible migration (throwaway rename of `sessions.amr`) | As in 2026-12-21: the previous images report ready and issue machine tokens, but a person's sign-in answers 500 (`42703`). Readiness cannot be trusted alone. |
| A5, restore to just before the upgrade, previous release | All checks pass; keys and audit records written after the recovery time are gone, as expected. 17 s to ready. |
| A7, rolling upgrade and rollback of three instances | All checks pass in every mixed state; 292 of 292 machine-token requests answered 200; 12 to 13 s per instance. |
| B, failover (asynchronous) | 3 s from the kill to the application back; 0 rows lost (1,399 written, lag under a millisecond on one machine: no RPO measured). The old primary returns as a second writer unless the operator fences it. |
| Quota load check | No refusal under 3,000 a minute; over it, 1,008 refusals, all counted as `admin_organization`. |

## Found
- **`podman-compose` and the migrator.** `up -d --no-deps migrate` from the new tree also recreated a web instance that depends on `migrate`, and Podman would not remove the old migrator while other instances depended on it, so it was started again and applied nothing, with no error. `compose run --rm --no-deps migrate` works. The upgrade runbook and `deploy/production/README.md` now say so. Seen on the development stack; not tried on `deploy/production`, and Docker Compose was not tried here (no Docker Engine on this machine).
- **Script faults (not product faults), fixed:** A5 used `compose rm`, which `podman-compose` does not have; A7 assumed Docker Compose's image and container names, ran the migrator with `up`, and proved the rollback by a log event that a recent previous release also writes (it compares image ids now).

## Not run
A4b (`NARROW=1`), B with `SYNC=1` and `PARTITION=1`, A1 to A3 alone. The scripts' changes were not run on Docker.
