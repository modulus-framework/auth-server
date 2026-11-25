using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Synvro.Modules.KeyLifecycle.Contracts;

namespace Synvro.Modules.KeyLifecycle.Infrastructure;

/// <summary>
/// The OpenBao token a host calls with. With AppRole (ADR-006) each service signs in as its own role and gets a short-lived token with that role's policy only; it signs in again after two
/// thirds of the lease, so a token that cannot be replaced is noticed while the old one still works. Without AppRole the configured token is used as it is. Neither the secret id nor a token
/// is ever logged or put in a message.
/// </summary>
public sealed class OpenBaoTokenSource(Func<HttpClient> http, OpenBaoOptions options, TimeProvider time)
{
    private static readonly TimeSpan RetryPause = TimeSpan.FromSeconds(10);

    private readonly Lock _gate = new();
    private string? _token;
    private DateTimeOffset _renewAt;
    private DateTimeOffset _expiresAt;

    private bool UsesAppRole => !string.IsNullOrWhiteSpace(options.RoleId);

    /// <summary>A token to call with. Throws <see cref="KeysUnavailableException"/> when there is none: no other credential is ever tried.</summary>
    public string GetToken()
    {
        if (!UsesAppRole)
        {
            return options.Token;
        }

        lock (_gate)
        {
            var now = time.GetUtcNow();
            if (_token is not null && now < _renewAt)
            {
                return _token;
            }

            try
            {
                var (token, lease) = SignIn();
                _token = token;
                _expiresAt = lease > TimeSpan.Zero ? now + lease : DateTimeOffset.MaxValue;
                _renewAt = lease > TimeSpan.Zero ? now + (lease * 2 / 3) : DateTimeOffset.MaxValue;
                return token;
            }
            catch (KeysUnavailableException) when (_token is not null && now < _expiresAt)
            {
                // The current token still works: keep it and try again shortly, without making every caller wait for a sign-in that fails.
                _renewAt = now + RetryPause < _expiresAt ? now + RetryPause : _expiresAt;
                return _token;
            }
        }
    }

    /// <summary>Called when OpenBao refused a call: if it refused <paramref name="token"/> itself (revoked, or the store was rebuilt), the next call signs in again.</summary>
    public void Refused(HttpStatusCode status, string token)
    {
        if (status != HttpStatusCode.Forbidden || !UsesAppRole)
        {
            return;
        }

        lock (_gate)
        {
            if (string.Equals(_token, token, StringComparison.Ordinal))
            {
                _token = null;
            }
        }
    }

    private (string Token, TimeSpan Lease) SignIn()
    {
        try
        {
            using var client = http();
            using var request = new HttpRequestMessage(HttpMethod.Post, $"v1/auth/{options.AppRoleMount}/login")
            {
                Content = JsonContent.Create(new JsonObject { ["role_id"] = options.RoleId, ["secret_id"] = options.SecretId }),
            };
            using var response = client.Send(request);
            if (!response.IsSuccessStatusCode)
            {
                throw new KeysUnavailableException($"OpenBao refused the sign-in ({(int)response.StatusCode}).");
            }

            using var stream = response.Content.ReadAsStream();
            var auth = JsonNode.Parse(stream)!["auth"]!;
            return (auth["client_token"]!.GetValue<string>(), TimeSpan.FromSeconds(auth["lease_duration"]!.GetValue<long>()));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or NullReferenceException or InvalidOperationException or FormatException)
        {
            throw new KeysUnavailableException("OpenBao sign-in failed.", ex);
        }
    }
}
