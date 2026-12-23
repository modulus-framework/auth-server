using System.Text;
using System.Text.Json.Nodes;
using Synvro.BuildingBlocks.Application.Secrets;

namespace Synvro.Modules.KeyLifecycle.Infrastructure;

/// <summary>
/// <see cref="ISecretVault"/> on OpenBao KV version 2 over plain HTTP: <c>PUT {mount}/data/{path}</c> with <c>{"data": {...}}</c>. A failure throws, so a caller that writes before it commits
/// rolls back and nothing is left half done. The response body is never read into a log or message: it can echo nothing of the secret, and the exception carries the status code only.
/// </summary>
public sealed class OpenBaoKvVault(HttpClient http, OpenBaoOptions options, OpenBaoTokenSource? tokenSource = null) : ISecretVault
{
    private readonly OpenBaoTokenSource _tokens = tokenSource ?? new OpenBaoTokenSource(() => throw new InvalidOperationException("AppRole needs a token source."), options, TimeProvider.System);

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
        try
        {
            var token = _tokens.GetToken();
            request.Headers.Add("X-Vault-Token", token);
            using var response = await http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                _tokens.Refused(response.StatusCode, token);
                throw new InvalidOperationException($"OpenBao refused the secret write ({(int)response.StatusCode}).");
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or Contracts.KeysUnavailableException)
        {
            throw new InvalidOperationException("OpenBao could not store the secret.", ex);
        }
    }

    public async Task DeleteAsync(string path, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        // KV v2: the metadata address removes every version, not only the latest.
        using var request = new HttpRequestMessage(HttpMethod.Delete, $"v1/{options.KvMount}/metadata/{path.Trim('/')}");
        try
        {
            var token = _tokens.GetToken();
            request.Headers.Add("X-Vault-Token", token);
            using var response = await http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode && response.StatusCode != System.Net.HttpStatusCode.NotFound)
            {
                _tokens.Refused(response.StatusCode, token);
                throw new InvalidOperationException($"OpenBao refused the secret removal ({(int)response.StatusCode}).");
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or Contracts.KeysUnavailableException)
        {
            throw new InvalidOperationException("OpenBao could not remove the secret.", ex);
        }
    }
}
