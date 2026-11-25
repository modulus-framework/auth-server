using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Authorization.Application;
using Synvro.Modules.Authorization.Domain;

namespace Synvro.Modules.Authorization.Tests;

public class AuthorizerTests
{
    private static readonly Guid Org = Guid.CreateVersion7();
    private static readonly Guid User = Guid.CreateVersion7();

    private sealed class FakeActor(EventActor actor) : ICurrentActor { public EventActor Actor { get; } = actor; }

    private sealed record Ctx(OrganizationId OrganizationId, string Slug, Uri Issuer) : IOrganizationContext;

    private sealed class Accessor(IOrganizationContext? current) : IOrganizationContextAccessor { public IOrganizationContext? Current { get; } = current; }

    private sealed class Directory(params string[] roles) : ISubjectRoleDirectory
    {
        public Guid? AskedOrg;
        public Task<IReadOnlyList<string>> RoleIdsAsync(Guid organizationId, EventActor actor, CancellationToken ct)
        {
            AskedOrg = organizationId;
            return Task.FromResult<IReadOnlyList<string>>(roles);
        }
    }

    private sealed class Custom(params RoleDefinition[] roles) : ICustomRoleStore
    {
        public Task<IReadOnlyList<RoleDefinition>> ListAsync(Guid organizationId, CancellationToken ct) => Task.FromResult<IReadOnlyList<RoleDefinition>>(roles);
    }

    private sealed class Log : IDecisionLog
    {
        public List<(string Permission, Guid Org, Guid? Subject)> Denied { get; } = [];
        public Task RecordDenyAsync(string permission, Guid organizationId, EventActor actor, CancellationToken ct)
        {
            Denied.Add((permission, organizationId, actor.Id));
            return Task.CompletedTask;
        }
    }

    private static RbacPermissionAuthorizer Make(Directory dir, Log log, EventActor? actor = null, bool withOrg = true, params RoleDefinition[] custom) =>
        new(new FakeActor(actor ?? new EventActor("user", User)),
            new Accessor(withOrg ? new Ctx(new OrganizationId(Org), "acme", new Uri("https://acme.auth.localhost")) : null),
            dir, new Custom(custom), log);

    // AS-AZ-03: an organization admin without user.suspend gets 403 and the denial is recorded.
    [Fact]
    [Trait("FR", "FR-AZ-002")]
    [Trait("AS", "AS-AZ-03")]
    public async Task An_actor_without_the_permission_is_denied_and_the_denial_is_recorded()
    {
        var log = new Log();
        var sut = Make(new Directory("auditor"), log);

        Assert.False(await sut.IsAllowedAsync("user.suspend", default));
        Assert.Equal([("user.suspend", Org, (Guid?)User)], log.Denied);
    }

    [Fact]
    [Trait("FR", "FR-AZ-002")]
    public async Task A_built_in_role_grants_its_catalogue_permissions()
    {
        var log = new Log();

        Assert.True(await Make(new Directory("organization-admin"), log).IsAllowedAsync("user.suspend", default));
        Assert.Empty(log.Denied);
    }

    [Fact]
    [Trait("FR", "FR-AZ-001")]
    public async Task A_custom_role_with_a_parent_grants_both()
    {
        var custom = new[]
        {
            new RoleDefinition("helpdesk", "auditor", new HashSet<string> { "user.unlock" }, false),
        };
        var sut = Make(new Directory("helpdesk"), new Log(), custom: custom);

        Assert.True(await sut.IsAllowedAsync("user.unlock", default));
        Assert.True(await sut.IsAllowedAsync("audit.read", default));
        Assert.False(await sut.IsAllowedAsync("user.delete", default));
    }

    [Fact]
    [Trait("FR", "FR-AZ-002")]
    public async Task No_organization_no_actor_or_unknown_permission_is_denied_without_asking_the_directory()
    {
        var dir = new Directory("organization-owner");

        Assert.False(await Make(dir, new Log(), withOrg: false).IsAllowedAsync("user.read", default));
        Assert.False(await Make(dir, new Log(), new EventActor("anonymous", null)).IsAllowedAsync("user.read", default));
        Assert.False(await Make(dir, new Log()).IsAllowedAsync("not.in.catalogue", default));
        Assert.Null(dir.AskedOrg);
    }

    [Fact]
    [Trait("FR", "FR-AZ-002")]
    public async Task Roles_are_only_ever_asked_for_the_current_organization()
    {
        var dir = new Directory("auditor");

        await Make(dir, new Log()).IsAllowedAsync("audit.read", default);

        Assert.Equal(Org, dir.AskedOrg);
    }
}
