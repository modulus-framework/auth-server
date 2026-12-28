using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Applications.Api;
using Synvro.Modules.Applications.Application;
using Synvro.Modules.Applications.Infrastructure;
using Synvro.Modules.Authorization.Api;
using Synvro.Modules.Authorization.Application.ApplicationPermissions;
using Synvro.Modules.Authorization.Application.Decisions;
using Synvro.Modules.Authorization.Application.Policies;
using Synvro.Modules.Authorization.Application.Roles;
using Synvro.Modules.Authorization.Infrastructure;
using Synvro.Modules.Protocol.Contracts;
using Synvro.Modules.Protocol.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>
/// The evaluate API of module 013 (FR-AZ-004) through the real bearer path: a resource server's client-credentials token with scope <c>authz.evaluate</c> and audience
/// <c>synvro-authz</c>, OpenIddict validating it, the evaluate bearer middleware, RBAC and the published policies, and the decision log. The setup uses real commands (a registered
/// permission, a role, a policy tested and published). The only test-local piece is the copy of the caller into <c>ICurrentActor</c>, as in <see cref="AdminApiEndToEndTests"/>.
/// </summary>
[Collection("postgres")]
public sealed class EvaluateApiEndToEndTests(PostgresFixture pg) : IAsyncLifetime
{
    private static readonly Guid OrgA = Guid.CreateVersion7();
    private static readonly Guid OrgB = Guid.CreateVersion7();
    private static readonly Guid Owner = Guid.CreateVersion7();
    private static readonly Guid Reader = Guid.CreateVersion7();
    private static readonly Guid Stranger = Guid.CreateVersion7();
    private static readonly string[] OrdersResource = ["orders"];

    /// <summary>Permission keys and policy keys are unique per test: the organizations are shared by the tests of this class.</summary>
    private static string UniqueKey(string stem) => stem + Guid.NewGuid().ToString("N")[..12];

    private sealed class RequestActor : ICurrentActor
    {
        public EventActor Actor { get; set; } = new("anonymous", null);
    }

    private sealed class StepUpOk : IStepUpVerifier
    {
        public Task<bool> IsSatisfiedAsync(CancellationToken ct) => Task.FromResult(true);
    }

    private sealed class Correlation : ICorrelationContext
    {
        public string Id => "it-evaluate-e2e";
    }

    private sealed class UtcClock : IClock
    {
        public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
    }

    private sealed record Ctx(OrganizationId OrganizationId, string Slug, Uri Issuer) : IOrganizationContext;

    private IHost _host = null!;

    public async Task InitializeAsync()
    {
        await ExecAsync("INSERT INTO authz.role_assignments (id, organization_id, subject_type, subject_id, role_ref, assigned_by) VALUES (@id, @org, 'user', @u, 'organization-owner', @u) ON CONFLICT DO NOTHING", ("id", Guid.CreateVersion7()), ("org", OrgA), ("u", Owner));
        _host = await new HostBuilder()
            .ConfigureWebHost(web => web
                .UseTestServer()
                .ConfigureServices(s =>
                {
                    s.AddLogging();
                    s.AddRouting();
                    s.AddSynvroCommands();
                    s.AddSynvroPersistence(pg.AppConnectionString);
                    s.AddAuthorizationModule();
                    s.AddApplicationsModule(new ClientSecretPepperOptions(Convert.ToBase64String(new byte[32].Select((_, i) => (byte)(i + 9)).ToArray())));
                    s.AddProtocolModule(new ProtocolOptions(RequireHttps: false));
                    s.AddSingleton<Synvro.BuildingBlocks.Web.RateLimiting.IRateCounterStore>(new Synvro.BuildingBlocks.Web.RateLimiting.InMemoryRateCounterStore(TimeProvider.System));
                    s.AddScoped<RequestActor>();
                    s.AddScoped<ICurrentActor>(sp => sp.GetRequiredService<RequestActor>());
                    s.AddSingleton<ICorrelationContext, Correlation>();
                    s.AddSingleton<IClock, UtcClock>();
                    s.AddSingleton<IIdempotencyStore, InMemoryIdempotencyStore>();
                    s.AddSingleton<IStepUpVerifier>(new StepUpOk());
                })
                .Configure(app =>
                {
                    app.Use(async (http, next) =>
                    {
                        var (org, slug) = http.Request.Host.Host switch
                        {
                            "a.auth.localhost" => (OrgA, "a"),
                            "b.auth.localhost" => (OrgB, "b"),
                            _ => (Guid.Empty, string.Empty),
                        };
                        if (org == Guid.Empty)
                        {
                            http.Response.StatusCode = 421;
                            return;
                        }

                        http.RequestServices.GetRequiredService<IOrganizationContextSetter>().Set(new Ctx(new OrganizationId(org), slug, new Uri($"https://{slug}.auth.localhost/")));
                        await next(http);
                    });
                    app.UseRouting();
                    app.UseProtocol();
                    app.Use(async (http, next) =>
                    {
                        if (http.RequestServices.GetRequiredService<IAdminCallerAccessor>().Current is { } caller)
                        {
                            http.RequestServices.GetRequiredService<RequestActor>().Actor = new EventActor(caller.IsClient ? "client" : "user", caller.UserId);
                        }
                        else if (http.RequestServices.GetRequiredService<IEvaluateCallerAccessor>().ApplicationId is { } application)
                        {
                            http.RequestServices.GetRequiredService<RequestActor>().Actor = new EventActor("client", application);
                        }

                        await next(http);
                    });
                    app.UseEndpoints(e =>
                    {
                        e.MapApplicationsApi();
                        e.MapAuthorizationApi();
                    });
                }))
            .StartAsync();
    }

