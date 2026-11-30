# Observability design

## 1. Signals
- **Logs:** Serilog, JSON, one event per line. Mandatory fields: `timestamp`, `level`, `traceId`, `correlationId`, `organizationId` (or `platform`), `module`, `event`, `outcome`. Redaction is central (`[Sensitive]`); canary tests guard it (Constitution IV).
- **Traces:** OpenTelemetry, W3C context; spans for endpoint, handler, DB, outbound HTTP, OpenBao, Valkey. Sampling: 100 % errors, 10 % success *(proposed)*.
- **Metrics:** OpenTelemetry → Prometheus. Organization label limited to the top-N busiest organizations; others aggregated as `other` to bound cardinality.

## 2. Key metrics
| Metric | Labels | Purpose |
|---|---|---|
| `http_server_request_duration_seconds` | route, method, status, organization | RED per endpoint |
| `auth_login_total` | outcome, method, organization | success/failure rates |
| `auth_lockout_total` | organization | brute-force signal |
| `token_issued_total` / `token_revoked_total` | grant, organization | token volume |
| `refresh_reuse_detected_total` | organization | theft signal |
| `key_age_seconds` / `key_state` | organization, purpose | rotation health |
| `key_sign_duration_seconds` | algorithm | OpenBao hot-path latency |
| `outbox_lag_seconds` / `outbox_dlq_depth` | module | delivery health |
| `notification_delivery_total` | status | SMTP health |
| `webhook_delivery_total` | status | integration health |
| `rate_limit_rejected_total` | policy, organization | abuse and misconfiguration |
| `session_active` | organization | capacity |
| `db_pool_in_use` / `db_query_duration_seconds` | module | saturation |
| `cache_hit_ratio` | cache | efficiency |
| `readiness_status` | component | dependency health |

## 3. Service level objectives *(proposed)*
| SLO | Target | Window |
|---|---|---|
| Authentication path availability (authorize + token) | 99.9 % | 30 days |
| Token endpoint latency | p95 < 150 ms | 30 days |
| Login latency (password, no MFA) | p95 < 300 ms | 30 days |
| Notification delivery within 60 s | 99 % | 30 days |

## 4. Alerts (rules versioned in `deploy/prometheus/`)
| Alert | Condition | Severity |
|---|---|---|
| AuthFailureSpike | login failures > 5× baseline for 10 min | high |
| RefreshReuse | any `refresh_reuse_detected_total` increase | high |
| KeyNearExpiry | active key age > 90 % of rotation interval and no rotation job success | high |
| KeyRevoked | any revoke event | critical |
| OpenBaoUnavailable | sign errors or readiness false > 1 min | critical |
| OutboxLag | lag > 5 min | medium |
| DLQDepth | > 0 for 15 min | medium |
| NotificationDeadLettered | any `synvro_notifications_dead_lettered_total` increase | medium |
| ReadinessFlapping | readiness changes > 3 in 10 min | medium |
| ErrorBudgetBurn | SLO burn rate 2× over 1 h | high |
| AuditChainBreak | verify job reports break | critical |
| AuditCheckStale / AuditCheckMissing | no completed audit check for 2 h, or none reported | critical |
| AuditAnchorsUnavailable / AuditAnchorExportStale / AuditAnchorExportMissing | audit chains checked without anchors, or anchors not written | high |
| AuditAddressRetentionStale / AuditAddressRetentionMissing | client addresses past their period not deleted for a day, or no deletion reported | high |
| RateLimitCountersUnavailable | a web instance counted rate limits by itself in the last 5 min | high |
| RateLimitMetricsMissing | no rate limit counter reported for 15 min | high |
| ClientAuthenticationRefusals | > 100 requests refused in 10 min for failed client authentication *(proposed threshold)* | medium |
| RequestLimitRefusals | > 100 requests refused in 10 min by one request limit (token, authorize or admin) *(proposed threshold)* | medium |
| AuditRefusalRecordsFailed | a refused change could not be stored in the audit trail, in the last 5 min | high |
| AuditRefusalRecordsLimited | a caller's refused changes passed the storing limit, in the last 10 min | medium |
| AuditRefusalMetricsMissing | no counter of refused changes reported for 15 min | high |
| BreachedPasswordListNotLoaded | a web instance has no breached-password list for 15 min | medium |
| BreachedPasswordCheckFailing | a new password was refused because the list could not be searched | high |
| BreachedPasswordMetricsMissing | no breached-password metric reported for 15 min | medium |
| LegalHoldReleased | a legal hold was released in the last 7 days | high |
| PlatformAdminChanged | a platform administrator was added or changed in the last 7 days | high |
| PlatformAdminWatchStale / PlatformAdminWatchMissing | changed administrators not counted for 15 min, or no count reported | high |
| ErasureStalled | an erasure not complete 24 h after its start | high |
| ErasureJobStale / ErasureJobMissing | no completed run of the erasure job for 2 h, or none reported | high |

As built: only the audit rules (`deploy/prometheus/audit-alerts.yml`) the four rate limit rules (`rate-limit-alerts.yml`) the three breached-password rules (`password-alerts.yml`) the three refusal record rules (`refusal-audit-alerts.yml`) the four erasure rules (`erasure-alerts.yml`) and the three platform administrator rules (`platform-admin-alerts.yml`) exist; the other alerts of this table do not yet. The files have `promtool` tests, run by hand. `scripts/compose-alert-check.py` runs them in a real Prometheus and Alertmanager against the development stack and shows three alerts delivered by mail (`PlatformAdminChanged`, `RateLimitCountersUnavailable`, `AuditChainBreak`; last run 2026-12-01 with 25 rules healthy); no other alert has been delivered, and no production monitoring is connected.

## 5. Dashboards
Provided as JSON for optional Grafana (separate service): platform overview, per-organization activity, auth funnel, token and key health, delivery health, database and cache saturation.

## 6. Privacy
No PII in metrics labels. Logs hold ids, not names or emails (email only as salted hash where correlation is needed). Retention for logs follows platform policy (default 30 days *(proposed)*).
