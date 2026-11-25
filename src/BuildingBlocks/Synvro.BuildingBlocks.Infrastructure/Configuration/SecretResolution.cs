using System.Net.Http.Json;
using System.Text.Json;

namespace Synvro.BuildingBlocks.Infrastructure.Configuration;

/// <summary>Resolves a secret reference such as <c>bao://secret/synvro#db_password</c> to its value.</summary>
public interface ISecretResolver
{
    Task<string> ResolveAsync(string reference, CancellationToken cancellationToken);
}

/// <summary>Reads KV v2 secrets from OpenBao: <c>bao://&lt;mount&gt;/&lt;path&gt;#&lt;key&gt;</c> becomes <c>GET /v1/&lt;mount&gt;/data/&lt;path&gt;</c>.</summary>
public sealed class OpenBaoSecretResolver(HttpClient client, Func<string> tokenProvider, Action<System.Net.HttpStatusCode, string>? refused = null) : ISecretResolver
{
    public const string Scheme = "bao://";

    public async Task<string> ResolveAsync(string reference, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reference);
        if (!reference.StartsWith(Scheme, StringComparison.Ordinal))
        {
            throw new ArgumentException("Not a bao:// reference.", nameof(reference));
        }

        var body = reference[Scheme.Length..];
        var hash = body.IndexOf('#', StringComparison.Ordinal);
        if (hash < 0)
        {
            throw new ArgumentException("A bao:// reference needs a '#key' part.", nameof(reference));
        }

        var location = body[..hash];
        var key = body[(hash + 1)..];
        var slash = location.IndexOf('/', StringComparison.Ordinal);
        if (slash <= 0)
        {
            throw new ArgumentException("A bao:// reference needs '<mount>/<path>'.", nameof(reference));
        }

        var uri = new Uri($"/v1/{location[..slash]}/data/{location[(slash + 1)..]}", UriKind.Relative);
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        var token = tokenProvider();
        request.Headers.Add("X-Vault-Token", token);
        using var response = await client.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            refused?.Invoke(response.StatusCode, token);
        }

        response.EnsureSuccessStatusCode();

        using var doc = await response.Content.ReadFromJsonAsync<JsonDocument>(cancellationToken)
            ?? throw new InvalidOperationException("Empty response.");
        return doc.RootElement.GetProperty("data").GetProperty("data").GetProperty(key).GetString()
            ?? throw new InvalidOperationException("Secret value is null.");
    }
}
