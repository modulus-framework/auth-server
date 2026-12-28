using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Applications.Application;
using Synvro.Modules.Applications.Contracts;
using Synvro.Modules.Applications.Domain;

namespace Synvro.Modules.Applications.Tests;

/// <summary>Resources (audiences), owner decision 2026-12-08 (<c>docs/requirements/proposal-resource-audiences.md</c>): the rules of AS-APP-22 and AS-APP-23 with a fake store.</summary>
public class ResourceTests
{
    private static readonly Guid Org = Guid.CreateVersion7();

    internal sealed class Store : IResourceStore
    {
        public Dictionary<Guid, ApiResource> Rows { get; } = [];
        public HashSet<string> ConfidentialClients { get; } = ["orders-api"];
        public HashSet<string> PublicClients { get; } = ["spa"];

        public Task<ResourceWriteOutcome> AddAsync(ApiResource resource, CancellationToken ct)
        {
            if (Rows.Values.Any(r => r.Identifier == resource.Identifier)) { return Task.FromResult(ResourceWriteOutcome.IdentifierTaken); }
            if (Rows.Values.Any(r => r.Scopes.Intersect(resource.Scopes).Any())) { return Task.FromResult(ResourceWriteOutcome.ScopeTaken); }
            Rows[resource.Id] = resource;
            return Task.FromResult(ResourceWriteOutcome.Written);
        }

        // A copy, as a database read is: a refused write must not change what is stored.
        public Task<ApiResource?> FindAsync(Guid id, CancellationToken ct) =>
            Task.FromResult(Rows.GetValueOrDefault(id) is { } r ? ApiResource.Rehydrate(r.Id, r.OrganizationId, r.Identifier, r.Name, r.Scopes, r.IntrospectionClientId, r.RowVersion) : null);

