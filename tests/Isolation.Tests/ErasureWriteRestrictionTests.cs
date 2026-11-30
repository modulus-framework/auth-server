using Npgsql;

namespace Synvro.Isolation.Tests;

/// <summary>
/// FR-RLM-013 on a real database: what the hosts' own login (<c>synvro_app</c>, which may enter <c>synvro_platform</c>) cannot force, whatever it sends. Plain SQL on purpose:
/// the attacker these rules are for does not use the application.
/// </summary>
[Collection("postgres")]
[Trait("FR", "FR-RLM-013")]
public class ErasureWriteRestrictionTests(PostgresFixture pg)
{
    private static NpgsqlCommand Command(string sql, NpgsqlConnection connection, Guid organization)
    {
        var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("o", organization);
        return command;
    }

    /// <summary>As the owner of the database, which the rules do not bind: sets a test up and reads the result.</summary>
    private async Task<string> OwnerAsync(string sql, Guid organization)
    {
        await using var connection = await pg.Migrator.OpenConnectionAsync();
        await using var command = Command(sql, connection, organization);
        return Convert.ToString(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
    }

    /// <summary>One committed statement of the hosts' login, in the platform role unless another is asked for.</summary>
    private async Task HostAsync(string sql, Guid organization, string role = "synvro_platform")
    {
        await using var connection = await pg.App.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        if (role != "synvro_app")
        {
            await using var enter = new NpgsqlCommand("SET LOCAL ROLE " + role, connection);
            await enter.ExecuteNonQueryAsync();
        }

        await using (var command = Command(sql, connection, organization))
        {
            await command.ExecuteNonQueryAsync();
        }

        await transaction.CommitAsync();
    }

    /// <summary>The erasing role, as the Worker's second connection signs in.</summary>
    private async Task<bool> StartAsync(Guid organization)
    {
        await using var connection = await pg.Migrator.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var enter = new NpgsqlCommand("SET LOCAL ROLE synvro_eraser", connection))
        {
            await enter.ExecuteNonQueryAsync();
        }

        bool started;
        await using (var command = Command("SELECT organizations.start_erasure(@o) IS NOT NULL", connection, organization))
        {
            started = (bool)(await command.ExecuteScalarAsync())!;
        }

        await transaction.CommitAsync();
        return started;
    }

    private async Task<Guid> OrganizationAsync(string status = "Archived", string? slug = null)
    {
        var id = Guid.CreateVersion7();
        slug ??= "restrict-" + Guid.NewGuid().ToString("N")[..10];
        await OwnerAsync(
            $"INSERT INTO organizations.organizations (id, slug, name, status, primary_hostname, issuer) VALUES (@o, '{slug}', 'Restricted', '{status}', '{slug}.auth.localhost', 'https://{slug}.auth.localhost/')", id);
        return id;
    }

    private async Task<Guid> DueAsync()
    {
        var id = await OrganizationAsync();
        await OwnerAsync("UPDATE organizations.organizations SET status = 'PendingDeletion', pending_deletion_at = now() - interval '31 days', delete_after = now() - interval '1 day' WHERE id = @o", id);
        return id;
    }

    private Task<string> StartedAsync(Guid id) => OwnerAsync("SELECT (erasure_started_at IS NOT NULL)::text FROM organizations.organizations WHERE id = @o", id);

    private Task<string> RecordsAsync(Guid id, string action) =>
        OwnerAsync($"SELECT count(*) FROM audit.audit_events WHERE scope_key = 'platform' AND target_id = @o::text AND action = '{action}' AND actor_type = 'system'", id);

    private static async Task RefusedAsync(Func<Task> statement)
    {
        var refused = await Assert.ThrowsAsync<PostgresException>(statement);
        Assert.Contains(refused.SqlState, new[] { PostgresErrorCodes.RaiseException, PostgresErrorCodes.InsufficientPrivilege });
    }

    [Theory]
    [Trait("AS", "AS-RLM-44")]
    [InlineData("synvro_app")]
    [InlineData("synvro_platform")]
    public async Task The_hosts_cannot_start_an_erasure(string role)
    {
        var id = await DueAsync();

        await RefusedAsync(() => HostAsync("SELECT organizations.start_erasure(@o)", id, role));
        if (role == "synvro_platform")
        {
            await RefusedAsync(() => HostAsync("UPDATE organizations.organizations SET erasure_started_at = now() WHERE id = @o", id));
        }

        Assert.Equal("false", await StartedAsync(id));
    }

