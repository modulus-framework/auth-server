using Synvro.BuildingBlocks.Domain;
using Synvro.Modules.UsersCredentials.Application;
using Synvro.Modules.UsersCredentials.Contracts;
using Synvro.Modules.UsersCredentials.Domain;
using Synvro.Modules.UsersCredentials.Infrastructure;

namespace Synvro.Modules.UsersCredentials.Tests;

/// <summary>FR-AUT-001 / FR-USR-004: password login with uniform failures, progressive lockout and rehash on login.</summary>
public class LoginTests
{
    private static readonly Guid Org = Guid.CreateVersion7();
    private const string Password = "correct-horse-battery";

    private sealed class CountingHasher(IPasswordHasher inner) : IPasswordHasher
    {
        public int Verifies { get; private set; }
        public string Algorithm => inner.Algorithm;
        public int Hashes { get; private set; }
        public string UnmatchableHash => inner.UnmatchableHash;
        public Task<string> HashAsync(string password, CancellationToken ct) { Hashes++; return inner.HashAsync(password, ct); }
        public Task<bool> VerifyAsync(string hash, string password, CancellationToken ct) { Verifies++; return inner.VerifyAsync(hash, password, ct); }
        public bool NeedsRehash(string hash) => inner.NeedsRehash(hash);
    }

    private sealed class Store : ILoginStore
    {
        public LoginRecord? Record { get; set; }
        public string? LastIdentifier { get; private set; }
        public List<(int Attempts, DateTimeOffset? LockedUntil)> Failures { get; } = [];
        public int Successes { get; private set; }
        public List<(Guid? User, string Reason)> Rejected { get; } = [];

        public Task RecordRejectedAsync(Guid organizationId, Guid? userId, string reason, CancellationToken ct)
        {
            Rejected.Add((userId, reason));
            return Task.CompletedTask;
        }
        public string? RehashedTo { get; private set; }

        public Task<LoginRecord?> FindAsync(Guid organizationId, string identifier, IReadOnlyList<byte[]> browsers, DateTimeOffset now, CancellationToken ct)
        {
            LastIdentifier = identifier;
            return Task.FromResult(Record);
        }

        public Task RecordFailureAsync(Guid organizationId, Guid userId, byte[]? browser, int attempts, DateTimeOffset? lockedUntil, CancellationToken ct)
        {
            Failures.Add((attempts, lockedUntil));
            Record = Record! with { FailedAttempts = attempts, LockedUntil = lockedUntil };
            return Task.CompletedTask;
        }

        public Task RecordSuccessAsync(Guid organizationId, Guid userId, byte[]? browser, PasswordRehash? rehash, DateTimeOffset now, CancellationToken ct)
        {
            Successes++;
            RehashedTo = rehash?.Hash;
            Record = Record! with { FailedAttempts = 0, LockedUntil = null };
            return Task.CompletedTask;
        }
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 11, 22, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static (PasswordAuthenticator Sut, Store Store, CountingHasher Hasher, Clock Clock) Make(UserStatus status = UserStatus.Active, int iterations = 1000)
    {
        var hasher = new CountingHasher(new Pbkdf2PasswordHasher(new Pbkdf2Options(iterations)));
        var store = new Store
        {
            Record = new LoginRecord(Guid.CreateVersion7(), "ada@example.com", "Ada", status, new Pbkdf2PasswordHasher(new Pbkdf2Options(1000)).Hash(Password), 0, null),
        };
        var clock = new Clock();
        return (new PasswordAuthenticator(store, hasher, clock), store, hasher, clock);
    }

