using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.OrganizationTenancy.Application.Statistics;
using Synvro.Modules.OrganizationTenancy.Domain;

namespace Synvro.Modules.OrganizationTenancy.Tests;

public class StatisticsTests
{
    private sealed class Uow : IUnitOfWork
    {
        public Task BeginAsync(CancellationToken ct) => Task.CompletedTask;

        public Task CommitAsync(CancellationToken ct) => Task.CompletedTask;

        public Task RollbackAsync(CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class Allow(bool ok) : IPermissionAuthorizer
    {
        public Task<bool> IsAllowedAsync(string permission, CancellationToken ct) => Task.FromResult(ok);
    }

    private sealed class Clock : IClock
    {
        public DateTimeOffset UtcNow => new(2026, 11, 21, 12, 0, 0, TimeSpan.Zero);
    }

    private sealed class Context(OrganizationId id) : IOrganizationContext, IOrganizationContextAccessor
    {
        public OrganizationId OrganizationId => id;

        public string Slug => "a";

        public Uri Issuer => new("https://a.auth.localhost/");

        public IOrganizationContext? Current => this;
    }

    // Behaves like an RLS-scoped module: it returns only the counts of the organization it is asked about.
    private sealed class PerOrganizationUsers(Dictionary<Guid, long> users) : IOrganizationStatisticsContributor
    {
        public Task<IReadOnlyDictionary<string, long>> GetCountersAsync(OrganizationId id, CancellationToken ct) =>
            Task.FromResult<IReadOnlyDictionary<string, long>>(new Dictionary<string, long> { ["users.total"] = users.GetValueOrDefault(id.Value) });
    }

    private sealed class Failing : IOrganizationStatisticsContributor
    {
        public Task<IReadOnlyDictionary<string, long>> GetCountersAsync(OrganizationId id, CancellationToken ct) => throw new InvalidOperationException("db down");
    }

    private static (Organization A, Organization B, InMemoryOrganizationRepository Repo) Seed()
    {
        var repo = new InMemoryOrganizationRepository();
        var a = Organization.Create(OrganizationId.New(), "A", "alpha", "alpha.auth.localhost", _ => false, new Clock().UtcNow, null).Value;
        var b = Organization.Create(OrganizationId.New(), "B", "bravo", "bravo.auth.localhost", _ => false, new Clock().UtcNow, null).Value;
        repo.AddAsync(a, default).GetAwaiter().GetResult();
        repo.AddAsync(b, default).GetAwaiter().GetResult();
        return (a, b, repo);
    }

    // AS-RLM-12: activity in A is visible to A's admin only; B's admin sees B's counts.
    [Fact]
    [Trait("FR", "FR-RLM-007")]
    [Trait("AS", "AS-RLM-12")]
    public async Task An_administrator_sees_only_the_counts_of_their_own_organization()
    {
        var (a, b, repo) = Seed();
        var users = new Dictionary<Guid, long> { [a.Id.Value] = 42, [b.Id.Value] = 7 };

        var forA = await new OrganizationStatisticsReader(new Context(a.Id), [new PerOrganizationUsers(users)], repo, new Allow(true), new Uow(), new Clock()).GetAsync(default);
        var forB = await new OrganizationStatisticsReader(new Context(b.Id), [new PerOrganizationUsers(users)], repo, new Allow(true), new Uow(), new Clock()).GetAsync(default);

        Assert.Equal(a.Id.Value, forA.Value.OrganizationId);
        Assert.Equal(42, forA.Value.Counters["users.total"]);
        Assert.Equal(7, forB.Value.Counters["users.total"]);
    }

    [Fact]
    [Trait("FR", "FR-RLM-007")]
    public async Task A_failing_contributor_is_reported_as_unavailable_and_does_not_hide_the_others()
    {
        var (a, _, repo) = Seed();
        var users = new Dictionary<Guid, long> { [a.Id.Value] = 3 };

        var result = await new OrganizationStatisticsReader(new Context(a.Id), [new Failing(), new PerOrganizationUsers(users)], repo, new Allow(true), new Uow(), new Clock()).GetAsync(default);

        Assert.True(result.IsSuccess);
        Assert.Equal(3, result.Value.Counters["users.total"]);
        Assert.Equal(1, result.Value.Counters["unavailable.Failing"]);
    }

    [Fact]
    [Trait("FR", "FR-RLM-007")]
    public async Task Without_the_read_permission_the_request_is_refused()
    {
        var (a, _, repo) = Seed();

        var result = await new OrganizationStatisticsReader(new Context(a.Id), [], repo, new Allow(false), new Uow(), new Clock()).GetAsync(default);

        Assert.Equal("authz.denied", result.Error.Code);
    }
}