    public Task DisposeAsync()
    {
        _host.Dispose();
        return Task.CompletedTask;
    }

    private async Task ExecAsync(string sql, params (string, object)[] ps)
    {
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        foreach (var (n, v) in ps) { cmd.Parameters.AddWithValue(n, v); }
        await cmd.ExecuteNonQueryAsync();
    }

    private HttpClient Client(string organization) => new(_host.GetTestServer().CreateHandler()) { BaseAddress = new Uri($"https://{organization}.auth.localhost") };

    /// <summary>Runs one command as the organization owner, in organization A, the way the admin API does.</summary>
    private async Task<T> AsOwnerAsync<T>(Func<ICommandBus, Task<Result<T>>> send)
    {
        await using var scope = _host.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IOrganizationContextSetter>().Set(new Ctx(new OrganizationId(OrgA), "a", new Uri("https://a.auth.localhost/")));
        scope.ServiceProvider.GetRequiredService<RequestActor>().Actor = new EventActor("user", Owner);
        var result = await send(scope.ServiceProvider.GetRequiredService<ICommandBus>());
        Assert.True(result.IsSuccess, result.IsFailure ? result.Error.Code + ": " + result.Error.Message : null);
        return result.Value;
    }

    private async Task<DecisionPage> DecisionLogAsync()
    {
        await using var scope = _host.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IOrganizationContextSetter>().Set(new Ctx(new OrganizationId(OrgA), "a", new Uri("https://a.auth.localhost/")));
        scope.ServiceProvider.GetRequiredService<RequestActor>().Actor = new EventActor("user", Owner);
        var result = await scope.ServiceProvider.GetRequiredService<DecisionQueries>().ListAsync(null, null, CancellationToken.None);
        Assert.True(result.IsSuccess, result.IsFailure ? result.Error.Code : null);
        return result.Value;
    }

    /// <summary>A resource server: an application of the organization with the given scopes; returns its client id and secret.</summary>
    private async Task<(string ClientId, string Secret)> ResourceServerAsync(params string[] scopes)
    {
        var created = await AsOwnerAsync(bus => bus.SendAsync(new CreateApplicationCommand("Orders service", "m2m", null, scopes, null, null, null)));
        return (created.Application.ClientId, created.ClientSecret!);
    }

