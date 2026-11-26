using Npgsql;
using Synvro.Modules.Sessions.Application;
using Synvro.Modules.Sessions.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>Sessions on a real database: hash-only storage, expiry, revocation and organization isolation (FR-SES-001/002, Constitution I).</summary>
[Collection("postgres")]
public class SessionsIntegrationTests(PostgresFixture pg)
{
    private SessionService Service(SessionPolicy? policy = null, TimeProvider? time = null, TimeSpan? lifetime = null) =>
        new(new PostgresSessionStore(pg.App), time ?? TimeProvider.System, policy ?? new SessionPolicy(), new TestSessionPolicy { Lifetime = lifetime ?? TimeSpan.FromHours(12) });

    private async Task<string> ScalarAsync(string sql, params (string, object)[] ps)
    {
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        foreach (var (n, v) in ps) { cmd.Parameters.AddWithValue(n, v); }
        return Convert.ToString(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture)!;
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    [Trait("FR", "FR-SES-001")]
    public async Task A_session_round_trips_and_only_a_hash_is_stored()
    {
        Guid org = Guid.CreateVersion7(), user = Guid.CreateVersion7();
        var created = await Service().CreateAsync(org, user, ["pwd", "otp"], default);

        var found = await Service().ValidateAsync(org, created.Token, default);

        Assert.Equal(created.Session.SessionId, found!.SessionId);
        Assert.Equal(["pwd", "otp"], found.Amr);
        Assert.Equal(user, found.UserId);
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM sessions.sessions WHERE encode(token_hash, 'escape') = @t", ("t", created.Token)));
        Assert.Equal("32", await ScalarAsync("SELECT length(token_hash) FROM sessions.sessions WHERE id = @id", ("id", created.Session.SessionId)));
    }

    [Fact]
    [Trait("FR", "FR-SES-001")]
    [Trait("Category", "Isolation")]
    public async Task A_session_of_one_organization_is_not_valid_in_another()
    {
        Guid orgA = Guid.CreateVersion7(), orgB = Guid.CreateVersion7();
        var created = await Service().CreateAsync(orgA, Guid.CreateVersion7(), ["pwd"], default);

        Assert.Null(await Service().ValidateAsync(orgB, created.Token, default));
        Assert.False(await Service().RevokeAsync(orgB, created.Token, default));
        Assert.NotNull(await Service().ValidateAsync(orgA, created.Token, default));
    }

    [Fact]
    [Trait("FR", "FR-SES-001")]
    public async Task Revocation_ends_the_session_and_revoke_all_ends_every_session_of_the_user()
    {
        Guid org = Guid.CreateVersion7(), user = Guid.CreateVersion7();
        var a = await Service().CreateAsync(org, user, ["pwd"], default);
        var b = await Service().CreateAsync(org, user, ["pwd"], default);
        var c = await Service().CreateAsync(org, user, ["pwd"], default);

        Assert.True(await Service().RevokeAsync(org, a.Token, default));
        Assert.Null(await Service().ValidateAsync(org, a.Token, default));
        Assert.Equal(2, await Service().RevokeAllForUserAsync(org, user, default));
        Assert.Null(await Service().ValidateAsync(org, b.Token, default));
        Assert.Null(await Service().ValidateAsync(org, c.Token, default));
    }

    [Fact]
    [Trait("FR", "FR-SES-002")]
    public async Task Idle_and_absolute_expiry_apply_on_the_real_store()
    {
        var clock = new Clock();
        Guid org = Guid.CreateVersion7(), user = Guid.CreateVersion7();
        var sut = Service(new SessionPolicy(TimeSpan.FromMinutes(30)), clock, TimeSpan.FromHours(2));
        var created = await sut.CreateAsync(org, user, ["pwd"], default);

        clock.Now = clock.Now.AddMinutes(20);
        Assert.NotNull(await sut.ValidateAsync(org, created.Token, default));
        clock.Now = clock.Now.AddMinutes(25); // 25 min since the activity at +20
        Assert.NotNull(await sut.ValidateAsync(org, created.Token, default));
        clock.Now = clock.Now.AddMinutes(31);
        Assert.Null(await sut.ValidateAsync(org, created.Token, default));
    }

    [Fact]
    [Trait("FR", "FR-SES-002")]
    [Trait("AS", "AS-SES-19")]
    [Trait("Category", "Isolation")]
    public async Task The_lifetime_of_a_session_is_found_by_id_only_in_its_organization()
    {
        var clock = new Clock();
        var org = Guid.CreateVersion7();
        var sut = Service(time: clock, lifetime: TimeSpan.FromHours(2));
        var created = await sut.CreateAsync(org, Guid.CreateVersion7(), ["pwd"], default);

        Assert.True(await sut.IsWithinLifetimeAsync(org, created.Session.SessionId, default));
        Assert.False(await sut.IsWithinLifetimeAsync(Guid.CreateVersion7(), created.Session.SessionId, default));
        clock.Now = clock.Now.AddHours(2);
        Assert.False(await sut.IsWithinLifetimeAsync(org, created.Session.SessionId, default));
    }

    [Fact]
    [Trait("FR", "FR-SES-001")]
    [Trait("Category", "Isolation")]
    public async Task The_app_role_cannot_read_sessions_without_an_organization_or_delete_them()
    {
        var created = await Service().CreateAsync(Guid.CreateVersion7(), Guid.CreateVersion7(), ["pwd"], default);

        await using var connection = await pg.App.OpenConnectionAsync();
        await using var tx = await connection.BeginTransactionAsync();
        await using (var read = new NpgsqlCommand("SELECT count(*) FROM sessions.sessions", connection, tx))
        {
            Assert.Equal(0L, await read.ExecuteScalarAsync());
        }

        await using var delete = new NpgsqlCommand("DELETE FROM sessions.sessions WHERE id = @id", connection, tx);
        delete.Parameters.AddWithValue("id", created.Session.SessionId);
        await Assert.ThrowsAsync<PostgresException>(() => delete.ExecuteNonQueryAsync());
    }
}
