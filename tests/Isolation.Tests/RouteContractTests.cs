using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Synvro.Isolation.Tests;

public partial class RouteAuthorizationSweepTests
{
    // What the web host serves under /admin and /account is written down in a module's contract (FR-API-001). The other way is not checked: a contract may declare what is not built yet.
    [Fact]
    [Trait("FR", "FR-API-001")]
    public void Every_admin_and_account_route_is_in_a_contract()
    {
        using var host = Host();
        var declared = DeclaredOperations();

        var routes = Routes(host.Factory);

        Assert.True(declared.Count > 200, $"only {declared.Count} operations read from the contracts");
        Assert.Equal([], routes.Select(r => Operation(r.Method, r.Pattern)).Where(o => !declared.Contains(o)).Order(StringComparer.Ordinal));
    }

    // What a document generated from the code can say about a route is what the route declares (FR-API-001): its success status and, unless there is no body, the type of that body.
    [Fact]
    [Trait("FR", "FR-API-001")]
    [Trait("AS", "AS-API-01")]
    public void Every_admin_and_account_route_declares_what_it_answers_on_success()
    {
        using var host = Host();

        var undeclared = host.Factory.Services.GetServices<EndpointDataSource>().SelectMany(d => d.Endpoints).OfType<RouteEndpoint>()
            .Where(e => e.RoutePattern.RawText!.TrimStart('/') is var path && (path.StartsWith("admin/", StringComparison.Ordinal) || path.StartsWith("account/", StringComparison.Ordinal)))
            .Where(e => !e.Metadata.GetOrderedMetadata<IProducesResponseTypeMetadata>().Any(Declares))
            .SelectMany(e => e.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods.Select(m => Operation(m, "/" + e.RoutePattern.RawText!.Trim('/'))))
            .Order(StringComparer.Ordinal).ToList();

        Assert.Equal([], undeclared);

        var hidden = host.Factory.Services.GetServices<EndpointDataSource>().SelectMany(d => d.Endpoints).OfType<RouteEndpoint>()
            .Where(e => e.RoutePattern.RawText!.TrimStart('/') is var path && (path.StartsWith("admin/", StringComparison.Ordinal) || path.StartsWith("account/", StringComparison.Ordinal)))
            .Where(e => e.Metadata.GetMetadata<IExcludeFromDescriptionMetadata>() is { ExcludeFromDescription: true })
            .Select(e => e.RoutePattern.RawText).Order(StringComparer.Ordinal).ToList();
        Assert.Equal([], hidden);

        static bool Declares(IProducesResponseTypeMetadata response) =>
            response.StatusCode is 204 or 302 or 303 || (response.StatusCode is >= 200 and < 300 && response.Type is { } type && type != typeof(void));
    }

    /// <summary>Method and path with every parameter written the same way, so that a route and a contract path compare.</summary>
    private static string Operation(string method, string path) => $"{method.ToUpperInvariant()} {AnyParameter().Replace(path.Length > 1 ? path.TrimEnd('/') : path, "{}")}";

    private static HashSet<string> DeclaredOperations()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Synvro.slnx")))
        {
            root = root.Parent;
        }

        var operations = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in Directory.GetDirectories(Path.Combine(root!.FullName, "specs")).Select(d => Path.Combine(d, "contracts", "openapi.yaml")).Where(File.Exists))
        {
            string? path = null;
            foreach (var line in File.ReadLines(file))
            {
                if (line.StartsWith("components:", StringComparison.Ordinal))
                {
                    break;
                }

                if (line.StartsWith("  /", StringComparison.Ordinal) && line.TrimEnd().EndsWith(':'))
                {
                    path = line.Trim().TrimEnd(':').Trim('\'', '"');
                }
                else if (path is not null && line.Length > 4 && line.StartsWith("    ", StringComparison.Ordinal) && line[4] != ' ' && line.Trim().TrimEnd(':') is "get" or "post" or "put" or "patch" or "delete")
                {
                    operations.Add(Operation(line.Trim().TrimEnd(':'), path));
                }
            }
        }

        return operations;
    }

    [GeneratedRegex(@"\{[^}]*\}")]
    private static partial Regex AnyParameter();
}
