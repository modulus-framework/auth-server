using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Infrastructure.Http;
using Synvro.Modules.Applications.Application;
using Synvro.Modules.Applications.Domain;

namespace Synvro.Modules.Applications.Infrastructure;

public sealed class ClientKeySourceOptions
{
    /// <summary>Development only: lets a key set address reach the private network.</summary>
    public bool AllowPrivateNetworks { get; set; }
}

/// <summary>
/// Reads the key set a client publishes (FR-APP-002, AS-APP-04): https only, no redirect, no proxy, the address checked where the connection is made, a size cap and a time limit.
/// Sign-ins use <see cref="CachedAsync"/>: a good answer is kept 5 minutes and a failed one 30 seconds, so requests cannot be made to hammer the client's server.
/// </summary>
public sealed class HttpClientKeySource(IHttpClientFactory clients, TimeProvider time) : IClientKeySource
{
    public const string HttpClientName = "client-jwks";
    public const int MaxBytes = 64 * 1024;
    public const int MaxKeys = 10;
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan KeptFor = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan FailureKeptFor = TimeSpan.FromSeconds(30);

    private readonly ConcurrentDictionary<string, (IReadOnlyList<string> Keys, DateTimeOffset Until)> _cache = new(StringComparer.Ordinal);

    public async Task<IReadOnlyList<string>> CachedAsync(string uri, CancellationToken cancellationToken)
    {
        if (_cache.TryGetValue(uri, out var held) && held.Until > time.GetUtcNow())
        {
            return held.Keys;
        }

        var fetched = await FetchAsync(uri, cancellationToken);
        return fetched.IsSuccess ? fetched.Value : [];
    }

    public async Task<Result<IReadOnlyList<string>>> FetchAsync(string uri, CancellationToken cancellationToken)
    {
        var result = await ReadAsync(uri, cancellationToken);
        _cache[uri] = result.IsSuccess ? (result.Value, time.GetUtcNow() + KeptFor) : ([], time.GetUtcNow() + FailureKeptFor);
        return result;
    }

    private async Task<Result<IReadOnlyList<string>>> ReadAsync(string uri, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Timeout);
        try
        {
            using var client = clients.CreateClient(HttpClientName);
            using var response = await client.GetAsync(new Uri(uri), HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                return Unreachable();
            }

            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            var buffer = new byte[MaxBytes + 1];
            var length = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, timeout.Token);
            if (length > MaxBytes)
            {
                return Unusable();
            }

            return Parse(buffer.AsMemory(0, length));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Unreachable();
        }
        catch (Exception e) when (e is HttpRequestException or IOException or SsrfBlockedException)
        {
            // One answer for every reason, so that the address cannot be used to probe the network.
            return Unreachable();
        }
    }

    private static Result<IReadOnlyList<string>> Parse(ReadOnlyMemory<byte> body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("keys", out var set) || set.ValueKind != JsonValueKind.Array)
            {
                return Unusable();
            }

            var keys = new List<string>();
            foreach (var key in set.EnumerateArray())
            {
                var normalized = ClientKeyRules.Normalize(key.GetRawText());
                if (normalized.IsSuccess)
                {
                    keys.Add(normalized.Value);
                }
                else if (normalized.Error.Code == "application.key_is_private")
                {
                    return Result.Failure<IReadOnlyList<string>>(normalized.Error);
                }

                if (keys.Count == MaxKeys)
                {
                    break;
                }
            }

            return keys.Count == 0 ? Unusable() : Result.Success<IReadOnlyList<string>>(keys);
        }
        catch (JsonException)
        {
            return Unusable();
        }
    }

    private static Result<IReadOnlyList<string>> Unreachable() =>
        Result.Failure<IReadOnlyList<string>>(Error.Validation("application.jwks_uri_unreachable", "The key set could not be read from that address."));

    private static Result<IReadOnlyList<string>> Unusable() =>
        Result.Failure<IReadOnlyList<string>>(Error.Validation("application.jwks_uri_no_keys", "That address holds no usable public signing key (RSA 2048 to 8192 bits or P-256)."));

    internal static SocketsHttpHandler Handler(IOptions<ClientKeySourceOptions> options) => new()
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        ConnectCallback = (context, ct) => SsrfGuard.ConnectAsync(context, options.Value.AllowPrivateNetworks, ct),
    };
}
