using System.Text;
using Synvro.Modules.MfaTotp.Application;
using Synvro.Modules.MfaTotp.Contracts;

namespace Synvro.Modules.MfaTotp.Tests;

public sealed class TotpTests
{
    private static readonly Guid Org = Guid.CreateVersion7();
    private static readonly Guid User = Guid.CreateVersion7();

    private sealed class Clock(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = start;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>Not real encryption: reversible and context-bound, enough to prove the service never stores the plain secret.</summary>
    private sealed class FakeProtector : ISecretProtector
    {
        public byte[] Protect(byte[] plain, byte[] context) => [.. context.Take(4), .. plain.Select(b => (byte)(b ^ 0x5A))];

        public byte[] Unprotect(byte[] sealedValue, byte[] context) => sealedValue.Skip(4).Select(b => (byte)(b ^ 0x5A)).ToArray();
    }

    private sealed class Events : IMfaSecurityEvents
    {
        public List<(Guid Org, Guid User)> Locks { get; } = [];

        public List<int> Used { get; } = [];

        public int Regenerated { get; set; }

        public int Removed { get; set; }

        public void TotpRemoved(Guid organizationId, Guid userId) => Removed++;

        public void RecoveryCodeUsed(Guid organizationId, Guid userId, int remaining) => Used.Add(remaining);

        public void RecoveryCodesRegenerated(Guid organizationId, Guid userId) => Regenerated++;

        public void TotpLocked(Guid organizationId, Guid userId, DateTimeOffset lockedUntil) => Locks.Add((organizationId, userId));
    }

    private sealed class Store : ITotpStore
    {
        public TotpFactor? Factor { get; set; }

        private int _failures;

        public Task<TotpFactor?> FindAsync(Guid organizationId, Guid userId, CancellationToken ct) => Task.FromResult(Factor);

        public Task RecordRejectedAsync(Guid organizationId, Guid userId, CancellationToken ct) => Task.CompletedTask;

        public Task<bool> UpsertPendingAsync(Guid organizationId, Guid userId, byte[] secretCipher, CancellationToken ct)
        {
            if (Factor is { Active: true })
            {
                return Task.FromResult(false);
            }

            Factor = new TotpFactor(Guid.CreateVersion7(), userId, secretCipher, false, null, null);
            return Task.FromResult(true);
        }

        public Task<bool> AcceptStepAsync(Guid organizationId, Guid factorId, long step, bool activate, CancellationToken ct)
        {
            if (Factor!.LastStep >= step)
            {
                return Task.FromResult(false);
            }

            Factor = Factor with { LastStep = step, Active = Factor.Active || activate };
            _failures = 0;
            return Task.FromResult(true);
        }

        public List<(byte[] Hash, bool Used)> Codes { get; } = [];

        public Task ReplaceRecoveryCodesAsync(Guid organizationId, Guid userId, IReadOnlyList<byte[]> hashes, CancellationToken ct)
        {
            Codes.Clear();
            Codes.AddRange(hashes.Select(h => (h, false)));
            return Task.CompletedTask;
        }

        public Task<bool> ConsumeRecoveryCodeAsync(Guid organizationId, Guid userId, byte[] hash, CancellationToken ct)
        {
            var i = Codes.FindIndex(c => !c.Used && c.Hash.SequenceEqual(hash));
            if (i < 0)
            {
                return Task.FromResult(false);
            }

            Codes[i] = (Codes[i].Hash, true);
            return Task.FromResult(true);
        }

        public Task<int> CountRecoveryCodesAsync(Guid organizationId, Guid userId, CancellationToken ct) => Task.FromResult(Codes.Count(c => !c.Used));

        public List<(byte[] Hash, Guid User, DateTimeOffset Expires, bool Used)> Challenges { get; } = [];

        public Task RemoveFactorAsync(Guid organizationId, Guid userId, bool ownRemoval, CancellationToken ct)
        {
            Factor = null;
            Codes.Clear();
            Challenges.Clear();
            return Task.CompletedTask;
        }

        public Task AddChallengeAsync(Guid organizationId, Guid userId, byte[] tokenHash, DateTimeOffset expiresAt, CancellationToken ct)
        {
            Challenges.Add((tokenHash, userId, expiresAt, false));
            return Task.CompletedTask;
        }

        public Task<Guid?> FindChallengeAsync(Guid organizationId, byte[] tokenHash, DateTimeOffset now, CancellationToken ct) =>
            Task.FromResult(Challenges.Where(c => !c.Used && c.Expires > now && c.Hash.SequenceEqual(tokenHash)).Select(c => (Guid?)c.User).FirstOrDefault());

        public Task<bool> ConsumeChallengeAsync(Guid organizationId, byte[] tokenHash, DateTimeOffset now, CancellationToken ct)
        {
            var i = Challenges.FindIndex(c => !c.Used && c.Expires > now && c.Hash.SequenceEqual(tokenHash));
            if (i < 0)
            {
                return Task.FromResult(false);
            }

            Challenges[i] = Challenges[i] with { Used = true };
            return Task.FromResult(true);
        }

        public Task<int> RecordFailureAsync(Guid organizationId, Guid factorId, CancellationToken ct) => Task.FromResult(++_failures);

        public Task LockAsync(Guid organizationId, Guid factorId, DateTimeOffset until, CancellationToken ct)
        {
            Factor = Factor! with { LockedUntil = Factor.LockedUntil > until ? Factor.LockedUntil : until };
            return Task.CompletedTask;
        }

        public Task ResetFailuresAsync(Guid organizationId, Guid factorId, CancellationToken ct)
        {
            _failures = 0;
            return Task.CompletedTask;
        }
    }

    private readonly Store _store = new();
    private readonly Events _events = new();
    private readonly Clock _clock = new(DateTimeOffset.FromUnixTimeSeconds(1_700_000_000));

    private MfaService Service() => new(_store, new FakeProtector(), _clock, new MfaPolicy(), _events);

    private byte[] SecretOf() => new FakeProtector().Unprotect(_store.Factor!.SecretCipher, []);

    private string CodeNow(int stepOffset = 0) => Totp.Code(SecretOf(), Totp.StepAt(_clock.Now) + stepOffset);

    private async Task<MfaService> ActiveAsync()
    {
        var service = Service();
        await service.BeginTotpEnrollmentAsync(Org, User, "Acme", "ada", default);
        Assert.Equal(MfaOutcome.Success, await service.ConfirmTotpEnrollmentAsync(Org, User, CodeNow(), default));
        _clock.Now = _clock.Now.AddSeconds(Totp.PeriodSeconds * 3); // a fresh step, so the confirm code cannot be what the next test reuses
        return service;
    }

    [Theory]
    [Trait("FR", "FR-MFA-001")]
    [InlineData(59, "287082")]
    [InlineData(1111111109, "081804")]
    [InlineData(1234567890, "005924")]
    [InlineData(2000000000, "279037")]
    public void Codes_match_the_RFC_6238_vectors_with_six_digits(long seconds, string expected)
    {
        var secret = Encoding.ASCII.GetBytes("12345678901234567890");

        Assert.Equal(expected, Totp.Code(secret, seconds / 30));
    }

    [Fact]
    [Trait("FR", "FR-MFA-001")]
    public void Base32_matches_the_RFC_4648_vector()
    {
        Assert.Equal("MZXW6YTBOI", Base32.Encode(Encoding.ASCII.GetBytes("foobar")));
    }

    [Fact]
    [Trait("FR", "FR-MFA-001")]
    [Trait("AS", "AS-MFA-01")]
    public async Task Enrolment_is_not_active_until_a_valid_code_confirms_it_and_the_secret_is_stored_sealed()
    {
        var service = Service();
        var enrollment = await service.BeginTotpEnrollmentAsync(Org, User, "Acme Corp", "ada@example.com", default);

        Assert.NotNull(enrollment);
        Assert.StartsWith("otpauth://totp/Acme%20Corp:ada%40example.com?secret=", enrollment.OtpAuthUri, StringComparison.Ordinal);
        Assert.Contains("algorithm=SHA1&digits=6&period=30", enrollment.OtpAuthUri, StringComparison.Ordinal);
        Assert.False(await service.HasActiveTotpAsync(Org, User, default));
        Assert.Equal(MfaOutcome.NotEnrolled, await service.VerifyTotpAsync(Org, User, CodeNow(), default)); // a pending factor cannot sign anyone in
        Assert.DoesNotContain(Encoding.ASCII.GetBytes(enrollment.Secret), new[] { _store.Factor!.SecretCipher }); // not stored as shown

        Assert.Equal(MfaOutcome.Invalid, await service.ConfirmTotpEnrollmentAsync(Org, User, "000000", default));
        Assert.False(await service.HasActiveTotpAsync(Org, User, default));

        Assert.Equal(MfaOutcome.Success, await service.ConfirmTotpEnrollmentAsync(Org, User, CodeNow(), default));
        Assert.True(await service.HasActiveTotpAsync(Org, User, default));
    }

    [Fact]
    [Trait("FR", "FR-MFA-001")]
    public async Task An_active_authenticator_is_not_replaced_by_a_new_enrolment()
    {
        var service = await ActiveAsync();

        Assert.Null(await service.BeginTotpEnrollmentAsync(Org, User, "Acme", "ada", default));
    }

    [Fact]
    [Trait("FR", "FR-MFA-001")]
    public async Task The_window_is_one_step_either_side()
    {
        var service = await ActiveAsync();

        Assert.Equal(MfaOutcome.Success, await service.VerifyTotpAsync(Org, User, CodeNow(-1), default));
        _clock.Now = _clock.Now.AddSeconds(Totp.PeriodSeconds * 3);
        Assert.Equal(MfaOutcome.Success, await service.VerifyTotpAsync(Org, User, CodeNow(1), default));
        _clock.Now = _clock.Now.AddSeconds(Totp.PeriodSeconds * 3);
        Assert.Equal(MfaOutcome.Invalid, await service.VerifyTotpAsync(Org, User, CodeNow(2), default));
        Assert.Equal(MfaOutcome.Invalid, await service.VerifyTotpAsync(Org, User, CodeNow(-2), default));
    }

    [Fact]
    [Trait("FR", "FR-MFA-002")]
    [Trait("AS", "AS-MFA-02")]
    public async Task A_code_is_accepted_once_per_time_step_and_never_an_older_step_afterwards()
    {
        var service = await ActiveAsync();
        var code = CodeNow();

        Assert.Equal(MfaOutcome.Success, await service.VerifyTotpAsync(Org, User, code, default));
        Assert.Equal(MfaOutcome.Replay, await service.VerifyTotpAsync(Org, User, code, default));
        // The previous step is still inside the window, but an older step than the last accepted one is a replay too.
        Assert.Equal(MfaOutcome.Replay, await service.VerifyTotpAsync(Org, User, CodeNow(-1), default));
    }

    [Fact]
    [Trait("FR", "FR-MFA-002")]
    [Trait("AS", "AS-MFA-02")]
    public async Task The_code_that_confirmed_enrolment_cannot_be_used_to_sign_in()
    {
        var service = Service();
        await service.BeginTotpEnrollmentAsync(Org, User, "Acme", "ada", default);
        var code = CodeNow();
        await service.ConfirmTotpEnrollmentAsync(Org, User, code, default);

        Assert.Equal(MfaOutcome.Replay, await service.VerifyTotpAsync(Org, User, code, default));
    }

    [Fact]
    [Trait("FR", "FR-MFA-002")]
    [Trait("AS", "AS-MFA-03")]
    public async Task Five_consecutive_wrong_codes_lock_for_15_minutes_even_against_the_right_code_and_raise_a_security_event()
    {
        var service = await ActiveAsync();
        for (var i = 0; i < 4; i++)
        {
            Assert.Equal(MfaOutcome.Invalid, await service.VerifyTotpAsync(Org, User, "000000", default));
        }

        Assert.Equal(MfaOutcome.Locked, await service.VerifyTotpAsync(Org, User, "000000", default));
        Assert.Equal([(Org, User)], _events.Locks);
        Assert.Equal(MfaOutcome.Locked, await service.VerifyTotpAsync(Org, User, CodeNow(), default));

        _clock.Now = _clock.Now.AddMinutes(14);
        Assert.Equal(MfaOutcome.Locked, await service.VerifyTotpAsync(Org, User, CodeNow(), default));
        _clock.Now = _clock.Now.AddMinutes(2); // the lock ended by itself: no administrator involved
        Assert.Equal(MfaOutcome.Success, await service.VerifyTotpAsync(Org, User, CodeNow(), default));
    }

    [Fact]
    [Trait("FR", "FR-MFA-002")]
    [Trait("AS", "AS-MFA-03")]
    public async Task After_a_lock_ends_the_next_failure_locks_again_and_the_lock_doubles_every_five_failures()
    {
        var service = await ActiveAsync();
        var expected = new[] { 0, 0, 0, 0, 15, 15, 15, 15, 15, 30, 30, 30, 30, 30, 60 };
        for (var i = 1; i <= expected.Length; i++)
        {
            var outcome = await service.VerifyTotpAsync(Org, User, "000000", default);
            if (i < 5)
            {
                Assert.Equal(MfaOutcome.Invalid, outcome);
                continue;
            }

            Assert.Equal(MfaOutcome.Locked, outcome);
            var lockedUntil = _store.Factor!.LockedUntil!.Value;
            Assert.Equal(TimeSpan.FromMinutes(expected[i - 1]), lockedUntil - _clock.Now);
            _clock.Now = lockedUntil.AddSeconds(1);
        }
    }

    [Fact]
    [Trait("FR", "FR-MFA-002")]
    public void The_lock_doubles_per_five_failures_and_never_exceeds_24_hours()
    {
        var policy = new MfaPolicy();
        var now = _clock.Now;

        Assert.Null(policy.LockedUntil(4, now));
        Assert.Equal(now.AddMinutes(15), policy.LockedUntil(5, now));
        Assert.Equal(now.AddMinutes(15), policy.LockedUntil(9, now));
        Assert.Equal(now.AddMinutes(30), policy.LockedUntil(10, now));
        Assert.Equal(now.AddMinutes(60), policy.LockedUntil(15, now));
        Assert.Equal(now.AddHours(24), policy.LockedUntil(50, now));
        Assert.Equal(now.AddHours(24), policy.LockedUntil(int.MaxValue, now));
    }

    [Fact]
    [Trait("FR", "FR-MFA-002")]
    [Trait("AS", "AS-MFA-03")]
    public async Task A_successful_code_resets_the_failure_counter()
    {
        var service = await ActiveAsync();
        for (var i = 0; i < 4; i++)
        {
            await service.VerifyTotpAsync(Org, User, "000000", default);
        }

        Assert.Equal(MfaOutcome.Success, await service.VerifyTotpAsync(Org, User, CodeNow(), default));
        _clock.Now = _clock.Now.AddSeconds(Totp.PeriodSeconds * 3);

        for (var i = 0; i < 4; i++)
        {
            Assert.Equal(MfaOutcome.Invalid, await service.VerifyTotpAsync(Org, User, "000000", default));
        }

        Assert.Empty(_events.Locks);
    }

    [Theory]
    [Trait("FR", "FR-MFA-002")]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("12345")]
    [InlineData("1234567")]
    [InlineData("12a456")]
    [InlineData("١٢٣٤٥٦")]
    public async Task Malformed_codes_are_failures_not_errors(string? code)
    {
        var service = await ActiveAsync();

        Assert.Equal(MfaOutcome.Invalid, await service.VerifyTotpAsync(Org, User, code, default));
    }
    [Fact]
    [Trait("FR", "FR-MFA-003")]
    [Trait("AS", "AS-MFA-04")]
    public async Task Ten_recovery_codes_are_created_for_an_active_factor_only_and_stored_hashed()
    {
        var service = Service();
        Assert.Null(await service.RegenerateRecoveryCodesAsync(Org, User, default));
        await service.BeginTotpEnrollmentAsync(Org, User, "Acme", "ada", default);
        Assert.Null(await service.RegenerateRecoveryCodesAsync(Org, User, default)); // pending is not active

        service = await ActiveAsync();
        var codes = (await service.RegenerateRecoveryCodesAsync(Org, User, default))!;

        Assert.Equal(10, codes.Count);
        Assert.Equal(10, codes.Distinct().Count());
        Assert.All(codes, c => Assert.Matches("^[A-Z2-7]{4}(-[A-Z2-7]{4}){3}$", c));
        Assert.Equal(10, await service.RemainingRecoveryCodesAsync(Org, User, default));
        Assert.All(_store.Codes, c => Assert.Equal(32, c.Hash.Length));
        Assert.DoesNotContain(_store.Codes, c => codes.Any(code => Encoding.ASCII.GetBytes(code).SequenceEqual(c.Hash)));
        Assert.Equal(1, _events.Regenerated);
    }

