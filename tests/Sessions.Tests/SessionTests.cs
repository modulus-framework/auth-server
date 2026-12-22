using Synvro.Modules.OrganizationTenancy.Contracts;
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

        public Task<SessionRecord?> FindByIdAsync(Guid organizationId, Guid sessionId, CancellationToken ct) =>
            Task.FromResult(Rows.GetValueOrDefault((organizationId, sessionId)));

        public Task TouchAsync(Guid organizationId, Guid sessionId, DateTimeOffset now, CancellationToken ct)
        {
            Touches++;
            Rows[(organizationId, sessionId)] = Rows[(organizationId, sessionId)] with { LastSeenAt = now };
            return Task.CompletedTask;
        }

        public Task<bool> RevokeAsync(Guid organizationId, Guid sessionId, SessionEnd how, DateTimeOffset now, CancellationToken ct)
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

        public Task<int> RevokeOthersForUserAsync(Guid organizationId, Guid userId, Guid keepSessionId, DateTimeOffset now, CancellationToken ct)
        {
            var others = Rows.Keys.Where(k => k.Org == organizationId && k.Id != keepSessionId && Rows[k].UserId == userId && Rows[k].RevokedAt is null).ToList();
            others.ForEach(key => Rows[key] = Rows[key] with { RevokedAt = now });
            return Task.FromResult(others.Count);
        }

        public Task<IReadOnlyList<SessionRecord>> ListOpenForUserAsync(Guid organizationId, Guid userId, DateTimeOffset now, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<SessionRecord>>([.. Rows.Where(r => r.Key.Item1 == organizationId && r.Value.UserId == userId && r.Value.RevokedAt is null && r.Value.AbsoluteExpiresAt > now).Select(r => r.Value).OrderByDescending(r => r.CreatedAt)]);

        public Task<IReadOnlyList<SessionRecord>> ListLivePageAsync(Guid organizationId, Guid userId, DateTimeOffset now, DateTimeOffset seenAfter, DateTimeOffset createdAfter, Guid? beforeId, int limit, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<SessionRecord>>([.. Rows.Where(r => r.Key.Org == organizationId).Select(r => r.Value)
                .Where(v => v.UserId == userId && v.RevokedAt is null && v.AbsoluteExpiresAt > now && v.LastSeenAt > seenAfter && v.CreatedAt > createdAfter && (beforeId is not { } before || string.CompareOrdinal(v.Id.ToString("N"), before.ToString("N")) < 0))
                .OrderByDescending(v => v.Id.ToString("N"), StringComparer.Ordinal).Take(limit)]);

        public DateTimeOffset? SignedOut { get; set; }

        public Task<DateTimeOffset?> SignedOutBeforeAsync(Guid organizationId, CancellationToken ct) => Task.FromResult(SignedOut);

        public Task<int> SignOutAllAsync(Guid organizationId, DateTimeOffset now, CancellationToken ct)
        {
            SignedOut = now;
            return RevokeAllOfOrganization(organizationId, now);
        }

        private Task<int> RevokeAllOfOrganization(Guid organizationId, DateTimeOffset now)
        {
            var open = Rows.Keys.Where(k => k.Org == organizationId && Rows[k].RevokedAt is null).ToList();
            open.ForEach(key => Rows[key] = Rows[key] with { RevokedAt = now });
            return Task.FromResult(open.Count);
        }

        public Task<bool> ReplaceTokenHashAsync(Guid organizationId, Guid sessionId, byte[] tokenHash, CancellationToken ct)
        {
            if (!Rows.TryGetValue((organizationId, sessionId), out var row) || row.RevokedAt is not null) { return Task.FromResult(false); }
            Rows[(organizationId, sessionId)] = row with { TokenHash = tokenHash };
            return Task.FromResult(true);
        }
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 11, 22, 8, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Lifetimes : IOrganizationSessionPolicy
    {
        public TimeSpan Value { get; set; } = TimeSpan.FromHours(12);
        public bool Unreadable { get; set; }
        public ConcurrentSessionLimit? Limit { get; set; }
        public TimeSpan? Idle { get; set; }

        public Task<TimeSpan?> IdleTimeoutAsync(Guid organizationId, CancellationToken ct) => Task.FromResult(Idle);

        public Task<ConcurrentSessionLimit?> ConcurrentLimitAsync(Guid organizationId, CancellationToken ct) => Task.FromResult(Limit);

        public Task<TimeSpan> AbsoluteLifetimeAsync(Guid organizationId, CancellationToken ct) =>
            Unreadable ? throw new InvalidOperationException("unreadable") : Task.FromResult(Value);
    }

    private static (SessionService Sut, Store Store, Clock Clock) Make(Lifetimes? lifetimes = null)
    {
        var store = new Store();
        var clock = new Clock();
        return (new SessionService(store, clock, new SessionPolicy(TimeSpan.FromHours(1)), lifetimes ?? new Lifetimes()), store, clock);
    }

    /// <summary>Stays active every 50 minutes until <paramref name="minutes"/> after now, so idle expiry never decides.</summary>
    private static async Task ActiveForAsync(SessionService sut, Clock clock, string token, int minutes)
    {
        for (var left = minutes; left > 0; left -= 50)
        {
            clock.Now = clock.Now.AddMinutes(Math.Min(50, left));
            await sut.ValidateAsync(Org, token, default);
        }
    }

    [Fact]
    [Trait("FR", "FR-SES-002")]
    [Trait("AS", "AS-SES-18")]
    public async Task A_new_session_ends_after_the_lifetime_of_its_organization()
    {
        var lifetimes = new Lifetimes { Value = TimeSpan.FromHours(2) };
        var (sut, store, clock) = Make(lifetimes);
        var created = await sut.CreateAsync(Org, User, ["pwd"], default);

        Assert.Equal(clock.Now.AddHours(2), Assert.Single(store.Rows.Values).AbsoluteExpiresAt);
        await ActiveForAsync(sut, clock, created.Token, 119);
        Assert.NotNull(await sut.ValidateAsync(Org, created.Token, default));
        clock.Now = clock.Now.AddMinutes(1);
        Assert.Null(await sut.ValidateAsync(Org, created.Token, default));
    }

    [Fact]
    [Trait("FR", "FR-SES-002")]
    [Trait("AS", "AS-SES-18")]
    public async Task A_shortened_lifetime_ends_an_older_open_session_at_its_next_use()
    {
        var lifetimes = new Lifetimes();
        var (sut, _, clock) = Make(lifetimes);
        var created = await sut.CreateAsync(Org, User, ["pwd"], default);
        await ActiveForAsync(sut, clock, created.Token, 90);
        Assert.NotNull(await sut.ValidateAsync(Org, created.Token, default));

        lifetimes.Value = TimeSpan.FromMinutes(60);

        Assert.Null(await sut.ValidateAsync(Org, created.Token, default));
        Assert.False(await sut.IsWithinLifetimeAsync(Org, created.Session.SessionId, default));
    }

    [Fact]
    [Trait("FR", "FR-SES-002")]
    [Trait("AS", "AS-SES-18")]
    public async Task A_lengthened_lifetime_does_not_extend_an_open_session()
    {
        var lifetimes = new Lifetimes { Value = TimeSpan.FromHours(2) };
        var (sut, _, clock) = Make(lifetimes);
        var created = await sut.CreateAsync(Org, User, ["pwd"], default);

        lifetimes.Value = TimeSpan.FromHours(24);
        await ActiveForAsync(sut, clock, created.Token, 120);

        Assert.Null(await sut.ValidateAsync(Org, created.Token, default));
        Assert.False(await sut.IsWithinLifetimeAsync(Org, created.Session.SessionId, default));
    }

    [Fact]
    [Trait("FR", "FR-SES-002")]
    [Trait("AS", "AS-SES-18")]
    public async Task An_unreadable_lifetime_creates_and_accepts_no_session()
    {
        var lifetimes = new Lifetimes();
        var (sut, store, _) = Make(lifetimes);
        var created = await sut.CreateAsync(Org, User, ["pwd"], default);
        lifetimes.Unreadable = true;

        await Assert.ThrowsAsync<InvalidOperationException>(() => sut.CreateAsync(Org, User, ["pwd"], default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => sut.ValidateAsync(Org, created.Token, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => sut.IsWithinLifetimeAsync(Org, created.Session.SessionId, default));
        Assert.Single(store.Rows);
    }

    // AS-SES-19: for tokens only the absolute lifetime counts here.
    [Fact]
    [Trait("FR", "FR-SES-002")]
    [Trait("AS", "AS-SES-19")]
    public async Task An_idle_or_replaced_session_is_still_within_its_lifetime()
    {
        var (sut, _, clock) = Make();
        var idle = await sut.CreateAsync(Org, User, ["pwd"], default);
        var replaced = await sut.CreateAsync(Org, User, ["pwd"], default);
        await sut.RevokeAsync(Org, replaced.Token, default);
        clock.Now = clock.Now.AddHours(3);

        Assert.True(await sut.IsWithinLifetimeAsync(Org, idle.Session.SessionId, default));
        Assert.True(await sut.IsWithinLifetimeAsync(Org, replaced.Session.SessionId, default));
        clock.Now = clock.Now.AddHours(9);
        Assert.False(await sut.IsWithinLifetimeAsync(Org, idle.Session.SessionId, default));
    }

    [Fact]
    [Trait("FR", "FR-SES-002")]
    [Trait("AS", "AS-SES-19")]
    public async Task An_unknown_session_or_one_of_another_organization_is_not_within_its_lifetime()
    {
        var (sut, _, _) = Make();
        var created = await sut.CreateAsync(Org, User, ["pwd"], default);

        Assert.False(await sut.IsWithinLifetimeAsync(OtherOrg, created.Session.SessionId, default));
        Assert.False(await sut.IsWithinLifetimeAsync(Org, Guid.CreateVersion7(), default));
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
        var absolute = TimeSpan.FromMinutes(IOrganizationSessionPolicy.DefaultAbsoluteMinutes);
        Assert.True(policy.IdleTimeout > TimeSpan.Zero && policy.IdleTimeout <= absolute);
        Assert.True(absolute <= TimeSpan.FromDays(1));
    }

    [Fact]
    [Trait("FR", "FR-SES-002")]
    [Trait("AS", "AS-SES-03")]
    public async Task With_a_limit_of_one_and_evict_oldest_the_second_sign_in_ends_the_first()
    {
        var (sut, store, clock) = Make(new Lifetimes { Limit = new ConcurrentSessionLimit(1, ConcurrentSessionStrategy.EvictOldest) });
        var first = await sut.CreateAsync(Org, User, ["pwd"], default);
        clock.Now = clock.Now.AddMinutes(5);

        var admission = await sut.AdmitAsync(Org, User, default);

        Assert.True(admission.Allowed);
        Assert.Equal([first.Session.SessionId], admission.Ended);
        Assert.Null(await sut.ValidateAsync(Org, first.Token, default));
        var second = await sut.CreateAsync(Org, User, ["pwd"], default);
        Assert.NotNull(await sut.ValidateAsync(Org, second.Token, default));
        Assert.Equal(1, store.Rows.Values.Count(r => r.RevokedAt is null));
    }

    [Fact]
    [Trait("FR", "FR-SES-002")]
    [Trait("AS", "AS-SES-03")]
    public async Task With_block_the_second_sign_in_is_refused_and_the_first_stays()
    {
        var (sut, _, _) = Make(new Lifetimes { Limit = new ConcurrentSessionLimit(1, ConcurrentSessionStrategy.Block) });
        var first = await sut.CreateAsync(Org, User, ["pwd"], default);

        var admission = await sut.AdmitAsync(Org, User, default);

        Assert.False(admission.Allowed);
        Assert.Empty(admission.Ended);
        Assert.NotNull(await sut.ValidateAsync(Org, first.Token, default));
    }

    [Fact]
    [Trait("FR", "FR-SES-002")]
    [Trait("AS", "AS-SES-03")]
    public async Task The_limit_counts_live_sessions_of_one_person_only_and_the_oldest_go_first()
    {
        var (sut, _, clock) = Make(new Lifetimes { Limit = new ConcurrentSessionLimit(2, ConcurrentSessionStrategy.EvictOldest) });
        var a = await sut.CreateAsync(Org, User, ["pwd"], default);
        clock.Now = clock.Now.AddMinutes(1);
        var b = await sut.CreateAsync(Org, User, ["pwd"], default);
        clock.Now = clock.Now.AddMinutes(1);
        var c = await sut.CreateAsync(Org, User, ["pwd"], default);
        var other = await sut.CreateAsync(Org, Guid.CreateVersion7(), ["pwd"], default);
        var elsewhere = await sut.CreateAsync(OtherOrg, User, ["pwd"], default);

        // Three are open for a limit of 2; one more is coming: the two oldest have to go.
        var admission = await sut.AdmitAsync(Org, User, default);

        Assert.Equal([a.Session.SessionId, b.Session.SessionId], admission.Ended);
        Assert.NotNull(await sut.ValidateAsync(Org, c.Token, default));
        Assert.NotNull(await sut.ValidateAsync(Org, other.Token, default));
        Assert.NotNull(await sut.ValidateAsync(OtherOrg, elsewhere.Token, default));
    }

    [Fact]
    [Trait("FR", "FR-SES-002")]
    [Trait("AS", "AS-SES-03")]
    public async Task Without_a_limit_everyone_is_admitted_and_nothing_ends()
    {
        var (sut, _, _) = Make();
        for (var i = 0; i < 5; i++)
        {
            await sut.CreateAsync(Org, User, ["pwd"], default);
        }

        var admission = await sut.AdmitAsync(Org, User, default);

        Assert.True(admission.Allowed);
        Assert.Empty(admission.Ended);
    }

    [Fact]
    [Trait("FR", "FR-SES-002")]
    [Trait("AS", "AS-SES-02")]
    public async Task The_idle_timeout_of_the_organization_decides_and_the_host_default_applies_without_one()
    {
        var lifetimes = new Lifetimes { Idle = TimeSpan.FromMinutes(10) };
        var (sut, _, clock) = Make(lifetimes);
        var created = await sut.CreateAsync(Org, User, ["pwd"], default);

        clock.Now = clock.Now.AddMinutes(9);
        Assert.NotNull(await sut.ValidateAsync(Org, created.Token, default)); // use renews the idle time
        clock.Now = clock.Now.AddMinutes(11);
        Assert.Null(await sut.ValidateAsync(Org, created.Token, default));

        // Without a setting the host's one hour applies.
        lifetimes.Idle = null;
        var other = await sut.CreateAsync(Org, User, ["pwd"], default);
        clock.Now = clock.Now.AddMinutes(59);
        Assert.NotNull(await sut.ValidateAsync(Org, other.Token, default));
        clock.Now = clock.Now.AddMinutes(61);
        Assert.Null(await sut.ValidateAsync(Org, other.Token, default));
    }

    [Fact]
    [Trait("FR", "FR-SES-002")]
    [Trait("AS", "AS-SES-02")]
    public async Task A_shorter_idle_timeout_applies_at_once_to_sessions_already_open_and_the_listing_shows_it()
    {
        var lifetimes = new Lifetimes();
        var (sut, _, clock) = Make(lifetimes);
        var created = await sut.CreateAsync(Org, User, ["pwd"], default);
        clock.Now = clock.Now.AddMinutes(20);
        Assert.Equal(created.Session.SessionId, Assert.Single(await sut.ListLiveAsync(Org, User, null, 10, default)).Id);

        lifetimes.Idle = TimeSpan.FromMinutes(15); // the administrator shortens it

        Assert.Empty(await sut.ListLiveAsync(Org, User, null, 10, default));
        Assert.Null(await sut.ValidateAsync(Org, created.Token, default));

        lifetimes.Idle = TimeSpan.FromMinutes(30);
        var again = await sut.CreateAsync(Org, User, ["pwd"], default);
        // A longer timeout applies to the open one too: its idle time is judged from when it was last used.
        var listed = await sut.ListLiveAsync(Org, User, null, 10, default);
        Assert.Equal(2, listed.Count);
        Assert.Equal(clock.Now.AddMinutes(30), listed.Single(l => l.Id == again.Session.SessionId).IdleExpiresAt);
        Assert.NotNull(await sut.ValidateAsync(Org, again.Token, default));
    }
}
