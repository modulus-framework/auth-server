using Synvro.Modules.Sessions.Application;
using Synvro.Modules.Sessions.Contracts;

namespace Synvro.Modules.Sessions.Tests;

/// <summary>Server-side sessions (FR-SES-001/002): opaque token, only its hash is stored, idle and absolute lifetimes, revocation.</summary>
public class SessionTests
{
    private static readonly Guid Org = Guid.CreateVersion7();
    private static readonly Guid OtherOrg = Guid.CreateVersion7();
    private static readonly Guid User = Guid.CreateVersion7();

    private sealed class Store : ISessionStore
    {
        public Dictionary<(Guid Org, Guid Id), SessionRecord> Rows { get; } = [];
        public int Touches { get; private set; }

        public Task AddAsync(Guid organizationId, SessionRecord record, CancellationToken ct) { Rows[(organizationId, record.Id)] = record; return Task.CompletedTask; }

        public Task<SessionRecord?> FindByHashAsync(Guid organizationId, byte[] tokenHash, CancellationToken ct) =>
            Task.FromResult(Rows.Where(r => r.Key.Org == organizationId && r.Value.TokenHash.SequenceEqual(tokenHash)).Select(r => r.Value).FirstOrDefault());

        public Task TouchAsync(Guid organizationId, Guid sessionId, DateTimeOffset now, CancellationToken ct)
        {
            Touches++;
            Rows[(organizationId, sessionId)] = Rows[(organizationId, sessionId)] with { LastSeenAt = now };
            return Task.CompletedTask;
        }

        public Task<bool> RevokeAsync(Guid organizationId, Guid sessionId, DateTimeOffset now, CancellationToken ct)
        {
            if (!Rows.TryGetValue((organizationId, sessionId), out var row) || row.RevokedAt is not null) { return Task.FromResult(false); }
            Rows[(organizationId, sessionId)] = row with { RevokedAt = now };
            return Task.FromResult(true);
        }

        public Task<int> RevokeAllForUserAsync(Guid organizationId, Guid userId, DateTimeOffset now, CancellationToken ct)
        {
            var n = 0;
            foreach (var key in Rows.Keys.Where(k => k.Org == organizationId && Rows[k].UserId == userId && Rows[k].RevokedAt is null).ToList())
            {
                Rows[key] = Rows[key] with { RevokedAt = now };
                n++;
            }
            return Task.FromResult(n);
        }
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 11, 22, 8, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static (SessionService Sut, Store Store, Clock Clock) Make(SessionPolicy? policy = null)
    {
        var store = new Store();
        var clock = new Clock();
        return (new SessionService(store, clock, policy ?? new SessionPolicy(TimeSpan.FromHours(1), TimeSpan.FromHours(12))), store, clock);
    }

    [Fact]
    [Trait("FR", "FR-SES-001")]
    public async Task A_session_is_created_with_an_opaque_token_and_only_its_hash_is_stored()
    {
        var (sut, store, clock) = Make();
        var created = await sut.CreateAsync(Org, User, ["pwd"], default);

        Assert.True(created.Token.Length >= 43); // 256 bits base64url
        var row = Assert.Single(store.Rows.Values);
        Assert.Equal(32, row.TokenHash.Length);
        Assert.NotEqual(System.Text.Encoding.UTF8.GetBytes(created.Token), row.TokenHash);
        Assert.Equal(clock.Now, created.Session.AuthTime);
        Assert.Equal(["pwd"], created.Session.Amr);
        Assert.Equal(User, created.Session.UserId);
    }

    [Fact]
    [Trait("FR", "FR-SES-001")]
    public async Task Tokens_are_unique()
    {
        var (sut, _, _) = Make();
        var a = await sut.CreateAsync(Org, User, ["pwd"], default);
        var b = await sut.CreateAsync(Org, User, ["pwd"], default);
        Assert.NotEqual(a.Token, b.Token);
    }

    [Fact]
    [Trait("FR", "FR-SES-001")]
    public async Task A_valid_token_returns_the_session()
    {
        var (sut, _, _) = Make();
        var created = await sut.CreateAsync(Org, User, ["pwd", "otp"], default);

        var found = await sut.ValidateAsync(Org, created.Token, default);

        Assert.Equal(created.Session.SessionId, found!.SessionId);
        Assert.Equal(["pwd", "otp"], found.Amr);
    }

    [Theory]
    [Trait("FR", "FR-SES-001")]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-a-token")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    public async Task Unknown_or_malformed_tokens_are_not_sessions(string? token)
    {
        var (sut, _, _) = Make();
        await sut.CreateAsync(Org, User, ["pwd"], default);
        Assert.Null(await sut.ValidateAsync(Org, token, default));
    }

