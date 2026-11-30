using System.Diagnostics.Metrics;
using Npgsql;
using Synvro.Modules.PlatformBootstrap.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>
/// FR-FND-009 on a real database: what the hosts' own login (<c>synvro_app</c>, which may enter <c>synvro_platform</c>) may not delete, and what the database records about platform
/// administrators whatever the host sends. Plain SQL on purpose: the attacker these rules are for does not use the application.
/// </summary>
[Collection("postgres")]
[Trait("FR", "FR-FND-009")]
public class DatabaseLoginLimitTests(PostgresFixture pg)
{
    private const string Record = "platform.admin.change_recorded";

    public static TheoryData<string, string> Protected()
    {
        var data = new TheoryData<string, string>();
        foreach (var table in new[]
        {
            "users.users", "users.user_emails", "users.password_credentials", "apps.applications", "apps.application_credentials", "protocol.oidc_applications", "protocol.oidc_scopes",
            "core.consumed_events",
        })
        {
            data.Add("synvro_app", table);
            data.Add("synvro_platform", table);
        }

        return data;
    }

    private async Task<string> OwnerAsync(string sql, Guid id = default)
    {
        await using var command = pg.Migrator.CreateCommand(sql);
        command.Parameters.AddWithValue("id", id);
        return Convert.ToString(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
    }

    /// <summary>One committed statement of the hosts' login in the given role.</summary>
    private async Task HostAsync(string sql, Guid id = default, string role = "synvro_platform")
    {
        await using var connection = await pg.App.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        if (role != "synvro_app")
        {
            await using var enter = new NpgsqlCommand("SET LOCAL ROLE " + role, connection);
            await enter.ExecuteNonQueryAsync();
        }

        await using (var command = new NpgsqlCommand(sql, connection))
        {
            command.Parameters.AddWithValue("id", id);
            await command.ExecuteNonQueryAsync();
        }

        await transaction.CommitAsync();
    }

    private async Task<Guid> AdminAsync(string status = "Active", string role = "platform-admin")
    {
        var id = Guid.CreateVersion7();
        await HostAsync($"INSERT INTO platform.platform_admins (id, user_ref, role, status) VALUES (@id, gen_random_uuid(), '{role}', '{status}')", id);
        return id;
    }

    private Task<string> RecordsAsync(Guid id) =>
        OwnerAsync($"SELECT count(*) FROM audit.audit_events WHERE scope_key = 'platform' AND target_type = 'platform_admin' AND target_id = @id::text AND action = '{Record}' AND actor_type = 'system'", id);

    private Task<string> StampAsync(Guid id) => OwnerAsync("SELECT coalesce(change_recorded_at::text, '') FROM platform.platform_admins WHERE id = @id", id);

    [Theory]
    [MemberData(nameof(Protected))]
    [Trait("AS", "AS-FND-15")]
    public async Task The_hosts_cannot_delete(string role, string table)
    {
        // Matches no row: the permission is judged before any row is looked for.
        var refused = await Assert.ThrowsAsync<PostgresException>(() => HostAsync($"DELETE FROM {table} WHERE false", role: role));

        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, refused.SqlState);
    }

    [Fact]
    [Trait("AS", "AS-FND-15")]
    public async Task No_delete_the_hosts_may_make_removes_a_protected_row_as_a_side_effect()
    {
        var tables = string.Join(", ", Protected().Select(row => (string)row[1]).Distinct().Select(t => $"'{t}'::regclass"));

        var cascading = await OwnerAsync($"SELECT coalesce(string_agg(conname, ', '), '') FROM pg_constraint WHERE contype = 'f' AND confdeltype <> 'a' AND confdeltype <> 'r' AND conrelid IN ({tables}) AND confrelid NOT IN ({tables})");

        Assert.Equal(string.Empty, cascading);
    }

    [Fact]
    [Trait("AS", "AS-FND-15")]
    public async Task The_erasing_role_still_deletes_what_it_erases()
    {
        var kept = await OwnerAsync(
            "SELECT bool_and(has_table_privilege('synvro_eraser', t, 'DELETE'))::text FROM unnest(ARRAY['users.users', 'users.user_emails', 'users.password_credentials', 'apps.applications', 'apps.application_credentials', 'protocol.oidc_applications', 'protocol.oidc_scopes']) t");

        Assert.Equal("true", kept);
    }

