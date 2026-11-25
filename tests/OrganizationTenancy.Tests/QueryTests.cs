using Microsoft.Extensions.DependencyInjection;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.OrganizationTenancy.Application;
using Synvro.Modules.OrganizationTenancy.Application.Queries;
using Synvro.Modules.OrganizationTenancy.Domain;

namespace Synvro.Modules.OrganizationTenancy.Tests;

public class QueryTests
{
    private sealed class Uow : IUnitOfWork
    {
        public Task BeginAsync(CancellationToken ct) => Task.CompletedTask;

        public Task CommitAsync(CancellationToken ct) => Task.CompletedTask;

        public Task RollbackAsync(CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class Allow(params string[] allowed) : IPermissionAuthorizer
    {
        public Task<bool> IsAllowedAsync(string permission, CancellationToken ct) => Task.FromResult(allowed.Contains(permission));
    }

    private sealed class Platform(bool yes) : IPlatformCaller
    {
        public Task<bool> IsPlatformCallerAsync(CancellationToken ct) => Task.FromResult(yes);
    }

    private sealed class Context(OrganizationId id) : IOrganizationContext, IOrganizationContextAccessor
    {
        public OrganizationId OrganizationId => id;

        public string Slug => "x";

        public Uri Issuer => new("https://x.auth.localhost/");

        public IOrganizationContext? Current => this;
    }

    private static Organization Make(string slug) =>
        Organization.Create(OrganizationId.New(), slug, slug, $"{slug}.auth.localhost", _ => false, DateTimeOffset.UnixEpoch, null).Value;

    private static (OrganizationQueries Q, Organization A, Organization B, InMemoryOrganizationRepository Repo) Setup(bool platform, params string[] permissions)
    {
        var repo = new InMemoryOrganizationRepository();
        var a = Make("alpha");
        var b = Make("bravo");
        repo.AddAsync(a, default).GetAwaiter().GetResult();
        repo.AddAsync(b, default).GetAwaiter().GetResult();
        return (new OrganizationQueries(repo, new Context(a.Id), new Allow(permissions), new Platform(platform), new Uow()), a, b, repo);
    }

    // AS-RLM-14: an id of organization B used by an administrator of organization A gives 404, not 403, and not the data.
    [Fact]
    [Trait("FR", "FR-RLM-004")]
    [Trait("AS", "AS-RLM-14")]
    public async Task A_foreign_organization_id_is_404_for_a_tenant_administrator()
    {
        var (q, a, b, _) = Setup(false, "organization.read");

        var foreign = await q.GetAsync(b.Id.Value, default);
        var unknown = await q.GetAsync(Guid.NewGuid(), default);
        var own = await q.GetAsync(a.Id.Value, default);

        Assert.Equal(ErrorKind.NotFound, foreign.Error.Kind);
        Assert.Equal(foreign.Error.Code, unknown.Error.Code);
        Assert.Equal(foreign.Error.Message, unknown.Error.Message);
        Assert.True(own.IsSuccess);
        Assert.Equal(1, own.Value.RowVersion);
    }

    [Fact]
    [Trait("FR", "FR-RLM-004")]
    public async Task A_platform_caller_can_read_any_organization_and_a_tenant_cannot_list()
    {
        var (platform, _, b, _) = Setup(true, "organization.read");
        var (tenant, _, _, _) = Setup(false, "organization.read");

        Assert.True((await platform.GetAsync(b.Id.Value, default)).IsSuccess);
        Assert.Equal(ErrorKind.Forbidden, (await tenant.ListAsync(null, null, default)).Error.Kind);
    }

    [Fact]
    [Trait("FR", "FR-RLM-004")]
    public async Task Listing_pages_with_an_opaque_cursor_and_rejects_a_forged_one()
    {
        var (q, _, _, _) = Setup(true, "organization.read");

        var first = await q.ListAsync(1, null, default);
        var second = await q.ListAsync(1, first.Value.NextCursor, default);

        Assert.Single(first.Value.Items);
        Assert.NotNull(first.Value.NextCursor);
        Assert.Single(second.Value.Items);
        Assert.Null(second.Value.NextCursor);
        Assert.NotEqual(first.Value.Items[0].Id, second.Value.Items[0].Id);
        Assert.Equal("request.invalid_cursor", (await q.ListAsync(1, "not-a-cursor!", default)).Error.Code);
    }

    [Fact]
    [Trait("FR", "FR-RLM-001")]
    public async Task Hostname_validation_reports_malformed_taken_and_free_names_and_needs_the_create_permission()
    {
        var (q, _, _, _) = Setup(true, "organization.create");
        var (noPermission, _, _, _) = Setup(true, "organization.read");

        Assert.False((await q.ValidateHostnameAsync("10.0.0.1", default)).Value.Valid);
        var taken = (await q.ValidateHostnameAsync("alpha.auth.localhost", default)).Value;
        Assert.True(taken.Valid);
        Assert.False(taken.Available);
        Assert.True((await q.ValidateHostnameAsync("fresh.auth.localhost", default)).Value.Available);
        Assert.Equal(ErrorKind.Forbidden, (await noPermission.ValidateHostnameAsync("fresh.auth.localhost", default)).Error.Kind);
    }

    [Fact]
    [Trait("FR", "FR-RLM-001")]
    public async Task Renaming_validates_the_name_and_uses_optimistic_concurrency()
    {
        var repo = new InMemoryOrganizationRepository();
        var a = Make("alpha");
        await repo.AddAsync(a, default);
        var handler = new RenameOrganizationHandler(repo, new Context(a.Id), new FixedClock());

        Assert.Equal("organization.if_match_required", (await handler.HandleAsync(new RenameOrganizationCommand("New", null), default)).Error.Code);
        Assert.Equal("organization.name_invalid", (await handler.HandleAsync(new RenameOrganizationCommand(" ", 1), default)).Error.Code);
        Assert.Equal("organization.stale_version", (await handler.HandleAsync(new RenameOrganizationCommand("New", 5), default)).Error.Code);
        var ok = await handler.HandleAsync(new RenameOrganizationCommand("New", 1), default);
        Assert.Equal("New", ok.Value.Organization.Name);
        Assert.Equal(2, ok.Value.RowVersion);
    }

    private sealed class FixedClock : IClock
    {
        public DateTimeOffset UtcNow => DateTimeOffset.UnixEpoch;
    }
}