    // Constitution I: a session of one organization is not valid in another.
    [Fact]
    [Trait("FR", "FR-SES-001")]
    public async Task A_token_is_not_valid_in_another_organization()
    {
        var (sut, _, _) = Make();
        var created = await sut.CreateAsync(Org, User, ["pwd"], default);
        Assert.Null(await sut.ValidateAsync(OtherOrg, created.Token, default));
    }

    // FR-SES-002: idle timeout and absolute lifetime.
    [Fact]
    [Trait("FR", "FR-SES-002")]
    public async Task An_idle_session_expires_but_activity_keeps_it_alive()
    {
        var (sut, _, clock) = Make();
        var created = await sut.CreateAsync(Org, User, ["pwd"], default);

        clock.Now = clock.Now.AddMinutes(50);
        Assert.NotNull(await sut.ValidateAsync(Org, created.Token, default));
        clock.Now = clock.Now.AddMinutes(50); // 100 minutes after creation, 50 after the last activity
        Assert.NotNull(await sut.ValidateAsync(Org, created.Token, default));
        clock.Now = clock.Now.AddMinutes(61);
        Assert.Null(await sut.ValidateAsync(Org, created.Token, default));
    }

    [Fact]
    [Trait("FR", "FR-SES-002")]
    public async Task A_session_ends_at_its_absolute_lifetime_even_when_active()
    {
        var (sut, _, clock) = Make();
        var created = await sut.CreateAsync(Org, User, ["pwd"], default);

        for (var i = 0; i < 12; i++) // up to 11 h 48 min
        {
            clock.Now = clock.Now.AddMinutes(59);
            Assert.NotNull(await sut.ValidateAsync(Org, created.Token, default));
        }

        clock.Now = clock.Now.AddMinutes(59); // 12 h 49 min after creation
        Assert.Null(await sut.ValidateAsync(Org, created.Token, default));
    }

    [Fact]
    [Trait("FR", "FR-SES-002")]
    public async Task Activity_is_recorded_at_most_once_a_minute()
    {
        var (sut, store, clock) = Make();
        var created = await sut.CreateAsync(Org, User, ["pwd"], default);

        await sut.ValidateAsync(Org, created.Token, default);
        clock.Now = clock.Now.AddSeconds(20);
        await sut.ValidateAsync(Org, created.Token, default);
        Assert.Equal(0, store.Touches);

        clock.Now = clock.Now.AddSeconds(50);
        await sut.ValidateAsync(Org, created.Token, default);
        Assert.Equal(1, store.Touches);
    }

    [Fact]
    [Trait("FR", "FR-SES-001")]
    public async Task A_revoked_session_is_invalid_and_revocation_is_reported_once()
    {
        var (sut, _, _) = Make();
        var created = await sut.CreateAsync(Org, User, ["pwd"], default);

        Assert.True(await sut.RevokeAsync(Org, created.Token, default));
        Assert.Null(await sut.ValidateAsync(Org, created.Token, default));
        Assert.False(await sut.RevokeAsync(Org, created.Token, default));
    }

    [Fact]
    [Trait("FR", "FR-SES-001")]
    public async Task A_session_can_be_ended_by_its_id_and_only_in_its_organization()
    {
        var (sut, _, _) = Make();
        var a = await sut.CreateAsync(Org, User, ["pwd"], default);
        var other = await sut.CreateAsync(Org, User, ["pwd"], default);

        Assert.False(await sut.RevokeByIdAsync(Guid.CreateVersion7(), a.Session.SessionId, default));
        Assert.True(await sut.RevokeByIdAsync(Org, a.Session.SessionId, default));
        Assert.False(await sut.RevokeByIdAsync(Org, a.Session.SessionId, default));

        Assert.Null(await sut.ValidateAsync(Org, a.Token, default));
        Assert.NotNull(await sut.ValidateAsync(Org, other.Token, default));
    }

    [Fact]
    [Trait("FR", "FR-SES-001")]
    public async Task Revoking_a_user_ends_all_of_their_sessions_and_only_theirs()
    {
        var (sut, _, _) = Make();
        var a = await sut.CreateAsync(Org, User, ["pwd"], default);
        var b = await sut.CreateAsync(Org, User, ["pwd"], default);
        var other = await sut.CreateAsync(Org, Guid.CreateVersion7(), ["pwd"], default);

        Assert.Equal(2, await sut.RevokeAllForUserAsync(Org, User, default));

        Assert.Null(await sut.ValidateAsync(Org, a.Token, default));
        Assert.Null(await sut.ValidateAsync(Org, b.Token, default));
        Assert.NotNull(await sut.ValidateAsync(Org, other.Token, default));
    }

    [Fact]
    [Trait("FR", "FR-SES-002")]
    public void The_default_policy_is_bounded()
    {
        var policy = new SessionPolicy();
        Assert.True(policy.IdleTimeout > TimeSpan.Zero && policy.IdleTimeout <= policy.AbsoluteLifetime);
        Assert.True(policy.AbsoluteLifetime <= TimeSpan.FromDays(1));
    }
}
