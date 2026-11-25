using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.Modules.Protocol.Infrastructure;

namespace Synvro.Isolation.Tests.Protocol;

/// <summary>Retention of tokens and authorizations (FR-OID-008, AS-OID-11): dead rows go after 30 / 90 days, active rows and other organizations are never touched.</summary>
[Collection("postgres")]
public sealed class RetentionTests(PostgresFixture pg)
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;
    private readonly Guid _a = Guid.CreateVersion7();
    private readonly Guid _b = Guid.CreateVersion7();
    private readonly RetentionOptions _options = new();

    private sealed class Lister(params Guid[] ids) : IOrganizationLister
    {
        public Task<IReadOnlyList<Guid>> ListIdsAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<Guid>>(ids);
    }

    private async Task<NpgsqlConnection> OpenAsync(Guid organization)
    {
        var connection = await pg.App.OpenConnectionAsync();
        await using var set = new NpgsqlCommand("SELECT set_config('app.organization_id', @o, false)", connection);
        set.Parameters.AddWithValue("o", organization.ToString());
        await set.ExecuteNonQueryAsync();
        return connection;
    }

    private async Task<Guid> AuthorizationAsync(Guid org, string status, string type, int createdDaysAgo, int? inactiveDaysAgo)
    {
        var id = Guid.CreateVersion7();
        await using var c = await OpenAsync(org);
        await using var cmd = new NpgsqlCommand("INSERT INTO protocol.oidc_authorizations (id, organization_id, status, type, creation_date) VALUES (@id, @o, @s, @t, @c)", c);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("o", org);
        cmd.Parameters.AddWithValue("s", status);
        cmd.Parameters.AddWithValue("t", type);
        cmd.Parameters.AddWithValue("c", Now.AddDays(-createdDaysAgo));
        await cmd.ExecuteNonQueryAsync();
        await StampAsync(c, "oidc_authorizations", id, inactiveDaysAgo);
        return id;
    }

    /// <summary>The trigger stamps "now"; tests move the stamp into the past to simulate age.</summary>
    private static async Task StampAsync(NpgsqlConnection c, string table, Guid id, int? daysAgo)
    {
        if (daysAgo is null)
        {
            return;
        }

        await using var cmd = new NpgsqlCommand($"UPDATE protocol.{table} SET inactive_at = @t WHERE id = @id", c);
        cmd.Parameters.AddWithValue("t", Now.AddDays(-daysAgo.Value));
        cmd.Parameters.AddWithValue("id", id);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<Guid> TokenAsync(Guid org, string status, int? expiresInDays, int? inactiveDaysAgo, Guid? authorization = null)
    {
        var id = Guid.CreateVersion7();
        await using var c = await OpenAsync(org);
        await using var cmd = new NpgsqlCommand("INSERT INTO protocol.oidc_tokens (id, organization_id, status, type, creation_date, expiration_date, authorization_id) VALUES (@id, @o, @s, 'refresh_token', @c, @e, @a)", c);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("o", org);
        cmd.Parameters.AddWithValue("s", status);
        cmd.Parameters.AddWithValue("c", Now.AddDays(-200));
        cmd.Parameters.AddWithValue("e", expiresInDays is { } d ? Now.AddDays(d) : DBNull.Value);
        cmd.Parameters.AddWithValue("a", (object?)authorization ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync();
        await StampAsync(c, "oidc_tokens", id, inactiveDaysAgo);
        return id;
    }

    private async Task<bool> ExistsAsync(Guid org, string table, Guid id)
    {
        await using var c = await OpenAsync(org);
        await using var cmd = new NpgsqlCommand($"SELECT count(*) FROM protocol.{table} WHERE id = @id", c);
        cmd.Parameters.AddWithValue("id", id);
        return (long)(await cmd.ExecuteScalarAsync())! == 1;
    }

    [Fact]
    [Trait("FR", "FR-OID-008")]
    [Trait("AS", "AS-OID-11")]
    public async Task Tokens_are_removed_30_days_after_they_became_inactive_and_active_ones_never()
    {
        var revokedOld = await TokenAsync(_a, "revoked", -100, 31);
        var redeemedOld = await TokenAsync(_a, "redeemed", -100, 45);
        var expiredOld = await TokenAsync(_a, "valid", -31, null); // expired 31 days ago, still marked valid
        var revokedYoung = await TokenAsync(_a, "revoked", null, 29);
        var expiredYoung = await TokenAsync(_a, "valid", -10, null);
        var active = await TokenAsync(_a, "valid", 5, null);
        var activeNoExpiry = await TokenAsync(_a, "valid", null, null);
        var redeemedUnexpired = await TokenAsync(_a, "redeemed", 5, 40); // keeps reuse detection until it expires
        var revokedUnexpired = await TokenAsync(_a, "revoked", 5, 40);

        var result = await new ProtocolPruner(pg.App).PruneAsync(_a, _options, Now, CancellationToken.None);

        Assert.Equal(3, result.Tokens);
        Assert.All(new[] { revokedOld, redeemedOld, expiredOld }, id => Assert.False(ExistsAsync(_a, "oidc_tokens", id).Result));
        Assert.All(new[] { revokedYoung, expiredYoung, active, activeNoExpiry, redeemedUnexpired, revokedUnexpired }, id => Assert.True(ExistsAsync(_a, "oidc_tokens", id).Result));
    }

    [Fact]
    [Trait("FR", "FR-OID-008")]
    [Trait("AS", "AS-OID-11")]
    public async Task Authorizations_are_removed_after_90_days_but_valid_permanent_ones_never()
    {
        var revokedOld = await AuthorizationAsync(_a, "revoked", "permanent", 400, 91);
        var revokedYoung = await AuthorizationAsync(_a, "revoked", "permanent", 400, 89);
        var permanentOld = await AuthorizationAsync(_a, "valid", "permanent", 900, null);
        var adHocOrphan = await AuthorizationAsync(_a, "valid", "ad-hoc", 200, null);
        var adHocFresh = await AuthorizationAsync(_a, "valid", "ad-hoc", 1, null); // created, token not yet issued
        var adHocLive = await AuthorizationAsync(_a, "valid", "ad-hoc", 200, null);
        await TokenAsync(_a, "valid", 5, null, adHocLive);
        var revokedWithYoungToken = await AuthorizationAsync(_a, "revoked", "permanent", 400, 95);
        await TokenAsync(_a, "revoked", null, 10, revokedWithYoungToken);

        var result = await new ProtocolPruner(pg.App).PruneAsync(_a, _options, Now, CancellationToken.None);

        Assert.Equal(2, result.Authorizations);
        Assert.False(await ExistsAsync(_a, "oidc_authorizations", revokedOld));
        Assert.False(await ExistsAsync(_a, "oidc_authorizations", adHocOrphan));
        foreach (var kept in new[] { revokedYoung, permanentOld, adHocFresh, adHocLive, revokedWithYoungToken })
        {
            Assert.True(await ExistsAsync(_a, "oidc_authorizations", kept));
        }

        // The family with a token still inside its own 30 days stayed; 25 days later the token is past 30 days, so the token goes first and then its family
        // (together with the one that was 89 days old). Valid permanent and live ad-hoc authorizations still stay.
        var later = await new ProtocolPruner(pg.App).PruneAsync(_a, _options, Now.AddDays(25), CancellationToken.None);
        Assert.Equal(2, later.Authorizations);
        Assert.False(await ExistsAsync(_a, "oidc_authorizations", revokedWithYoungToken));
        Assert.True(await ExistsAsync(_a, "oidc_authorizations", permanentOld));
        Assert.True(await ExistsAsync(_a, "oidc_authorizations", adHocLive));
    }

    [Fact]
    [Trait("FR", "FR-OID-008")]
    [Trait("AS", "AS-OID-11")]
    public async Task Pruning_one_organization_never_touches_another()
    {
        var dead = await TokenAsync(_b, "revoked", -100, 60);
        var deadAuthorization = await AuthorizationAsync(_b, "revoked", "permanent", 400, 200);

        var result = await new ProtocolPruner(pg.App).PruneAsync(_a, _options, Now, CancellationToken.None);

        Assert.Equal(default, result);
        Assert.True(await ExistsAsync(_b, "oidc_tokens", dead));
        Assert.True(await ExistsAsync(_b, "oidc_authorizations", deadAuthorization));
        // And the row-level security of the role hides it from a connection scoped to A, even when asked for by id.
        Assert.False(await ExistsAsync(_a, "oidc_tokens", dead));
    }

    [Fact]
    [Trait("FR", "FR-OID-008")]
    public async Task Pruning_works_in_batches_and_is_idempotent()
    {
        var ids = new List<Guid>();
        for (var i = 0; i < 7; i++)
        {
            ids.Add(await TokenAsync(_a, "revoked", -100, 60));
        }

        var keep = await TokenAsync(_a, "valid", 5, null);
        var small = new RetentionOptions { BatchSize = 3 };

        var first = await new ProtocolPruner(pg.App).PruneAsync(_a, small, Now, CancellationToken.None);
        var second = await new ProtocolPruner(pg.App).PruneAsync(_a, small, Now, CancellationToken.None);

        Assert.Equal(7, first.Tokens);
        Assert.Equal(0, second.Tokens);
        Assert.True(await ExistsAsync(_a, "oidc_tokens", keep));
        Assert.All(ids, id => Assert.False(ExistsAsync(_a, "oidc_tokens", id).Result));
    }

    [Fact]
    [Trait("FR", "FR-OID-008")]
    public async Task The_database_stamps_the_time_a_token_stopped_being_valid()
    {
        var id = await TokenAsync(_a, "valid", 5, null);
        await using var c = await OpenAsync(_a);
        Assert.Null(await ScalarAsync(c, id));

        await using (var revoke = new NpgsqlCommand("UPDATE protocol.oidc_tokens SET status = 'revoked' WHERE id = @id", c))
        {
            revoke.Parameters.AddWithValue("id", id);
            await revoke.ExecuteNonQueryAsync();
        }

        Assert.NotNull(await ScalarAsync(c, id));

        static async Task<object?> ScalarAsync(NpgsqlConnection c, Guid id)
        {
            await using var cmd = new NpgsqlCommand("SELECT inactive_at FROM protocol.oidc_tokens WHERE id = @id", c);
            cmd.Parameters.AddWithValue("id", id);
            var value = await cmd.ExecuteScalarAsync();
            return value is DBNull ? null : value;
        }
    }

    [Fact]
    [Trait("FR", "FR-OID-008")]
    [Trait("AS", "AS-OID-11")]
    public async Task A_run_sweeps_every_listed_organization_and_a_second_instance_skips_while_it_holds_the_lock()
    {
        var deadA = await TokenAsync(_a, "revoked", -100, 60);
        var deadB = await TokenAsync(_b, "revoked", -100, 60);
        var runner = new TokenRetentionRunner(pg.App, new Lister(_a, _b), new ProtocolPruner(pg.App), TimeProvider.System, NullLogger<TokenRetentionRunner>.Instance);

        // Another worker instance holds the advisory lock: this run does nothing.
        await using (var other = await pg.App.OpenConnectionAsync())
        {
            await using var take = new NpgsqlCommand("SELECT pg_advisory_lock(@k)", other);
            take.Parameters.AddWithValue("k", TokenRetentionRunner.LockKey);
            await take.ExecuteNonQueryAsync();
            Assert.Null(await runner.RunOnceAsync(_options, CancellationToken.None));
            Assert.True(await ExistsAsync(_a, "oidc_tokens", deadA));
            await using var release = new NpgsqlCommand("SELECT pg_advisory_unlock(@k)", other);
            release.Parameters.AddWithValue("k", TokenRetentionRunner.LockKey);
            await release.ExecuteScalarAsync();
        }

        var result = await runner.RunOnceAsync(_options, CancellationToken.None);

        Assert.NotNull(result);
        Assert.False(await ExistsAsync(_a, "oidc_tokens", deadA));
        Assert.False(await ExistsAsync(_b, "oidc_tokens", deadB));
        // The lock is released after the run, so the next one can start.
        Assert.NotNull(await runner.RunOnceAsync(_options, CancellationToken.None));
    }

    [Fact]
    [Trait("FR", "FR-OID-008")]
    public async Task Pruning_without_an_organization_fails_closed()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => new ProtocolPruner(pg.App).PruneAsync(Guid.Empty, _options, Now, CancellationToken.None));
    }
}
