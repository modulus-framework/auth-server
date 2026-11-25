using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Json;

namespace Synvro.BuildingBlocks.Infrastructure.Configuration;

/// <summary>
/// Layered configuration (FR-FND-005): defaults, then files, then environment variables, then OpenBao references.
/// Secrets must not sit in files; they come from the environment or an OpenBao reference.
/// </summary>
public static partial class ConfigurationLoader
{
    [GeneratedRegex(@"(?i)(password|secret|token|apikey|privatekey|pwd)$")]
    private static partial Regex SecretKeyName();

    [GeneratedRegex(@"(?i)(^|;)\s*(password|pwd)\s*=\s*[^;]+")]
    private static partial Regex InlinePassword();

    public static async Task<IConfigurationRoot> LoadAsync(
        IReadOnlyDictionary<string, string?> defaults,
        IReadOnlyList<string> files,
        string environmentPrefix,
        ISecretResolver? resolver,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(defaults);
        ArgumentNullException.ThrowIfNull(files);

        var builder = new ConfigurationBuilder().AddInMemoryCollection(defaults);
        foreach (var file in files)
        {
            builder.AddJsonFile(file, optional: false, reloadOnChange: false);
        }

        builder.AddEnvironmentVariables(environmentPrefix);
        var root = builder.Build();

        RejectPlaintextSecretsInFiles(root);
        await ResolveReferencesAsync(root, resolver, cancellationToken);
        return root;
    }

    private static void RejectPlaintextSecretsInFiles(IConfigurationRoot root)
    {
        foreach (var provider in root.Providers.OfType<JsonConfigurationProvider>())
        {
            var file = Path.GetFileName(provider.Source.Path);
            foreach (var key in LeafKeys(provider, null))
            {
                if (!provider.TryGet(key, out var value) || string.IsNullOrEmpty(value) || value.StartsWith(OpenBaoSecretResolver.Scheme, StringComparison.Ordinal))
                {
                    continue;
                }

                var last = key[(key.LastIndexOf(':') + 1)..];
                if (SecretKeyName().IsMatch(last) || InlinePassword().IsMatch(value))
                {
                    throw new ConfigurationException(
                        $"Setting '{key}' in {file} holds a plaintext secret. Use an environment variable or an OpenBao reference (bao://<mount>/<path>#<key>) instead.");
                }
            }
        }
    }

    private static IEnumerable<string> LeafKeys(IConfigurationProvider provider, string? parent)
    {
        foreach (var child in provider.GetChildKeys([], parent).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var full = parent is null ? child : $"{parent}:{child}";
            if (provider.TryGet(full, out _))
            {
                yield return full;
            }

            foreach (var nested in LeafKeys(provider, full))
            {
                yield return nested;
            }
        }
    }

    private static async Task ResolveReferencesAsync(IConfigurationRoot root, ISecretResolver? resolver, CancellationToken cancellationToken)
    {
        var references = root.AsEnumerable()
            .Where(p => p.Value is not null && p.Value.StartsWith(OpenBaoSecretResolver.Scheme, StringComparison.Ordinal))
            .ToList();
        if (references.Count == 0)
        {
            return;
        }

        if (resolver is null)
        {
            throw new ConfigurationException($"Setting '{references[0].Key}' is an OpenBao reference but no secret resolver is configured.");
        }

        foreach (var (key, reference) in references)
        {
            try
            {
                root[key] = await resolver.ResolveAsync(reference!, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new ConfigurationException($"The secret reference of setting '{key}' could not be resolved ({ex.GetType().Name}).", ex);
            }
        }
    }
}
