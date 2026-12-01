using System.Security.Cryptography;
using Npgsql;
using Synvro.BuildingBlocks.Application;
using Synvro.Modules.MfaTotp.Application;
using Synvro.Modules.MfaTotp.Contracts;
using Synvro.Modules.MfaTotp.Infrastructure;
using Synvro.Modules.Notifications.Contracts;
using Synvro.Modules.Protocol.Contracts;
using Synvro.Modules.Sessions.Contracts;
using Synvro.Modules.UsersCredentials.Application;
using Synvro.Modules.UsersCredentials.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>FR-USR-003 password reset on a real PostgreSQL: single-use hashed token, uniform request, policy, revocation, notice, audit and organization isolation.</summary>
[Collection("postgres")]
[Trait("Category", "Isolation")]
public class PasswordResetTests(PostgresFixture pg)
{
    private const string OldPassword = "old-password-123456";
    private const string NewPassword = "brand-new-password-9876";
    private static readonly Uri Base = new("https://acme.auth.localhost/");
    private static readonly Pbkdf2PasswordHasher Hasher = new(new Pbkdf2Options(1000));

    private sealed class Notifier : INotificationSender
    {
        public List<NotificationRequest> Sent { get; } = [];

        public Task<bool> EnqueueAsync(NotificationRequest request, CancellationToken cancellationToken)
        {
            Sent.Add(request);
            return Task.FromResult(true);
        }
    }

    private sealed class Sessions : ISessionService
    {
        public List<Guid> Revoked { get; } = [];

