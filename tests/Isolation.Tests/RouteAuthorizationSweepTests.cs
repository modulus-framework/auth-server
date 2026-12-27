using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Application.Reports;
using Synvro.Modules.Audit.Contracts;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Applications.Application;
using Xunit.Abstractions;

namespace Synvro.Isolation.Tests;

/// <summary>
/// Deny by default over the whole management and account API (Constitution I, FR-RLM-004, AS-PLT-07): the real web host, real modules, real database and real authorizer, and every
/// route it maps. A route added later is swept without a change here.
/// </summary>
[Collection("postgres")]
public sealed partial class RouteAuthorizationSweepTests(PostgresFixture pg, ITestOutputHelper output) : IAsyncLifetime
{
    private sealed record Ctx(OrganizationId OrganizationId, string Slug, Uri Issuer) : IOrganizationContext;

    private readonly Guid _orgA = Guid.CreateVersion7();
    private readonly Guid _orgB = Guid.CreateVersion7();
    private readonly string _slugA = "swa" + Guid.NewGuid().ToString("N")[..12];
    private readonly string _slugB = "swb" + Guid.NewGuid().ToString("N")[..12];

    private sealed class SteppedUp : IStepUpVerifier
    {
        public Task<bool> IsSatisfiedAsync(CancellationToken cancellationToken) => Task.FromResult(true);
    }

    public async Task InitializeAsync()
    {
        await SeedOrganizationAsync(_orgA, _slugA);
        await SeedOrganizationAsync(_orgB, _slugB);

        // Signing keys live in Transit; already mounted by another test class is fine.
        using var http = new HttpClient();
        http.DefaultRequestHeaders.Add("X-Vault-Token", PostgresFixture.OpenBaoToken);
        using var mount = await http.PostAsync($"{pg.OpenBaoAddress}/v1/sys/mounts/transit", new StringContent("{\"type\":\"transit\"}", Encoding.UTF8, "application/json"));
        Assert.True(mount.IsSuccessStatusCode || mount.StatusCode == HttpStatusCode.BadRequest, $"transit mount: {(int)mount.StatusCode}");
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private async Task SeedOrganizationAsync(Guid id, string slug)
    {
        await using var connection = await pg.Migrator.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            "INSERT INTO organizations.organizations (id, slug, name, status, primary_hostname, issuer, settings_jsonb) VALUES (@id, @s, 'Sweep', 'Active', @s || '.auth.localhost', 'https://' || @s || '.auth.localhost/', '{}')",
            connection);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("s", slug);
        await command.ExecuteNonQueryAsync();
        await using var domain = new NpgsqlCommand(
            "INSERT INTO organizations.organization_domains (id, organization_id, hostname, kind) VALUES (@d, @id, @s || '.auth.localhost', 'primary')", connection);
        domain.Parameters.AddWithValue("d", Guid.CreateVersion7());
        domain.Parameters.AddWithValue("id", id);
        domain.Parameters.AddWithValue("s", slug);
        await domain.ExecuteNonQueryAsync();
    }

    private Running Host(Action<IServiceCollection>? services = null) =>
        new(new WebApplicationFactory<Program>().WithWebHostBuilder(web =>
        {
            web.UseEnvironment("Development");
            static string Key(int bytes, byte fill) => Convert.ToBase64String(Enumerable.Repeat(fill, bytes).ToArray());
            web.UseSetting("Database:ConnectionString", pg.AppConnectionString);
            web.UseSetting("OpenBao:Address", pg.OpenBaoAddress);
            web.UseSetting("OpenBao:Token", PostgresFixture.OpenBaoToken);
            web.UseSetting("OpenBao:RoleId", string.Empty);
            web.UseSetting("OpenBao:SecretId", string.Empty);
            web.UseSetting("Mfa:SecretKey", Key(32, 11));
            web.UseSetting("Applications:SecretPepper", Key(32, 12));
            web.UseSetting("Notifications:PayloadKey", Key(32, 13));
            web.UseSetting("Notifications:RecipientSalt", Key(16, 14));
            web.UseSetting("Protocol:RequireHttps", "false");
            web.UseSetting("Valkey:Host", "127.0.0.1"); // nothing listens: the limits are counted in the process
            web.UseSetting("Valkey:Port", "1");
            web.UseSetting("Console:Enabled", "false");
            web.UseSetting("AccountPortal:Enabled", "false");
            if (services is not null)
            {
                web.ConfigureTestServices(services);
            }
        }));