        public Task<IReadOnlyList<ApiResource>> ListAsync(int limit, Guid? after, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ApiResource>>([.. Rows.Values.OrderBy(r => r.Id).Where(r => after is null || r.Id.CompareTo(after.Value) > 0).Take(limit)]);

        public Task<ResourceWriteOutcome> UpdateAsync(ApiResource resource, int expectedVersion, CancellationToken ct)
        {
            if (Rows.Values.Any(r => r.Id != resource.Id && r.Scopes.Intersect(resource.Scopes).Any())) { return Task.FromResult(ResourceWriteOutcome.ScopeTaken); }
            Rows[resource.Id] = resource;
            return Task.FromResult(ResourceWriteOutcome.Written);
        }

        public Task<bool> DeleteAsync(Guid id, CancellationToken ct) => Task.FromResult(Rows.Remove(id));

        public Task<IReadOnlyList<string>> ScopesOwnedElsewhereAsync(IReadOnlyCollection<string> scopes, Guid? except, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<string>>([.. Rows.Values.Where(r => r.Id != except).SelectMany(r => r.Scopes).Intersect(scopes)]);

        public Task<bool> IsConfidentialClientAsync(string clientId, CancellationToken ct) => Task.FromResult(ConfidentialClients.Contains(clientId));
    }

    private sealed record Ctx(OrganizationId OrganizationId, string Slug, Uri Issuer) : IOrganizationContext;

    private sealed class Accessor : IOrganizationContextAccessor
    {
        public IOrganizationContext? Current { get; } = new Ctx(new OrganizationId(Org), "a", new Uri("https://a.auth.localhost/"));
    }

    private static CreateResourceCommand Create(string identifier = "https://orders.example", string[]? scopes = null, bool? sensitive = null, string? client = null) =>
        new(identifier, "Orders API", scopes ?? ["orders.read", "orders.write"], sensitive, client);

    private static (Store Store, CreateResourceHandler Create, UpdateResourceHandler Update, DeleteResourceHandler Delete) Rig()
    {
        var store = new Store();
        var scopes = new ScopeTests.Store { KnowsAll = true };
        return (store, new CreateResourceHandler(store, new Accessor(), scopes), new UpdateResourceHandler(store, scopes), new DeleteResourceHandler(store));
    }

    [Fact]
    [Trait("FR", "FR-APP-005")]
    [Trait("AS", "AS-APP-22")]
    public async Task A_resource_is_created_updated_with_its_version_and_deleted()
    {
        var (store, create, update, delete) = Rig();

        var created = await create.HandleAsync(Create(client: "orders-api"), default);
        Assert.True(created.IsSuccess, created.IsFailure ? created.Error.Code : null);
        Assert.Equal("https://orders.example", created.Value.Identifier);
        Assert.Equal(["orders.read", "orders.write"], created.Value.Scopes);
        Assert.Equal("orders-api", created.Value.IntrospectionClientId);
        Assert.False(created.Value.Sensitive);
        Assert.Equal(Org, store.Rows[created.Value.Id].OrganizationId);

        var id = created.Value.Id;
        var changed = await update.HandleAsync(new UpdateResourceCommand(id, "https://orders.example", "Orders", ["orders.read"], false, null, IfMatch: created.Value.RowVersion), default);
        Assert.True(changed.IsSuccess, changed.IsFailure ? changed.Error.Code : null);
        Assert.Equal("Orders", changed.Value.Name);
        Assert.Equal(["orders.read"], changed.Value.Scopes);
        Assert.Null(changed.Value.IntrospectionClientId); // the write replaces the whole resource: an absent link is cleared
        Assert.Equal(created.Value.RowVersion + 1, changed.Value.RowVersion);

        Assert.Equal(ErrorKind.Validation, (await update.HandleAsync(new UpdateResourceCommand(id, "https://orders.example", "x", [], null, null, IfMatch: null), default)).Error.Kind);
        Assert.Equal(ErrorKind.PreconditionFailed, (await update.HandleAsync(new UpdateResourceCommand(id, "https://orders.example", "x", [], null, null, IfMatch: created.Value.RowVersion), default)).Error.Kind);

        Assert.True((await delete.HandleAsync(new DeleteResourceCommand(id), default)).IsSuccess);
        Assert.Empty(store.Rows);
        Assert.Equal(ErrorKind.NotFound, (await delete.HandleAsync(new DeleteResourceCommand(id), default)).Error.Kind);
        Assert.Equal(ErrorKind.NotFound, (await update.HandleAsync(new UpdateResourceCommand(id, "https://orders.example", "x", [], null, null, IfMatch: 1), default)).Error.Kind);
    }

    [Theory]
    [Trait("FR", "FR-APP-005")]
    [Trait("AS", "AS-APP-23")]
    [InlineData("openid")]
    [InlineData("profile")]
    [InlineData("email")]
    [InlineData("phone")]
    [InlineData("address")]
    [InlineData("offline_access")]
    [InlineData("roles")]
    [InlineData("permissions")]
    [InlineData("groups")]
    [InlineData("admin")]
    [InlineData("account")]
    public async Task A_reserved_scope_cannot_belong_to_a_resource(string scope)
    {
        var (store, create, _, _) = Rig();

        var result = await create.HandleAsync(Create(scopes: ["orders.read", scope]), default);

        Assert.Equal("resource.scope_reserved", result.Error.Code);
        Assert.Empty(store.Rows);
    }

    [Theory]
    [Trait("FR", "FR-APP-005")]
    [Trait("AS", "AS-APP-23")]
    [InlineData("orders")]                              // not absolute
    [InlineData("http://orders.example")]               // not https
    [InlineData("ftp://orders.example")]
    [InlineData("https://orders.example/api?x=1")]      // query
    [InlineData("https://orders.example/api#x")]        // fragment
    [InlineData("https://user@orders.example")]         // user info
    [InlineData("https://orders .example")]
    [InlineData("urn:orders")]                          // a URN needs a namespace and a name
    [InlineData("synvro-admin")]
    [InlineData("")]
    public async Task An_identifier_that_is_not_an_absolute_https_or_urn_uri_without_query_or_fragment_is_refused(string identifier)
    {
        var (store, create, _, _) = Rig();

        Assert.Equal("resource.identifier_invalid", (await create.HandleAsync(Create(identifier), default)).Error.Code);
        Assert.Empty(store.Rows);
    }

    [Theory]
    [Trait("FR", "FR-APP-005")]
    [Trait("AS", "AS-APP-23")]
    [InlineData("https://orders.example")]
    [InlineData("https://orders.example/api/v1")]
    [InlineData("https://orders.example:8443/")]
    [InlineData("urn:example:orders")]
    public async Task Absolute_https_and_urn_identifiers_are_accepted_as_written(string identifier)
    {
        var (_, create, _, _) = Rig();

        var result = await create.HandleAsync(Create(identifier), default);

        Assert.True(result.IsSuccess, result.IsFailure ? result.Error.Code : null);
        Assert.Equal(identifier, result.Value.Identifier); // the token's aud is compared exactly, so nothing is normalised
    }

    [Fact]
    [Trait("FR", "FR-APP-005")]
    [Trait("AS", "AS-APP-23")]
    public async Task An_identifier_longer_than_two_hundred_characters_is_refused()
    {
        var (_, create, _, _) = Rig();

        Assert.Equal("resource.identifier_invalid", (await create.HandleAsync(Create("https://orders.example/" + new string('a', 178)), default)).Error.Code);
        Assert.True((await create.HandleAsync(Create("https://orders.example/" + new string('a', 177)), default)).IsSuccess);
    }

    [Fact]
    [Trait("FR", "FR-APP-005")]
    [Trait("AS", "AS-APP-23")]
    public async Task A_scope_belongs_to_one_resource_and_an_identifier_to_one_resource()
    {
        var (store, create, update, _) = Rig();
        var orders = (await create.HandleAsync(Create(), default)).Value;

        Assert.Equal("resource.scope_taken", (await create.HandleAsync(Create("https://billing.example", ["billing.read", "orders.read"]), default)).Error.Code);
        Assert.Equal(ErrorKind.Conflict, (await create.HandleAsync(Create("https://billing.example", ["orders.write"]), default)).Error.Kind);
        Assert.Equal("resource.identifier_taken", (await create.HandleAsync(Create(scopes: ["other.read"]), default)).Error.Code);
        Assert.Single(store.Rows);

        var billing = (await create.HandleAsync(Create("https://billing.example", ["billing.read"]), default)).Value;
        var taken = await update.HandleAsync(new UpdateResourceCommand(billing.Id, billing.Identifier, "Billing", ["billing.read", "orders.read"], null, null, billing.RowVersion), default);
        Assert.Equal("resource.scope_taken", taken.Error.Code);

        // Its own scopes are not "taken" when it is saved again.
        Assert.True((await update.HandleAsync(new UpdateResourceCommand(orders.Id, orders.Identifier, "Orders", ["orders.read", "orders.write"], null, null, orders.RowVersion), default)).IsSuccess);
    }

    [Fact]
    [Trait("FR", "FR-APP-005")]
    [Trait("AS", "AS-APP-23")]
    public async Task The_identifier_cannot_be_changed_and_sensitive_is_refused_until_reference_tokens_exist()
    {
        var (store, create, update, _) = Rig();

        Assert.Equal("resource.sensitive_unsupported", (await create.HandleAsync(Create(sensitive: true), default)).Error.Code);
        Assert.Empty(store.Rows);

        var orders = (await create.HandleAsync(Create(sensitive: false), default)).Value;
        Assert.Equal("resource.identifier_immutable", (await update.HandleAsync(new UpdateResourceCommand(orders.Id, "https://orders2.example", "Orders", ["orders.read"], null, null, orders.RowVersion), default)).Error.Code);
        Assert.Equal("resource.sensitive_unsupported", (await update.HandleAsync(new UpdateResourceCommand(orders.Id, orders.Identifier, "Orders", ["orders.read"], true, null, orders.RowVersion), default)).Error.Code);
        Assert.Equal(["orders.read", "orders.write"], store.Rows[orders.Id].Scopes);
    }

    [Theory]
    [Trait("FR", "FR-APP-005")]
    [Trait("AS", "AS-APP-23")]
    [InlineData("spa")]          // public client: it cannot authenticate at introspection
    [InlineData("unknown-app")]
    [InlineData("")]
    public async Task The_introspection_client_must_be_a_confidential_application_of_the_organization(string client)
    {
        var (store, create, update, _) = Rig();

        Assert.Equal("resource.introspection_client_invalid", (await create.HandleAsync(Create(client: client), default)).Error.Code);
        Assert.Empty(store.Rows);

        var orders = (await create.HandleAsync(Create(), default)).Value;
        Assert.Equal("resource.introspection_client_invalid", (await update.HandleAsync(new UpdateResourceCommand(orders.Id, orders.Identifier, "Orders", orders.Scopes, null, client, orders.RowVersion), default)).Error.Code);
    }

    [Fact]
    [Trait("FR", "FR-APP-005")]
    [Trait("AS", "AS-APP-23")]
    public async Task Names_scope_syntax_and_the_number_of_scopes_are_checked()
    {
        var (_, create, _, _) = Rig();

        Assert.Equal("resource.name_invalid", (await create.HandleAsync(new CreateResourceCommand("https://orders.example", " ", ["orders.read"], null, null), default)).Error.Code);
        Assert.Equal("resource.name_invalid", (await create.HandleAsync(new CreateResourceCommand("https://orders.example", new string('n', 101), ["orders.read"], null, null), default)).Error.Code);
        Assert.Equal("resource.scope_invalid", (await create.HandleAsync(Create(scopes: ["orders.*"]), default)).Error.Code);
        Assert.Equal("resource.scope_invalid", (await create.HandleAsync(Create(scopes: [.. Enumerable.Range(0, 51).Select(i => "s" + i)]), default)).Error.Code);

        // Duplicates collapse; no scopes at all is allowed (a resource being set up).
        var made = await create.HandleAsync(Create(scopes: ["orders.read", "orders.read"]), default);
        Assert.Equal(["orders.read"], made.Value.Scopes);
        Assert.True((await create.HandleAsync(Create("https://empty.example", []), default)).IsSuccess);
    }
}
