using Npgsql;

namespace Synvro.Isolation.Tests;

/// <summary>Spec 016 T004: the webhook tables of schema <c>api</c> show the application role nothing without an organization, and never another organization's rows (Constitution I).</summary>
[Collection("postgres")]
[Trait("Category", "Isolation")]
[Trait("FR", "FR-API-005")]
public sealed class ManagementApiRlsTests(PostgresFixture pg)
{
    private const string InsertWebhook =
        "INSERT INTO api.webhooks (id, organization_id, url, subscribed_events, secret_ref) VALUES (@id, @o, 'https://hooks.example.test/in', ARRAY['user.created'], 'ref')";

    private const string InsertDelivery =
        "INSERT INTO api.webhook_deliveries (id, organization_id, webhook_id, event_id, status) VALUES (gen_random_uuid(), @o, @id, gen_random_uuid(), 'Queued')";

    /// <summary>Runs one statement as <c>synvro_app</c>. <paramref name="organization"/> is the transaction's organization; <paramref name="row"/> the one written, when it differs.</summary>
    private async Task<long> AsAppAsync(Guid? organization, string sql, Guid? id = null, Guid? row = null)
    {
        await using var connection = await pg.App.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        if (organization is { } value)
        {
            await using var set = new NpgsqlCommand("SELECT set_config('app.organization_id', @v, true)", connection, transaction);
            set.Parameters.AddWithValue("v", value.ToString());
            await set.ExecuteNonQueryAsync();
        }

        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("o", row ?? organization ?? Guid.Empty);
        command.Parameters.AddWithValue("id", id ?? Guid.Empty);
        var result = sql.StartsWith("SELECT", StringComparison.Ordinal) ? (long)(await command.ExecuteScalarAsync())! : await command.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
        return result;
    }

    [Fact]
    public async Task Without_an_organization_nothing_is_seen_and_another_organizations_rows_never_are()
    {
        var (one, two, webhook) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        await AsAppAsync(one, InsertWebhook, webhook);
        await AsAppAsync(one, InsertDelivery, webhook);

        foreach (var table in new[] { "api.webhooks", "api.webhook_deliveries" })
        {
            var count = $"SELECT count(*) FROM {table} WHERE organization_id = @id";
            Assert.Equal(1, await AsAppAsync(one, count, one));
            Assert.Equal(0, await AsAppAsync(two, count, one));
            Assert.Equal(0, await AsAppAsync(null, count, one));
        }

        Assert.Equal(0, await AsAppAsync(two, "UPDATE api.webhooks SET enabled = false WHERE id = @id", webhook));
        Assert.Equal(0, await AsAppAsync(two, "DELETE FROM api.webhooks WHERE id = @id", webhook));
    }

    [Fact]
    public async Task A_row_cannot_be_written_for_another_organization_or_hung_on_its_webhook()
    {
        var (one, two, webhook) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        await AsAppAsync(one, InsertWebhook, webhook);

        var foreign = await Assert.ThrowsAsync<PostgresException>(() => AsAppAsync(two, InsertWebhook, Guid.CreateVersion7(), one));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, foreign.SqlState);
        var hung = await Assert.ThrowsAsync<PostgresException>(() => AsAppAsync(two, InsertDelivery, webhook));
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, hung.SqlState);
    }

    [Fact]
    public async Task Removing_a_webhook_removes_its_deliveries()
    {
        var (one, webhook) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        await AsAppAsync(one, InsertWebhook, webhook);
        await AsAppAsync(one, InsertDelivery, webhook);

        Assert.Equal(1, await AsAppAsync(one, "DELETE FROM api.webhooks WHERE id = @id", webhook));
        Assert.Equal(0, await AsAppAsync(one, "SELECT count(*) FROM api.webhook_deliveries WHERE webhook_id = @id", webhook));
    }
}