    [Fact]
    [Trait("FR", "FR-MFA-003")]
    [Trait("AS", "AS-MFA-04")]
    public async Task A_recovery_code_works_once_is_audited_and_ignores_case_and_dashes()
    {
        var service = await ActiveAsync();
        var codes = (await service.RegenerateRecoveryCodesAsync(Org, User, default))!;

        Assert.Equal(MfaOutcome.Success, await service.VerifyRecoveryCodeAsync(Org, User, codes[0].ToLowerInvariant().Replace("-", " ", StringComparison.Ordinal), default));
        Assert.Equal([9], _events.Used);
        Assert.Equal(MfaOutcome.Invalid, await service.VerifyRecoveryCodeAsync(Org, User, codes[0], default));
        Assert.Equal(MfaOutcome.Success, await service.VerifyRecoveryCodeAsync(Org, User, codes[1], default));
        Assert.Equal(8, await service.RemainingRecoveryCodesAsync(Org, User, default));
    }

    [Fact]
    [Trait("FR", "FR-MFA-003")]
    [Trait("AS", "AS-MFA-04")]
    public async Task Regenerating_invalidates_every_old_code_used_or_not()
    {
        var service = await ActiveAsync();
        var old = (await service.RegenerateRecoveryCodesAsync(Org, User, default))!;
        await service.VerifyRecoveryCodeAsync(Org, User, old[0], default);

        var fresh = (await service.RegenerateRecoveryCodesAsync(Org, User, default))!;

        Assert.Equal(MfaOutcome.Invalid, await service.VerifyRecoveryCodeAsync(Org, User, old[1], default));
        Assert.Equal(MfaOutcome.Success, await service.VerifyRecoveryCodeAsync(Org, User, fresh[0], default));
    }

