using System.Reflection;
using OpenIddict.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using OpenIddict.Server;

namespace Synvro.Spikes.S1;

[Trait("Spike", "S1")]
public class E6Matrix
{
    // E6 desk research helper: prints the API surface of the exact release so the feature matrix is derived from the binaries, not from memory.
    [Fact]
    public void Print_api_surface()
    {
        var methods = typeof(OpenIddictServerBuilder).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly).Select(m => m.Name).Distinct().Order();
        Console.WriteLine("S1-E6 BUILDER " + string.Join(", ", methods));
        var options = typeof(OpenIddictServerOptions).GetProperties().Select(p => p.Name).Order();
        Console.WriteLine("S1-E6 OPTIONS " + string.Join(", ", options));
        string Consts(Type t) => string.Join(", ", t.GetFields(BindingFlags.Public | BindingFlags.Static).Select(f => f.Name).Order());
        Console.WriteLine("S1-E6 GRANTTYPES " + Consts(typeof(OpenIddictConstants.GrantTypes)));
        Console.WriteLine("S1-E6 PARAMETERS " + Consts(typeof(OpenIddictConstants.Parameters)));
        Console.WriteLine("S1-E6 CLIENTAUTH " + Consts(typeof(OpenIddictConstants.ClientAuthenticationMethods)));
        Console.WriteLine("S1-E6 PERMISSIONS " + Consts(typeof(OpenIddictConstants.Permissions.Endpoints)) + " | " + Consts(typeof(OpenIddictConstants.Permissions.GrantTypes)));
        var handlers = typeof(OpenIddictServerHandlers).GetNestedTypes().Select(t => t.Name).Order();
        Console.WriteLine("S1-E6 HANDLERGROUPS " + string.Join(", ", handlers));
        var ext = typeof(OpenIddictServerEvents).GetNestedTypes().Select(t => t.Name).Where(n => n.EndsWith("Context", StringComparison.Ordinal)).Order();
        Console.WriteLine("S1-E6 EVENTS " + string.Join(", ", ext));
    }
}