    [Fact]
    [Trait("AS", "AS-FND-16")]
    public async Task A_created_administrator_is_recorded_and_stamped()
    {
        var id = await AdminAsync(role: "platform-owner");
        try
        {
            Assert.Equal("1", await RecordsAsync(id));
            Assert.NotEqual(string.Empty, await StampAsync(id));
            Assert.Contains("platform-owner", await OwnerAsync($"SELECT data_jsonb::text FROM audit.audit_events WHERE target_id = @id::text AND action = '{Record}'", id));
        }
        finally
        {
            await OwnerAsync("DELETE FROM platform.platform_admins WHERE id = @id", id); // other tests count Active owners
        }
    }

    [Theory]
    [InlineData("role = 'platform-security'")]
    [InlineData("status = 'Disabled'")]
    [InlineData("user_ref = gen_random_uuid()")]
    [Trait("AS", "AS-FND-16")]
    public async Task A_change_of_role_status_or_user_is_recorded_and_stamped_again(string change)
    {
        var id = await AdminAsync();
        await OwnerAsync("UPDATE platform.platform_admins SET change_recorded_at = now() - interval '30 days' WHERE id = @id", id);
        var before = await StampAsync(id);

        await HostAsync($"UPDATE platform.platform_admins SET {change} WHERE id = @id", id);

        Assert.Equal("2", await RecordsAsync(id));
        Assert.NotEqual(before, await StampAsync(id));
    }

    [Fact]
    [Trait("AS", "AS-FND-16")]
    public async Task A_write_that_changes_none_of_the_three_is_not_recorded()
    {
        var id = await AdminAsync();
        var before = await StampAsync(id);

        await HostAsync("UPDATE platform.platform_admins SET role = role, status = status, row_version = row_version + 1, updated_at = now() WHERE id = @id", id);

        Assert.Equal("1", await RecordsAsync(id));
        Assert.Equal(before, await StampAsync(id));
    }

    [Theory]
    [InlineData("UPDATE platform.platform_admins SET change_recorded_at = NULL WHERE id = @id")]
    [InlineData("UPDATE platform.platform_admins SET change_recorded_at = now() - interval '30 days' WHERE id = @id")]
    [InlineData("UPDATE platform.platform_admins SET role = 'platform-owner', change_recorded_at = now() - interval '30 days' WHERE id = @id")]
    [InlineData("INSERT INTO platform.platform_admins (id, user_ref, role, status, change_recorded_at) VALUES (gen_random_uuid(), @id, 'platform-admin', 'Disabled', now() - interval '30 days')")]
    [Trait("AS", "AS-FND-16")]
    public async Task The_hosts_cannot_write_or_clear_the_time(string statement)
    {
        var id = await AdminAsync();

        await Assert.ThrowsAsync<PostgresException>(() => HostAsync(statement, id));
    }

    [Fact]
    [Trait("AS", "AS-FND-17")]
    public async Task The_worker_reports_the_administrators_changed_in_the_last_seven_days()
    {
        await OwnerAsync("UPDATE platform.platform_admins SET change_recorded_at = now() - interval '8 days' WHERE change_recorded_at IS NOT NULL");
        using var metrics = new PlatformAdminMetrics();
        var seen = new Dictionary<string, long>(StringComparer.Ordinal);
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == "Synvro.PlatformAdmins")
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, _, _) => seen[instrument.Name] = value);
        listener.Start();
        var watch = new PlatformAdminWatch(pg.App, metrics, TimeProvider.System);
        listener.RecordObservableInstruments();
        Assert.Empty(seen); // absent until known

        Assert.Equal(0, await watch.RunAsync(CancellationToken.None));
        var first = await AdminAsync(status: "Disabled");
        await AdminAsync(status: "Disabled");
        await HostAsync("UPDATE platform.platform_admins SET role = 'platform-auditor' WHERE id = @id", first); // one administrator, changed twice
        Assert.Equal(2, await watch.RunAsync(CancellationToken.None));

        listener.RecordObservableInstruments();
        Assert.Equal(2, seen["synvro.platform.admins.changed_recently"]);
        Assert.True(seen["synvro.platform.admins.watch.last_success.timestamp.seconds"] > 0);

        await OwnerAsync("UPDATE platform.platform_admins SET change_recorded_at = now() - interval '7 days 1 minute' WHERE change_recorded_at IS NOT NULL");
        Assert.Equal(0, await watch.RunAsync(CancellationToken.None));
    }
}
