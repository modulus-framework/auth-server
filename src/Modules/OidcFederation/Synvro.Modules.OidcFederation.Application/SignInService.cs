using System.Security.Cryptography;
using System.Text;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.OidcFederation.Contracts;
using Synvro.Modules.OidcFederation.Domain;
using Synvro.Modules.UsersCredentials.Contracts;

namespace Synvro.Modules.OidcFederation.Application;

/// <inheritdoc cref="IFederatedSignIn"/>
/// <remarks>
/// The browser holds one random value in its cookie. The state, the nonce and the PKCE verifier are all derived from it, so a return is accepted only in the browser that left (AB-07),
/// and the database holds no secret. No call to a provider is made inside a transaction.
/// </remarks>
public sealed class FederatedSignInService(IProviderStore providers, ISignInStore store, IProviderClient client, IFederatedUsers users, IAuditWriter audit, ICorrelationContext correlation,
    IClock clock, IUnitOfWork unitOfWork) : IFederatedSignIn
{
    public static readonly TimeSpan RedirectLifetime = TimeSpan.FromMinutes(10);

    public static readonly TimeSpan LinkLifetime = TimeSpan.FromMinutes(5);

    public async Task<IReadOnlyList<FederationButton>> ProvidersAsync(Guid organizationId, CancellationToken cancellationToken) =>
        await InTransactionAsync<IReadOnlyList<FederationButton>>(async () =>
            [.. (await providers.ListAsync(100, null, cancellationToken)).Where(p => p.Provider.Enabled).Select(p => new FederationButton(p.Provider.Alias, p.Provider.DisplayName))], cancellationToken);

    public async Task<FederationStart?> StartAsync(Guid organizationId, string alias, Uri organizationBase, string returnUrl, CancellationToken cancellationToken)
    {
        if (await InTransactionAsync(() => providers.FindAsync(alias, forUpdate: false, cancellationToken), cancellationToken) is not { Provider.Enabled: true } found)
        {
            return null;
        }

        // Asked before the browser leaves, so that a provider that is down is said here, next to the password form, and not on an error page of the browser.
        if (!await client.IsReachableAsync(found, cancellationToken))
        {
            return new FederationStart(null, null, found.Provider.DisplayName);
        }

        var binder = Random();
        await InTransactionAsync(async () =>
        {
            await store.AddStateAsync(organizationId, SignInStateKind.Redirect, Hash(binder), new SignInState(found.Provider.Id, null, null, returnUrl), RedirectLifetime, null, cancellationToken);
            return true;
        }, cancellationToken);

        var query = new Dictionary<string, string>
        {
            ["response_type"] = "code",
            ["client_id"] = found.Provider.ClientId,
            ["redirect_uri"] = RedirectUri(organizationBase, found.Provider.Alias),
            ["scope"] = string.Join(' ', found.Provider.Scopes),
            ["state"] = Derive(binder, "state"),
            ["nonce"] = Derive(binder, "nonce"),
            ["code_challenge"] = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(Derive(binder, "pkce")))),
            ["code_challenge_method"] = "S256",
        };
        // The application asked for a fresh sign-in: ask the provider for one too, instead of letting it answer from its own session.
        var asked = returnUrl.IndexOf('?', StringComparison.Ordinal) is var mark and >= 0 ? returnUrl[(mark + 1)..].Split('&') : [];
        if (asked.Any(p => p == "prompt=login" || p.StartsWith("max_age=", StringComparison.Ordinal)))
        {
            query["prompt"] = "login";
        }

        var authorize = new UriBuilder(found.Metadata.AuthorizationEndpoint!);
        var added = string.Join('&', query.Select(p => $"{Uri.EscapeDataString(p.Key)}={Uri.EscapeDataString(p.Value)}"));
        authorize.Query = authorize.Query.Length > 1 ? authorize.Query[1..] + "&" + added : added;
        return new FederationStart(authorize.Uri, binder, found.Provider.DisplayName);
    }

    public async Task<FederationResult> CompleteAsync(Guid organizationId, string alias, Uri organizationBase, string? binder, string? state, string? code, string? error, string? issuer,
        CancellationToken cancellationToken)
    {
        if (binder is not { Length: > 0 and <= 100 } || state is null || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Derive(binder, "state")), Encoding.UTF8.GetBytes(state)))
        {
            return new FederationResult.Failed(null);
        }

        var (taken, provider) = await InTransactionAsync(async () =>
        {
            var row = await store.TakeStateAsync(SignInStateKind.Redirect, Hash(binder), cancellationToken);
            var found = row is null ? null : await providers.FindAsync(alias, forUpdate: false, cancellationToken);
            return (row, found);
        }, cancellationToken);
        // The provider of the address must be the one this browser was sent to (mix-up, AB-07), and `iss`, when the provider sends it, must name it.
        if (taken is null || provider is not { Provider.Enabled: true } || provider.Provider.Id != taken.ProviderId)
        {
            return new FederationResult.Failed(taken?.ReturnUrl);
        }

        var returnUrl = taken.ReturnUrl!;
        var identity = error is null && code is { Length: > 0 and <= 2048 } && (issuer is null || issuer == provider.Provider.Issuer)
            ? await client.ExchangeAsync(provider, code, RedirectUri(organizationBase, provider.Provider.Alias), Derive(binder, "pkce"), Derive(binder, "nonce"), cancellationToken)
            : null;
        return await InTransactionAsync(() => DecideAsync(organizationId, provider.Provider, identity, returnUrl, cancellationToken), cancellationToken);
    }

    /// <summary>FR-FED-003: what a checked identity, or none, leads to. Nothing is ever linked because two addresses are the same.</summary>
    private async Task<FederationResult> DecideAsync(Guid organizationId, IdentityProvider provider, ExternalIdentity? identity, string returnUrl, CancellationToken cancellationToken)
    {
        if (identity is null)
        {
            return await RefuseAsync(organizationId, null, returnUrl, cancellationToken);
        }

        if (await store.FindUserAsync(provider.Id, identity.Subject, cancellationToken) is { } linked)
        {
            if (!await users.CanSignInAsync(organizationId, linked, cancellationToken))
            {
                return await RefuseAsync(organizationId, linked, returnUrl, cancellationToken);
            }

            await store.SignedInAsync(provider.Id, identity.Subject, cancellationToken);
            await users.RecordSignInAsync(organizationId, linked, cancellationToken);
            await MapAsync(organizationId, provider.Id, linked, identity, created: false, cancellationToken);
            return new FederationResult.SignedIn(linked, returnUrl);
        }

        if (provider.FirstLoginPolicy == FirstLoginPolicy.Deny)
        {
            return await RefuseAsync(organizationId, null, returnUrl, cancellationToken);
        }

        if (provider.FirstLoginPolicy == FirstLoginPolicy.Create && identity is { EmailVerified: true, Email: { } email }
            && await users.CreateAsync(organizationId, email, identity.Name, cancellationToken) is { } created)
        {
            if (!await store.LinkAsync(organizationId, provider.Id, created, identity.Subject, cancellationToken))
            {
                // Someone linked this subject a moment ago: nothing of this attempt is kept.
                throw new InvalidOperationException("The external account was linked while an account was being made for it.");
            }

            await MapAsync(organizationId, provider.Id, created, identity, created: true, cancellationToken);
            await AuditAsync("federation.user_created", organizationId, created, cancellationToken);
            return new FederationResult.SignedIn(created, returnUrl);
        }

        var token = Random();
        await store.AddStateAsync(organizationId, SignInStateKind.Link, Hash(token), new SignInState(provider.Id, null, identity.Subject, null), LinkLifetime, null, cancellationToken);
        return new FederationResult.LinkNeeded(token, returnUrl, provider.DisplayName, identity.Email);
    }

    /// <summary>FR-FED-006: only what a mapper names is written. A claim the provider did not send leaves the attribute as it is.</summary>
    private async Task MapAsync(Guid organizationId, Guid providerId, Guid userId, ExternalIdentity identity, bool created, CancellationToken cancellationToken)
    {
        var values = new Dictionary<string, System.Text.Json.JsonElement>(StringComparer.Ordinal);
        foreach (var mapper in await providers.MappersAsync(providerId, cancellationToken))
        {
            if ((created || mapper.Mode == ClaimMapper.SyncOnLogin) && identity.Claims.TryGetValue(mapper.SourceClaim, out var value))
            {
                values[mapper.TargetAttribute] = value;
            }
        }

        // Over the attribute limits nothing is written; the person still signs in.
        await users.SetAttributesAsync(organizationId, userId, values, cancellationToken);
    }

    public Task LinkAsync(Guid organizationId, string linkToken, Guid userId, CancellationToken cancellationToken) =>
        InTransactionAsync(async () =>
        {
            if (await store.TakeStateAsync(SignInStateKind.Link, Hash(linkToken), cancellationToken) is { } waiting)
            {
                await ApplyAsync(organizationId, waiting, userId, cancellationToken);
            }

            return true;
        }, cancellationToken);

    public Task HoldLinkAsync(Guid organizationId, string linkToken, Guid userId, string challenge, CancellationToken cancellationToken) =>
        InTransactionAsync(async () =>
        {
            await store.HoldLinkAsync(Hash(linkToken), userId, Hash(challenge), cancellationToken);
            return true;
        }, cancellationToken);

    public Task MarkChallengeAsync(Guid organizationId, Guid userId, string challenge, CancellationToken cancellationToken) =>
        InTransactionAsync(async () =>
        {
            await store.AddStateAsync(organizationId, SignInStateKind.SecondStep, Hash(challenge), new SignInState(null, userId, null, null), RedirectLifetime, null, cancellationToken);
            return true;
        }, cancellationToken);

    public async Task<bool> CompleteChallengeAsync(Guid organizationId, Guid userId, string? challenge, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(challenge))
        {
            return false;
        }

        var hash = Hash(challenge);
        return await InTransactionAsync(async () =>
        {
            if (await store.TakeHeldLinkAsync(hash, userId, cancellationToken) is { } held)
            {
                await ApplyAsync(organizationId, held, userId, cancellationToken);
            }

            return await store.TakeStateAsync(SignInStateKind.SecondStep, hash, cancellationToken) is { } marked && marked.UserId == userId;
        }, cancellationToken);
    }

    private async Task ApplyAsync(Guid organizationId, SignInState waiting, Guid userId, CancellationToken cancellationToken)
    {
        if (waiting is { ProviderId: { } providerId, Subject: { } subject } && await store.LinkAsync(organizationId, providerId, userId, subject, cancellationToken))
        {
            await AuditAsync("federation.account_linked", organizationId, userId, cancellationToken);
        }
    }

    private async Task<FederationResult> RefuseAsync(Guid organizationId, Guid? userId, string returnUrl, CancellationToken cancellationToken)
    {
        await AuditAsync("federation.sign_in_refused", organizationId, userId, cancellationToken);
        return new FederationResult.Failed(returnUrl);
    }

    private Task AuditAsync(string action, Guid organizationId, Guid? userId, CancellationToken cancellationToken) =>
        audit.WriteAsync(new AuditRecord(action, new OrganizationId(organizationId),
            userId is { } id ? new EventActor("user", id) : new EventActor("anonymous", Guid.Empty), correlation.Id, clock.UtcNow,
            userId is { } target ? new AuditTarget("user", target.ToString()) : null), cancellationToken);

    /// <summary>The address registered at the provider: one per provider, on the organization's own host.</summary>
    public static string RedirectUri(Uri organizationBase, string alias) => new Uri(organizationBase, $"/auth/federation/{alias}/callback").AbsoluteUri;

    public static string Derive(string binder, string purpose) => Base64Url(HMACSHA256.HashData(Encoding.UTF8.GetBytes(binder), Encoding.ASCII.GetBytes(purpose)));

    private static byte[] Hash(string value) => SHA256.HashData(Encoding.UTF8.GetBytes(value));

    private static string Random() => Base64Url(RandomNumberGenerator.GetBytes(32));

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private async Task<T> InTransactionAsync<T>(Func<Task<T>> work, CancellationToken cancellationToken)
    {
        await unitOfWork.BeginAsync(cancellationToken);
        try
        {
            var result = await work();
            await unitOfWork.CommitAsync(cancellationToken);
            return result;
        }
        catch
        {
            await unitOfWork.RollbackAsync(cancellationToken);
            throw;
        }
    }
}