        public Task<CreatedSession> CreateAsync(Guid organizationId, Guid userId, IReadOnlyList<string> amr, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<SessionInfo?> ValidateAsync(Guid organizationId, string? token, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<bool> RevokeAsync(Guid organizationId, string? token, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<bool> IsWithinLifetimeAsync(Guid organizationId, Guid sessionId, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<bool> RevokeByIdAsync(Guid organizationId, Guid sessionId, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<int> RevokeAllForUserAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken)
        {
            Revoked.Add(userId);
            return Task.FromResult(1);
        }
    }

    private sealed class Tokens : IUserTokenRevoker
    {
        public List<Guid> Revoked { get; } = [];

        public Task<int> RevokeForUserAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken)
        {
            Revoked.Add(userId);
            return Task.FromResult(1);
        }
    }

    private sealed class Correlation : ICorrelationContext
    {
        public string Id => "corr-1";
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private (PasswordResetService Service, Notifier Notifier, Sessions Sessions, Tokens Tokens, Clock Clock) Build(int minimumPasswordLength = 12, TestBreachedPasswords? breached = null, TestPasswordPolicy? passwords = null)
    {
        var notifier = new Notifier();
        var sessions = new Sessions();
        var tokens = new Tokens();
        var clock = new Clock();
        return (new PasswordResetService(new PostgresPasswordResetStore(pg.App), Hasher, passwords ?? new TestPasswordPolicy { Minimum = minimumPasswordLength }, new NewPasswordPolicy(breached ?? new TestBreachedPasswords()), notifier, clock, new Correlation(), sessions, tokens), notifier, sessions, tokens, clock);
    }

    private async Task<(Guid Id, string Email)> SeedAsync(Guid org, string username, string status = "Active")
    {
        var id = Guid.CreateVersion7();
        var email = $"{username}@mail.example";
        await ExecAsync("INSERT INTO users.users (id, organization_id, username, status, display_name, locale) VALUES (@id, @org, @u, @s, 'Ada', 'fr')", ("id", id), ("org", org), ("u", username), ("s", status));
        await ExecAsync("INSERT INTO users.user_emails (id, organization_id, user_id, email, email_normalized, is_primary, verified_at) VALUES (@e, @org, @id, @m, @m, true, now())", ("e", Guid.CreateVersion7()), ("org", org), ("id", id), ("m", email));
        await ExecAsync("INSERT INTO users.password_credentials (user_id, organization_id, hash, algorithm) VALUES (@id, @org, @h, 'pbkdf2-sha256')", ("id", id), ("org", org), ("h", Hasher.Hash(OldPassword)));
        return (id, email);
    }

    private async Task ExecAsync(string sql, params (string, object)[] ps)
    {
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        foreach (var (n, v) in ps)
        {
            cmd.Parameters.AddWithValue(n, v);
        }

        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<T> ScalarAsync<T>(string sql, params (string, object)[] ps)
    {
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        foreach (var (n, v) in ps)
        {
            cmd.Parameters.AddWithValue(n, v);
        }

        return (T)Convert.ChangeType((await cmd.ExecuteScalarAsync())!, typeof(T), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static string TokenOf(NotificationRequest request) => request.Variables["link"][(request.Variables["link"].IndexOf("token=", StringComparison.Ordinal) + 6)..];

    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-23")]
    public async Task A_reset_applies_the_organizations_minimum_length_without_spending_the_link()
    {
        var (service, notifier, _, _, _) = Build(minimumPasswordLength: 30);
        var org = Guid.CreateVersion7();
        var (_, email) = await SeedAsync(org, "ada");
        await service.RequestAsync(org, Base, email, default);
        var token = TokenOf(Assert.Single(notifier.Sent));

        var refused = await service.CompleteAsync(org, token, NewPassword, default); // 23 characters
        var accepted = await service.CompleteAsync(org, token, NewPassword + "-and-longer", default);

        Assert.Equal("user.password_too_short", refused.Error.Code);
        Assert.Contains("30", refused.Error.Message, StringComparison.Ordinal);
        Assert.True(accepted.IsSuccess);
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-30")]
    [Trait("AS", "AS-USR-31")]
    public async Task A_reset_refuses_a_breached_password_and_one_it_cannot_check_without_spending_the_link()
    {
        var breached = new TestBreachedPasswords();
        var (service, notifier, sessions, _, _) = Build(breached: breached);
        var org = Guid.CreateVersion7();
        var (user, email) = await SeedAsync(org, "ada");
        await service.RequestAsync(org, Base, email, default);
        var token = TokenOf(Assert.Single(notifier.Sent));
        breached.Listed.Add(NewPassword);

        var listed = await service.CompleteAsync(org, token, NewPassword, default);
        breached.Unavailable = true;
        var unchecked_ = await service.CompleteAsync(org, token, NewPassword + "-other", default);

        Assert.Equal("user.password_breached", listed.Error.Code);
        Assert.Equal("user.password_check_unavailable", unchecked_.Error.Code);
        Assert.True(Hasher.Verify(await ScalarAsync<string>("SELECT hash FROM users.password_credentials WHERE user_id = @u", ("u", user)), OldPassword));
        Assert.Empty(sessions.Revoked);
        Assert.Single(notifier.Sent);
        breached.Unavailable = false;
        Assert.True((await service.CompleteAsync(org, token, NewPassword + "-other", default)).IsSuccess);
    }

    /// <summary>Asks for a link and takes it, an hour after the last one so that the limit on reset mails never decides.</summary>
    private static async Task<string> FreshLinkAsync(PasswordResetService service, Notifier notifier, Clock clock, Guid org, string email)
    {
        clock.Now += TimeSpan.FromMinutes(61);
        await service.RequestAsync(org, Base, email, default);
        return TokenOf(notifier.Sent.Last(n => n.TemplateKey == TemplateKeys.Reset));
    }

    private static string Numbered(int n) => $"history-password-number-{n}";

    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-33")]
    public async Task A_reset_refuses_each_of_the_last_five_passwords_without_spending_the_link()
    {
        var (service, notifier, sessions, _, clock) = Build();
        var org = Guid.CreateVersion7();
        var (user, email) = await SeedAsync(org, "ada");
        for (var n = 1; n <= 5; n++)
        {
            var done = await service.CompleteAsync(org, await FreshLinkAsync(service, notifier, clock, org, email), Numbered(n), default);
            Assert.True(done.IsSuccess, done.IsFailure ? done.Error.Code : null);
        }

        var token = await FreshLinkAsync(service, notifier, clock, org, email);
        var ended = sessions.Revoked.Count;
        var current = await ScalarAsync<string>("SELECT hash FROM users.password_credentials WHERE user_id = @u", ("u", user));

        // The current one (5) and the four before it (1 to 4).
        for (var n = 1; n <= 5; n++)
        {
            var refused = await service.CompleteAsync(org, token, Numbered(n), default);
            Assert.Equal("user.password_reused", refused.Error.Code);
            Assert.Contains("5", refused.Error.Message, StringComparison.Ordinal);
        }

        Assert.Equal(ended, sessions.Revoked.Count);
        Assert.Equal(current, await ScalarAsync<string>("SELECT hash FROM users.password_credentials WHERE user_id = @u", ("u", user)));

        // The sixth latest, the one the account began with, may be chosen again, with the same link.
        Assert.True((await service.CompleteAsync(org, token, OldPassword, default)).IsSuccess);
        // Only what the rule needs is kept: four earlier hashes beside the current one.
        Assert.Equal(4, await ScalarAsync<long>("SELECT count(*) FROM users.password_history WHERE user_id = @u AND organization_id = @o", ("u", user), ("o", org)));
        // The web host's database role reads them only within their own organization, and cannot change one.
        Assert.Equal(4, (await new PostgresPasswordResetStore(pg.App).RecentPasswordHashesAsync(org, user, 24, default)).Count - 1);
        Assert.Empty(await new PostgresPasswordResetStore(pg.App).RecentPasswordHashesAsync(Guid.CreateVersion7(), user, 24, default));
        Assert.False(await ScalarAsync<bool>("SELECT has_table_privilege('synvro_app', 'users.password_history', 'UPDATE')"));
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-33")]
    public async Task An_organization_that_asks_for_a_longer_history_gets_it()
    {
        var passwords = new TestPasswordPolicy { History = 7 };
        var (service, notifier, _, _, clock) = Build(passwords: passwords);
        var org = Guid.CreateVersion7();
        var (user, email) = await SeedAsync(org, "ada");
        for (var n = 1; n <= 6; n++)
        {
            Assert.True((await service.CompleteAsync(org, await FreshLinkAsync(service, notifier, clock, org, email), Numbered(n), default)).IsSuccess);
        }

        var token = await FreshLinkAsync(service, notifier, clock, org, email);

        Assert.Equal("user.password_reused", (await service.CompleteAsync(org, token, OldPassword, default)).Error.Code); // the seventh latest
        Assert.Equal(6, await ScalarAsync<long>("SELECT count(*) FROM users.password_history WHERE user_id = @u", ("u", user)));

        // Back at five, only the last five are refused, and the next change drops what is no longer needed.
        passwords.History = 5;
        Assert.True((await service.CompleteAsync(org, token, Numbered(1), default)).IsSuccess);
        Assert.Equal(4, await ScalarAsync<long>("SELECT count(*) FROM users.password_history WHERE user_id = @u", ("u", user)));
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-34")]
    public async Task A_reset_refuses_a_password_with_the_organizations_name_without_spending_the_link()
    {
        var (service, notifier, _, _, _) = Build(passwords: new TestPasswordPolicy { Names = ["acme-bank", "Acme Banking"] });
        var org = Guid.CreateVersion7();
        var (_, email) = await SeedAsync(org, "ada");
        await service.RequestAsync(org, Base, email, default);
        var token = TokenOf(Assert.Single(notifier.Sent));

        var refused = await service.CompleteAsync(org, token, "welcome-to-AcmeBanking-1", default);

        Assert.Equal("user.password_contains_organization_name", refused.Error.Code);
        Assert.True((await service.CompleteAsync(org, token, NewPassword, default)).IsSuccess);
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-07")]
    public async Task A_request_for_an_unknown_address_answers_the_same_and_sends_and_stores_nothing()
    {
        var (service, notifier, _, _, _) = Build();
        var org = Guid.CreateVersion7();
        var (_, email) = await SeedAsync(org, "ada");

        await service.RequestAsync(org, Base, "nobody@mail.example", default);
        await service.RequestAsync(org, Base, "not an email", default);
        await service.RequestAsync(org, Base, null, default);
        Assert.Empty(notifier.Sent);
        Assert.Equal(0, await ScalarAsync<long>("SELECT count(*) FROM users.password_reset_tokens WHERE organization_id = @o", ("o", org)));

        await service.RequestAsync(org, Base, email, default);
        var mail = Assert.Single(notifier.Sent);
        Assert.Equal(TemplateKeys.Reset, mail.TemplateKey);
        Assert.Equal("fr", mail.Locale);
        Assert.StartsWith("https://acme.auth.localhost/auth/reset-password?token=", mail.Variables["link"], StringComparison.Ordinal);
        Assert.Equal("60", mail.Variables["expires_in_minutes"]);
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AB-09")]
    public async Task A_sixth_request_within_the_hour_sends_nothing_and_a_later_one_is_allowed_again()
    {
        var (service, notifier, _, _, clock) = Build();
        var org = Guid.CreateVersion7();
        var (_, email) = await SeedAsync(org, "ada");
        var other = await SeedAsync(org, "bob");

        for (var i = 0; i < 7; i++)
        {
            await service.RequestAsync(org, Base, email, default);
        }

        Assert.Equal(5, notifier.Sent.Count);
        await service.RequestAsync(org, Base, other.Email, default);
        Assert.Equal(6, notifier.Sent.Count);

        clock.Now = clock.Now.AddMinutes(61);
        await service.RequestAsync(org, Base, email, default);
        Assert.Equal(7, notifier.Sent.Count);
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-08")]
    public async Task A_reset_sets_the_password_once_ends_sessions_and_tokens_notifies_and_audits()
    {
        var (service, notifier, sessions, tokens, _) = Build();
        var org = Guid.CreateVersion7();
        var (user, email) = await SeedAsync(org, "grace");
        await service.RequestAsync(org, Base, email, default);
        var token = TokenOf(notifier.Sent[0]);

        // Only the hash is stored: the token itself is nowhere in the database.
        Assert.Equal(0, await ScalarAsync<long>("SELECT count(*) FROM users.password_reset_tokens WHERE encode(token_hash, 'escape') LIKE '%' || @t || '%'", ("t", token)));

        var done = await service.CompleteAsync(org, token, NewPassword, default);

        Assert.True(done.IsSuccess);
        var hash = await ScalarAsync<string>("SELECT hash FROM users.password_credentials WHERE user_id = @u", ("u", user));
        Assert.True(Hasher.Verify(hash, NewPassword));
        Assert.False(Hasher.Verify(hash, OldPassword));
        Assert.Equal([user], sessions.Revoked);
        Assert.Equal([user], tokens.Revoked);
        Assert.Equal(TemplateKeys.SecurityAlert, notifier.Sent[^1].TemplateKey);
        // The notice reads as a sentence, which the system template ends with " at {time}.", and says what to do.
        var notice = Synvro.Modules.Notifications.Infrastructure.TemplateEngine.Render(
            TemplateKeys.SecurityAlert, Synvro.Modules.Notifications.Infrastructure.SystemTemplates.Find(TemplateKeys.SecurityAlert, "en")!,
            new Dictionary<string, string>(notifier.Sent[^1].Variables) { ["user.display_name"] = "Grace", ["organization.name"] = "Acme" }).BodyText!;
        Assert.Matches(@"The password of your account was changed using a password reset link sent by email\. [^_]* The password was changed at \d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}Z\.", notice);
        Assert.Contains("If you did not do this", notice, StringComparison.Ordinal);
        Assert.Contains("tell your administrator", notice, StringComparison.Ordinal);
        Assert.DoesNotContain("://", notice, StringComparison.Ordinal);
        Assert.DoesNotContain(token, notice, StringComparison.Ordinal);
        Assert.Equal(1, await ScalarAsync<long>("SELECT count(*) FROM core.outbox_messages WHERE organization_id = @o AND type = 'audit.recorded' AND payload->>'action' = 'user.password.reset'", ("o", org)));
        Assert.Equal($"user:{user}", await ScalarAsync<string>("SELECT concat(target_type, ':', target_id) FROM audit.audit_events WHERE organization_id = @o AND action = 'user.password.reset'", ("o", org))); // FR-AUD-001

        var again = await service.CompleteAsync(org, token, "another-password-4567", default);
        Assert.True(again.IsFailure);
        Assert.Equal("password_reset.invalid_token", again.Error.Code);
        Assert.True(Hasher.Verify(await ScalarAsync<string>("SELECT hash FROM users.password_credentials WHERE user_id = @u", ("u", user)), NewPassword));
    }

    private sealed class MfaEvents : IMfaSecurityEvents
    {
        public void TotpRemoved(Guid organizationId, Guid userId)
        {
        }

        public void RecoveryCodeUsed(Guid organizationId, Guid userId, int remaining)
        {
        }

        public void RecoveryCodesRegenerated(Guid organizationId, Guid userId)
        {
        }

        public void TotpLocked(Guid organizationId, Guid userId, DateTimeOffset lockedUntil)
        {
        }
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    public async Task A_reset_leaves_the_authenticator_and_recovery_codes_in_place()
    {
        var (service, notifier, _, _, clock) = Build();
        var org = Guid.CreateVersion7();
        var (user, email) = await SeedAsync(org, "mary");
        var protector = new AesGcmSecretProtector(new MfaSecretKeyOptions(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))));
        var factors = new PostgresTotpStore(pg.App);
        var mfa = new MfaService(factors, protector, clock, new MfaPolicy(), new MfaEvents());
        Assert.NotNull(await mfa.BeginTotpEnrollmentAsync(org, user, "Acme", "mary", default));
        var context = new byte[32];
        org.TryWriteBytes(context.AsSpan(0, 16));
        user.TryWriteBytes(context.AsSpan(16, 16));
        var secret = protector.Unprotect((await factors.FindAsync(org, user, default))!.SecretCipher, context);
        Assert.Equal(MfaOutcome.Success, await mfa.ConfirmTotpEnrollmentAsync(org, user, Totp.Code(secret, Totp.StepAt(clock.Now)), default));
        var codes = (await mfa.RegenerateRecoveryCodesAsync(org, user, default))!;

        await service.RequestAsync(org, Base, email, default);
        Assert.True((await service.CompleteAsync(org, TokenOf(notifier.Sent[0]), NewPassword, default)).IsSuccess);

        // The mailbox alone must not be enough: the same authenticator and the same recovery codes are still required.
        Assert.True(await mfa.HasActiveTotpAsync(org, user, default));
        Assert.Equal(codes.Count, await mfa.RemainingRecoveryCodesAsync(org, user, default));
        clock.Now = clock.Now.AddSeconds(Totp.PeriodSeconds * 3);
        Assert.Equal(MfaOutcome.Success, await mfa.VerifyTotpAsync(org, user, Totp.Code(secret, Totp.StepAt(clock.Now)), default));
    }

    [Fact]
    [Trait("FR", "FR-USR-004")]
    [Trait("AS", "AS-USR-20")]
    public async Task Completing_a_reset_ends_the_password_lockout_and_a_refused_reset_does_not()
    {
        var (service, notifier, _, _, _) = Build();
        var org = Guid.CreateVersion7();
        var (user, email) = await SeedAsync(org, "locked");
        var authenticator = new PasswordAuthenticator(new PostgresLoginStore(pg.App), Hasher, TimeProvider.System);
        for (var i = 0; i < Synvro.Modules.UsersCredentials.Domain.LockoutPolicy.Threshold; i++)
        {
            Assert.True((await authenticator.AuthenticateAsync(org, email, "wrong-password-000000", null, default)).IsFailure);
        }

        Assert.True((await authenticator.AuthenticateAsync(org, email, OldPassword, null, default)).IsFailure); // locked, even with the right password
        await service.RequestAsync(org, Base, email, default);
        var token = TokenOf(notifier.Sent[0]);

        Assert.True((await service.CompleteAsync(org, token, "short", default)).IsFailure);
        Assert.True((await service.CompleteAsync(org, "not-the-token", NewPassword, default)).IsFailure);
        Assert.True((await authenticator.AuthenticateAsync(org, email, OldPassword, null, default)).IsFailure);

        Assert.True((await service.CompleteAsync(org, token, NewPassword, default)).IsSuccess);
        Assert.Equal(user, (await authenticator.AuthenticateAsync(org, email, NewPassword, null, default)).Value.UserId);
    }

    [Fact]
    [Trait("FR", "FR-USR-004")]
    [Trait("AS", "AS-USR-26")]
    public async Task A_password_reset_makes_every_browser_of_the_account_a_stranger_again()
    {
        var (service, notifier, _, _, _) = Build();
        var org = Guid.CreateVersion7();
        var (user, email) = await SeedAsync(org, "known");
        var (other, _) = await SeedAsync(org, "bystander");
        var browsers = new PostgresKnownBrowsers(pg.App, TimeProvider.System);
        var mine = await browsers.RememberAsync(org, user, null, default);
        await browsers.RememberAsync(org, user, null, default);
        await browsers.RememberAsync(org, other, null, default);
        async Task<long> CountAsync(Guid id)
        {
            await using var command = pg.Migrator.CreateCommand("SELECT count(*) FROM users.known_browsers WHERE user_id = @id");
            command.Parameters.AddWithValue("id", id);
            return (long)(await command.ExecuteScalarAsync())!;
        }

        await service.RequestAsync(org, Base, email, default);
        var token = TokenOf(notifier.Sent[0]);
        Assert.True((await service.CompleteAsync(org, token, "short", default)).IsFailure);
        Assert.Equal(2, await CountAsync(user));

        Assert.True((await service.CompleteAsync(org, token, NewPassword, default)).IsSuccess);

        Assert.Equal(0, await CountAsync(user));
        Assert.Equal(1, await CountAsync(other));
        var authenticator = new PasswordAuthenticator(new PostgresLoginStore(pg.App), Hasher, TimeProvider.System);
        for (var i = 0; i < Synvro.Modules.UsersCredentials.Domain.LockoutPolicy.Threshold; i++)
        {
            Assert.True((await authenticator.AuthenticateAsync(org, email, "wrong-password-000000", null, default)).IsFailure);
        }

        Assert.True((await authenticator.AuthenticateAsync(org, email, NewPassword, mine, default)).IsFailure);
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-42")]
    public async Task A_reset_removes_the_mark_that_asked_for_a_new_password()
    {
        var (service, notifier, _, _, _) = Build();
        var org = Guid.CreateVersion7();
        var (user, email) = await SeedAsync(org, "marked");
        await ExecAsync("UPDATE users.password_credentials SET must_change = true WHERE user_id = @id", ("id", user));
        await service.RequestAsync(org, Base, email, default);

        Assert.True((await service.CompleteAsync(org, TokenOf(notifier.Sent[0]), NewPassword, default)).IsSuccess);

        Assert.False(await ScalarAsync<bool>("SELECT must_change FROM users.password_credentials WHERE user_id = @id", ("id", user)));
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-06")]
    public async Task A_weak_password_is_refused_with_the_reason_and_does_not_use_up_the_link()
    {
        var (service, notifier, sessions, _, _) = Build();
        var org = Guid.CreateVersion7();
        var (_, email) = await SeedAsync(org, "alan");
        await service.RequestAsync(org, Base, email, default);
        var token = TokenOf(notifier.Sent[0]);

        var weak = await service.CompleteAsync(org, token, "short", default);
        Assert.Equal("user.password_too_short", weak.Error.Code);
        Assert.Empty(sessions.Revoked);

        Assert.True((await service.CompleteAsync(org, token, NewPassword, default)).IsSuccess);
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    public async Task Expired_foreign_superseded_and_unknown_tokens_are_all_the_same_invalid_answer()
    {
        var (service, notifier, _, _, clock) = Build();
        var org = Guid.CreateVersion7();
        var other = Guid.CreateVersion7();
        var (_, email) = await SeedAsync(org, "edsger");

        await service.RequestAsync(org, Base, email, default);
        var first = TokenOf(notifier.Sent[0]);
        await service.RequestAsync(org, Base, email, default);
        var second = TokenOf(notifier.Sent[1]);

        Assert.Equal("password_reset.invalid_token", (await service.CompleteAsync(org, first, NewPassword, default)).Error.Code);
        Assert.Equal("password_reset.invalid_token", (await service.CompleteAsync(other, second, NewPassword, default)).Error.Code);
        Assert.Equal("password_reset.invalid_token", (await service.CompleteAsync(org, "made-up", NewPassword, default)).Error.Code);
        Assert.Equal("password_reset.invalid_token", (await service.CompleteAsync(org, null, NewPassword, default)).Error.Code);

        clock.Now = clock.Now.AddMinutes(61);
        Assert.Equal("password_reset.invalid_token", (await service.CompleteAsync(org, second, NewPassword, default)).Error.Code);
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    public async Task A_suspended_user_gets_no_reset_mail_and_a_token_issued_earlier_stops_working()
    {
        var (service, notifier, _, _, _) = Build();
        var org = Guid.CreateVersion7();
        var (user, email) = await SeedAsync(org, "barbara");
        await service.RequestAsync(org, Base, email, default);
        var token = TokenOf(notifier.Sent[0]);

        await ExecAsync("UPDATE users.users SET status = 'Suspended' WHERE id = @u", ("u", user));
        await service.RequestAsync(org, Base, email, default);

        Assert.Single(notifier.Sent);
        Assert.Equal("password_reset.invalid_token", (await service.CompleteAsync(org, token, NewPassword, default)).Error.Code);
    }
}
