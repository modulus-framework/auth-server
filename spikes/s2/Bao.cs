using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace Synvro.Spikes.S2;

/// <summary>Plain HTTP client for the OpenBao API (no client library, so no new dependency).</summary>
public sealed class Bao(string token = "spike-root", string address = "http://127.0.0.1:18200", string? ns = null, TimeSpan? timeout = null)
{
    private readonly HttpClient _http = Create(token, address, ns, timeout ?? TimeSpan.FromSeconds(10));

    private static HttpClient Create(string token, string address, string? ns, TimeSpan timeout)
    {
        var h = new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5), MaxConnectionsPerServer = 256 }) { BaseAddress = new Uri(address), Timeout = timeout };
        h.DefaultRequestHeaders.Add("X-Vault-Token", token);
        if (ns is not null)
        {
            h.DefaultRequestHeaders.Add("X-Vault-Namespace", ns);
        }

        return h;
    }

    public async Task<(int Status, JsonDocument? Body)> SendAsync(HttpMethod method, string path, object? body = null, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(method, "/v1/" + path.TrimStart('/'));
        if (body is not null)
        {
            req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, new MediaTypeHeaderValue("application/json"));
        }

        using var res = await _http.SendAsync(req, ct);
        var text = await res.Content.ReadAsStringAsync(ct);
        return ((int)res.StatusCode, string.IsNullOrWhiteSpace(text) ? null : JsonDocument.Parse(text));
    }

    public async Task<JsonElement> PostAsync(string path, object? body = null, CancellationToken ct = default)
    {
        var (status, doc) = await SendAsync(HttpMethod.Post, path, body, ct);
        if (status >= 300)
        {
            throw new InvalidOperationException($"POST {path} -> {status}: {doc?.RootElement}");
        }

        return doc is null ? default : doc.RootElement.TryGetProperty("data", out var d) ? d.Clone() : default;
    }

    public async Task<JsonElement> PostRootAsync(string path, object? body = null, CancellationToken ct = default)
    {
        var (status, doc) = await SendAsync(HttpMethod.Post, path, body, ct);
        if (status >= 300)
        {
            throw new InvalidOperationException($"POST {path} -> {status}: {doc?.RootElement}");
        }

        return doc!.RootElement.Clone();
    }

    public async Task<JsonElement> GetAsync(string path, CancellationToken ct = default)
    {
        var (status, doc) = await SendAsync(HttpMethod.Get, path, null, ct);
        if (status >= 300)
        {
            throw new InvalidOperationException($"GET {path} -> {status}: {doc?.RootElement}");
        }

        return doc!.RootElement.GetProperty("data").Clone();
    }

    public static async Task EnsureTransitAsync(Bao admin)
    {
        var (status, _) = await admin.SendAsync(HttpMethod.Get, "sys/mounts/transit");
        if (status == 404 || status == 400)
        {
            await admin.PostAsync("sys/mounts/transit", new { type = "transit" });
        }
    }

    public static string B64(byte[] b) => Convert.ToBase64String(b);

    public static string B64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static byte[] FromB64Url(string s)
    {
        var t = s.Replace('-', '+').Replace('_', '/');
        t = t.PadRight(t.Length + ((4 - (t.Length % 4)) % 4), '=');
        return Convert.FromBase64String(t);
    }
}