    private sealed class Running(WebApplicationFactory<Program> factory) : IDisposable
    {
        public WebApplicationFactory<Program> Factory { get; } = factory;

        public void Dispose()
        {
            // The entry point's RunAsync and the factory both stop the host; a hosted service of the host may then be stopped after it was disposed.
            try
            {
                Factory.Dispose();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private sealed record Route(string Method, string Pattern);

    private sealed record Answer(Route Route, HttpStatusCode Status, string Body)
    {
        public override string ToString() => $"{(int)Status} {Route.Method} {Route.Pattern} {Body[..Math.Min(Body.Length, 160)]}";
    }

    private static List<Route> Routes(WebApplicationFactory<Program> host) =>
        [.. host.Services.GetServices<EndpointDataSource>().SelectMany(d => d.Endpoints).OfType<RouteEndpoint>()
            .SelectMany(e => (e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? []).Select(m => new Route(m, "/" + e.RoutePattern.RawText!.Trim('/'))))
            .Where(r => r.Pattern.StartsWith("/admin/", StringComparison.Ordinal) || r.Pattern.StartsWith("/account/", StringComparison.Ordinal))
            .Distinct()];

    [GeneratedRegex(@"\{(\w+)(:[^}]*)?\}")]
    private static partial Regex Parameter();

    /// <summary>
    /// Routes that read their body before the caller's permission get a body they accept, or the sweep would not reach the permission check: a new such route fails the sweep until it is added here.
    /// </summary>
    private static string Body(Route route)
    {
        var id = Guid.CreateVersion7();
        return route.Pattern switch
        {
            "/admin/v1/reserved-slugs" or "/admin/v1/platform/feature-flags" => "[]",
            _ when route.Pattern.EndsWith("/assignment-policy", StringComparison.Ordinal) => """{"required":true}""",
            _ when route.Pattern.Contains("/templates/", StringComparison.Ordinal) => """{"subject":"s","bodyHtml":"<p>b</p>"}""",
            _ when route.Pattern.EndsWith("/members", StringComparison.Ordinal) => $$"""{"userId":"{{id}}","role":"member"}""",
            _ when route.Pattern.Contains("/groups/{groupId", StringComparison.Ordinal) && route.Pattern.EndsWith("-assignments", StringComparison.Ordinal) => """{"ids":[]}""",
            _ when route.Pattern.EndsWith("/role-assignments", StringComparison.Ordinal) => $$"""{"assignments":[{"subjectType":"user","subjectId":"{{id}}","roleId":"auditor","scopeType":"organization"}]}""",
            _ => "{}",
        };
    }

    /// <summary>Calls one route on the organization's host, with whatever a handler might insist on before it looks at the caller.</summary>
    private static async Task<Answer> CallAsync(HttpClient client, Route route, string slug, Guid organizationId, string? token)
    {
        var path = Parameter().Replace(route.Pattern, m => m.Groups[1].Value == "organizationId" ? organizationId.ToString() : m.Groups[2].Value.Contains("guid", StringComparison.Ordinal) || m.Groups[1].Value.EndsWith("Id", StringComparison.Ordinal) ? Guid.CreateVersion7().ToString() : "sweep");
        if (route.Method == "DELETE" && route.Pattern.EndsWith("/members", StringComparison.Ordinal))
        {
            path += $"?userId={Guid.CreateVersion7()}";
        }

        using var request = new HttpRequestMessage(new HttpMethod(route.Method), $"http://{slug}.auth.localhost{path}");
        if (route.Method is "POST" or "PUT" or "PATCH")
        {
            request.Content = new StringContent(Body(route), Encoding.UTF8, route.Method == "PATCH" ? "application/merge-patch+json" : "application/json");
        }

        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        request.Headers.TryAddWithoutValidation("If-Match", "\"1\"");
        request.Headers.TryAddWithoutValidation("Idempotency-Key", Guid.NewGuid().ToString());
        using var response = await client.SendAsync(request);
        return new Answer(route, response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private async Task<List<Answer>> SweepAsync(WebApplicationFactory<Program> host, Guid organizationId, string? token = null)
    {
        var client = host.CreateClient();
        var routes = Routes(host);
        Assert.True(routes.Count > 100, $"only {routes.Count} routes found");
        var answers = new List<Answer>();
        foreach (var route in routes)
        {
            answers.Add(await CallAsync(client, route, _slugA, organizationId, token));
        }

        output.WriteLine($"{answers.Count} routes");
        foreach (var answer in answers)
        {
            output.WriteLine(answer.ToString());
        }

        return answers;
    }

    /// <summary>A real machine client of organization A with the <c>admin</c> scope and the given role (or none), and its access token from <c>/connect/token</c>.</summary>
    private async Task<string> MachineTokenAsync(WebApplicationFactory<Program> host, string? role)
    {
        var owner = Guid.CreateVersion7();
        await AssignAsync("user", owner, "organization-owner");

        await using var scope = host.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IOrganizationContextSetter>().Set(new Ctx(new OrganizationId(_orgA), _slugA, new Uri($"https://{_slugA}.auth.localhost/")));
        // The host's request actor is internal to it: set it as its bearer middleware would.
        var actor = scope.ServiceProvider.GetRequiredService<ICurrentActor>();
        actor.GetType().GetProperty(nameof(ICurrentActor.Actor))!.SetValue(actor, new EventActor("user", owner));
        var created = await scope.ServiceProvider.GetRequiredService<ICommandBus>().SendAsync(new CreateApplicationCommand("Sweep", "m2m", null, ["admin"], null, null, null));
        Assert.True(created.IsSuccess, created.IsFailure ? created.Error.Code : null);
        if (role is not null)
        {
            await AssignAsync("client", created.Value.Application.Id, role);
        }

        using var client = host.CreateClient();
        using var response = await client.PostAsync(
            $"http://{_slugA}.auth.localhost/connect/token",
            new FormUrlEncodedContent(new Dictionary<string, string> { ["grant_type"] = "client_credentials", ["client_id"] = created.Value.Application.ClientId, ["client_secret"] = created.Value.ClientSecret!, ["scope"] = "admin" }));
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, text);
        return JsonDocument.Parse(text).RootElement.GetProperty("access_token").GetString()!;
    }

    private async Task AssignAsync(string subjectType, Guid subject, string role)
    {
        await using var connection = await pg.Migrator.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            "INSERT INTO authz.role_assignments (id, organization_id, subject_type, subject_id, role_ref, assigned_by) VALUES (@id, @o, @t, @s, @r, @s)", connection);
        command.Parameters.AddWithValue("id", Guid.CreateVersion7());
        command.Parameters.AddWithValue("o", _orgA);
        command.Parameters.AddWithValue("t", subjectType);
        command.Parameters.AddWithValue("s", subject);
        command.Parameters.AddWithValue("r", role);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>A machine client can never satisfy step-up, which would hide a missing permission check behind a 403: here it is satisfied.</summary>
    private static void SteppedUpAlways(IServiceCollection services) => services.AddScoped<IStepUpVerifier, SteppedUp>();

    private static void AssertNone(IEnumerable<Answer> wrong)
    {
        var list = wrong.ToList();
        Assert.True(list.Count == 0, $"{list.Count} routes answered otherwise:\n" + string.Join('\n', list));
    }

    // Only the web host runs the outbox dispatcher. A message with no consumer there is closed as unsubscribed, so a job whose builder is elsewhere is never built.
    [Fact]
    [Trait("FR", "FR-AUD-003")]
    [Trait("AS", "AS-AUD-05")]
    public async Task The_host_that_dispatches_the_outbox_builds_audit_exports()
    {
        using var host = Host();

        await using var scope = host.Factory.Services.CreateAsyncScope();

        Assert.Single(scope.ServiceProvider.GetServices<IIntegrationEventConsumer>(), c => c.EventType == AuditEventTypes.ExportRequested);
    }

    // The real role check inside the command's transaction, the real dispatcher and the real builder.
    [Fact]
    [Trait("FR", "FR-API-007")]
    [Trait("AS", "AS-API-09")]
    public async Task A_report_is_requested_built_and_downloaded_once_through_the_web_host()
    {
        using var host = Host();
        var token = await MachineTokenAsync(host.Factory, "organization-owner");
        using var client = host.Factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var reports = $"http://{_slugA}.auth.localhost/admin/v1/organizations/{_orgA}/reports";

        using var requested = await client.PostAsync(reports, new StringContent("""{"type":"application-list","format":"json"}""", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Accepted, requested.StatusCode);
        var id = JsonDocument.Parse(await requested.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();

        var status = "Queued";
        for (var i = 0; i < 100 && status == "Queued"; i++)
        {
            await Task.Delay(200);
            status = JsonDocument.Parse(await client.GetStringAsync($"{reports}/{id}")).RootElement.GetProperty("status").GetString()!;
        }

        Assert.Equal("Completed", status);
        using var file = await client.GetAsync($"{reports}/{id}/content");
        Assert.Equal(HttpStatusCode.OK, file.StatusCode);
        Assert.Contains("\"name\":\"Sweep\"", await file.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        using var again = await client.GetAsync($"{reports}/{id}/content");
        Assert.Equal(HttpStatusCode.NotFound, again.StatusCode);
    }

    // Each report of the real host against the real schema, as the application role: a column or a grant that is missing fails here. No report may carry a secret's column.
    [Fact]
    [Trait("FR", "FR-API-007")]
    [Trait("AS", "AS-API-09")]
    public async Task Every_report_runs_with_each_of_its_filters_and_holds_only_its_organizations_rows()
    {
        using var host = Host();
        await SeedReportRowsAsync(_orgA);
        await SeedReportRowsAsync(Guid.CreateVersion7());
        var generators = host.Factory.Services.GetServices<IReportGenerator>().ToList();
        Assert.Equal(["application-list", "key-list", "mfa-factors", "provider-list", "session", "user-list"], generators.Select(g => g.Definition.Type).Order(StringComparer.Ordinal));

        foreach (var generator in generators)
        {
            await using var uow = new NpgsqlUnitOfWork(pg.App, new Accessor(_orgA));
            await uow.BeginAsync(default);

            var table = await generator.GenerateAsync(uow.Transaction!, _orgA, new Dictionary<string, string>(), 10, default);

            Assert.True(table.Rows.Count == 1, $"{generator.Definition.Type}: {table.Rows.Count} rows");
            Assert.Equal(table.Columns.Count, table.Rows[0].Count);
            Assert.DoesNotContain(table.Columns, c => Forbidden.Any(f => c.Contains(f, StringComparison.OrdinalIgnoreCase)));
            Assert.DoesNotContain(table.Rows[0], v => v is not null && v.Contains("do-not-export", StringComparison.Ordinal));
            foreach (var (filter, values) in generator.Definition.Filters)
            {
                foreach (var value in values)
                {
                    await generator.GenerateAsync(uow.Transaction!, _orgA, new Dictionary<string, string> { [filter] = value }, 10, default);
                }
            }
        }
    }

    private static readonly string[] Forbidden = ["secret", "hash", "cipher", "vault", "wrapped", "jwk", "token"];

    private sealed record Accessor(Guid Organization) : IOrganizationContextAccessor
    {
        public IOrganizationContext? Current => new Ctx(new OrganizationId(Organization), "rep", new Uri("https://rep.auth.localhost/"));
    }

    private async Task SeedReportRowsAsync(Guid organization)
    {
        string[] statements =
        [
            "INSERT INTO users.users (id, organization_id, username, status) VALUES (gen_random_uuid(), @o, 'r-' || @o::text, 'Active')",
            "INSERT INTO apps.applications (id, organization_id, client_id, name, type, status, grant_types) VALUES (gen_random_uuid(), @o, @o::text, 'R', 'm2m', 'Active', '{client_credentials}')",
            "INSERT INTO sessions.sessions (id, organization_id, user_id, token_hash, created_at, auth_time, last_seen_at, absolute_expires_at, amr) VALUES (gen_random_uuid(), @o, gen_random_uuid(), sha256('do-not-export'), now(), now(), now(), now() + interval '1 hour', ARRAY['pwd', 'otp'])",
            "INSERT INTO mfa.totp_factors (id, organization_id, user_id, secret_cipher, status) VALUES (gen_random_uuid(), @o, gen_random_uuid(), convert_to('do-not-export', 'UTF8'), 'Active')",
            "INSERT INTO keys.key_versions (id, organization_id, kid, purpose, algorithm, state, public_jwk, vault_ref) VALUES (gen_random_uuid(), @o, 'kid-' || @o::text, 'signing', 'ES256', 'Active', '{}', 'do-not-export')",
            "INSERT INTO federation.identity_providers (id, organization_id, alias, display_name, type, issuer, config_jsonb, client_id, secret_ref, first_login_policy) VALUES (gen_random_uuid(), @o, 'corp', 'Corp', 'oidc', 'https://idp.example', '{}', 'c', 'do-not-export', 'deny')",
        ];
        await using var connection = await pg.Migrator.OpenConnectionAsync();
        foreach (var statement in statements)
        {
            await using var command = new NpgsqlCommand(statement, connection);
            command.Parameters.AddWithValue("o", organization);
            await command.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    [Trait("FR", "FR-RLM-004")]
    public async Task No_admin_or_account_route_serves_a_caller_without_a_token()
    {
        using var host = Host();

        var answers = await SweepAsync(host.Factory, _orgA);

        AssertNone(answers.Where(a => a.Status is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound)));
    }

    [Fact]
    [Trait("FR", "FR-API-002")]
    public async Task No_admin_route_serves_a_caller_that_holds_no_role()
    {
        using var host = Host(SteppedUpAlways);

        var answers = await SweepAsync(host.Factory, _orgA, await MachineTokenAsync(host.Factory, role: null));

        // A caller may always ask what it holds: here nothing.
        var own = Assert.Single(answers, a => a.Route.Pattern == "/admin/v1/me/capabilities");
        Assert.Equal(HttpStatusCode.OK, own.Status);
        Assert.Contains("\"roles\":[],\"permissions\":[]", own.Body, StringComparison.Ordinal);
        AssertNone(answers.Where(a => a != own && a.Status is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound)));
    }

    [Fact]
    [Trait("FR", "FR-RLM-004")]
    [Trait("AS", "AS-RLM-14")]
    public async Task An_organization_owner_reaches_neither_another_organization_nor_the_platform()
    {
        using var host = Host(SteppedUpAlways);

        var answers = await SweepAsync(host.Factory, _orgB, await MachineTokenAsync(host.Factory, "organization-owner"));

        var forbidden = answers.Where(a => a.Route.Pattern.Contains("{organizationId", StringComparison.Ordinal) || a.Route.Pattern.StartsWith("/admin/v1/platform/", StringComparison.Ordinal) || a.Route.Pattern.StartsWith("/admin/v1/reserved-slugs", StringComparison.Ordinal) || a.Route.Pattern is "/admin/v1/organizations" or "/admin/v1/organizations:import" or "/admin/v1/organizations:validate-hostname");
        AssertNone(forbidden.Where(a => a.Status is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound)));
    }
}
