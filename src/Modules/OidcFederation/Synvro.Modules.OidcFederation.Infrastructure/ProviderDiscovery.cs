using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Synvro.BuildingBlocks.Domain;
using Synvro.Modules.OidcFederation.Application;
using Synvro.Modules.OidcFederation.Domain;

namespace Synvro.Modules.OidcFederation.Infrastructure;

/// <summary>Settings of module 014.</summary>
public sealed class FederationOptions
{
    public const string Section = "Federation";

    /// <summary>Development and tests only: lets providers be on loopback and private addresses. A host outside Development refuses to start with it (AB-16).</summary>
    public bool AllowPrivateNetworks { get; set; }
}

/// <summary>
/// Reads discovery documents (FR-FED-005, AS-FED-07). The client of this name connects only to checked addresses, follows no redirect and uses no proxy; the answer is capped and timed.
/// Every failure is the same answer, so that the endpoint cannot be used to look around a network.
/// </summary>
public sealed class ProviderDiscovery(IHttpClientFactory clients) : IProviderDiscovery
{
    public const string HttpClientName = "federation";

    public const int MaxBytes = 64 * 1024;

    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    private sealed record Document(
        [property: JsonPropertyName("issuer")] string? Issuer,
        [property: JsonPropertyName("authorization_endpoint")] string? AuthorizationEndpoint,
        [property: JsonPropertyName("token_endpoint")] string? TokenEndpoint,
        [property: JsonPropertyName("jwks_uri")] string? JwksUri,
        [property: JsonPropertyName("userinfo_endpoint")] string? UserInfoEndpoint,
        [property: JsonPropertyName("response_types_supported")] string[]? ResponseTypes,
        [property: JsonPropertyName("code_challenge_methods_supported")] string[]? CodeChallengeMethods,
        [property: JsonPropertyName("id_token_signing_alg_values_supported")] string[]? IdTokenAlgorithms,
        [property: JsonPropertyName("token_endpoint_auth_methods_supported")] string[]? TokenEndpointAuthMethods);

    public async Task<Result<ProviderMetadata>> FetchAsync(string discoveryUrl, CancellationToken cancellationToken)
    {
        try
        {
            using var client = clients.CreateClient(HttpClientName);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(Timeout);
            using var response = await client.GetAsync(new Uri(discoveryUrl), HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (response.StatusCode != HttpStatusCode.OK || await ReadCappedAsync(response.Content, timeout.Token) is not { } body
                || JsonSerializer.Deserialize<Document>(body) is not { } d)
            {
                return Failed();
            }

            return Result.Success(new ProviderMetadata(d.Issuer, d.AuthorizationEndpoint, d.TokenEndpoint, d.JwksUri, d.UserInfoEndpoint, d.ResponseTypes, d.CodeChallengeMethods,
                d.IdTokenAlgorithms, d.TokenEndpointAuthMethods));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Failed();
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException or UriFormatException)
        {
            return Failed();
        }
    }

    /// <summary>Null when the answer is larger than the cap, whatever its headers said.</summary>
    private static async Task<byte[]?> ReadCappedAsync(HttpContent content, CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken);
        var buffer = new byte[MaxBytes + 1];
        var length = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken);
        return length > MaxBytes ? null : buffer[..length];
    }

    private static Result<ProviderMetadata> Failed() =>
        Result.Failure<ProviderMetadata>(Error.Validation("idp.discovery_failed", "The provider's discovery document could not be read."));
}