    [Fact]
    [Trait("AS", "AS-RLM-44")]
    public async Task The_erasing_role_starts_a_due_organization_once_with_one_record_and_no_other()
    {
        var due = await DueAsync();
        var early = await DueAsync();
        await OwnerAsync("UPDATE organizations.organizations SET delete_after = now() + interval '1 hour' WHERE id = @o", early);
        var held = await DueAsync();
        await OwnerAsync("UPDATE organizations.organizations SET legal_hold_reason = 'case 7' WHERE id = @o", held);
        var living = await OrganizationAsync("Active");

        Assert.True(await StartAsync(due));
        Assert.False(await StartAsync(due));
        foreach (var other in new[] { early, held, living, Guid.CreateVersion7() })
        {
            Assert.False(await StartAsync(other));
        }

        Assert.Equal("true", await StartedAsync(due));
        Assert.Equal("false", await StartedAsync(held));
        Assert.Equal("1", await RecordsAsync(due, "organization.erasure.start"));
        Assert.Equal("0", await RecordsAsync(held, "organization.erasure.start"));
    }

    [Fact]
    [Trait("AS", "AS-RLM-44")]
    public async Task The_platform_organization_is_never_started()
    {
        // Its slug is unique; another test of this database may have made it already.
        var existing = await OwnerAsync("SELECT coalesce((SELECT id FROM organizations.organizations WHERE slug = 'platform' AND id <> @o)::text, '')", Guid.Empty);
        if (existing.Length > 0)
        {
            Assert.False(await StartAsync(Guid.Parse(existing)));
            return;
        }

        var platform = await OrganizationAsync("Archived", "platform");
        try
        {
            await OwnerAsync("UPDATE organizations.organizations SET status = 'PendingDeletion', delete_after = now() - interval '1 day' WHERE id = @o", platform);
            Assert.False(await StartAsync(platform));
        }
        finally
        {
            await OwnerAsync("DELETE FROM organizations.organizations WHERE id = @o", platform);
        }
    }

    [Theory]
    [Trait("AS", "AS-RLM-45")]
    [InlineData("Active")]
    [InlineData("Suspended")]
    [InlineData("Provisioning")]
    public async Task A_deletion_is_entered_only_from_Archived(string status)
    {
        var id = await OrganizationAsync(status);

        await RefusedAsync(() => HostAsync("UPDATE organizations.organizations SET status = 'PendingDeletion', delete_after = now() - interval '1 day' WHERE id = @o", id));
    }

    [Fact]
    [Trait("AS", "AS-RLM-45")]
    [Trait("AS", "AS-RLM-48")]
    public async Task A_back_dated_deletion_gets_the_databases_times_and_its_own_record()
    {
        var id = await OrganizationAsync();

        await HostAsync("UPDATE organizations.organizations SET status = 'PendingDeletion', pending_deletion_at = now() - interval '31 days', delete_after = now() - interval '1 day' WHERE id = @o", id);

        Assert.Equal("true", await OwnerAsync(
            "SELECT (pending_deletion_at > now() - interval '1 minute' AND delete_after >= pending_deletion_at + interval '30 days')::text FROM organizations.organizations WHERE id = @o", id));
        Assert.False(await StartAsync(id));
        Assert.Equal("1", await RecordsAsync(id, "organization.erasure.deletion_recorded"));
    }

    [Theory]
    [Trait("AS", "AS-RLM-45")]
    [InlineData("delete_after = now() - interval '1 day'")]
    [InlineData("delete_after = delete_after - interval '1 second'")]
    [InlineData("pending_deletion_at = pending_deletion_at - interval '31 days'")]
    [InlineData("status = 'Deleted'")]
    [InlineData("id = gen_random_uuid()")]
    public async Task The_hosts_cannot_move_a_pending_deletion(string change)
    {
        var id = await OrganizationAsync();
        await HostAsync("UPDATE organizations.organizations SET status = 'PendingDeletion', delete_after = now() + interval '30 days' WHERE id = @o", id);

        await RefusedAsync(() => HostAsync($"UPDATE organizations.organizations SET {change} WHERE id = @o", id));
    }