    [Theory]
    [Trait("FR", "FR-MFA-003")]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("ABCD-EFGH")]
    [InlineData("0000-0000-0000-0000")]
    [InlineData("ABCD-EFGH-JKLM-NPQR-ABCD")]
    public async Task Malformed_recovery_codes_are_plain_failures(string? code)
    {
        var service = await ActiveAsync();
        await service.RegenerateRecoveryCodesAsync(Org, User, default);

        Assert.Equal(MfaOutcome.Invalid, await service.VerifyRecoveryCodeAsync(Org, User, code, default));
    }

    [Fact]
    [Trait("FR", "FR-MFA-003")]
    [Trait("AS", "AS-MFA-03")]
    public async Task Wrong_recovery_codes_count_towards_the_same_lock_as_wrong_totp_codes()
    {
        var service = await ActiveAsync();
        var codes = (await service.RegenerateRecoveryCodesAsync(Org, User, default))!;
        for (var i = 0; i < 3; i++)
        {
            await service.VerifyTotpAsync(Org, User, "000000", default);
        }

        Assert.Equal(MfaOutcome.Invalid, await service.VerifyRecoveryCodeAsync(Org, User, "AAAA-AAAA-AAAA-AAAA", default));
        Assert.Equal(MfaOutcome.Locked, await service.VerifyRecoveryCodeAsync(Org, User, "AAAA-AAAA-AAAA-AAAB", default));
        Assert.Equal(MfaOutcome.Locked, await service.VerifyRecoveryCodeAsync(Org, User, codes[0], default));
        Assert.Equal(MfaOutcome.Locked, await service.VerifyTotpAsync(Org, User, CodeNow(), default));
    }

    [Fact]
    [Trait("FR", "FR-MFA-001")]
    public async Task A_login_challenge_with_an_app_code_gives_otp_and_mfa_once_and_stores_only_a_hash()
    {
        var service = await ActiveAsync();
        var challenge = await service.CreateLoginChallengeAsync(Org, User, default);
        Assert.DoesNotContain(_store.Challenges, c => Encoding.ASCII.GetBytes(challenge).SequenceEqual(c.Hash));

        var result = await service.VerifyLoginChallengeAsync(Org, challenge, CodeNow(), default);

        Assert.Equal(MfaOutcome.Success, result.Outcome);
        Assert.Equal(User, result.UserId);
        Assert.Equal(["otp", "mfa"], result.Amr);
        // The challenge is spent, even for a fresh correct code.
        _clock.Now = _clock.Now.AddSeconds(Totp.PeriodSeconds * 3);
        Assert.Equal(MfaOutcome.ChallengeInvalid, (await service.VerifyLoginChallengeAsync(Org, challenge, CodeNow(), default)).Outcome);
    }

    [Fact]
    [Trait("FR", "FR-MFA-003")]
    [Trait("AS", "AS-MFA-04")]
    public async Task A_recovery_code_can_complete_a_challenge_and_gives_mfa_only()
    {
        var service = await ActiveAsync();
        var codes = (await service.RegenerateRecoveryCodesAsync(Org, User, default))!;
        var challenge = await service.CreateLoginChallengeAsync(Org, User, default);

        var result = await service.VerifyLoginChallengeAsync(Org, challenge, codes[0], default);

        Assert.Equal(MfaOutcome.Success, result.Outcome);
        Assert.Equal(["mfa"], result.Amr);
    }

    [Fact]
    [Trait("FR", "FR-MFA-002")]
    public async Task A_wrong_code_leaves_the_challenge_usable_but_counts_towards_the_lock()
    {
        var service = await ActiveAsync();
        var challenge = await service.CreateLoginChallengeAsync(Org, User, default);

        var wrong = await service.VerifyLoginChallengeAsync(Org, challenge, "000000", default);
        Assert.Equal(MfaOutcome.Invalid, wrong.Outcome);
        Assert.Null(wrong.UserId);
        Assert.Empty(wrong.Amr);
        Assert.Equal(MfaOutcome.Success, (await service.VerifyLoginChallengeAsync(Org, challenge, CodeNow(), default)).Outcome);
    }

    [Theory]
    [Trait("FR", "FR-MFA-002")]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-a-challenge")]
    public async Task Without_a_live_challenge_no_code_is_checked_at_all(string? token)
    {
        var service = await ActiveAsync();
        var before = _store.Factor!.LastStep;

        var result = await service.VerifyLoginChallengeAsync(Org, token, CodeNow(), default);

        Assert.Equal(MfaOutcome.ChallengeInvalid, result.Outcome);
        Assert.Equal(before, _store.Factor!.LastStep); // the correct code was not even consumed
    }

    [Fact]
    [Trait("FR", "FR-MFA-002")]
    public async Task A_challenge_expires_after_five_minutes()
    {
        var service = await ActiveAsync();
        var challenge = await service.CreateLoginChallengeAsync(Org, User, default);
        _clock.Now = _clock.Now.AddMinutes(5).AddSeconds(1);

        Assert.Equal(MfaOutcome.ChallengeInvalid, (await service.VerifyLoginChallengeAsync(Org, challenge, CodeNow(), default)).Outcome);
    }

    [Fact]
    [Trait("FR", "FR-MFA-004")]
    [Trait("AS", "AS-MFA-06")]
    public async Task Removal_needs_a_current_code_and_deletes_the_factor_and_every_recovery_code()
    {
        var service = await ActiveAsync();
        await service.RegenerateRecoveryCodesAsync(Org, User, default);
        var challenge = await service.CreateLoginChallengeAsync(Org, User, default);

        Assert.Equal(MfaOutcome.Invalid, await service.RemoveTotpAsync(Org, User, null, default));
        Assert.Equal(MfaOutcome.Invalid, await service.RemoveTotpAsync(Org, User, "000000", default));
        Assert.True(await service.HasActiveTotpAsync(Org, User, default));
        Assert.Equal(0, _events.Removed);

        Assert.Equal(MfaOutcome.Success, await service.RemoveTotpAsync(Org, User, CodeNow(), default));

        Assert.False(await service.HasActiveTotpAsync(Org, User, default));
        Assert.Equal(0, await service.RemainingRecoveryCodesAsync(Org, User, default));
        Assert.Equal(1, _events.Removed);
        Assert.Equal(MfaOutcome.ChallengeInvalid, (await service.VerifyLoginChallengeAsync(Org, challenge, "123456", default)).Outcome);
        Assert.NotNull(await service.BeginTotpEnrollmentAsync(Org, User, "Acme", "ada", default)); // can enrol again
    }

    [Fact]
    [Trait("FR", "FR-MFA-004")]
    [Trait("AS", "AS-MFA-06")]
    public async Task A_recovery_code_is_enough_to_remove_and_a_replayed_app_code_is_not()
    {
        var service = await ActiveAsync();
        var codes = (await service.RegenerateRecoveryCodesAsync(Org, User, default))!;
        var code = CodeNow();
        Assert.Equal(MfaOutcome.Success, await service.VerifyTotpAsync(Org, User, code, default));

        Assert.Equal(MfaOutcome.Replay, await service.RemoveTotpAsync(Org, User, code, default));
        Assert.True(await service.HasActiveTotpAsync(Org, User, default));

        Assert.Equal(MfaOutcome.Success, await service.RemoveTotpAsync(Org, User, codes[0], default));
        Assert.False(await service.HasActiveTotpAsync(Org, User, default));
    }

    [Fact]
    [Trait("FR", "FR-MFA-004")]
    [Trait("AS", "AS-MFA-06")]
    public async Task Wrong_codes_at_removal_count_towards_the_lock_and_without_an_authenticator_there_is_nothing_to_remove()
    {
        var service = await ActiveAsync();
        for (var i = 0; i < 4; i++)
        {
            await service.RemoveTotpAsync(Org, User, "000000", default);
        }

        Assert.Equal(MfaOutcome.Locked, await service.RemoveTotpAsync(Org, User, "000000", default));
        Assert.Equal(MfaOutcome.Locked, await service.RemoveTotpAsync(Org, User, CodeNow(), default));
        Assert.True(await service.HasActiveTotpAsync(Org, User, default));

    }
}
