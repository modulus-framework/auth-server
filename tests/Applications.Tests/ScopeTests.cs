using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Applications.Application;
using Synvro.Modules.Applications.Domain;

namespace Synvro.Modules.Applications.Tests;

/// <summary>Registered scopes (<c>docs/requirements/proposal-scopes.md</c>): the rules of AS-APP-31 and AS-APP-32 with a fake store.</summary>
public class ScopeTests
{
    private static readonly Guid Org = Guid.CreateVersion7();

    /// <summary>A registry that knows the names given to it; with none given, every name (for tests that are about something else).</summary>
    internal sealed class Store : IScopeStore
    {
        public Dictionary<string, ScopeRecord> Rows { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Held { get; } = new(StringComparer.Ordinal);
        public bool KnowsAll { get; init; }

        public Task<bool> AddAsync(ScopeRecord scope, CancellationToken ct) => Task.FromResult(Rows.TryAdd(scope.Name, scope));

        public Task<ScopeRecord?> FindAsync(string name, CancellationToken ct) =>
            Task.FromResult(Rows.GetValueOrDefault(name) is { } r ? ScopeRecord.Rehydrate(r.Id, r.OrganizationId, r.Name, r.DisplayName, r.Description, r.ConsentRequired, r.RowVersion) : null);

        public Task<IReadOnlyList<ScopeRecord>> ListAsync(int limit, string? after, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ScopeRecord>>([.. Rows.Values.OrderBy(r => r.Name, StringComparer.Ordinal).Where(r => after is null || string.CompareOrdinal(r.Name, after) > 0).Take(limit)]);

        public Task<bool> UpdateAsync(ScopeRecord scope, int expectedVersion, CancellationToken ct)
        {
            Rows[scope.Name] = scope;
            return Task.FromResult(true);
        }

        public Task<bool> DeleteAsync(string name, CancellationToken ct) => Task.FromResult(Rows.Remove(name));

        public Task<bool> IsInUseAsync(string name, CancellationToken ct) => Task.FromResult(Held.Contains(name));

        public Task<IReadOnlyList<string>> UnregisteredAsync(IReadOnlyCollection<string> names, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<string>>(KnowsAll ? [] : [.. names.Where(n => !Rows.ContainsKey(n))]);
    }

    private sealed record Ctx(OrganizationId OrganizationId, string Slug, Uri Issuer) : IOrganizationContext;

    private sealed class Accessor : IOrganizationContextAccessor
    {
        public IOrganizationContext? Current { get; } = new Ctx(new OrganizationId(Org), "a", new Uri("https://a.auth.localhost/"));
    }

    [Fact]
    [Trait("FR", "FR-APP-005")]
    [Trait("AS", "AS-APP-31")]
    public async Task A_scope_is_registered_changed_with_its_version_and_deleted()
    {
        var store = new Store();
        var created = await new CreateScopeHandler(store, new Accessor()).HandleAsync(new CreateScopeCommand("orders.read", " Read orders ", "See your orders"), default);
        Assert.True(created.IsSuccess, created.IsFailure ? created.Error.Code : null);
        Assert.Equal(("orders.read", "Read orders", "See your orders", false), (created.Value.Name, created.Value.DisplayName, created.Value.Description, created.Value.BuiltIn));
        Assert.Equal(Org, store.Rows["orders.read"].OrganizationId);

        var update = new UpdateScopeHandler(store);
        Assert.Equal("scope.if_match_required", (await update.HandleAsync(new UpdateScopeCommand("orders.read", null, "x", null, null), default)).Error.Code);
        Assert.Equal(ErrorKind.PreconditionFailed, (await update.HandleAsync(new UpdateScopeCommand("orders.read", null, "x", null, 9), default)).Error.Kind);
        Assert.Equal("scope.name_immutable", (await update.HandleAsync(new UpdateScopeCommand("orders.read", "orders.write", "x", null, 1), default)).Error.Code);

        // A field that is absent is left, an empty one is cleared.
        var changed = await update.HandleAsync(new UpdateScopeCommand("orders.read", null, null, "", 1), default);
        Assert.Equal(("Read orders", null, 2), (changed.Value.DisplayName, changed.Value.Description, changed.Value.RowVersion));

        var delete = new DeleteScopeHandler(store);
        Assert.True((await delete.HandleAsync(new DeleteScopeCommand("orders.read"), default)).IsSuccess);
        Assert.Equal(ErrorKind.NotFound, (await delete.HandleAsync(new DeleteScopeCommand("orders.read"), default)).Error.Kind);
    }

    [Fact]
    [Trait("FR", "FR-APP-005")]
    [Trait("AS", "AS-APP-09")]
    public async Task The_consent_required_flag_is_off_unless_asked_for_and_an_update_without_it_leaves_it()
    {
        var store = new Store();
        var create = new CreateScopeHandler(store, new Accessor());
        Assert.False((await create.HandleAsync(new CreateScopeCommand("plain", null, null), default)).Value.ConsentRequired);
        Assert.True((await create.HandleAsync(new CreateScopeCommand("payroll", null, null) { ConsentRequired = true }, default)).Value.ConsentRequired);

        var update = new UpdateScopeHandler(store);
        Assert.True((await update.HandleAsync(new UpdateScopeCommand("payroll", null, "Payslips", null, 1), default)).Value.ConsentRequired);
        Assert.False((await update.HandleAsync(new UpdateScopeCommand("payroll", null, null, null, 2) { ConsentRequired = false }, default)).Value.ConsentRequired);
    }

    [Theory]
    [Trait("FR", "FR-APP-005")]
    [Trait("AS", "AS-APP-31")]
    [InlineData("openid", "scope.reserved")]
    [InlineData("phone", "scope.reserved")]
    [InlineData("admin", "scope.reserved")]
    [InlineData("authz.evaluate", "scope.reserved")]
    [InlineData("has space", "scope.name_invalid")]
    [InlineData("orders.*", "scope.name_invalid")]
    [InlineData("", "scope.name_invalid")]
    public async Task A_reserved_or_malformed_name_is_not_registered(string name, string code)
    {
        var store = new Store();
        Assert.Equal(code, (await new CreateScopeHandler(store, new Accessor()).HandleAsync(new CreateScopeCommand(name, null, null), default)).Error.Code);
        Assert.Empty(store.Rows);
    }

    [Fact]
    [Trait("FR", "FR-APP-005")]
    [Trait("AS", "AS-APP-31")]
    public async Task A_name_is_registered_once_texts_are_bounded_and_built_in_scopes_are_fixed()
    {
        var store = new Store();
        var create = new CreateScopeHandler(store, new Accessor());
        await create.HandleAsync(new CreateScopeCommand("orders.read", null, null), default);
        Assert.Equal("scope.name_taken", (await create.HandleAsync(new CreateScopeCommand("orders.read", null, null), default)).Error.Code);
        Assert.Equal("scope.text_invalid", (await create.HandleAsync(new CreateScopeCommand("a", new string('x', 101), null), default)).Error.Code);
        Assert.Equal("scope.text_invalid", (await create.HandleAsync(new CreateScopeCommand("a", null, new string('x', 501)), default)).Error.Code);
        Assert.Equal("scope.built_in", (await new UpdateScopeHandler(store).HandleAsync(new UpdateScopeCommand("openid", null, "x", null, 1), default)).Error.Code);
        Assert.Equal("scope.built_in", (await new DeleteScopeHandler(store).HandleAsync(new DeleteScopeCommand("profile"), default)).Error.Code);
    }

    [Fact]
    [Trait("FR", "FR-APP-005")]
    [Trait("AS", "AS-APP-32")]
    public async Task A_scope_that_is_held_is_not_deleted()
    {
        var store = new Store();
        await new CreateScopeHandler(store, new Accessor()).HandleAsync(new CreateScopeCommand("orders.read", null, null), default);
        store.Held.Add("orders.read");
        var refused = await new DeleteScopeHandler(store).HandleAsync(new DeleteScopeCommand("orders.read"), default);
        Assert.Equal((ErrorKind.Conflict, "scope.in_use"), (refused.Error.Kind, refused.Error.Code));
    }

    [Fact]
    [Trait("FR", "FR-APP-005")]
    [Trait("AS", "AS-APP-32")]
    public async Task A_resource_takes_only_registered_names_and_keeps_those_it_already_holds()
    {
        var scopes = new Store();
        var resources = new ResourceTests.Store();
        var create = new CreateResourceHandler(resources, new Accessor(), scopes);
        var command = new CreateResourceCommand("https://orders.example", "Orders", ["orders.read"], null, null);
        Assert.Equal("resource.scope_unknown", (await create.HandleAsync(command, default)).Error.Code);
        Assert.Empty(resources.Rows);

        await new CreateScopeHandler(scopes, new Accessor()).HandleAsync(new CreateScopeCommand("orders.read", null, null), default);
        var made = await create.HandleAsync(command, default);
        Assert.True(made.IsSuccess, made.IsFailure ? made.Error.Code : null);

        // The record goes (as after a rollback to a release that did not keep them): the resource can still be edited, but takes no other unknown name.
        scopes.Rows.Clear();
        var update = new UpdateResourceHandler(resources, scopes);
        var kept = await update.HandleAsync(new UpdateResourceCommand(made.Value.Id, "https://orders.example", "Renamed", ["orders.read"], null, null, 1), default);
        Assert.True(kept.IsSuccess, kept.IsFailure ? kept.Error.Code : null);
        var added = await update.HandleAsync(new UpdateResourceCommand(made.Value.Id, "https://orders.example", "Renamed", ["orders.read", "orders.write"], null, null, 2), default);
        Assert.Equal("resource.scope_unknown", added.Error.Code);
    }
}
