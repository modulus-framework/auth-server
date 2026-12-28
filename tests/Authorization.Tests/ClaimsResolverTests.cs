using Synvro.BuildingBlocks.Application.Events;
using Synvro.Modules.Authorization.Application;
using Synvro.Modules.Authorization.Application.ApplicationPermissions;
using Synvro.Modules.Authorization.Contracts;
using Synvro.Modules.Authorization.Domain;
using Synvro.Modules.UnitsGroups.Contracts;

namespace Synvro.Authorization.Tests;

/// <summary>The role, permission and group claims of a person (FR-AZ-001, spec 013 section 9).</summary>
[Trait("FR", "FR-AZ-001")]
public sealed class ClaimsResolverTests
{
    private static readonly Guid Organization = Guid.CreateVersion7();
    private static readonly Guid Person = Guid.CreateVersion7();
    private static readonly string[] All = [ClaimScopes.Roles, ClaimScopes.Permissions, ClaimScopes.Groups];

    private sealed class Data : ISubjectRoleDirectory, ICustomRoleStore, IRoleNameReader, IRegisteredPermissionReader, IGroupDirectory
    {
        public List<string> Held { get; } = [];
        public List<RoleDefinition> Custom { get; } = [];
        public Dictionary<string, string> Names { get; } = [];
        public HashSet<string> Registered { get; } = [];
        public List<string> Groups { get; } = [];
        public int Reads { get; private set; }

        public void Role(string id, string name, string? parent, params string[] permissions)
        {
            Custom.Add(new RoleDefinition(id, parent, permissions.ToHashSet(StringComparer.Ordinal), BuiltIn: false));
            Names[id] = name;
        }

        public Task<IReadOnlyList<string>> RoleIdsAsync(Guid organizationId, EventActor actor, CancellationToken cancellationToken)
        {
            Reads++;
            return Task.FromResult<IReadOnlyList<string>>(organizationId == Organization && actor.Id == Person ? Held : []);
        }

        public Task<IReadOnlyList<RoleDefinition>> ListAsync(Guid organizationId, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<RoleDefinition>>(Custom);

        public Task<IReadOnlyDictionary<string, string>> NamesAsync(Guid organizationId, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyDictionary<string, string>>(Names);

        public Task<IReadOnlySet<string>> KeysAsync(Guid organizationId, CancellationToken cancellationToken) => Task.FromResult<IReadOnlySet<string>>(Registered);

        public Task<IReadOnlyList<string>> RoleRefsOfMemberAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<string>>([]);

        public Task<IReadOnlyList<string>> GroupNamesOfMemberAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<string>>(Groups);
    }

    private static Task<TokenClaims> ResolveAsync(Data data, params string[] scopes) =>
        new ClaimsResolver(data, data, data, data, data).ResolveAsync(Organization, Person, scopes, CancellationToken.None);

    [Fact]
    [Trait("AS", "AS-AZ-18")]
    public async Task Roles_include_parents_and_permissions_are_the_registered_ones_sorted()
    {
        var data = new Data();
        data.Registered.UnionWith(["orders.read", "orders.write", "stock.read"]);
        data.Role("r2", "clerk", null, "orders.read");
        data.Role("r1", "supervisor", "r2", "orders.write", "user.create");
        data.Role("r9", "unheld", null, "stock.read");
        data.Held.Add("r1");
        data.Groups.AddRange(["Sales", "Europe", "Sales"]);

        var claims = await ResolveAsync(data, All);

        Assert.Equal(["clerk", "supervisor"], claims.Roles);
        Assert.Equal(["orders.read", "orders.write"], claims.Permissions);
        Assert.Equal(["Europe", "Sales"], claims.Groups);
        Assert.Empty(claims.Omitted);
    }

    [Fact]
    [Trait("AS", "AS-AZ-19")]
    public async Task Built_in_roles_and_catalogue_permissions_are_never_named()
    {
        var data = new Data();
        data.Registered.Add("orders.read");
        data.Held.Add("organization-owner");

        var claims = await ResolveAsync(data, All);

        Assert.Empty(claims.Roles!);
        Assert.Equal(["orders.read"], claims.Permissions);
    }

    [Fact]
    [Trait("AS", "AS-AZ-20")]
    public async Task A_claim_of_more_than_100_values_is_left_out_and_named()
    {
        var data = new Data();
        data.Groups.AddRange(Enumerable.Range(0, 101).Select(i => $"group-{i:000}"));
        data.Role("r1", "clerk", null);
        data.Held.Add("r1");

        var claims = await ResolveAsync(data, All);

        Assert.Null(claims.Groups);
        Assert.Equal([ClaimScopes.Groups], claims.Omitted);
        Assert.Equal(["clerk"], claims.Roles);

        data.Groups.RemoveAt(0);
        Assert.Equal(100, (await ResolveAsync(data, All)).Groups!.Count);
    }

    [Fact]
    [Trait("AS", "AS-AZ-21")]
    public async Task Only_the_granted_scopes_are_answered_and_nothing_is_read_for_none()
    {
        var data = new Data();
        data.Role("r1", "clerk", null);
        data.Held.Add("r1");
        data.Groups.Add("Sales");

        var none = await ResolveAsync(data, "openid", "profile");
        Assert.True(none is { Roles: null, Permissions: null, Groups: null, Omitted.Count: 0 });
        Assert.Equal(0, data.Reads);

        var groups = await ResolveAsync(data, ClaimScopes.Groups);
        Assert.True(groups is { Roles: null, Permissions: null });
        Assert.Equal(["Sales"], groups.Groups);
    }
}
