using System.Diagnostics.Metrics;
using Microsoft.Extensions.Logging.Abstractions;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.BuildingBlocks.Organizations;
using Synvro.BuildingBlocks.Web.RateLimiting;

namespace Synvro.Isolation.Tests;

/// <summary>Records of refused attempts (FR-AUD-001, AS-AUD-10) on real PostgreSQL, through the real unit of work, writer, audit store and limit.</summary>
[Collection("postgres")]
public sealed class RefusalAuditTests(PostgresFixture pg)
{
    private sealed record Ctx(OrganizationId OrganizationId, string Slug, Uri Issuer) : IOrganizationContext;

    private sealed class Accessor(Guid organization) : IOrganizationContextAccessor
    {
        public IOrganizationContext? Current => new Ctx(new OrganizationId(organization), "x", new Uri("https://x.auth.localhost/"));
    }

    private sealed class Unreachable : IRateCounterStore
    {
        public Task<RateDecision> TryAcquireAsync(string key, IReadOnlyList<RateRule> rules, CancellationToken cancellationToken) => throw new RateCounterUnavailableException("down");

        public Task<RateDecision> TryBeginAttemptAsync(string attemptId, IReadOnlyList<FailureBudget> budgets, CancellationToken cancellationToken) => throw new RateCounterUnavailableException("down");

        public Task EndAttemptAsync(string attemptId, IReadOnlyList<FailureBudget> budgets, bool failed, CancellationToken cancellationToken) => throw new RateCounterUnavailableException("down");
    }

    private sealed class BrokenWriter : IAuditWriter
    {
        public Task WriteAsync(AuditRecord record, CancellationToken cancellationToken) => throw new InvalidOperationException("audit store down");
    }

    private static SharedRateLimiter Limiter(IRateCounterStore? store = null) =>
        new(store ?? new InMemoryRateCounterStore(TimeProvider.System), TimeProvider.System, NullLogger<SharedRateLimiter>.Instance);

    private static AuditRecord Refusal(Guid organization, Guid caller, string? target = null) => new(
        "user.suspend", new OrganizationId(organization), new EventActor("user", caller), "corr-refused", DateTimeOffset.UtcNow,
        target is null ? null : new AuditTarget("user", target), Refusal: "authz.denied");

    private async Task RecordAsync(SharedRateLimiter limiter, AuditRecord record, bool broken = false)
    {
        var organization = record.OrganizationId!.Value.Value;
        await using var uow = new NpgsqlUnitOfWork(pg.App, new Accessor(organization));
        IAuditWriter writer = broken ? new BrokenWriter() : new OutboxAuditWriter(uow);
        await new RefusalAuditor(uow, writer, limiter, NullLogger<RefusalAuditor>.Instance).RecordAsync(record);
    }

    private async Task<List<(string Actor, Guid ActorId, string Action, string? TargetId, string Outcome, string Data)>> StoredAsync(Guid organization)
    {
        await using var command = pg.Migrator.CreateCommand("SELECT actor_type, actor_id, action, target_id, outcome, data_jsonb::text FROM audit.audit_events WHERE scope_key = @s ORDER BY seq");
        command.Parameters.AddWithValue("s", organization.ToString());
        var rows = new List<(string, Guid, string, string?, string, string)>();
        await using var r = await command.ExecuteReaderAsync();
        while (await r.ReadAsync())
        {
            rows.Add((r.GetString(0), r.GetGuid(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3), r.GetString(4), r.GetString(5)));
        }

        return rows;
    }

    private async Task<long> BrokenLinksAsync(Guid organization)
    {
        await using var command = pg.Migrator.CreateCommand("SELECT count(*) FROM audit.verify_chain(@s)");
        command.Parameters.AddWithValue("s", organization.ToString());
        return (long)(await command.ExecuteScalarAsync())!;
    }

    [Fact]
    [Trait("FR", "FR-AUD-001")]
    [Trait("AS", "AS-AUD-10")]
    public async Task A_refusal_is_stored_in_the_chain_as_denied_with_its_reason()
    {
        var (organization, caller, user) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7().ToString());

        await RecordAsync(Limiter(), Refusal(organization, caller, user));

        var row = Assert.Single(await StoredAsync(organization));
        Assert.Equal(("user", caller, "user.suspend", user, "denied", "{\"failure\": \"authz.denied\"}"), (row.Actor, row.ActorId, row.Action, row.TargetId!, row.Outcome, row.Data));
        Assert.Equal(0, await BrokenLinksAsync(organization));
    }

    [Fact]
    [Trait("FR", "FR-AUD-001")]
    [Trait("AS", "AS-AUD-10")]
    public async Task Ten_refusals_a_minute_are_stored_for_one_caller_in_one_organization_and_the_rest_counted()
    {
        var limiter = Limiter();
        var (organization, elsewhere, caller, other) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        var limited = 0L;
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Name == "synvro.audit.refusals.limited.total")
                {
                    l.EnableMeasurementEvents(instrument);
                }
            },
        };
        listener.SetMeasurementEventCallback<long>((_, value, _, _) => Interlocked.Add(ref limited, value));
        listener.Start();

        for (var i = 0; i < 13; i++)
        {
            await RecordAsync(limiter, Refusal(organization, caller));
        }

        await RecordAsync(limiter, Refusal(organization, other));
        await RecordAsync(limiter, Refusal(elsewhere, caller));

        var stored = await StoredAsync(organization);
        Assert.Equal(10, stored.Count(r => r.ActorId == caller));
        Assert.Single(stored, r => r.ActorId == other);
        Assert.Single(await StoredAsync(elsewhere));
        Assert.True(limited >= 3, $"the refusals that were not stored must be counted, got {limited}");
    }

    [Fact]
    [Trait("FR", "FR-AUD-001")]
    [Trait("AS", "AS-AUD-10")]
    public async Task Without_the_shared_counters_an_instance_stores_half()
    {
        var limiter = Limiter(new Unreachable());
        var (organization, caller) = (Guid.CreateVersion7(), Guid.CreateVersion7());

        for (var i = 0; i < 8; i++)
        {
            await RecordAsync(limiter, Refusal(organization, caller));
        }

        Assert.Equal(5, (await StoredAsync(organization)).Count);
    }

    [Fact]
    [Trait("FR", "FR-AUD-001")]
    [Trait("AS", "AS-AUD-10")]
    public async Task A_record_that_cannot_be_stored_does_not_throw_and_leaves_the_unit_of_work_free()
    {
        var organization = Guid.CreateVersion7();
        await using var uow = new NpgsqlUnitOfWork(pg.App, new Accessor(organization));

        await new RefusalAuditor(uow, new BrokenWriter(), Limiter(), NullLogger<RefusalAuditor>.Instance).RecordAsync(Refusal(organization, Guid.CreateVersion7()));

        await uow.BeginAsync(default);
        await uow.RollbackAsync(default);
        Assert.Empty(await StoredAsync(organization));
    }
}