    [Theory]
    [Trait("AS", "AS-RLM-45")]
    [InlineData("status", "'PendingDeletion'")]
    [InlineData("status", "'Deleted'")]
    [InlineData("erasure_started_at", "now()")]
    [InlineData("delete_after", "now()")]
    [InlineData("legal_hold_released_at", "now()")]
    public async Task The_hosts_cannot_insert_an_organization_already_on_its_way_out(string column, string value)
    {
        var slug = "inserted-" + Guid.NewGuid().ToString("N")[..10];
        var status = column == "status" ? value : "'Active'";
        var (extraColumn, extraValue) = column == "status" ? (string.Empty, string.Empty) : (", " + column, ", " + value);

        await RefusedAsync(() => HostAsync(
            $"INSERT INTO organizations.organizations (id, slug, name, status, primary_hostname, issuer{extraColumn}) VALUES (@o, '{slug}', 'x', {status}, '{slug}.auth.localhost', 'https://{slug}.auth.localhost/'{extraValue})",
            Guid.CreateVersion7()));
    }

    [Theory]
    [Trait("AS", "AS-RLM-46")]
    [InlineData("Active")]
    [InlineData("PendingDeletion")]
    public async Task The_hosts_cannot_delete_a_record_before_its_erasure_has_started(string status)
    {
        var id = status == "Active" ? await OrganizationAsync("Active") : await DueAsync();

        await RefusedAsync(() => HostAsync("DELETE FROM organizations.organizations WHERE id = @o", id));

        Assert.Equal("1", await OwnerAsync("SELECT count(*) FROM organizations.organizations WHERE id = @o", id));
    }

    /// <summary>Compensation of a failed provisioning removes an organization that never became Active (AS-RLM-03).</summary>
    [Fact]
    [Trait("AS", "AS-RLM-46")]
    public async Task The_hosts_delete_a_record_that_never_left_Provisioning()
    {
        var id = await OrganizationAsync("Provisioning");

        await HostAsync("DELETE FROM organizations.organizations WHERE id = @o", id);

        Assert.Equal("0", await OwnerAsync("SELECT count(*) FROM organizations.organizations WHERE id = @o", id));
    }

    /// <summary>Otherwise a living organization could be moved there and then deleted as one that never was.</summary>
    [Theory]
    [Trait("AS", "AS-RLM-46")]
    [InlineData("Active")]
    [InlineData("Suspended")]
    [InlineData("Archived")]
    public async Task The_hosts_cannot_take_an_organization_back_to_Provisioning(string status)
    {
        var id = await OrganizationAsync(status);

        await RefusedAsync(() => HostAsync("UPDATE organizations.organizations SET status = 'Provisioning' WHERE id = @o", id));
    }

    [Fact]
    [Trait("AS", "AS-RLM-46")]
    public async Task The_hosts_delete_a_record_once_its_erasure_has_started()
    {
        var id = await DueAsync();
        Assert.True(await StartAsync(id));

        await HostAsync("DELETE FROM organizations.organizations WHERE id = @o", id);

        Assert.Equal("0", await OwnerAsync("SELECT count(*) FROM organizations.organizations WHERE id = @o", id));
    }

    [Fact]
    [Trait("AS", "AS-RLM-47")]
    [Trait("AS", "AS-RLM-48")]
    public async Task Nothing_starts_for_seven_days_after_a_release_and_the_hosts_cannot_move_that_time()
    {
        var id = await DueAsync();
        await HostAsync("UPDATE organizations.organizations SET legal_hold_reason = 'case 7' WHERE id = @o", id);
        await HostAsync("UPDATE organizations.organizations SET legal_hold_reason = NULL WHERE id = @o", id);

        Assert.Equal("true", await OwnerAsync("SELECT (legal_hold_released_at > now() - interval '1 minute')::text FROM organizations.organizations WHERE id = @o", id));
        Assert.Equal("1", await RecordsAsync(id, "organization.erasure.hold_release_recorded"));
        Assert.False(await StartAsync(id));
        await RefusedAsync(() => HostAsync("UPDATE organizations.organizations SET legal_hold_released_at = NULL WHERE id = @o", id));
        await RefusedAsync(() => HostAsync("UPDATE organizations.organizations SET legal_hold_released_at = now() - interval '8 days' WHERE id = @o", id));
        // The rule holds for every role, also for a start written directly by the owner of the database.
        await RefusedAsync(() => OwnerAsync("UPDATE organizations.organizations SET erasure_started_at = now() WHERE id = @o", id));

        await OwnerAsync("UPDATE organizations.organizations SET legal_hold_released_at = now() - interval '7 days 1 second' WHERE id = @o", id);

        Assert.True(await StartAsync(id));
    }
}
