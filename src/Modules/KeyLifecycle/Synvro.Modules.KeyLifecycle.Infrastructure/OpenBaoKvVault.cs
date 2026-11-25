using System.Text;
using System.Text.Json.Nodes;
using Synvro.BuildingBlocks.Application.Secrets;

namespace Synvro.Modules.KeyLifecycle.Infrastructure;

/// <summary>
/// <see cref="ISecretVault"/> on OpenBao KV version 2 over plain HTTP: <c>PUT {mount}/data/{path}</c> with <c>{"data": {...}}</c>. A failure throws, so a caller that writes before it commits
/// rolls back and nothing is left half done. The response body is never read into a log or message: it can echo nothing of the secret, and the exception carries the status code only.
/// </summary>
public sealed class OpenBaoKvVault(HttpClient http, OpenBaoOptions options) : ISecretVault
{
    public async Task PutAsync(string path, IReadOnlyDictionary<string, string> values, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(values);
        var data = new JsonObject();
        foreach (var (key, value) in values)
        {
            data[key] = value;
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, $"v1/{options.KvMount}/data/{path.Trim('/')}")
        {
            Content = new StringContent(new JsonObject { ["data"] = data }.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("X-Vault-Token", options.Token);
        try
        {
            using var response = await http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw new InvalidOperationException($"OpenBao refused the secret write ({(int)response.StatusCode}).");
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            throw new InvalidOperationException("OpenBao could not store the secret.", ex);
        }
    }
}
