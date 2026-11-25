using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.Modules.Notifications.Api;
using Synvro.Modules.Notifications.Application;

namespace Synvro.Isolation.Tests;

/// <summary>Contract test (T014): the operations in <c>specs/003-notifications/contracts/openapi.yaml</c> and the routes the host maps are the same set, so neither can drift alone.</summary>
public sealed partial class NotificationsContractTests
{
    [GeneratedRegex(@"^  (/\S+):\s*$")]
    private static partial Regex PathLine();

    [GeneratedRegex(@"^    (get|put|post|delete|patch):\s*$")]
    private static partial Regex MethodLine();

    [GeneratedRegex(@"\{(\w+)(:[^}]*)?\}")]
    private static partial Regex Parameter();

    internal static string RepositoryRoot() => Root();

    private static string Root()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "Synvro.slnx")))
        {
            dir = Path.GetDirectoryName(dir);
        }

        return dir ?? throw new InvalidOperationException("repository root not found");
    }

    private static HashSet<string> Documented()
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        string? path = null;
        foreach (var line in File.ReadLines(Path.Combine(Root(), "specs", "003-notifications", "contracts", "openapi.yaml")))
        {
            if (PathLine().Match(line) is { Success: true } p)
            {
                path = p.Groups[1].Value;
            }
            else if (path is not null && MethodLine().Match(line) is { Success: true } m)
            {
                set.Add($"{m.Groups[1].Value.ToUpperInvariant()} {path}");
            }
        }

        return set;
    }

    private static async Task<HashSet<string>> MappedAsync()
    {
        using var host = await new HostBuilder().ConfigureWebHost(web => web.UseTestServer()
            .ConfigureServices(s =>
            {
                s.AddRouting();
                // Only the routes are read here and no handler runs: the parameter types just have to be known services so they are not taken for request bodies.
                s.AddSingleton(_ => (ICommandBus)null!);
                s.AddSingleton(_ => (IOrganizationContextAccessor)null!);
                s.AddSingleton(_ => (NotificationAdminQueries)null!);
            })
            .Configure(app =>
            {
                app.UseRouting();
                app.UseEndpoints(e => e.MapNotificationsApi());
            })).StartAsync();
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var endpoint in host.Services.GetServices<EndpointDataSource>().SelectMany(d => d.Endpoints).OfType<RouteEndpoint>())
        {
            var pattern = Parameter().Replace(endpoint.RoutePattern.RawText ?? string.Empty, "{$1}");
            foreach (var method in endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? [])
            {
                set.Add($"{method} {pattern}");
            }
        }

        return set;
    }

    [Fact]
    [Trait("FR", "FR-NTF-003")]
    [Trait("FR", "FR-NTF-004")]
    public async Task The_openapi_document_and_the_mapped_routes_describe_the_same_operations()
    {
        var documented = Documented();
        var mapped = await MappedAsync();
        Assert.NotEmpty(documented);
        Assert.Empty(documented.Except(mapped));
        Assert.Empty(mapped.Except(documented));
    }
}
