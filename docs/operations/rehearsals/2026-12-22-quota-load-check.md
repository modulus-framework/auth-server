# Load check of the admin API request limits (2026-12-22)

Script: `python3 scripts/compose-quota-load-check.py` (on Windows `py`). Own Compose project `synvro-rehearsal-q-<time>`, removed afterwards. Current tree `a90a286`, one web instance, one machine (Windows, Docker Desktop), tiny data, 8 machine clients as 8 principals, 70 s a phase.

## Result
| Phase | Asked for | Answers | Counters |
|---|---|---|---|
| Q1 the owner, key list, sequential, 300 a minute | 60 requests | all 200; p50 16.7 ms, p95 38.6 ms, p99 59.3 ms | - |
| Q2 under the quota: 8 principals x 250 a minute | 2,000 a minute | 2,336 requests, no 429; p99 37.6 ms | nothing moved |
| Q3 over the quota: 8 principals x 500 a minute (each under its own 600) | 4,000 a minute | 3,672 passed the limits, **1,000 refused with 429** `rate_limit.exceeded`, `Retry-After` 1 to 13 s; first 429 after 45 s (3,000 reached); p99 43 ms | `limit="admin_organization"` +1,000, `limit="admin"` +0 |

What it shows (AS-API-05, AS-API-10): below 3,000 a minute nobody in the organization is refused; above it the quota refuses, counted under `admin_organization` and never as a principal's own limit; the count restarts with the next minute (3,672 = 3,000 + the new window's start). One instance served 4,000 requests a minute from one generator with a p99 below 45 ms.

## What it does not show
- **Not a capacity figure.** The generator (one Python process) was the limit, not the server. It says nothing about where the host saturates, about real, heavier admin calls, or about the database under write load.
- The 8 machine clients have no role, so their requests pass the limits and are then denied with 403 (the limits count before authorization, `AdminBearer.cs`). Q2 and Q3 latencies are those of a denied request, which does less work than a real one; Q1 is a real answer.
- **The 3,000 a minute default is still not derived from any real traffic.** The deployment guide tells operators to measure their own peak and set the quota above it.
- One instance, Valkey up; the multi-instance and Valkey-outage behaviour are covered by the unit tests and `compose-multi-instance-check.py`, not here.
