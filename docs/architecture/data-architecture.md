# Logical data model and conventions

> **Status:** Baseline · **Last updated:** 2026-11-19 · **Source:** spec-pack-plan.md, Part F4
> Column-level definitions are in each module's `specs/NNN/data-model.md` (the implementation baseline); this file is the logical overview.
> Values marked *(proposed)* are recommended defaults awaiting owner confirmation (see `docs/requirements/open-questions.md`).

| Schema | Tables (key columns / constraints) |
|---|---|
| `organizations` | `organizations(id, slug UNIQUE, name, status, issuer UNIQUE, settings_jsonb, settings_version)`, `organization_domains(organization_id, hostname UNIQUE)`, `reserved_slugs(slug, reason, reserved_until)`, `organization_tombstones` |
| `platform` | `platform_settings`, `platform_admins(id, user_ref, roles)`, `feature_flags` (platform-scoped, **not** RLS) |
| `api` | `webhooks(id, organization_id, url, events[], secret_ref, enabled)`, `webhook_deliveries(id, webhook_id, event_id, status, attempts, next_attempt_at)`, `idempotency_keys(organization_id, key, request_hash, response_ref, expires_at)`, `report_jobs(id, organization_id, report_type, format, status, result_ref)` |
| `users` | `users(id, organization_id, username CI-unique per organization, status, locale, tz, attributes_jsonb, deleted_at)`, `user_emails(user_id, email_normalized, verified_at, is_primary)` UNIQUE `(organization_id, email_normalized)` where verified, `user_phones`, `user_profiles`, `password_credentials(user_id, hash, algo_params, changed_at, must_change)`, `password_history(user_id, hash)` |
| `units` | `units(id, organization_id, parent_id, name, status)`, `unit_members(unit_id, user_id, role)`, `groups(id, organization_id, unit_id NULL, parent_id NULL, name)`, `group_members` |
| `authn` | `login_attempts(organization_id, subject_hash, ip, outcome, at)`, `login_challenges` |
| `mfa` | `authenticators(id, user_id, type[totp|passkey|email_otp], secret_ref/enc, confirmed_at, last_used_at)`, `recovery_codes(user_id, code_hash, used_at)`, trusted browsers (FR-MFA-005) |
| `authz` | `roles(id, organization_id, app_id NULL, unit_id NULL, name, parent_role_id)`, `permissions(id, organization_id, app_id NULL, key)`, `role_permissions`, `role_assignments(subject_type, subject_id, role_id, scope_type, scope_id)`, `policies(id, organization_id, key)`, `policy_versions(policy_id, version, state, definition_jsonb, hash, published_by)`, `decision_log(…)` partitioned |
| `apps` | `applications(id, organization_id, client_id, type, status, settings_jsonb)` UNIQUE `(organization_id, client_id)`, `application_credentials(app_id, kind, secret_hash/jwk, state, expires_at)`, `redirect_uris`, `post_logout_uris`, `allowed_origins`, `scopes(id, organization_id, name UNIQUE per organization, consent_required)`, `scope_claims(scope_id, claim UNIQUE per organization, kind, attribute, value)`, `resources(id, organization_id, audience UNIQUE per organization)`, `resource_scopes` |
| `protocol` | OpenIddict stores via **custom entity types carrying `organization_id`** (`OpenIddictApplication/Authorization/Scope/Token`), keyed and filtered by organization. Mapping rows `apps.applications ↔ protocol.applications` |
| `keys` | `key_versions(id, organization_id, purpose, algorithm, state, kid UNIQUE, public_jwk, vault_ref, activate_at, retire_at, revoked_at, revoked_reason)`, `key_events` |
| `sessions` | `sessions(id, organization_id, user_id, created_at, last_seen_at, idle_expires_at, abs_expires_at, status, auth_methods, acr, ip, ua_hash)`, `session_clients(session_id, app_id)`, `device_registrations(id, user_id, public_key, enrolled_at, revoked_at)` |
| `consent` | `user_consents(user_id, app_id, granted_scopes[], granted_at, expires_at, revoked_at)` |
| `federation` | `identity_providers(id, organization_id, alias, type, config_jsonb, secret_ref, enabled)`, `external_accounts(id, organization_id, user_id, idp_id, subject, linked_at)` UNIQUE `(idp_id, subject)`, `mappers` |
| `audit` | `audit_events(id, organization_id NULL for platform, occurred_at, actor_type/id, action, target_type/id, outcome, correlation_id, ip, data_jsonb(redacted), prev_hash, hash)` monthly partitions, `security_events` |
| `branding` | `branding_settings(organization_id UNIQUE, theme_tokens_jsonb, terms_url, privacy_url, messages_jsonb, font_ref)`, `branding_assets(id, organization_id, kind, content_type, size_bytes, storage_ref, sha256)` |
| `reporting` | `counters_hourly(organization_id NULL for platform, bucket_start, metric, dimension, value)`, `rollup_watermarks` |
| `notify` | `email_settings`, `templates`, `template_versions`, `deliveries(id, organization_id, template_key, status, attempts, next_attempt_at, error)` |
| `core` | `outbox_messages`, `consumed_events` (shared building blocks, owned by module 000); `quartz` holds the Quartz.NET clustered job-store tables |

**Conventions:** UUIDv7 ids, `timestamptz` UTC only, snake_case, optimistic concurrency via `row_version`, soft-delete only where specified (users), migrations are expand/contract and forward-only, each module owns its migration history table.
