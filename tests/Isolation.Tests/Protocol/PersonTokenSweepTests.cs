using Npgsql;
using Synvro.Modules.Protocol.Contracts;
using Synvro.Modules.Protocol.Infrastructure;

namespace Synvro.Isolation.Tests.Protocol;

/// <summary>The Worker's part of signing everyone out (FR-SES-013, AS-SES-28): families of people's sessions, and their tokens, are revoked with SQL, in the organization only.</summary>
[Collection("postgres")]
public sealed class PersonTokenSweepTests(PostgresFixture pg)
{
    private readonly Guid _a = Guid.CreateVersion7();
    private readonly Guid _b = Guid.CreateVersion7();

    private async Task<NpgsqlConnection> OpenAsync(Guid organization)
    {
        var connection = await pg.App.OpenConnectionAsync();
        await using var set = new NpgsqlCommand("SELECT set_config('app.organization_id', @o, false)", connection);
        set.Parameters.AddWithValue("o", organization.ToString());
        await set.ExecuteNonQueryAsync();
        return connection;
    }

    private async Task<Guid> FamilyAsync(Guid org, Guid? session, string status = "valid")
    {
        var id = Guid.CreateVersion7();
        await using var c = await OpenAsync(org);
        await using var cmd = new NpgsqlCommand("INSERT INTO protocol.oidc_authorizations (id, organization_id, status, type, creation_date, session_id, concurrency_token) VALUES (@id, @o, @s, 'permanent', now(), @session, 'old')", c);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("o", org);
        cmd.Parameters.AddWithValue("s", status);
        cmd.Parameters.AddWithValue("session", (object?)session ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync();
        return id;
    }

    private async Task<Guid> TokenAsync(Guid org, Guid family, string status = "valid")
    {
        var id = Guid.CreateVersion7();
        await using var c = await OpenAsync(org);
        await using var cmd = new NpgsqlCommand("INSERT INTO protocol.oidc_tokens (id, organization_id, status, type, creation_date, authorization_id, concurrency_token) VALUES (@id, @o, @s, 'refresh_token', now(), @a, 'old')", c);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("o", org);
        cmd.Parameters.AddWithValue("s", status);
        cmd.Parameters.AddWithValue("a", family);
        await cmd.ExecuteNonQueryAsync();
        return id;
    }

    private async Task<string?> StatusAsync(Guid org, string table, Guid id)
    {
        await using var c = await OpenAsync(org);
        await using var cmd = new NpgsqlCommand($"SELECT status FROM protocol.{table} WHERE id = @id", c);
        cmd.Parameters.AddWithValue("id", id);
        return (string?)await cmd.ExecuteScalarAsync();
    }

    private PersonTokenSweep Sweep(int batch = 500) => new(pg.App, batch);

    [Fact]
    [Trait("FR", "FR-SES-013")]
    [Trait("AS", "AS-SES-28")]
    public async Task Families_of_sessions_and_their_tokens_are_revoked_and_nothing_else()
    {
        var person = await FamilyAsync(_a, Guid.CreateVersion7());
        var personAccess = await TokenAsync(_a, person);
        var personRefresh = await TokenAsync(_a, person);
        var redeemed = await TokenAsync(_a, person, "redeemed");
        var machine = await FamilyAsync(_a, null);
        var machineToken = await TokenAsync(_a, machine);
        var alreadyRevoked = await FamilyAsync(_a, Guid.CreateVersion7(), "revoked");
        var otherOrg = await FamilyAsync(_b, Guid.CreateVersion7());
        var otherToken = await TokenAsync(_b, otherOrg);

        var swept = await Sweep().SweepPersonsAsync(_a, CancellationToken.None);

        Assert.Equal(1, swept);
        Assert.Equal("revoked", await StatusAsync(_a, "oidc_authorizations", person));
        Assert.All(new[] { personAccess, personRefresh, redeemed }, id => Assert.Equal("revoked", StatusAsync(_a, "oidc_tokens", id).Result));
        Assert.Equal("valid", await StatusAsync(_a, "oidc_authorizations", machine));
        Assert.Equal("valid", await StatusAsync(_a, "oidc_tokens", machineToken));
        Assert.Equal("revoked", await StatusAsync(_a, "oidc_authorizations", alreadyRevoked));
        Assert.Equal("valid", await StatusAsync(_b, "oidc_authorizations", otherOrg));
        Assert.Equal("valid", await StatusAsync(_b, "oidc_tokens", otherToken));
    }

    [Fact]
    [Trait("FR", "FR-SES-013")]
    [Trait("AS", "AS-SES-28")]
    public async Task A_second_run_finds_nothing_and_a_large_organization_is_swept_in_batches()
    {
        var families = new List<Guid>();
        for (var i = 0; i < 7; i++)
        {
            var family = await FamilyAsync(_a, Guid.CreateVersion7());
            await TokenAsync(_a, family);
            families.Add(family);
        }

        Assert.Equal(7, await Sweep(batch: 3).SweepPersonsAsync(_a, CancellationToken.None));
        Assert.Equal(0, await Sweep(batch: 3).SweepPersonsAsync(_a, CancellationToken.None));
        Assert.All(families, id => Assert.Equal("revoked", StatusAsync(_a, "oidc_authorizations", id).Result));
    }

    [Fact]
    [Trait("FR", "FR-SES-013")]
    [Trait("AS", "AS-SES-28")]
    public async Task Revoked_rows_get_a_new_concurrency_token_and_the_database_stamps_the_time_they_ended()
    {
        var family = await FamilyAsync(_a, Guid.CreateVersion7());
        var token = await TokenAsync(_a, family);

        await Sweep().SweepPersonsAsync(_a, CancellationToken.None);

        await using var c = await OpenAsync(_a);
        foreach (var (table, id) in new[] { ("oidc_authorizations", family), ("oidc_tokens", token) })
        {
            await using var cmd = new NpgsqlCommand($"SELECT concurrency_token <> 'old', inactive_at IS NOT NULL FROM protocol.{table} WHERE id = @id", c);
            cmd.Parameters.AddWithValue("id", id);
            await using var r = await cmd.ExecuteReaderAsync();
            Assert.True(await r.ReadAsync());
            Assert.True(r.GetBoolean(0), table + " keeps its old concurrency token");
            Assert.True(r.GetBoolean(1), table + " has no inactive time");
        }
    }

    [Fact]
    [Trait("FR", "FR-SES-013")]
    [Trait("AS", "AS-SES-28")]
    public async Task Without_an_organization_nothing_is_done()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => Sweep().SweepPersonsAsync(Guid.Empty, CancellationToken.None));
    }
}
