using Synvro.BuildingBlocks.Application.Commands;

namespace Synvro.Host.Web.Tests;

/// <summary>FR-AUD-006: a create that answers with a secret says what to keep for replay, so that the secret is not stored.</summary>
public class IdempotentSecretTests
{
    [Fact]
    [Trait("FR", "FR-AUD-006")]
    [Trait("AS", "AS-AUD-08")]
    public void No_idempotent_command_keeps_a_response_that_carries_a_secret()
    {
        var commands = System.Reflection.Assembly.Load("Synvro.Host.Web").GetReferencedAssemblies()
            .Where(a => a.Name!.StartsWith("Synvro.Modules.", StringComparison.Ordinal) && a.Name.EndsWith(".Infrastructure", StringComparison.Ordinal))
            .SelectMany(a => System.Reflection.Assembly.Load(a).GetReferencedAssemblies())
            .Where(a => a.Name!.StartsWith("Synvro.Modules.", StringComparison.Ordinal) && a.Name.EndsWith(".Application", StringComparison.Ordinal))
            .DistinctBy(a => a.Name)
            .SelectMany(a => System.Reflection.Assembly.Load(a).GetTypes())
            .Where(t => !t.IsAbstract && typeof(IIdempotentCommand).IsAssignableFrom(t))
            .ToList();

        var keeping = commands.Where(command =>
        {
            var response = command.GetInterfaces().Single(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(ICommand<>)).GetGenericArguments()[0];
            // A name ending in "Ref" points at a secret kept elsewhere.
            var secret = response.GetProperties().Any(p => p.PropertyType == typeof(string) && !p.Name.EndsWith("Ref", StringComparison.Ordinal)
                && (p.Name.Contains("Secret", StringComparison.Ordinal) || p.Name.Contains("Token", StringComparison.Ordinal) || p.Name.Contains("Password", StringComparison.Ordinal)));
            return secret && !typeof(IReplaysWithoutSecrets<>).MakeGenericType(response).IsAssignableFrom(command);
        });

        Assert.True(commands.Count >= 5, $"only {commands.Count} idempotent commands were found");
        Assert.Empty(keeping.Select(c => c.Name));
    }
}
