using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Infrastructure.Http;
using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.Modules.PlatformBootstrap.Api;
using Synvro.Modules.PlatformBootstrap.Application;
using Synvro.Modules.PlatformBootstrap.Application.Admins;
using Synvro.Modules.PlatformBootstrap.Application.FeatureFlags;
using Synvro.Modules.PlatformBootstrap.Application.Setup;
using Synvro.Modules.PlatformBootstrap.Contracts;

namespace Synvro.Modules.PlatformBootstrap.Tests;

public class ApiTests
{
    private static async Task<(IHost Host, HttpClient Client, InMemoryPlatformRepository Repo)> StartAsync(bool allowed)
    {
        var repo = new InMemoryPlatformRepository();
        var host = await new HostBuilder().ConfigureWebHost(web => web
            .UseTestServer()
            .ConfigureServices(s =>
            {
                s.AddRouting();
                s.AddSynvroHttp();
                s.AddSynvroCommands();
                s.AddSingleton<IPermissionAuthorizer>(new Permissions(allowed ? ["platform.admin.manage", "platform.admin.read"] : []));
                s.AddSingleton<IStepUpVerifier>(new StepUp(allowed));
                s.AddSingleton<IPlatformRepository>(repo);
                var signIn = new FakeSignIn();
                s.AddSingleton<IOwnershipLock>(signIn);
                s.AddSingleton<Synvro.Modules.UsersCredentials.Contracts.IActiveUserDirectory>(signIn);
                s.AddSingleton<IOrganizationCreator>(new FakeOrganizationCreator());
                s.AddSingleton<IEventOutbox>(new RecordingOutbox());
                s.AddScoped<IUnitOfWork, NoopUow>();
                s.AddScoped<IAuditWriter, RecordingAudit>();
                s.AddSingleton<ICurrentActor>(new TestActor("platform_admin"));
                s.AddSingleton<IClock, TestClock>();
                s.AddSingleton<IIdempotencyStore, InMemoryIdempotencyStore>();
                s.AddSingleton(new PlatformOptions(AdminSignInRedirectUris: ["https://console.example.test/callback"]));
                s.AddSingleton<Synvro.Modules.Applications.Contracts.IAdminSignInClientPort>(new FakeSignInClients());
                s.AddScoped<ICommandHandler<CompleteSetupCommand, SetupResult>, CompleteSetupHandler>();
                s.AddScoped<ICommandHandler<InvitePlatformAdminCommand, PlatformAdminDto>, InvitePlatformAdminHandler>();
                s.AddScoped<ICommandHandler<ResendPlatformAdminInvitationCommand, PlatformAdminDto>, ResendPlatformAdminInvitationHandler>();
                s.AddScoped<ICommandHandler<UpdatePlatformAdminCommand, PlatformAdminDto>, UpdatePlatformAdminHandler>();
                s.AddScoped<PlatformAdminQueries>();
                s.AddSingleton<IFeatureFlagStore>(new FeatureFlagTests.InMemoryFlags());
                s.AddScoped<FeatureFlagQueries>();
            })
            .Configure(app =>
            {
                app.UseSynvroHttp();
                app.UseRouting();
                app.UseEndpoints(e => e.MapPlatformBootstrapApi());
            })).StartAsync();
        return (host, host.GetTestClient(), repo);
    }

    [Fact]
    [Trait("FR", "FR-PLT-001")]
    public async Task Setup_is_reachable_without_authentication_and_a_wrong_token_is_401()
    {
        var (host, client, _) = await StartAsync(allowed: false);
        using var _h = host;

        var response = await client.PostAsJsonAsync("/setup/owner", new SetupOwnerRequest("wrong", "owner@example.com", "Owner", "correct-horse-battery"));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("setup.token_invalid", JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("code").GetString());
    }

    [Fact]
    [Trait("FR", "FR-PLT-003")]
    [Trait("AS", "AS-PLT-07")]
    public async Task Admin_endpoints_are_refused_without_the_platform_permissions()
    {
        var (host, client, _) = await StartAsync(allowed: false);
        using var _h = host;

        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/admin/v1/platform/admins")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync("/admin/v1/platform/admins", new PlatformAdminCreate("a@example.com", "platform-admin"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PatchAsJsonAsync($"/admin/v1/platform/admins/{Guid.NewGuid()}", new PlatformAdminPatch("platform-admin", null))).StatusCode);
    }

    [Fact]
    [Trait("FR", "FR-PLT-003")]
    [Trait("AS", "AS-PLT-05")]
    public async Task The_last_owner_conflict_is_a_409_problem_over_http()
    {
        var (host, client, repo) = await StartAsync(allowed: true);
        using var _h = host;
        var owner = Synvro.Modules.PlatformBootstrap.Domain.PlatformAdmin.FirstOwner(Guid.NewGuid());
        await repo.AddAdminAsync(owner, default);
        await repo.SaveSetupStateAsync(repo.State, Guid.NewGuid(), default);
        var request = new HttpRequestMessage(HttpMethod.Patch, $"/admin/v1/platform/admins/{owner.Id}") { Content = JsonContent.Create(new PlatformAdminPatch(null, "Disabled")) };
        request.Headers.TryAddWithoutValidation("If-Match", "\"1\"");

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("owner.last_owner", JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("code").GetString());
    }

    // The implemented operations are a subset of the module's OpenAPI contract; the rest arrives with FR-PLT-004..007.
    [Fact]
    [Trait("FR", "FR-PLT-001")]
    public async Task Every_implemented_route_is_in_the_openapi_contract()
    {
        var (host, _, _) = await StartAsync(allowed: true);
        using var _h = host;
        var implemented = host.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .SelectMany(e => (e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? []).Select(m => $"{m} {System.Text.RegularExpressions.Regex.Replace(e.RoutePattern.RawText!, @"\{(\w+):guid\}", "{$1}")}"))
            .ToList();

        var contract = new List<string>();
        string? path = null;
        foreach (var line in await File.ReadAllLinesAsync(ContractPath()))
        {
            if (line.StartsWith("components:", StringComparison.Ordinal))
            {
                break;
            }

            if (line.StartsWith("  /", StringComparison.Ordinal) && line.TrimEnd().EndsWith(':'))
            {
                path = line.Trim().TrimEnd(':');
            }
            else if (path is not null && line.StartsWith("    ", StringComparison.Ordinal) && line.Length > 4 && line[4] != ' ' && line.Trim()[..^1] is "get" or "post" or "put" or "patch" or "delete")
            {
                contract.Add($"{line.Trim()[..^1].ToUpperInvariant()} {path}");
            }
        }

        Assert.Equal(7, implemented.Count); // setup + list, invite, send again, update + feature flags read and replace
        Assert.All(implemented, r => Assert.Contains(r, contract));
    }

    private static string ContractPath()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Synvro.slnx")))
        {
            dir = dir.Parent;
        }

        return Path.Combine(dir!.FullName, "specs", "002-platform-bootstrap", "contracts", "openapi.yaml");
    }
}
