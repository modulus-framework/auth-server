namespace Synvro.Isolation.Tests;

/// <summary>Rows in every table an erasure step names, written by the migrator. <c>@o</c> is the organization.</summary>
public partial class ErasureDataTests
{
    private const string User = "(SELECT id FROM users.users WHERE organization_id = @o AND username = 'ann')";
    private const string App = "(SELECT id FROM apps.applications WHERE organization_id = @o)";
    private const string Hash = "sha256(gen_random_uuid()::text::bytea)";

    private static string Event(string state) =>
        $$"""
        INSERT INTO core.outbox_messages (id, organization_id, type, payload, correlation_id, state)
        VALUES (gen_random_uuid(), @o, 'organization.something_happened', '{}', 'it', '{{state}}')
        """;

    private static readonly string[] Seed =
    [
        // Users: two, so that batches of one need more than one turn.
        "INSERT INTO users.users (id, organization_id, username, status) VALUES (gen_random_uuid(), @o, 'ann', 'Active'), (gen_random_uuid(), @o, 'ben', 'Pending')",
        $"INSERT INTO users.user_emails (id, organization_id, user_id, email, email_normalized, is_primary) VALUES (gen_random_uuid(), @o, {User}, 'ann@example.test', 'ann@example.test', true)",
        $"INSERT INTO users.password_credentials (user_id, organization_id, hash, algorithm) VALUES ({User}, @o, 'h', 'argon2id')",
        $"INSERT INTO users.password_history (id, organization_id, user_id, hash, replaced_at) VALUES (gen_random_uuid(), @o, {User}, 'h', now())",
        $"INSERT INTO users.deletion_requests (user_id, organization_id, requested_at, scheduled_for) VALUES ({User}, @o, now(), now())",
        $"INSERT INTO users.data_exports (id, organization_id, user_id, requested_at, expires_at) VALUES (gen_random_uuid(), @o, {User}, now(), now())",
        $"INSERT INTO users.password_change_challenges (token_hash, organization_id, user_id, amr, password_changed_at, user_version, created_at, expires_at) VALUES (sha256(convert_to(@o::text, 'UTF8')), @o, {User}, ARRAY['pwd'], now(), 1, now(), now())",
        $"INSERT INTO users.known_browsers (user_id, token_hash, organization_id, created_at, expires_at) VALUES ({User}, {Hash}, @o, now(), now())",
        $"INSERT INTO users.known_networks (user_id, network_hash, organization_id, last_seen_at, expires_at) VALUES ({User}, {Hash}, @o, now(), now())",
        $"INSERT INTO users.lockout_notices (user_id, lock_type, organization_id, event_id, locked_at) VALUES ({User}, 'account_password', @o, gen_random_uuid(), now())",
        $"INSERT INTO users.password_reset_tokens (id, organization_id, user_id, token_hash, created_at, expires_at) VALUES (gen_random_uuid(), @o, {User}, {Hash}, now(), now())",
        $"INSERT INTO users.invitation_tokens (id, organization_id, user_id, email_normalized, token_hash, created_at, expires_at) VALUES (gen_random_uuid(), @o, {User}, 'ann@example.test', {Hash}, now(), now())",
        $"INSERT INTO users.registration_tokens (id, organization_id, user_id, email_normalized, token_hash, created_at, expires_at) VALUES (gen_random_uuid(), @o, {User}, 'ann@example.test', {Hash}, now(), now())",

        $"INSERT INTO mfa.totp_factors (id, organization_id, user_id, secret_cipher, status) VALUES (gen_random_uuid(), @o, {User}, '\\x01', 'Active')",
        $"INSERT INTO mfa.recovery_codes (id, organization_id, user_id, code_hash) VALUES (gen_random_uuid(), @o, {User}, {Hash})",
        $"INSERT INTO mfa.login_challenges (id, organization_id, user_id, token_hash, expires_at) VALUES (gen_random_uuid(), @o, {User}, {Hash}, now())",

        $"INSERT INTO sessions.sessions (id, organization_id, user_id, token_hash, created_at, auth_time, last_seen_at, absolute_expires_at) VALUES (gen_random_uuid(), @o, {User}, {Hash}, now(), now(), now(), now())",
        "INSERT INTO sessions.organization_sign_outs (organization_id, valid_from) VALUES (@o, now())",
        $"INSERT INTO sessions.device_registrations (id, organization_id, user_id, state, proof_type, public_key_jwk, key_thumbprint, label, requested_at) VALUES (gen_random_uuid(), @o, {User}, 'Approved', 'webcrypto-p256', jsonb_build_object(), gen_random_uuid()::text, 'Laptop', now())",
        "INSERT INTO sessions.device_policies (organization_id, scope_type, mode, approval_mode, max_devices_per_user, row_version, updated_at) VALUES (@o, 'organization', 'monitor', 'admin', 3, 1, now())",
        "INSERT INTO authz.policies (id, organization_id, key) VALUES (gen_random_uuid(), @o, 'p')",
        "INSERT INTO authz.application_permissions (organization_id, key) VALUES (@o, 'erasure.read')",
        "INSERT INTO authz.decisions (id, organization_id, at, subject, action, decision, reasons, caller_type, caller_id) VALUES (gen_random_uuid(), @o, now(), gen_random_uuid(), 'erasure.read', 'allow', ARRAY['rbac.held'], 'client', gen_random_uuid())",
        "INSERT INTO authz.policy_versions (policy_id, organization_id, version, state, definition_jsonb, hash, created_by, created_at) SELECT id, @o, 1, 'Draft', '{}', 'h', gen_random_uuid(), now() FROM authz.policies WHERE organization_id = @o",
        $"INSERT INTO sessions.device_policy_resets (id, organization_id, requested_by, reason, ticket_reference, requested_at) VALUES (gen_random_uuid(), @o, {User}, 'lockout', 'T-1', now())",
        $"INSERT INTO sessions.device_sign_ins (id, organization_id, user_id, secret_hash, amr, expires_at) VALUES (gen_random_uuid(), @o, {User}, {Hash}, ARRAY['pwd'], now())",
        $"INSERT INTO sessions.device_challenges (id, organization_id, user_id, purpose, nonce_hash, expires_at) VALUES (gen_random_uuid(), @o, {User}, 'Enroll', {Hash}, now())",
        $"INSERT INTO sessions.device_enrollment_codes (id, organization_id, user_id, code_hash, issued_by, issued_at, expires_at) VALUES (gen_random_uuid(), @o, {User}, {Hash}, {User}, now(), now())",
        $"INSERT INTO consent.user_consents (id, organization_id, user_id, application_id, granted_scopes, granted_at) VALUES (gen_random_uuid(), @o, {User}, gen_random_uuid(), ARRAY['openid'], now())",
        $"INSERT INTO consent.decisions (id, organization_id, user_id, session_id, application_id, token_hash, request_hash, scopes, expires_at) VALUES (gen_random_uuid(), @o, {User}, gen_random_uuid(), gen_random_uuid(), sha256(gen_random_uuid()::text::bytea), sha256('r'::bytea), ARRAY['openid'], now())",
        "INSERT INTO audit_retention.policies (organization_id, audit_days, updated_at) VALUES (@o, 365, now())",
        $"INSERT INTO audit_export.jobs (id, organization_id, requested_by, format, range_from, range_to, status, content, created_at, expires_at) VALUES (gen_random_uuid(), @o, {User}, 'csv', now(), now(), 'Completed', '\\x01', now(), now())",
        $"INSERT INTO bff.sessions (id_hash, organization_id, payload, created_at, expires_at) VALUES ({Hash}, @o, '\\x01', now(), now())",

        "INSERT INTO apps.applications (id, organization_id, client_id, name, type, status, grant_types) VALUES (gen_random_uuid(), @o, 'c', 'C', 'web', 'Active', ARRAY['authorization_code'])",
        $"INSERT INTO apps.application_credentials (id, organization_id, application_id, kind, secret_hash, pepper_id, state) VALUES (gen_random_uuid(), @o, {App}, 'secret', {Hash}, 1, 'Active')",
        $"INSERT INTO apps.redirect_uris (id, organization_id, application_id, uri) VALUES (gen_random_uuid(), @o, {App}, 'https://a.test/cb')",
        $"INSERT INTO apps.post_logout_uris (id, organization_id, application_id, uri) VALUES (gen_random_uuid(), @o, {App}, 'https://a.test/out')",
        "INSERT INTO federation.identity_providers (id, organization_id, alias, display_name, type, issuer, config_jsonb, client_id, first_login_policy) VALUES (gen_random_uuid(), @o, 'corp', 'Corp', 'oidc', 'https://idp.example', '{}', 'c', 'deny')",
        "INSERT INTO federation.idp_mappers (id, organization_id, idp_id, source_claim, target_attribute, mode) SELECT gen_random_uuid(), @o, id, 'department', 'department', 'import' FROM federation.identity_providers WHERE organization_id = @o",
        $"INSERT INTO federation.external_accounts (id, organization_id, user_id, idp_id, subject) SELECT gen_random_uuid(), @o, {User}, id, 'sub' FROM federation.identity_providers WHERE organization_id = @o",
        "INSERT INTO api.webhooks (id, organization_id, url, subscribed_events, secret_ref) VALUES (gen_random_uuid(), @o, 'https://hooks.example.test/in', ARRAY['user.created'], 'ref')",
        "INSERT INTO api.webhook_deliveries (id, organization_id, webhook_id, event_id, status) SELECT gen_random_uuid(), @o, id, gen_random_uuid(), 'Queued' FROM api.webhooks WHERE organization_id = @o",
        "INSERT INTO api.report_jobs (id, organization_id, report_type, format, status, requested_by, requested_at, expires_at) VALUES (gen_random_uuid(), @o, 'user-list', 'csv', 'Queued', gen_random_uuid(), now(), now())",
        "INSERT INTO federation.sign_in_states (id, organization_id, kind, key_hash, expires_at) VALUES (gen_random_uuid(), @o, 'redirect', sha256('x'), now())",
        "INSERT INTO units.units (id, organization_id, parent_id, name, status, depth, path) VALUES (gen_random_uuid(), @o, NULL, 'Sales', 'Active', 1, '/x/')",
        "INSERT INTO units.unit_members (unit_id, organization_id, user_id, role) VALUES (gen_random_uuid(), @o, gen_random_uuid(), 'member')",
        "INSERT INTO units.groups (id, organization_id, unit_id, parent_id, name, depth, path) VALUES (gen_random_uuid(), @o, NULL, NULL, 'Staff', 1, '/y/')",
        "INSERT INTO units.group_members (group_id, organization_id, user_id) VALUES (gen_random_uuid(), @o, gen_random_uuid())",
        "INSERT INTO units.group_role_links (group_id, organization_id, role_ref, assigned_by) VALUES (gen_random_uuid(), @o, 'auditor', gen_random_uuid())",
        "INSERT INTO units.group_application_links (group_id, organization_id, application_id, assigned_by) VALUES (gen_random_uuid(), @o, gen_random_uuid(), gen_random_uuid())",
        "INSERT INTO units.unit_invitations (id, organization_id, unit_id, email_hash, role, token_hash, invited_by, created_at, expires_at) VALUES (gen_random_uuid(), @o, gen_random_uuid(), sha256('a'), 'member', sha256(@o::text::bytea), gen_random_uuid(), now(), now())",
        $"INSERT INTO apps.allowed_origins (id, organization_id, application_id, origin) VALUES (gen_random_uuid(), @o, {App}, 'https://a.test')",
        $"INSERT INTO apps.application_scopes (application_id, organization_id, scope_name) VALUES ({App}, @o, 'openid'), ({App}, @o, 'profile')",
        "INSERT INTO apps.resources (id, organization_id, identifier, name, introspection_client_id) VALUES (gen_random_uuid(), @o, 'https://orders.test', 'Orders', 'c')",
        "INSERT INTO apps.resource_scopes (resource_id, organization_id, scope_name) SELECT id, @o, 'orders.read' FROM apps.resources WHERE organization_id = @o",
        "INSERT INTO apps.scopes (id, organization_id, name, display_name) VALUES (gen_random_uuid(), @o, 'orders.read', 'Read orders')",
        "INSERT INTO apps.scope_claims (id, organization_id, scope_id, position, claim, kind, attribute) SELECT gen_random_uuid(), @o, id, 0, 'department', 'attribute', 'department' FROM apps.scopes WHERE organization_id = @o",

        "INSERT INTO protocol.oidc_applications (id, organization_id, client_id) VALUES (gen_random_uuid(), @o, 'c')",
        "INSERT INTO protocol.oidc_authorizations (id, organization_id, application_id) SELECT gen_random_uuid(), @o, id FROM protocol.oidc_applications WHERE organization_id = @o",
        "INSERT INTO protocol.oidc_tokens (id, organization_id, application_id, authorization_id, payload) SELECT gen_random_uuid(), @o, application_id, id, 'p' FROM protocol.oidc_authorizations WHERE organization_id = @o",
        "INSERT INTO protocol.oidc_scopes (id, organization_id, name) VALUES (gen_random_uuid(), @o, 'openid')",
        "INSERT INTO protocol.consumed_tokens (organization_id, token_id, expires_at) VALUES (@o, 't', now())",
        "INSERT INTO protocol.pending_logouts (organization_id, session_id, client_id, subject) VALUES (@o, gen_random_uuid(), 'c', 's')",
        "INSERT INTO protocol.backchannel_logout_deliveries (id, organization_id, session_id, client_id, endpoint, logout_token, status, next_attempt_at, expires_at) VALUES (gen_random_uuid(), @o, gen_random_uuid(), 'c', 'https://a.test/bc', 'x', 'Pending', now(), now())",

        // Roles three deep: a parent can go only after the role that names it.
        "INSERT INTO authz.roles (id, organization_id, name) VALUES (gen_random_uuid(), @o, 'a')",
        "INSERT INTO authz.roles (id, organization_id, name, parent_role_id) SELECT gen_random_uuid(), @o, 'b', id FROM authz.roles WHERE organization_id = @o AND name = 'a'",
        "INSERT INTO authz.roles (id, organization_id, name, parent_role_id) SELECT gen_random_uuid(), @o, 'c', id FROM authz.roles WHERE organization_id = @o AND name = 'b'",
        "INSERT INTO authz.role_permissions (role_id, organization_id, permission_key) SELECT id, @o, 'users.user.read' FROM authz.roles WHERE organization_id = @o",
        $"INSERT INTO authz.role_assignments (id, organization_id, subject_type, subject_id, role_ref, assigned_by) VALUES (gen_random_uuid(), @o, 'user', {User}, 'organization-owner', gen_random_uuid())",

        "INSERT INTO notify.email_settings (organization_id, host, port, security, from_address) VALUES (@o, 'smtp.test', 25, 'none', 'no-reply@a.test')",
        "INSERT INTO notify.deliveries (id, organization_id, template_key, locale, recipient_hash, payload_enc, dedupe_key, status, created_at) VALUES (gen_random_uuid(), @o, 'k', 'en', '\\x01', '\\x02', 'd', 'Queued', now())",
        "INSERT INTO notify.templates (id, organization_id, key, locale, current_version, created_at, updated_at) VALUES (gen_random_uuid(), @o, 'k', 'en', 1, now(), now())",
        "INSERT INTO notify.template_versions (template_id, organization_id, version, subject, body_html, created_at) SELECT id, @o, 1, 's', 'b', now() FROM notify.templates WHERE organization_id = @o",

        // Delivered, dead-lettered and an audit record, which the trigger copies to the chain.
        Event("Dispatched"),
        Event("DeadLettered"),
        """
        INSERT INTO core.outbox_messages (id, organization_id, type, payload, correlation_id, state)
        VALUES (gen_random_uuid(), @o, 'audit.recorded', '{"action":"organization.updated","actor":{"type":"system"},"target":{"type":"organization","id":"x"}}', 'it', 'Dispatched')
        """,
        "INSERT INTO core.idempotency_keys (organization_id, key, request_hash, response_type, response) VALUES (@o, 'k', 'h', 't', '{}')",
    ];
}
