using System.Collections.Concurrent;
using System.Security.Claims;
using OpenIddict.Abstractions;
using OpenIddict.Server;
using static OpenIddict.Abstractions.OpenIddictConstants;
using static OpenIddict.Server.OpenIddictServerEvents;

namespace Synvro.Spikes.S1;

/// <summary>In-memory client registry keyed by (organization, client_id): the same client_id may exist in several organizations (BRS-v1.1 A-03).</summary>
public sealed class OrgClients
{
    private readonly ConcurrentDictionary<(string Org, string ClientId), string> _secrets = new();

    public void Register(string org, string clientId, string secret) => _secrets[(org, clientId)] = secret;

    public bool Validate(string? org, string? clientId, string? secret) =>
        org is not null && clientId is not null && _secrets.TryGetValue((org, clientId), out var s) && s == secret;
}

public sealed class ValidateTokenRequest(OrgContext org, OrgClients clients) : IOpenIddictServerHandler<ValidateTokenRequestContext>
{
    public ValueTask HandleAsync(ValidateTokenRequestContext context)
    {
        if (!clients.Validate(org.OrganizationId, context.ClientId, context.ClientSecret))
        {
            context.Reject(Errors.InvalidClient, "Invalid client credentials.");
        }

        return default;
    }
}

public sealed class HandleTokenRequest(OrgContext org) : IOpenIddictServerHandler<HandleTokenRequestContext>
{
    public ValueTask HandleAsync(HandleTokenRequestContext context)
    {
        var identity = new ClaimsIdentity(TokenValidationParametersAuthType, Claims.Name, Claims.Role);
        identity.SetClaim(Claims.Subject, context.Request!.ClientId);
        identity.SetClaim("org", org.OrganizationId);
        identity.SetScopes(context.Request.GetScopes());
        identity.SetAudiences($"api-{org.OrganizationId}");
        foreach (var claim in identity.Claims)
        {
            claim.SetDestinations(Destinations.AccessToken);
        }

        context.SignIn(new ClaimsPrincipal(identity));
        return default;
    }

    private const string TokenValidationParametersAuthType = "SpikeS1";
}