    [Fact]
    [Trait("FR", "FR-OPS-003")]
    [Trait("AS", "AS-OPS-03")]
    public async Task Each_password_sign_in_is_counted_by_its_outcome_and_nothing_else()
    {
        var (sut, _, _, _) = Make();
        var mine = new AsyncLocal<bool>();
        var counted = new List<(long Value, string Tags)>();
        using var listener = new System.Diagnostics.Metrics.MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name == "synvro.auth.password.total")
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            if (mine.Value) // other tests sign in at the same time
            {
                counted.Add((value, string.Join(";", tags.ToArray().Select(t => $"{t.Key}={t.Value}"))));
            }
        });
        listener.Start();
        mine.Value = true;

        await sut.AuthenticateAsync(Org, "ada@example.com", Password, null, default);
        await sut.AuthenticateAsync(Org, "ada@example.com", "not-the-password", null, default);
        await sut.AuthenticateAsync(Org, "", Password, null, default);

        // The label is the outcome only: no organization, user or reason (low cardinality, no personal data).
        Assert.Equal([(1L, "outcome=success"), (1L, "outcome=failure"), (1L, "outcome=failure")], counted);
    }

    [Fact]
    [Trait("FR", "FR-AUT-001")]
    public async Task The_right_password_authenticates_an_active_user()
    {
        var (sut, store, _, _) = Make();
        var result = await sut.AuthenticateAsync(Org, "Ada@Example.com", Password, null, default);

        Assert.True(result.IsSuccess);
        Assert.Equal(store.Record!.UserId, result.Value.UserId);
        Assert.Equal("ada@example.com", store.LastIdentifier); // normalised before lookup
        Assert.Equal(1, store.Successes);
    }

    // AS-AUT-01: unknown user and wrong password are indistinguishable: same error and the same amount of hashing work.
    [Fact]
    [Trait("FR", "FR-AUT-001")]
    [Trait("AS", "AS-AUT-01")]
    public async Task An_unknown_user_and_a_wrong_password_fail_identically_with_the_same_hashing_work()
    {
        var (known, _, knownHasher, _) = Make();
        var wrong = await known.AuthenticateAsync(Org, "ada@example.com", "wrong-password-123", null, default);

        var (unknown, store, unknownHasher, _) = Make();
        store.Record = null;
        var missing = await unknown.AuthenticateAsync(Org, "nobody@example.com", "wrong-password-123", null, default);

        Assert.Equal(wrong.Error.Code, missing.Error.Code);
        Assert.Equal(wrong.Error.Message, missing.Error.Message);
        Assert.Equal(ErrorKind.Unauthorized, wrong.Error.Kind);
        Assert.Equal(1, knownHasher.Verifies);
        Assert.Equal(1, unknownHasher.Verifies);
        // Making a hash costs as much as verifying one: neither case may make any.
        Assert.Equal((0, 0), (knownHasher.Hashes, unknownHasher.Hashes));
    }

    [Theory]
    [Trait("FR", "FR-AUT-001")]
    [InlineData(UserStatus.Pending)]
    [InlineData(UserStatus.Inactive)]
    [InlineData(UserStatus.Suspended)]
    [InlineData(UserStatus.Archived)]
    [InlineData(UserStatus.Deleted)]
    public async Task Only_active_users_can_log_in_and_the_failure_looks_the_same(UserStatus status)
    {
        var (sut, _, hasher, _) = Make(status);
        var result = await sut.AuthenticateAsync(Org, "ada@example.com", Password, null, default);

        Assert.Equal("authn.invalid_credentials", result.Error.Code);
        Assert.Equal(1, hasher.Verifies);
    }

    [Theory]
    [Trait("FR", "FR-AUT-001")]
    [InlineData(null, "x")]
    [InlineData("", "x")]
    [InlineData("ada@example.com", null)]
    [InlineData("ada@example.com", "")]
    public async Task Blank_input_is_an_invalid_credential_not_an_error(string? id, string? password)
    {
        var result = await Make().Sut.AuthenticateAsync(Org, id, password, null, default);
        Assert.Equal("authn.invalid_credentials", result.Error.Code);
    }

    [Fact]
    [Trait("FR", "FR-AUT-001")]
    public async Task An_oversized_password_is_refused_without_hashing_it()
    {
        var (sut, _, hasher, _) = Make();
        var result = await sut.AuthenticateAsync(Org, "ada@example.com", new string('a', 10_000), null, default);

        Assert.Equal("authn.invalid_credentials", result.Error.Code);
        Assert.Equal(0, hasher.Verifies);
    }

    // FR-USR-004: five failures lock the account for 15 minutes, even against the right password.
    [Fact]
    [Trait("FR", "FR-USR-004")]
    [Trait("AS", "AS-USR-09")]
    public async Task Five_failures_lock_the_account_for_fifteen_minutes()
    {
        var (sut, store, _, clock) = Make();
        for (var i = 0; i < 5; i++)
        {
            await sut.AuthenticateAsync(Org, "ada@example.com", "wrong-password-123", null, default);
        }

        Assert.Equal((5, clock.Now.AddMinutes(15)), store.Failures[^1]);
        Assert.All(store.Failures.Take(4), f => Assert.Null(f.LockedUntil));

        var locked = await sut.AuthenticateAsync(Org, "ada@example.com", Password, null, default);
        Assert.Equal("authn.invalid_credentials", locked.Error.Code);

        clock.Now = clock.Now.AddMinutes(16);
        Assert.True((await sut.AuthenticateAsync(Org, "ada@example.com", Password, null, default)).IsSuccess);
        Assert.Equal(0, store.Record!.FailedAttempts);
    }

    [Theory]
    [Trait("FR", "FR-USR-004")]
    [InlineData(4, 0)]
    [InlineData(5, 15)]
    [InlineData(9, 15)]
    [InlineData(10, 30)]
    [InlineData(15, 60)]
    [InlineData(20, 120)]
    [InlineData(200, 1440)]
    public void The_lock_doubles_every_five_failures_up_to_24_hours(int attempts, int minutes)
    {
        var now = DateTimeOffset.UnixEpoch;
        var locked = LockoutPolicy.LockedUntil(attempts, now);
        Assert.Equal(minutes == 0 ? null : now.AddMinutes(minutes), locked);
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    public async Task A_hash_below_the_current_cost_is_replaced_at_login()
    {
        var (sut, store, _, _) = Make(iterations: 2000);
        await sut.AuthenticateAsync(Org, "ada@example.com", Password, null, default);

        Assert.StartsWith("$pbkdf2-sha256$i=2000$", store.RehashedTo, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    public async Task A_current_hash_is_not_rewritten()
    {
        var (sut, store, _, _) = Make();
        await sut.AuthenticateAsync(Org, "ada@example.com", Password, null, default);
        Assert.Null(store.RehashedTo);
    }
}
