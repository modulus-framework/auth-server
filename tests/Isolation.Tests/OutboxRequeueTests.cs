using Npgsql;
using Synvro.BuildingBlocks.Infrastructure.Persistence;

namespace Synvro.Isolation.Tests;

/// <summary>
/// The operator's way to put a dead-lettered event back (FR-OPS-004, G-44): it works on exactly one message, only a dead one, and records the act in the audit chain of the message's
/// organization in the same transaction (Constitution V).
/// </summary>
[Collection("postgres")]
[Trait("Category", "Isolation")]
[Trait("FR", "FR-OPS-004")]
public sealed class OutboxRequeueTests(PostgresFixture pg)
{
    private async Task<Guid> InsertAsync(string state, Guid? organization, int attempts = 8, string? error = "boom")
    {
        var id = Guid.CreateVersion7();
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(
            "INSERT INTO core.outbox_messages (id, organization_id, type, payload, correlation_id, state, attempts, last_error, available_at) VALUES (@id, @o, 'test.requeue', '[1]'::jsonb, 'corr-rq', @s, @a, @e, now() + interval '1 day')",
            c);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("o", NpgsqlTypes.NpgsqlDbType.Uuid, (object?)organization ?? DBNull.Value);
        cmd.Parameters.AddWithValue("s", state);
        cmd.Parameters.AddWithValue("a", attempts);
        cmd.Parameters.AddWithValue("e", NpgsqlTypes.NpgsqlDbType.Text, (object?)error ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync();
        return id;
    }

    private async Task<Guid> OperatorAsync(string status = "Active")
    {
        var userRef = Guid.CreateVersion7();
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("INSERT INTO platform.platform_admins (id, user_ref, role, status) VALUES (@id, @u, 'platform-owner', @s)", c);
        cmd.Parameters.AddWithValue("id", Guid.CreateVersion7());
        cmd.Parameters.AddWithValue("u", userRef);
        cmd.Parameters.AddWithValue("s", status);
        await cmd.ExecuteNonQueryAsync();
        return userRef;
    }

    private async Task<(string State, int Attempts, string? Error, bool Due)> RowAsync(Guid id)
    {
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("SELECT state, attempts, last_error, available_at <= now() FROM core.outbox_messages WHERE id = @id", c);
        cmd.Parameters.AddWithValue("id", id);
        await using var r = await cmd.ExecuteReaderAsync();
        await r.ReadAsync();
        return (r.GetString(0), r.GetInt32(1), r.IsDBNull(2) ? null : r.GetString(2), r.GetBoolean(3));
    }

    private async Task<List<(string Scope, string Action, string? TargetType, string? TargetId, string ActorType)>> AuditAsync(Guid target)
    {
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("SELECT scope_key, action, target_type, target_id, actor_type FROM audit.audit_events WHERE target_id = @t ORDER BY seq", c);
        cmd.Parameters.AddWithValue("t", target.ToString());
        await using var r = await cmd.ExecuteReaderAsync();
        var list = new List<(string, string, string?, string?, string)>();
        while (await r.ReadAsync())
        {
            list.Add((r.GetString(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3), r.GetString(4)));
        }

        return list;
    }

    [Fact]
    [Trait("AS", "AS-OPS-DLQ-01")]
    public async Task A_dead_letter_goes_back_to_pending_with_its_attempts_cleared_and_the_act_is_audited_in_its_organization()
    {
        var org = Guid.CreateVersion7();
        var id = await InsertAsync("DeadLettered", org);

        var op = await OperatorAsync();
        Assert.Equal(RequeueOutcome.Requeued, await OutboxRequeue.RunAsync(pg.App, id, op, DateTimeOffset.UtcNow, default));

        Assert.Equal(("Pending", 0, null, true), await RowAsync(id));
        var record = Assert.Single(await AuditAsync(id));
        Assert.Equal((org.ToString(), OutboxRequeue.AuditAction, "outbox_message", "platform_admin"), (record.Scope, record.Action, record.TargetType, record.ActorType));
        Assert.Equal(op.ToString(), await ActorIdAsync(id));
    }

    private async Task<string?> ActorIdAsync(Guid target)
    {
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("SELECT actor_id FROM audit.audit_events WHERE target_id = @t", c);
        cmd.Parameters.AddWithValue("t", target.ToString());
        return Convert.ToString(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    [Theory]
    [Trait("AS", "AS-OPS-DLQ-07")]
    [InlineData("unknown")]
    [InlineData("Disabled")]
    [InlineData("Invited")]
    public async Task Only_an_active_platform_administrator_may_requeue_and_otherwise_nothing_changes_or_is_audited(string kind)
    {
        var id = await InsertAsync("DeadLettered", Guid.CreateVersion7());
        var op = kind == "unknown" ? Guid.CreateVersion7() : await OperatorAsync(kind);

        Assert.Equal(RequeueOutcome.UnknownOperator, await OutboxRequeue.RunAsync(pg.App, id, op, DateTimeOffset.UtcNow, default));

        Assert.Equal(("DeadLettered", 8, "boom", false), await RowAsync(id));
        Assert.Empty(await AuditAsync(id));
    }

    [Fact]
    [Trait("AS", "AS-OPS-DLQ-02")]
    public async Task A_dead_letter_of_no_organization_is_audited_in_the_platform_chain()
    {
        var id = await InsertAsync("DeadLettered", null);

        Assert.Equal(RequeueOutcome.Requeued, await OutboxRequeue.RunAsync(pg.App, id, await OperatorAsync(), DateTimeOffset.UtcNow, default));

        Assert.Equal("platform", Assert.Single(await AuditAsync(id)).Scope);
    }

    [Theory]
    [Trait("AS", "AS-OPS-DLQ-03")]
    [InlineData("Pending")]
    [InlineData("Dispatched")]
    public async Task A_message_that_is_not_dead_is_refused_and_left_alone_and_nothing_is_audited(string state)
    {
        var id = await InsertAsync(state, Guid.CreateVersion7(), attempts: 3, error: null);

        Assert.Equal(RequeueOutcome.NotDeadLettered, await OutboxRequeue.RunAsync(pg.App, id, await OperatorAsync(), DateTimeOffset.UtcNow, default));

        Assert.Equal((state, 3, null, false), await RowAsync(id));
        Assert.Empty(await AuditAsync(id));
    }

    [Fact]
    [Trait("AS", "AS-OPS-DLQ-04")]
    public async Task An_unknown_message_is_reported_and_nothing_is_audited()
    {
        var id = Guid.CreateVersion7();

        Assert.Equal(RequeueOutcome.NotFound, await OutboxRequeue.RunAsync(pg.App, id, await OperatorAsync(), DateTimeOffset.UtcNow, default));

        Assert.Empty(await AuditAsync(id));
    }

    [Fact]
    [Trait("AS", "AS-OPS-DLQ-05")]
    public async Task Another_dead_letter_is_not_touched()
    {
        var org = Guid.CreateVersion7();
        var one = await InsertAsync("DeadLettered", org);
        var other = await InsertAsync("DeadLettered", org);

        await OutboxRequeue.RunAsync(pg.App, one, await OperatorAsync(), DateTimeOffset.UtcNow, default);

        Assert.Equal(("DeadLettered", 8, "boom", false), await RowAsync(other));
    }

    [Fact]
    [Trait("AS", "AS-OPS-DLQ-06")]
    public async Task Two_operators_requeueing_at_once_requeue_it_once_and_audit_it_once()
    {
        var op = await OperatorAsync();
        var id = await InsertAsync("DeadLettered", Guid.CreateVersion7());

        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => OutboxRequeue.RunAsync(pg.App, id, op, DateTimeOffset.UtcNow, default)));

        Assert.Equal(1, results.Count(r => r == RequeueOutcome.Requeued));
        Assert.Single(await AuditAsync(id));
    }
    [Fact]
    [Trait("AS", "AS-OPS-DLQ-08")]
    public async Task A_dead_letter_can_be_discarded_its_content_is_erased_and_the_act_is_audited_with_the_operator()
    {
        var org = Guid.CreateVersion7();
        var id = await InsertAsync("DeadLettered", org);
        var op = await OperatorAsync();

        Assert.Equal(RequeueOutcome.Requeued, await OutboxRequeue.DiscardAsync(pg.App, id, op, DateTimeOffset.UtcNow, default));

        Assert.Equal("Discarded", (await RowAsync(id)).State);
        Assert.Equal("{}", await PayloadAsync(id));
        var record = Assert.Single(await AuditAsync(id));
        Assert.Equal((org.ToString(), OutboxRequeue.DiscardAuditAction, "outbox_message", "platform_admin"), (record.Scope, record.Action, record.TargetType, record.ActorType));
        Assert.Equal(op.ToString(), await ActorIdAsync(id));
    }

    [Theory]
    [Trait("AS", "AS-OPS-DLQ-09")]
    [InlineData("Pending")]
    [InlineData("Dispatched")]
    [InlineData("Discarded")]
    public async Task Only_a_dead_letter_can_be_discarded_and_otherwise_nothing_changes_or_is_audited(string state)
    {
        var id = await InsertAsync(state, Guid.CreateVersion7(), attempts: 3, error: null);

        Assert.Equal(RequeueOutcome.NotDeadLettered, await OutboxRequeue.DiscardAsync(pg.App, id, await OperatorAsync(), DateTimeOffset.UtcNow, default));

        Assert.Equal((state, 3, null, false), await RowAsync(id));
        Assert.Equal("[1]", await PayloadAsync(id));
        Assert.Empty(await AuditAsync(id));
    }

    [Fact]
    [Trait("AS", "AS-OPS-DLQ-09")]
    public async Task A_discard_by_someone_who_is_not_an_active_platform_administrator_changes_nothing()
    {
        var id = await InsertAsync("DeadLettered", Guid.CreateVersion7());

        Assert.Equal(RequeueOutcome.UnknownOperator, await OutboxRequeue.DiscardAsync(pg.App, id, Guid.CreateVersion7(), DateTimeOffset.UtcNow, default));

        Assert.Equal(("DeadLettered", 8, "boom", false), await RowAsync(id));
        Assert.Empty(await AuditAsync(id));
    }

    [Fact]
    [Trait("AS", "AS-OPS-DLQ-10")]
    public void A_discarded_event_goes_with_the_organization_when_it_is_erased()
    {
        var outbox = Assert.Single(CoreErasure.Step.Tables, t => t.Name == "core.outbox_messages");

        Assert.Contains("'Discarded'", outbox.Only);
    }

    private async Task<string> PayloadAsync(Guid id)
    {
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("SELECT payload::text FROM core.outbox_messages WHERE id = @id", c);
        cmd.Parameters.AddWithValue("id", id);
        return (string)(await cmd.ExecuteScalarAsync())!;
    }
}