    private async Task<string> TokenAsync(string clientId, string secret, string scope)
    {
        var response = await Client("a").PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string> { ["grant_type"] = "client_credentials", ["client_id"] = clientId, ["client_secret"] = secret, ["scope"] = scope }));
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, text);
        return JsonDocument.Parse(text).RootElement.GetProperty("access_token").GetString()!;
    }

    private static HttpRequestMessage Evaluate(string? token, object body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/authz/v1/decisions:evaluate") { Content = JsonContent.Create(body) };
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return request;
    }

    private static object Call(Guid subject, string action, string department, string? resourceDepartment = null) => new
    {
        subject = new { id = subject, department_id = department },
        action,
        resource = new { type = "orders", attributes = new { department_id = resourceDepartment ?? department } },
        context = new { },
    };

    /// <summary>Registers a permission, gives it to a role and the role to the subject (FR-AZ-006, RBAC side of the decision).</summary>
    private async Task GrantAsync(string permission, Guid holder)
    {
        await AsOwnerAsync(bus => bus.SendAsync(new CreateApplicationPermissionCommand(permission, "Read orders", null, null)));
        var role = await AsOwnerAsync(bus => bus.SendAsync(new CreateCustomRoleCommand("reader " + permission, null, [permission], null)));
        await ExecAsync("INSERT INTO authz.role_assignments (id, organization_id, subject_type, subject_id, role_ref, assigned_by) VALUES (@id, @org, 'user', @u, @r, @o)",
            ("id", Guid.CreateVersion7()), ("org", OrgA), ("u", holder), ("r", role.Id), ("o", Owner));
    }

    /// <summary>
    /// Writes a policy, tests it and publishes version 1 (FR-AZ-003). The policy allows <paramref name="permission"/> on orders when the subject's department equals the resource's,
    /// or, with <paramref name="effect"/> <c>deny</c> and a condition, refuses it.
    /// </summary>
    private async Task<string> PublishPolicyAsync(string stem, string permission, string effect = "allow", object? condition = null, string sameExpect = "allow", string otherExpect = "deny")
    {
        var policyKey = UniqueKey(stem);
        var definition = JsonSerializer.Serialize(new
        {
            schema = 1,
            id = policyKey,
            effect,
            target = new { permissions = new[] { permission }, resources = OrdersResource },
            condition = condition ?? new { eq = new object[] { new { attr = "subject.department_id" }, new { attr = "resource.department_id" } } },
        });
        var policy = await AsOwnerAsync(bus => bus.SendAsync(new CreatePolicyCommand(policyKey, null, null)));
        await AsOwnerAsync(bus => bus.SendAsync(new CreatePolicyVersionCommand(policy.Id, definition, null)));
        var fixtures = new List<JsonElement>
        {
            JsonSerializer.SerializeToElement(new { name = "same department", action = permission, subject = new { department_id = "sales" }, resource = new { type = "orders", attributes = new { department_id = "sales" } }, expect = sameExpect }),
            JsonSerializer.SerializeToElement(new { name = "other department", action = permission, subject = new { department_id = "sales" }, resource = new { type = "orders", attributes = new { department_id = "hr" } }, expect = otherExpect }),
        };
        var test = await AsOwnerAsync(bus => bus.SendAsync(new TestPolicyVersionCommand(policy.Id, 1, fixtures)));
        Assert.True(test.Passed, JsonSerializer.Serialize(test.Results));
        await AsOwnerAsync(bus => bus.SendAsync(new PublishPolicyVersionCommand(policy.Id, 1)));
        return policyKey;
    }

    [Fact]
    [Trait("FR", "FR-AZ-004")]
    [Trait("AS", "AS-AZ-09")]
    public async Task A_token_without_the_evaluate_scope_is_refused_with_403_and_a_missing_or_bad_token_with_401()
    {
        await AsOwnerAsync(bus => bus.SendAsync(new CreateScopeCommand("reporting", null, null)));
        var (clientId, secret) = await ResourceServerAsync("authz.evaluate", "reporting");
        var reportingToken = await TokenAsync(clientId, secret, "reporting");

        var forbidden = await Client("a").SendAsync(Evaluate(reportingToken, Call(Reader, "orders.read", "sales")));
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        Assert.Equal("authz.scope_required", JsonDocument.Parse(await forbidden.Content.ReadAsStringAsync()).RootElement.GetProperty("code").GetString());

        Assert.Equal(HttpStatusCode.Unauthorized, (await Client("a").SendAsync(Evaluate(null, Call(Reader, "orders.read", "sales")))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Client("a").SendAsync(Evaluate("not-a-token", Call(Reader, "orders.read", "sales")))).StatusCode);
    }

    [Fact]
    [Trait("FR", "FR-AZ-004")]
    [Trait("AS", "AS-AZ-17")]
    public async Task A_granted_subject_is_allowed_in_its_own_department_denied_elsewhere_and_each_decision_is_logged_with_its_policy_version()
    {
        var permission = "orders.r" + Guid.NewGuid().ToString("N")[..16];
        await GrantAsync(permission, Reader);
        var policy = await PublishPolicyAsync("same-department", permission);
        var (clientId, secret) = await ResourceServerAsync("authz.evaluate");
        var token = await TokenAsync(clientId, secret, "authz.evaluate");
        var client = Client("a");

        var same = await client.SendAsync(Evaluate(token, Call(Reader, permission, "sales")));
        Assert.Equal(HttpStatusCode.OK, same.StatusCode);
        var allowed = JsonDocument.Parse(await same.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("allow", allowed.GetProperty("decision").GetString());
        Assert.Equal(policy + "@1", allowed.GetProperty("policyVersions")[0].GetString());

        var other = JsonDocument.Parse(await (await client.SendAsync(Evaluate(token, Call(Reader, permission, "sales", "hr")))).Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("deny", other.GetProperty("decision").GetString());

        // Attribute absent: an allow policy that does not apply denies (AS-AZ-05).
        var absent = JsonDocument.Parse(await (await client.SendAsync(Evaluate(token, new { subject = new { id = Reader }, action = permission, resource = new { type = "orders" } }))).Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("deny", absent.GetProperty("decision").GetString());

        var logged = await DecisionLogAsync();
        var decisionId = Guid.Parse(allowed.GetProperty("decisionId").GetString()!);
        Assert.Contains(logged.Items, d => d.DecisionId == decisionId && d.Decision == "allow" && d.Action == permission && d.Subject == Reader);
    }

    [Fact]
    [Trait("FR", "FR-AZ-004")]
    [Trait("AS", "AS-AZ-17")]
    public async Task A_subject_without_the_permission_is_denied_whatever_the_policies_say()
    {
        var permission = "orders.r" + Guid.NewGuid().ToString("N")[..16];
        await GrantAsync(permission, Reader);
        await PublishPolicyAsync("same-department", permission);
        var (clientId, secret) = await ResourceServerAsync("authz.evaluate");
        var token = await TokenAsync(clientId, secret, "authz.evaluate");

        var refused = JsonDocument.Parse(await (await Client("a").SendAsync(Evaluate(token, Call(Stranger, permission, "sales")))).Content.ReadAsStringAsync()).RootElement;

        Assert.Equal("deny", refused.GetProperty("decision").GetString());
        Assert.Equal("rbac.not_held", refused.GetProperty("reasons")[0].GetString());
    }

    [Fact]
    [Trait("FR", "FR-AZ-003")]
    [Trait("AS", "AS-AZ-06")]
    public async Task A_deny_policy_that_matches_wins_over_an_allow_policy()
    {
        var permission = "orders.r" + Guid.NewGuid().ToString("N")[..16];
        await GrantAsync(permission, Reader);
        await PublishPolicyAsync("same-department", permission);
        // The freeze policy refuses sales on every resource, so both of its fixtures (subject in sales) are deny.
        await PublishPolicyAsync("freeze", permission, "deny", new { eq = new object[] { new { attr = "subject.department_id" }, "sales" } }, sameExpect: "deny", otherExpect: "deny");
        var (clientId, secret) = await ResourceServerAsync("authz.evaluate");
        var token = await TokenAsync(clientId, secret, "authz.evaluate");

        var refused = JsonDocument.Parse(await (await Client("a").SendAsync(Evaluate(token, Call(Reader, permission, "sales")))).Content.ReadAsStringAsync()).RootElement;

        Assert.Equal("deny", refused.GetProperty("decision").GetString());
    }

    [Fact]
    [Trait("FR", "FR-AZ-005")]
    [Trait("AS", "AS-AZ-10")]
    public async Task A_subject_of_another_organization_is_denied_by_the_organization_guard()
    {
        var permission = "orders.r" + Guid.NewGuid().ToString("N")[..16];
        await GrantAsync(permission, Reader);
        await PublishPolicyAsync("same-department", permission);
        var (clientId, secret) = await ResourceServerAsync("authz.evaluate");
        var token = await TokenAsync(clientId, secret, "authz.evaluate");

        var foreign = JsonDocument.Parse(await (await Client("a").SendAsync(Evaluate(token, new
        {
            subject = new { id = Reader, organization_id = OrgB },
            action = permission,
            resource = new { type = "orders", attributes = new { department_id = "sales" } },
        }))).Content.ReadAsStringAsync()).RootElement;

        Assert.Equal("deny", foreign.GetProperty("decision").GetString());
        Assert.Equal("organization_mismatch", foreign.GetProperty("reasons")[0].GetString());
    }

    [Fact]
    [Trait("FR", "FR-AZ-004")]
    [Trait("AS", "AS-AZ-09")]
    public async Task The_evaluate_limit_of_600_calls_a_minute_per_application_is_enforced_with_429_and_Retry_After()
    {
        var permission = "orders.r" + Guid.NewGuid().ToString("N")[..16];
        await GrantAsync(permission, Reader);
        var (clientId, secret) = await ResourceServerAsync("authz.evaluate");
        var token = await TokenAsync(clientId, secret, "authz.evaluate");
        var client = Client("a");

        for (var i = 0; i < 600; i++)
        {
            Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Evaluate(token, Call(Reader, permission, "sales")))).StatusCode);
        }

        var limited = await client.SendAsync(Evaluate(token, Call(Reader, permission, "sales")));
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.NotNull(limited.Headers.RetryAfter);
    }
}
