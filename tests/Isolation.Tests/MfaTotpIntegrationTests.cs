using System.Security.Cryptography;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.MfaTotp.Application;
using Synvro.Modules.MfaTotp.Contracts;
using Synvro.Modules.MfaTotp.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>TOTP factor on a real PostgreSQL (FR-MFA-001/002): sealed storage, organization isolation, atomic replay protection and lockout.</summary>
[Collection("postgres")]
public sealed class MfaTotpIntegrationTests(PostgresFixture pg)
{
    private readonly Guid _a = Guid.CreateVersion7();
    private readonly Guid _b = Guid.CreateVersion7();
    private readonly Guid _user = Guid.CreateVersion7();
    private static readonly string Key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    private sealed class Events : IMfaSecurityEvents
    {
        public int Locks;
        public int Used;

        public void TotpRemoved(Guid organizationId, Guid userId)
        {
        }

        public void RecoveryCodeUsed(Guid organizationId, Guid userId, int remaining) => Interlocked.Increment(ref Used);

        public void RecoveryCodesRegenerated(Guid organizationId, Guid userId)
        {
        }

        public void TotpLocked(Guid organizationId, Guid userId, DateTimeOffset lockedUntil) => Interlocked.Increment(ref Locks);
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly Clock _clock = new();
    private readonly Events _events = new();

    private MfaService Service(string? key = null) => new(new PostgresTotpStore(pg.App), new AesGcmSecretProtector(new MfaSecretKeyOptions(key ?? Key)), _clock, new MfaPolicy(), _events);

    /// <summary>The outbox rows (type and payload) of one organization that are about recovery-code use.</summary>
    private async Task<List<(string Type, string Payload, string Correlation)>> UseRecordsAsync(Guid org)
    {
        await using var connection = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(
            "SELECT type, payload::text, correlation_id FROM core.outbox_messages WHERE organization_id = @o AND (type = 'mfa.recovery_code_used' OR payload->>'action' = 'user.mfa.recovery_code.use') ORDER BY type",
            connection);
        cmd.Parameters.AddWithValue("o", org);
        var rows = new List<(string, string, string)>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2)));
        }

        return rows;
    }

    [Fact]
    [Trait("FR", "FR-MFA-003")]
    [Trait("AS", "AS-MFA-04")]
    public async Task Using_a_recovery_code_writes_one_audit_record_and_one_event_with_ids_only_and_a_refused_code_writes_none()
    {
        var service = Service();
        await EnrolAsync(service, _a);
        var codes = (await service.RegenerateRecoveryCodesAsync(_a, _user, default))!;
        Assert.Empty(await UseRecordsAsync(_a)); // generating is not a use

        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => service.VerifyRecoveryCodeAsync(_a, _user, codes[0], default)));
        Assert.Single(results, r => r == MfaOutcome.Success);
        await service.VerifyRecoveryCodeAsync(_a, _user, "AAAA-AAAA-AAAA-AAAA", default);

        var records = await UseRecordsAsync(_a);
        Assert.Equal(["audit.recorded", "mfa.recovery_code_used"], records.Select(r => r.Type));
        Assert.Single(records.Select(r => r.Correlation).Distinct());
        Assert.All(records, r =>
        {
            Assert.Contains(_user.ToString(), r.Payload, StringComparison.Ordinal);
            Assert.DoesNotContain(codes[0], r.Payload, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(RecoveryCodes.Normalize(codes[0])!, r.Payload, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(Convert.ToHexString(RecoveryCodes.Hash(codes[0])), r.Payload, StringComparison.OrdinalIgnoreCase);
        });
        Assert.Empty(await UseRecordsAsync(_b));
    }

    [Fact]
    [Trait("FR", "FR-USR-004")]
    [Trait("AS", "AS-USR-27")]
    public async Task Starting_the_second_steps_lock_publishes_one_event_with_ids_only()
    {
        var service = Service();
        await EnrolAsync(service, _a);
        async Task<List<string>> LockedAsync(Guid org)
        {
            await using var connection = await pg.Migrator.OpenConnectionAsync();
            await using var cmd = new NpgsqlCommand("SELECT payload->'data'->>'UserId' || ' ' || (SELECT count(*) FROM jsonb_object_keys(payload->'data')) FROM core.outbox_messages WHERE organization_id = @o AND type = 'mfa.locked'", connection);
            cmd.Parameters.AddWithValue("o", org);
            var rows = new List<string>();
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                rows.Add(reader.GetString(0));
            }

            return rows;
        }

        for (var i = 0; i < 4; i++)
        {
            Assert.Equal(MfaOutcome.Invalid, await service.VerifyTotpAsync(_a, _user, "000000x", default));
        }

        Assert.Empty(await LockedAsync(_a));
        Assert.Equal(MfaOutcome.Locked, await service.VerifyTotpAsync(_a, _user, "000000x", default));
        Assert.Equal(MfaOutcome.Locked, await service.VerifyTotpAsync(_a, _user, "000000x", default));

        Assert.Equal([$"{_user} 1"], await LockedAsync(_a));
        Assert.Empty(await LockedAsync(_b));
    }

    private async Task<byte[]> SecretAsync(Guid org, Guid user, string? key = null)
    {
        var factor = (await new PostgresTotpStore(pg.App).FindAsync(org, user, default))!;
        return new AesGcmSecretProtector(new MfaSecretKeyOptions(key ?? Key)).Unprotect(factor.SecretCipher, Context(org, user));
    }

    private static byte[] Context(Guid org, Guid user)
    {
        var bytes = new byte[32];
        org.TryWriteBytes(bytes.AsSpan(0, 16));
        user.TryWriteBytes(bytes.AsSpan(16, 16));
        return bytes;
    }

    private async Task<string> CodeAsync(Guid org, int offset = 0) => Totp.Code(await SecretAsync(org, _user), Totp.StepAt(_clock.Now) + offset);

    private async Task EnrolAsync(MfaService service, Guid org)
    {
        Assert.NotNull(await service.BeginTotpEnrollmentAsync(org, _user, "Acme", "ada", default));
        Assert.Equal(MfaOutcome.Success, await service.ConfirmTotpEnrollmentAsync(org, _user, await CodeAsync(org), default));
        _clock.Now = _clock.Now.AddSeconds(Totp.PeriodSeconds * 3);
    }

    [Fact]
    [Trait("FR", "FR-MFA-001")]
    [Trait("AS", "AS-MFA-01")]
    public async Task The_stored_secret_is_sealed_and_bound_to_its_user()
    {
        var service = Service();
        var enrollment = await service.BeginTotpEnrollmentAsync(_a, _user, "Acme", "ada", default);

        var factor = (await new PostgresTotpStore(pg.App).FindAsync(_a, _user, default))!;
        Assert.False(factor.Active);
        Assert.DoesNotContain(enrollment!.Secret, Convert.ToBase64String(factor.SecretCipher), StringComparison.Ordinal);
        var protector = new AesGcmSecretProtector(new MfaSecretKeyOptions(Key));
        Assert.Equal(20, protector.Unprotect(factor.SecretCipher, Context(_a, _user)).Length);
        // Moved to another user, or opened with another key, it does not open.
        Assert.ThrowsAny<CryptographicException>(() => protector.Unprotect(factor.SecretCipher, Context(_a, Guid.CreateVersion7())));
        Assert.ThrowsAny<CryptographicException>(() => new AesGcmSecretProtector(new MfaSecretKeyOptions(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)))).Unprotect(factor.SecretCipher, Context(_a, _user)));
    }

    [Theory]
    [Trait("FR", "FR-MFA-001")]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-base64!")]
    [InlineData("AAAA")]
    public async Task Without_a_valid_key_nothing_can_be_enrolled(string? key)
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => Service(key ?? string.Empty).BeginTotpEnrollmentAsync(_a, _user, "Acme", "ada", default));
    }

    [Fact]
    [Trait("FR", "FR-MFA-001")]
    [Trait("AS", "AS-MFA-01")]
    public async Task A_factor_is_invisible_to_another_organization_and_cannot_be_confirmed_there()
    {
        var service = Service();
        await service.BeginTotpEnrollmentAsync(_a, _user, "Acme", "ada", default);
        var code = await CodeAsync(_a);

        Assert.Null(await new PostgresTotpStore(pg.App).FindAsync(_b, _user, default));
        Assert.Equal(MfaOutcome.NotEnrolled, await service.ConfirmTotpEnrollmentAsync(_b, _user, code, default));
        Assert.False(await service.HasActiveTotpAsync(_a, _user, default));
        Assert.Equal(MfaOutcome.Success, await service.ConfirmTotpEnrollmentAsync(_a, _user, code, default));
    }

    [Fact]
    [Trait("FR", "FR-MFA-001")]
    public async Task Restarting_enrolment_replaces_the_pending_secret_but_never_an_active_one()
    {
        var service = Service();
        await service.BeginTotpEnrollmentAsync(_a, _user, "Acme", "ada", default);
        var first = await SecretAsync(_a, _user);
        await service.BeginTotpEnrollmentAsync(_a, _user, "Acme", "ada", default);
        Assert.NotEqual(first, await SecretAsync(_a, _user));

        Assert.Equal(MfaOutcome.Success, await service.ConfirmTotpEnrollmentAsync(_a, _user, await CodeAsync(_a), default));
        var active = await SecretAsync(_a, _user);

        Assert.Null(await service.BeginTotpEnrollmentAsync(_a, _user, "Acme", "ada", default));
        Assert.Equal(active, await SecretAsync(_a, _user));
    }

    [Fact]
    [Trait("FR", "FR-MFA-002")]
    [Trait("AS", "AS-MFA-02")]
    public async Task Concurrent_attempts_with_the_same_code_succeed_exactly_once()
    {
        var service = Service();
        await EnrolAsync(service, _a);
        var code = await CodeAsync(_a);

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => service.VerifyTotpAsync(_a, _user, code, default)));

        Assert.Equal(1, results.Count(r => r == MfaOutcome.Success));
        Assert.All(results.Where(r => r != MfaOutcome.Success), r => Assert.True(r is MfaOutcome.Replay or MfaOutcome.Locked));
    }

    [Fact]
    [Trait("FR", "FR-MFA-002")]
    [Trait("AS", "AS-MFA-03")]
    public async Task Five_consecutive_wrong_codes_lock_only_that_user_in_that_organization()
    {
        var service = Service();
        await EnrolAsync(service, _a);
        var other = Guid.CreateVersion7();
        Assert.NotNull(await service.BeginTotpEnrollmentAsync(_b, _user, "Acme", "ada", default));
        Assert.NotNull(await service.BeginTotpEnrollmentAsync(_a, other, "Acme", "bob", default));

        for (var i = 0; i < 4; i++)
        {
            Assert.Equal(MfaOutcome.Invalid, await service.VerifyTotpAsync(_a, _user, "000000", default));
        }

        Assert.Equal(MfaOutcome.Locked, await service.VerifyTotpAsync(_a, _user, "000000", default));
        Assert.Equal(1, _events.Locks);
        Assert.Equal(MfaOutcome.Locked, await service.VerifyTotpAsync(_a, _user, await CodeAsync(_a), default));
        // Not locked: the same user id in organization B, and another user in A.
        Assert.Equal(MfaOutcome.Success, await service.ConfirmTotpEnrollmentAsync(_b, _user, await CodeAsync(_b), default));
        var otherCode = Totp.Code(await SecretAsync(_a, other), Totp.StepAt(_clock.Now));
        Assert.Equal(MfaOutcome.Success, await service.ConfirmTotpEnrollmentAsync(_a, other, otherCode, default));

        _clock.Now = _clock.Now.AddMinutes(16);
        Assert.Equal(MfaOutcome.Success, await service.VerifyTotpAsync(_a, _user, await CodeAsync(_a), default));
    }

    [Fact]
    [Trait("FR", "FR-MFA-001")]
    public async Task Row_level_security_hides_factors_without_an_organization()
    {
        await Service().BeginTotpEnrollmentAsync(_a, _user, "Acme", "ada", default);

        await using var connection = await pg.App.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("SELECT count(*) FROM mfa.totp_factors", connection);
        Assert.Equal(0L, await cmd.ExecuteScalarAsync());
    }

    [Fact]
    [Trait("FR", "FR-MFA-003")]
    [Trait("AS", "AS-MFA-04")]
    public async Task Recovery_codes_are_stored_hashed_isolated_per_organization_and_single_use_under_concurrency()
    {
        var service = Service();
        await EnrolAsync(service, _a);
        var codes = (await service.RegenerateRecoveryCodesAsync(_a, _user, default))!;

        Assert.Equal(10, await service.RemainingRecoveryCodesAsync(_a, _user, default));
        Assert.Equal(0, await service.RemainingRecoveryCodesAsync(_b, _user, default));
        Assert.Equal(MfaOutcome.NotEnrolled, await service.VerifyRecoveryCodeAsync(_b, _user, codes[0], default));

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => service.VerifyRecoveryCodeAsync(_a, _user, codes[0], default)));
        Assert.Equal(1, results.Count(r => r == MfaOutcome.Success));
        Assert.Equal(1, _events.Used);
        Assert.Equal(9, await service.RemainingRecoveryCodesAsync(_a, _user, default));

        await using (var connection = await pg.Migrator.OpenConnectionAsync())
        {
            await using var cmd = new NpgsqlCommand("SELECT code_hash FROM mfa.recovery_codes WHERE organization_id = @o", connection);
            cmd.Parameters.AddWithValue("o", _a);
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                Assert.Equal(32, reader.GetFieldValue<byte[]>(0).Length);
            }
        }

        // The seven losers counted as wrong codes and locked the factor; wait the 15-minute lock out.
        _clock.Now = _clock.Now.AddMinutes(16);
        var fresh = (await service.RegenerateRecoveryCodesAsync(_a, _user, default))!;
        Assert.Equal(10, await service.RemainingRecoveryCodesAsync(_a, _user, default));
        // How many of the seven wrong codes still count depends on when the winner's success reset the counter, so the test does not rely on it: wrong (old) codes, one at a time,
        // lock the factor again within the threshold (5).
        var outcome = MfaOutcome.Invalid;
        for (var attempt = 0; attempt < 5 && outcome != MfaOutcome.Locked; attempt++)
        {
            outcome = await service.VerifyRecoveryCodeAsync(_a, _user, codes[1], default);
        }

        Assert.Equal(MfaOutcome.Locked, outcome);
        _clock.Now = _clock.Now.AddMinutes(16);
        Assert.Equal(MfaOutcome.Success, await service.VerifyRecoveryCodeAsync(_a, _user, fresh[0], default));
    }

    [Fact]
    [Trait("FR", "FR-MFA-002")]
    public async Task A_login_challenge_is_hashed_expires_belongs_to_one_organization_and_completes_one_sign_in()
    {
        var service = Service();
        await EnrolAsync(service, _a);
        var challenge = await service.CreateLoginChallengeAsync(_a, _user, default);
        var code = await CodeAsync(_a);

        await using (var connection = await pg.Migrator.OpenConnectionAsync())
        {
            await using var cmd = new NpgsqlCommand("SELECT token_hash FROM mfa.login_challenges WHERE organization_id = @o", connection);
            cmd.Parameters.AddWithValue("o", _a);
            Assert.Equal(32, ((byte[])(await cmd.ExecuteScalarAsync())!).Length);
        }

        // Another organization does not know this challenge, whatever the code.
        Assert.Equal(MfaOutcome.ChallengeInvalid, (await service.VerifyLoginChallengeAsync(_b, challenge, code, default)).Outcome);

        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => service.VerifyLoginChallengeAsync(_a, challenge, code, default)));
        Assert.Equal(1, results.Count(r => r.Outcome == MfaOutcome.Success));
        Assert.Equal(_user, results.Single(r => r.Outcome == MfaOutcome.Success).UserId);

        // An expired challenge is refused.
        var late = await service.CreateLoginChallengeAsync(_a, _user, default);
        _clock.Now = _clock.Now.AddMinutes(6);
        Assert.Equal(MfaOutcome.ChallengeInvalid, (await service.VerifyLoginChallengeAsync(_a, late, await CodeAsync(_a), default)).Outcome);
    }

    [Fact]
    [Trait("FR", "FR-MFA-004")]
    [Trait("AS", "AS-MFA-06")]
    public async Task Removal_deletes_only_that_users_authenticator_codes_and_challenges_in_that_organization()
    {
        var service = Service();
        await EnrolAsync(service, _a);
        await EnrolAsync(service, _b); // the same user id in another organization
        await service.RegenerateRecoveryCodesAsync(_a, _user, default);
        await service.RegenerateRecoveryCodesAsync(_b, _user, default);
        await service.CreateLoginChallengeAsync(_a, _user, default);

        Assert.Equal(MfaOutcome.Invalid, await service.RemoveTotpAsync(_a, _user, "000000", default));
        Assert.True(await service.HasActiveTotpAsync(_a, _user, default));
        Assert.Equal(MfaOutcome.Success, await service.RemoveTotpAsync(_a, _user, await CodeAsync(_a, 1), default));

        Assert.False(await service.HasActiveTotpAsync(_a, _user, default));
        Assert.Equal(0, await service.RemainingRecoveryCodesAsync(_a, _user, default));
        Assert.True(await service.HasActiveTotpAsync(_b, _user, default));
        Assert.Equal(10, await service.RemainingRecoveryCodesAsync(_b, _user, default));
        Assert.Equal(MfaOutcome.NotEnrolled, await service.RemoveTotpAsync(_a, _user, "123456", default));
        await using var connection = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("SELECT count(*) FROM mfa.login_challenges WHERE organization_id = @o", connection);
        cmd.Parameters.AddWithValue("o", _a);
        Assert.Equal(0L, await cmd.ExecuteScalarAsync());
    }

    private sealed record OrgCtx(OrganizationId OrganizationId, string Slug, Uri Issuer) : IOrganizationContext;

    private sealed class Accessor(Guid org) : IOrganizationContextAccessor
    {
        public IOrganizationContext? Current { get; } = new OrgCtx(new OrganizationId(org), "x", new Uri("https://x.auth.localhost/"));
    }

    private sealed class Outbox : IEventOutbox
    {
        public List<EventEnvelope> Sent { get; } = [];

        public Task EnqueueAsync(EventEnvelope envelope, CancellationToken ct)
        {
            Sent.Add(envelope);
            return Task.CompletedTask;
        }
    }

    private sealed class AdminActor : ICurrentActor
    {
        public EventActor Actor { get; } = new("user", Guid.CreateVersion7());
    }

    private sealed class FixedCorrelation : ICorrelationContext
    {
        public string Id => "it-mfa-reset";
    }

    private sealed class NowClock : IClock
    {
        public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
    }

    // FR-MFA-004, AS-MFA-05: the reset removes the factor, the recovery codes and an active lock of that user only.
    [Fact]
    [Trait("FR", "FR-MFA-004")]
    [Trait("AS", "AS-MFA-05")]
    public async Task An_administrator_reset_removes_the_factor_codes_and_lock_of_that_user_only()
    {
        var service = Service();
        await EnrolAsync(service, _a);
        Assert.NotNull(await service.RegenerateRecoveryCodesAsync(_a, _user, default));
        var other = Guid.CreateVersion7();
        Assert.NotNull(await service.BeginTotpEnrollmentAsync(_b, other, "Acme", "bob", default));
        for (var i = 0; i < 5; i++)
        {
            await service.VerifyTotpAsync(_a, _user, "000000", default);
        }

        Assert.Equal(MfaOutcome.Locked, await service.VerifyTotpAsync(_a, _user, await CodeAsync(_a), default));

        var outbox = new Outbox();
        ResetUserMfaHandler Handler(Guid org) => new(new PostgresTotpStore(pg.App), new Accessor(org), _events, outbox, new NowClock(), new AdminActor(), new FixedCorrelation());

        // Another organization cannot reset this user's MFA.
        Assert.True((await Handler(_b).HandleAsync(new ResetUserMfaCommand(_user), default)).IsFailure);
        Assert.NotNull(await new PostgresTotpStore(pg.App).FindAsync(_a, _user, default));

        Assert.True((await Handler(_a).HandleAsync(new ResetUserMfaCommand(_user), default)).IsSuccess);

        Assert.Null(await new PostgresTotpStore(pg.App).FindAsync(_a, _user, default));
        Assert.Equal(0, await service.RemainingRecoveryCodesAsync(_a, _user, default));
        Assert.NotNull(await new PostgresTotpStore(pg.App).FindAsync(_b, other, default));
        Assert.Equal(MfaEventTypes.Reset, Assert.Single(outbox.Sent).Type);

        // Nothing to reset the second time, and the user can enrol again at once (no lock left).
        Assert.True((await Handler(_a).HandleAsync(new ResetUserMfaCommand(_user), default)).IsFailure);
        Assert.NotNull(await service.BeginTotpEnrollmentAsync(_a, _user, "Acme", "ada", default));
    }

    /// <summary>The audit records (action, actor type, actor id, target id) an organization's outbox holds for actions that start with <paramref name="prefix"/>, oldest first.</summary>
    private async Task<List<(string Action, string ActorType, string? ActorId, string TargetId, string Outcome)>> AuditRecordsAsync(Guid org, string prefix)
    {
        await using var connection = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(
            "SELECT payload->>'action', payload->'actor'->>'Type', payload->'actor'->>'Id', payload->'target'->>'Id', payload->>'outcome' FROM core.outbox_messages " +
            "WHERE organization_id = @o AND type = 'audit.recorded' AND payload->>'action' LIKE @p ORDER BY created_at, id",
            connection);
        cmd.Parameters.AddWithValue("o", org);
        cmd.Parameters.AddWithValue("p", prefix + "%");
        var rows = new List<(string, string, string?, string, string)>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add((reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetString(3), reader.GetString(4)));
        }

        return rows;
    }

    // FR-MFA-007, AS-MFA-10: enrolment and removal of the user's own authenticator are recorded, in the transaction of the change, by the user.
    [Fact]
    [Trait("FR", "FR-MFA-007")]
    [Trait("AS", "AS-MFA-10")]
    public async Task Activating_and_removing_the_own_authenticator_each_write_one_audit_record_by_the_user_and_a_pending_one_writes_none()
    {
        var service = Service();
        Assert.NotNull(await service.BeginTotpEnrollmentAsync(_a, _user, "Acme", "ada", default));
        Assert.Empty(await AuditRecordsAsync(_a, "user.mfa."));

        Assert.Equal(MfaOutcome.Success, await service.ConfirmTotpEnrollmentAsync(_a, _user, await CodeAsync(_a), default));
        Assert.Equal([("user.mfa.enroll", "user", _user.ToString(), _user.ToString(), "success")], await AuditRecordsAsync(_a, "user.mfa."));

        _clock.Now = _clock.Now.AddSeconds(Totp.PeriodSeconds * 3);
        Assert.Equal(MfaOutcome.Success, await service.RemoveTotpAsync(_a, _user, await CodeAsync(_a), default));
        Assert.Equal(["user.mfa.enroll", "user.mfa.remove"], (await AuditRecordsAsync(_a, "user.mfa.")).Select(r => r.Action));
        Assert.Equal(_user.ToString(), (await AuditRecordsAsync(_a, "user.mfa.remove")).Single().ActorId);
        Assert.Empty(await AuditRecordsAsync(_b, "user.mfa."));
    }

    // FR-MFA-007: replacing the recovery codes replaces what gets a person past the second step, so it is recorded, by the user, with the new codes; no code or hash is in the record.
    [Fact]
    [Trait("FR", "FR-MFA-007")]
    [Trait("AS", "AS-MFA-10")]
    public async Task Regenerating_the_recovery_codes_writes_one_audit_record_by_the_user_without_any_code()
    {
        var service = Service();
        await EnrolAsync(service, _a);
        var codes = (await service.RegenerateRecoveryCodesAsync(_a, _user, default))!;

        var record = Assert.Single(await AuditRecordsAsync(_a, "user.mfa.recovery_codes."));
        Assert.Equal(("user.mfa.recovery_codes.regenerate", "user", _user.ToString(), _user.ToString(), "success"), record);
        Assert.Empty(await AuditRecordsAsync(_b, "user.mfa."));
        await using var connection = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("SELECT payload::text FROM core.outbox_messages WHERE organization_id = @o AND payload->>'action' = 'user.mfa.recovery_codes.regenerate'", connection);
        cmd.Parameters.AddWithValue("o", _a);
        var payload = (string)(await cmd.ExecuteScalarAsync())!;
        Assert.All(codes, c => Assert.DoesNotContain(RecoveryCodes.Normalize(c)!, payload, StringComparison.OrdinalIgnoreCase));

        // A refused regeneration (no active authenticator) writes nothing.
        Assert.Null(await service.RegenerateRecoveryCodesAsync(_a, Guid.CreateVersion7(), default));
        Assert.Single(await AuditRecordsAsync(_a, "user.mfa.recovery_codes."));
    }

    // The administrator's reset is audited by the command pipeline (user.mfa.reset, by the administrator); the store must not add a removal "by the user" for it.
    [Fact]
    [Trait("FR", "FR-MFA-007")]
    [Trait("AS", "AS-MFA-10")]
    public async Task An_administrator_reset_writes_no_removal_record_by_the_user()
    {
        var service = Service();
        await EnrolAsync(service, _a);
        var outbox = new Outbox();
        Assert.True((await new ResetUserMfaHandler(new PostgresTotpStore(pg.App), new Accessor(_a), _events, outbox, new NowClock(), new AdminActor(), new FixedCorrelation()).HandleAsync(new ResetUserMfaCommand(_user), default)).IsSuccess);
        Assert.Equal(["user.mfa.enroll"], (await AuditRecordsAsync(_a, "user.mfa.")).Select(r => r.Action));
    }
}
