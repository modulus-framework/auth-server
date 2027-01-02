using Synvro.BuildingBlocks.Application.Commands;

namespace Synvro.Modules.UsersCredentials.Infrastructure;

/// <summary>
/// Module 004's part (FR-USR-009). <c>Profile</c> and <c>Emails</c> are exported; <c>Removal</c> empties the account. The host may not delete users, addresses or credentials (FR-FND-009), so
/// those rows are overwritten and stay as the tombstone.
/// </summary>
public static class UsersPersonalData
{
    public static PersonalDataStep Profile { get; } = new("profile",
        """
        SELECT json_build_object('id', id, 'username', username, 'displayName', display_name, 'locale', locale, 'timezone', timezone, 'attributes', attributes_jsonb, 'status', status, 'createdAt', created_at, 'lastLoginAt', last_login_at)::text FROM users.users WHERE id = @u
        """,
        []);

    public static PersonalDataStep Emails { get; } = new("emails",
        """
        SELECT coalesce(json_agg(json_build_object('email', email, 'primary', is_primary, 'verifiedAt', verified_at) ORDER BY is_primary DESC, email), '[]')::text FROM users.user_emails WHERE user_id = @u
        """,
        []);

    public static PersonalDataStep Removal { get; } = new("account", null,
        [
            "DELETE FROM users.password_reset_tokens WHERE user_id = @u",
            "DELETE FROM users.invitation_tokens WHERE user_id = @u",
            "DELETE FROM users.registration_tokens WHERE user_id = @u",
            "DELETE FROM users.password_change_challenges WHERE user_id = @u",
            "DELETE FROM users.known_browsers WHERE user_id = @u",
            "DELETE FROM users.known_networks WHERE user_id = @u",
            "DELETE FROM users.lockout_notices WHERE user_id = @u",
            "DELETE FROM users.password_history WHERE user_id = @u",
            "DELETE FROM users.data_exports WHERE user_id = @u",
            "UPDATE users.password_credentials SET hash = '!', algorithm = 'none', needs_rehash = false, must_change = false, failed_attempts = 0, last_failed_at = NULL, changed_at = now() WHERE user_id = @u",
            "UPDATE users.user_emails SET email = 'deleted-' || id || '@deleted.invalid', email_normalized = 'deleted-' || id || '@deleted.invalid', verified_at = NULL WHERE user_id = @u",
            "UPDATE users.users SET username = 'deleted-' || id, display_name = NULL, locale = NULL, timezone = NULL, attributes_jsonb = '{}'::jsonb, status = 'Deleted', status_reason = NULL, locked_until = NULL, last_login_at = NULL, deleted_at = now(), updated_at = now(), row_version = row_version + 1 WHERE id = @u",
        ]);
}
