using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Applications.Application;
using Synvro.Modules.Applications.Contracts;
using Synvro.Modules.Applications.Domain;
using Synvro.Modules.Authorization.Contracts;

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

        public Task<ClaimsStored> SetClaimsAsync(ScopeRecord scope, CancellationToken ct)
        {
            var others = Rows.Values.Where(r => r.Name != scope.Name).SelectMany(r => r.Claims).ToList();
            if (others.Count + scope.Claims.Count > ScopeClaim.MaxPerOrganization)
            {
                return Task.FromResult(ClaimsStored.OverLimit);
            }

            return Task.FromResult(scope.Claims.Any(c => others.Any(o => o.Claim == c.Claim)) ? ClaimsStored.Taken : ClaimsStored.Stored);
        }

        public Task<bool> AddAsync(ScopeRecord scope, CancellationToken ct) => Task.FromResult(Rows.TryAdd(scope.Name, scope));

        public Task<ScopeRecord?> FindAsync(string name, CancellationToken ct) =>
            Task.FromResult(Rows.GetValueOrDefault(name) is { } r ? ScopeRecord.Rehydrate(r.Id, r.OrganizationId, r.Name, r.DisplayName, r.Description, r.ConsentRequired, r.RowVersion, r.Claims, r.RequiredPermissions) : null);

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

    private static readonly string[] TextInAList = ["x"];

    private static ScopeClaimDto Attribute(string claim, string attribute) => new(claim, "attribute", attribute);

    private static ScopeClaimDto Constant(string claim, object value) => new(claim, "constant", Value: System.Text.Json.JsonSerializer.SerializeToElement(value));

    private static async Task<string?> CreateWithAsync(Store store, string name, params ScopeClaimDto[] claims)
    {
        var made = await new CreateScopeHandler(store, new Accessor()).HandleAsync(new CreateScopeCommand(name, null, null) { Claims = claims }, default);
        return made.IsFailure ? made.Error.Code : null;
    }

    [Theory]
    [Trait("FR", "FR-APP-005")]
    [Trait("AS", "AS-APP-36")]
    [InlineData("sub")]
    [InlineData("iss")]
    [InlineData("aud")]
    [InlineData("exp")]
    [InlineData("auth_time")]
    [InlineData("amr")]
    [InlineData("acr")]
    [InlineData("scope")]
    [InlineData("client_id")]
    [InlineData("email_verified")]
    [InlineData("roles")]
    [InlineData("permissions")]
    [InlineData("groups")]
    [InlineData("organization_id")]
    [InlineData("active")]
    [InlineData("username")]
    [InlineData("cnf")]
    [InlineData("synvro_app")]
    [InlineData("synvro_anything")]
    [InlineData("oi_scp")]
    public async Task A_claim_the_product_or_the_protocol_uses_cannot_be_mapped(string claim) =>
        Assert.Equal("scope.claim_reserved", await CreateWithAsync(new Store(), "hr", Constant(claim, "x")));

    [Fact]
    [Trait("FR", "FR-APP-005")]
    [Trait("AS", "AS-APP-36")]
    public async Task A_malformed_mapping_is_refused()
    {
        ScopeClaimDto[] bad =
        [
            Constant("Dept", "x"), Constant("dept-name", "x"), Constant("", "x"), Constant(new string('a', 65), "x"),
            new("dept", "expression", "dept"), new("dept", null, "dept"),
            new("dept", "attribute"), Attribute("dept", "Not A Key"), new("dept", "attribute", "dept", System.Text.Json.JsonSerializer.SerializeToElement("x")),
            new("dept", "constant"), new("dept", "constant", "dept", System.Text.Json.JsonSerializer.SerializeToElement("x")),
            Constant("dept", TextInAList), Constant("dept", new { a = 1 }), Constant("dept", ""), Constant("dept", new string('x', 1025)),
            Constant("dept", "a\0b"), new("dept", "constant", Value: System.Text.Json.JsonDocument.Parse("\"\\uD800\"").RootElement),
        ];
        foreach (var claim in bad)
        {
            Assert.Equal("scope.claim_invalid", await CreateWithAsync(new Store(), "hr", claim));
        }

        Assert.Equal("scope.claim_invalid", await CreateWithAsync(new Store(), "hr", Constant("dept", "a"), Constant("dept", "b")));
    }

    [Fact]
    [Trait("FR", "FR-APP-005")]
    [Trait("AS", "AS-APP-36")]
    public async Task A_claim_belongs_to_one_scope_and_their_number_is_bounded()
    {
        var store = new Store();
        ScopeClaimDto[] Ten(string prefix) => [.. Enumerable.Range(0, 10).Select(i => Constant($"{prefix}_{i}", i))];

        Assert.Equal("scope.claim_limit", await CreateWithAsync(new Store(), "hr", [.. Ten("a"), Constant("one_more", 1)]));
        Assert.Null(await CreateWithAsync(store, "a", Ten("a")));
        Assert.Equal("scope.claim_taken", await CreateWithAsync(store, "other", Constant("a_0", 1)));
        store.Rows.Remove("other"); // the refused command's transaction is rolled back; this fake has none
        Assert.Null(await CreateWithAsync(store, "b", Ten("b")));
        Assert.Null(await CreateWithAsync(store, "c", Ten("c")));
        Assert.Equal("scope.claim_limit", await CreateWithAsync(store, "d", Constant("d_0", 1)));
    }

    [Fact]
    [Trait("FR", "FR-APP-005")]
    [Trait("AS", "AS-APP-37")]
    public async Task Only_a_change_of_mappings_asks_for_a_recent_sign_in_and_the_record_names_them_without_values()
    {
        static bool StepUp(object command) => command is IRequiresStepUpWhen { RequiresStepUp: true };
        Assert.False(StepUp(new CreateScopeCommand("a", null, null)));
        Assert.False(StepUp(new CreateScopeCommand("a", null, null) { Claims = [] }));
        Assert.True(StepUp(new CreateScopeCommand("a", null, null) { Claims = [Constant("tier", "gold")] }));
        Assert.False(StepUp(new UpdateScopeCommand("a", null, "x", null, 1)));
        Assert.True(StepUp(new UpdateScopeCommand("a", null, null, null, 1) { Claims = [] }));

        var store = new Store();
        var command = new CreateScopeCommand("hr", null, null) { Claims = [Attribute("department", "dept"), Constant("tier", "gold")] };
        var made = await new CreateScopeHandler(store, new Accessor()).HandleAsync(command, default);
        var audit = ((IAuditedCommand<ScopeDto>)command).Audit(made.Value, null);
        Assert.Equal(["department=attribute:dept", "tier=constant"], audit.Claims!);

        var update = new UpdateScopeCommand("hr", null, null, null, 1) { Claims = [] };
        var changed = await new UpdateScopeHandler(store).HandleAsync(update, default);
        Assert.Empty(((IAuditedCommand<ScopeDto>)update).Audit(changed.Value, null).Claims!);
        Assert.Empty(changed.Value.Claims);
        var untouched = new UpdateScopeCommand("hr", null, "Human resources", null, 2);
        Assert.Null(((IAuditedCommand<ScopeDto>)untouched).Audit(changed.Value, null).Claims);
    }

    /// <summary>The organization registered <c>orders.view</c> and <c>orders.edit</c>.</summary>
    private sealed class Permissions : IScopePermissionCheck
    {
        public Task<IReadOnlyList<string>> UnregisteredAsync(Guid organizationId, IReadOnlyCollection<string> keys, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<string>>([.. keys.Where(k => k is not ("orders.view" or "orders.edit"))]);

        public Task<IReadOnlySet<string>> HeldAsync(Guid organizationId, Guid userId, CancellationToken ct) => Task.FromResult<IReadOnlySet<string>>(new HashSet<string>());
    }

    [Fact]
    [Trait("FR", "FR-APP-005")]
    [Trait("AS", "AS-APP-39")]
    public async Task A_scope_names_only_registered_permissions_and_an_update_without_the_list_leaves_it()
    {
        var store = new Store();
        var create = new CreateScopeHandler(store, new Accessor(), new Permissions());
        Assert.Equal("scope.permission_unknown", (await create.HandleAsync(new CreateScopeCommand("orders", null, null) { RequiredPermissions = ["orders.delete"] }, default)).Error.Code);
        Assert.Equal("scope.permissions_invalid", (await create.HandleAsync(new CreateScopeCommand("orders", null, null) { RequiredPermissions = [.. Enumerable.Range(0, 21).Select(i => $"a.b{i}")] }, default)).Error.Code);
        Assert.Empty(store.Rows);

        var made = await create.HandleAsync(new CreateScopeCommand("orders", null, null) { RequiredPermissions = ["orders.view", "orders.edit", "orders.view"] }, default);
        Assert.Equal(["orders.edit", "orders.view"], made.Value.RequiredPermissions);

        var update = new UpdateScopeHandler(store, new Permissions());
        Assert.Equal(["orders.edit", "orders.view"], (await update.HandleAsync(new UpdateScopeCommand("orders", null, "Orders", null, 1), default)).Value.RequiredPermissions);
        Assert.Equal("scope.permission_unknown", (await update.HandleAsync(new UpdateScopeCommand("orders", null, null, null, 2) { RequiredPermissions = ["orders.delete"] }, default)).Error.Code);
        Assert.Empty((await update.HandleAsync(new UpdateScopeCommand("orders", null, null, null, 2) { RequiredPermissions = [] }, default)).Value.RequiredPermissions);

        // Without module 013 no permission is registered (deny by default).
        Assert.Equal("scope.permission_unknown", (await new CreateScopeHandler(store, new Accessor()).HandleAsync(new CreateScopeCommand("b", null, null) { RequiredPermissions = ["orders.view"] }, default)).Error.Code);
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
