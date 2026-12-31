using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using Synvro.Modules.Applications.Application;
using Synvro.Modules.Applications.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>Registered scopes on a real database (FR-APP-005, AS-APP-31, AS-APP-32, AS-APP-35 and AS-APP-36).</summary>
public sealed partial class ApplicationsIntegrationTests
{
    /// <summary>Registers the names an application or resource of a test is about to be given; one already there is left.</summary>
    private async Task RegisterScopesAsync(Guid org, params string[] names)
    {
        foreach (var name in names)
        {
            var made = await SendAsync(org, new CreateScopeCommand(name, null, null));
            Assert.True(made.IsSuccess || made.Error.Code is "scope.name_taken" or "scope.reserved", made.IsFailure ? made.Error.Code : null);
        }
    }

    private static async Task<string> CodeOfAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(body.Contains("\"code\"", StringComparison.Ordinal), $"{(int)response.StatusCode} {body}");
        return JsonDocument.Parse(body).RootElement.GetProperty("code").GetString()!;
    }

    [Fact]
    [Trait("FR", "FR-APP-005")]
    [Trait("AS", "AS-APP-36")]
    [Trait("Category", "Isolation")]
    public async Task Claim_mappings_are_stored_one_name_per_organization_and_go_with_their_scope()
    {
        var client = ApiClient("a");
        var scopes = $"/admin/v1/organizations/{OrgA}/scopes";
        var (first, second) = (NewScope("hr"), NewScope("crm"));
        var claim = "dept_" + Guid.NewGuid().ToString("N");

        var created = await client.PostAsJsonAsync(scopes, new { name = first, claims = new object[] { new { claim, kind = "attribute", attribute = "department" }, new { claim = claim + "_v", kind = "constant", value = 7 } } });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var read = JsonDocument.Parse(await (await client.GetAsync($"{scopes}/{first}")).Content.ReadAsStringAsync()).RootElement.GetProperty("claims").EnumerateArray().ToList();
        Assert.Equal([claim, claim + "_v"], read.Select(c => c.GetProperty("claim").GetString()!));
        Assert.Equal("department", read[0].GetProperty("attribute").GetString());
        Assert.Equal(7, read[1].GetProperty("value").GetInt32());

        var taken = await client.PostAsJsonAsync(scopes, new { name = second, claims = new[] { new { claim, kind = "constant", value = "x" } } });
        Assert.Equal((HttpStatusCode.Conflict, "scope.claim_taken"), (taken.StatusCode, await CodeOfAsync(taken)));
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"{scopes}/{second}")).StatusCode);

        // Another organization may use the same claim name.
        var other = ApiClient("b");
        Assert.Equal(HttpStatusCode.Created, (await other.PostAsJsonAsync($"/admin/v1/organizations/{OrgB}/scopes", new { name = first, claims = new[] { new { claim, kind = "constant", value = "b" } } })).StatusCode);

        // The list carries them too; deleting the scope frees the names.
        var listed = JsonDocument.Parse(await (await client.GetAsync($"{scopes}?limit=200")).Content.ReadAsStringAsync()).RootElement.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(2, listed.Single(s => s.GetProperty("name").GetString() == first).GetProperty("claims").GetArrayLength());
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"{scopes}/{first}")).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync(scopes, new { name = second, claims = new[] { new { claim, kind = "constant", value = "x" } } })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"{scopes}/{second}")).StatusCode);
    }

    [Fact]
    [Trait("FR", "FR-APP-005")]
    [Trait("AS", "AS-APP-35")]
    [Trait("Category", "Isolation")]
    public async Task A_machine_client_gets_the_constant_claims_of_its_scopes_and_no_attribute_claim()
    {
        var name = NewScope("sync");
        var suffix = Guid.NewGuid().ToString("N");
        var made = await SendAsync(OrgA, new CreateScopeCommand(name, null, null)
        {
            Claims =
            [
                new("tier_" + suffix, "constant", Value: JsonSerializer.SerializeToElement("gold")),
                new("limit_" + suffix, "constant", Value: JsonSerializer.SerializeToElement(25)),
                new("beta_" + suffix, "constant", Value: JsonSerializer.SerializeToElement(true)),
                new("dept_" + suffix, "attribute", "department"),
            ],
        });
        Assert.True(made.IsSuccess, made.IsFailure ? made.Error.Code : null);
        var app = (await SendAsync(OrgA, new CreateApplicationCommand("Sync", "m2m", null, [name], null, true, null))).Value;

        var token = await TokenAsync("a", app.Application.ClientId, app.ClientSecret!, name);
        var body = await token.Content.ReadAsStringAsync();
        Assert.True(token.IsSuccessStatusCode, body);
        var claims = JsonDocument.Parse(Base64UrlEncoder.Decode(JsonDocument.Parse(body).RootElement.GetProperty("access_token").GetString()!.Split('.')[1])).RootElement;

        Assert.Equal("gold", claims.GetProperty("tier_" + suffix).GetString());
        Assert.Equal(25, claims.GetProperty("limit_" + suffix).GetInt32());
        Assert.True(claims.GetProperty("beta_" + suffix).GetBoolean());
        Assert.False(claims.TryGetProperty("dept_" + suffix, out _));
    }

    [Fact]
    [Trait("FR", "FR-APP-005")]
    [Trait("AS", "AS-APP-31")]
    [Trait("AS", "AS-APP-32")]
    [Trait("Category", "Isolation")]
    public async Task The_admin_api_manages_scopes_of_its_own_organization_and_gives_out_only_registered_ones()
    {
        var client = ApiClient("a");
        var scopes = $"/admin/v1/organizations/{OrgA}/scopes";
        var applications = $"/admin/v1/organizations/{OrgA}/applications";
        var name = NewScope("invoices");

        // Not registered: neither an application nor a resource takes it, and nothing is stored.
        var refused = await client.PostAsJsonAsync(applications, new { name = "Billing", type = "m2m", scopes = (string[])[name], generateSecret = true });
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "application.scope_unknown"), (refused.StatusCode, await CodeOfAsync(refused)));
        var refusedResource = await client.PostAsJsonAsync($"/admin/v1/organizations/{OrgA}/resources", new { identifier = $"https://i-{Guid.NewGuid():N}.example", name = "Invoices", scopes = (string[])[name] });
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "resource.scope_unknown"), (refusedResource.StatusCode, await CodeOfAsync(refusedResource)));

        var created = await client.PostAsJsonAsync(scopes, new { name, displayName = "Invoices", description = "Your invoices" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var etag = created.Headers.ETag!.Tag;
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(scopes, new { name })).StatusCode);

        var listed = JsonDocument.Parse(await (await client.GetAsync($"{scopes}?limit=200")).Content.ReadAsStringAsync()).RootElement.GetProperty("items").EnumerateArray().ToList();
        Assert.Contains(listed, s => s.GetProperty("name").GetString() == name && !s.GetProperty("builtIn").GetBoolean());
        Assert.Contains(listed, s => s.GetProperty("name").GetString() == "openid" && s.GetProperty("builtIn").GetBoolean());
        var names = listed.Select(s => s.GetProperty("name").GetString()!).ToList();
        Assert.Equal(names.Order(StringComparer.Ordinal), names);

        // Pages follow one another by name, built-in and registered together.
        var first = JsonDocument.Parse(await (await client.GetAsync($"{scopes}?limit=2")).Content.ReadAsStringAsync()).RootElement;
        var next = JsonDocument.Parse(await (await client.GetAsync($"{scopes}?limit=200&cursor={first.GetProperty("nextCursor").GetString()}")).Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(names, first.GetProperty("items").EnumerateArray().Concat(next.GetProperty("items").EnumerateArray()).Select(s => s.GetProperty("name").GetString()!));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await SendJsonAsync(client, HttpMethod.Patch, $"{scopes}/{name}", new { displayName = "x" }, null)).StatusCode);
        var updated = await SendJsonAsync(client, HttpMethod.Patch, $"{scopes}/{name}", new { displayName = "All invoices" }, etag);
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        Assert.Equal("Your invoices", JsonDocument.Parse(await updated.Content.ReadAsStringAsync()).RootElement.GetProperty("description").GetString());

        // The consent-required flag (AS-APP-09): off unless set, stored, and left by an update that does not name it.
        Assert.False(JsonDocument.Parse(await (await client.GetAsync($"{scopes}/{name}")).Content.ReadAsStringAsync()).RootElement.GetProperty("consentRequired").GetBoolean());
        var flagged = await SendJsonAsync(client, HttpMethod.Patch, $"{scopes}/{name}", new { consentRequired = true }, updated.Headers.ETag!.Tag);
        Assert.Equal(HttpStatusCode.OK, flagged.StatusCode);
        var renamed = await SendJsonAsync(client, HttpMethod.Patch, $"{scopes}/{name}", new { displayName = "Invoices" }, flagged.Headers.ETag!.Tag);
        Assert.True(JsonDocument.Parse(await renamed.Content.ReadAsStringAsync()).RootElement.GetProperty("consentRequired").GetBoolean());
        Assert.True(JsonDocument.Parse(await (await client.GetAsync($"{scopes}/{name}")).Content.ReadAsStringAsync()).RootElement.GetProperty("consentRequired").GetBoolean());
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await SendJsonAsync(client, HttpMethod.Patch, $"{scopes}/{name}", new { displayName = "Lost" }, etag)).StatusCode);

        // Another organization: not found by route or by host, and the name is free there.
        var other = ApiClient("b");
        var theirs = $"/admin/v1/organizations/{OrgB}/scopes";
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"{scopes}/{name}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"{theirs}/{name}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.DeleteAsync($"{theirs}/{name}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendJsonAsync(other, HttpMethod.Patch, $"{theirs}/{name}", new { displayName = "hijack" }, "\"2\"")).StatusCode);
        var theirApplication = await other.PostAsJsonAsync($"/admin/v1/organizations/{OrgB}/applications", new { name = "B", type = "m2m", scopes = (string[])[name], generateSecret = true });
        Assert.Equal("application.scope_unknown", await CodeOfAsync(theirApplication));

        // Held by an application: not deleted until it lets go.
        var application = await client.PostAsJsonAsync(applications, new { name = "Billing", type = "m2m", scopes = (string[])[name], generateSecret = true });
        Assert.Equal(HttpStatusCode.Created, application.StatusCode);
        var id = JsonDocument.Parse(await application.Content.ReadAsStringAsync()).RootElement.GetProperty("application").GetProperty("id").GetString();
        var held = await client.DeleteAsync($"{scopes}/{name}");
        Assert.Equal((HttpStatusCode.Conflict, "scope.in_use"), (held.StatusCode, await CodeOfAsync(held)));
        Assert.Equal(1, await CountAsync("SELECT count(*) FROM apps.scopes WHERE organization_id = @o AND name = @n", ("o", OrgA), ("n", name)));

        var read = await client.GetAsync($"{applications}/{id}");
        Assert.Equal(HttpStatusCode.OK, (await SendJsonAsync(client, HttpMethod.Patch, $"{applications}/{id}", new { scopes = Array.Empty<string>() }, read.Headers.ETag!.Tag)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"{scopes}/{name}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"{scopes}/{name}")).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await client.DeleteAsync($"{scopes}/openid")).StatusCode);

        foreach (var action in (string[])["scope.create", "scope.update", "scope.delete"])
        {
            Assert.True(await CountAsync("SELECT count(*) FROM core.outbox_messages WHERE organization_id = @o AND payload::text LIKE '%' || @a || '%' AND payload::text LIKE '%' || @n || '%'", ("o", OrgA), ("a", action), ("n", name)) >= 1, action);
        }
    }

    [Fact]
    [Trait("FR", "FR-APP-005")]
    [Trait("AS", "AS-APP-32")]
    public async Task The_migration_registers_every_name_already_held()
    {
        var name = NewScope("held");
        await RegisterScopesAsync(OrgA, name);
        var owned = NewScope("owned");
        await RegisterScopesAsync(OrgA, owned);
        await CreateM2mAsync(OrgA, name);
        await ResourceAsync(OrgA, $"https://m-{Guid.NewGuid():N}.example", owned, null);

        var assembly = typeof(PostgresScopeStore).Assembly;
        await using var stream = assembly.GetManifestResourceStream(assembly.GetManifestResourceNames().Single(n => n.EndsWith("0016_scopes.sql", StringComparison.Ordinal)))!;
        using var reader = new StreamReader(stream);
        var migration = await reader.ReadToEndAsync();

        // The database as it was before the migration, then the migration as the migrator runs it; all rolled back.
        await using var connection = await pg.Migrator.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var cmd = new NpgsqlCommand("DROP TABLE apps.scope_claims; DROP TABLE apps.scopes; " + migration, connection, transaction))
        {
            await cmd.ExecuteNonQueryAsync();
        }

        await using (var cmd = new NpgsqlCommand("ALTER TABLE apps.scopes NO FORCE ROW LEVEL SECURITY; SELECT string_agg(name, ',' ORDER BY name) FROM apps.scopes WHERE organization_id = @o AND name IN (@a, @b, 'openid')", connection, transaction))
        {
            cmd.Parameters.AddWithValue("o", OrgA);
            cmd.Parameters.AddWithValue("a", name);
            cmd.Parameters.AddWithValue("b", owned);
            Assert.Equal($"{name},{owned}", (string)(await cmd.ExecuteScalarAsync())!);
        }

        await transaction.RollbackAsync();
    }
}
