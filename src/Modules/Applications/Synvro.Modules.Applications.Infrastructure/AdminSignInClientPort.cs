using Microsoft.Extensions.DependencyInjection;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Application.Secrets;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Applications.Application;
using Synvro.Modules.Applications.Contracts;
using Synvro.Modules.Applications.Domain;

namespace Synvro.Modules.Applications.Infrastructure;

/// <summary>
/// FR-PLT-002, FR-APP-008: one organization's admin sign-in client. One unit of work that creates the admin sign-in client and its audit event, found by its stored purpose on a repeat. It has no roles: whoever signs in through it
/// acts with their own roles. Its redirect addresses come from the installation's configuration and no administrator operation can change them. With the Console it is confidential
/// (AS-PLT-21): its secret goes to the vault before the commit, so a failure creates nothing, and a retry after a failed commit overwrites the vault with the new secret.
/// </summary>
public sealed class AdminSignInClientPort(IServiceScopeFactory scopes, TimeProvider time, AdminSignInOptions? options = null, ISecretVault? vault = null) : IAdminSignInClientPort
{
    private const string Name = "Synvro admin sign-in";

    private static readonly string[] Scopes = ["openid", "profile", "email", AdminAccess.Scope];

    public bool AcceptsRedirectUris(IReadOnlyList<string> redirectUris)
    {
        ArgumentNullException.ThrowIfNull(redirectUris);
        return redirectUris.Count is > 0 and <= ReplaceApplicationUrisHandler.MaxUris && redirectUris.All(u => RedirectUriRules.Validate(u, ApplicationType.Spa).IsSuccess);
    }

    public Task<ProvisionedClient> EnsureAsync(Guid organizationId, IReadOnlyList<string> redirectUris, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(redirectUris);
        return EnsureAsync(organizationId, redirectUris, options?.Confidential == true, AdminSignInOptions.SecretPath, cancellationToken);
    }

    public Task<ProvisionedClient> EnsureForTenantAsync(Guid organizationId, string redirectUri, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(redirectUri);
        return EnsureAsync(organizationId, [redirectUri], true, AdminSignInOptions.TenantSecretPath(organizationId), cancellationToken);
    }

    private async Task<ProvisionedClient> EnsureAsync(Guid organizationId, IReadOnlyList<string> redirectUris, bool confidential, string secretPath, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        services.GetRequiredService<IOrganizationContextSetter>().Set(new EventOrganizationContext(new OrganizationId(organizationId)));
        var unit = services.GetRequiredService<IUnitOfWork>();
        await unit.BeginAsync(cancellationToken);
        try
        {
            var store = services.GetRequiredService<IApplicationStore>();
            if (await store.FindBySystemPurposeAsync(SystemPurposes.AdminSignIn, cancellationToken) is { } existing)
            {
                await unit.RollbackAsync(cancellationToken);
                return new ProvisionedClient(existing.Id, existing.ClientId);
            }

            if (!AcceptsRedirectUris(redirectUris))
            {
                throw new InvalidOperationException("the admin sign-in client needs valid redirect addresses (Platform:AdminSignInRedirectUris)");
            }

            if (confidential && vault is null)
            {
                throw new InvalidOperationException("the Console's confidential sign-in client needs the secret vault (OpenBao)");
            }

            // Authorization code only: with its secret alone nobody gets a token.
            var created = OAuthApplication.Create(organizationId, AdminAccess.SignInClientId, Name, confidential ? ApplicationType.Web : ApplicationType.Spa, [GrantTypes.AuthorizationCode], redirectUris, Scopes, true, null, SystemPurposes.AdminSignIn);
            if (created.IsFailure)
            {
                throw new InvalidOperationException("admin sign-in client refused: " + created.Error.Code);
            }

            string? secret = null;
            if (confidential)
            {
                var issued = services.GetRequiredService<ClientSecrets>().Issue(time.GetUtcNow()) ?? throw new InvalidOperationException("the Console's sign-in client needs a configured client secret pepper");
                created.Value.AddCredential(issued.Credential);
                secret = issued.Secret;
            }

            if (!await store.AddAsync(created.Value, cancellationToken))
            {
                throw new InvalidOperationException("the admin sign-in client id is taken");
            }

            if (secret is not null)
            {
                await vault!.PutAsync(secretPath, new Dictionary<string, string> { ["client_id"] = AdminAccess.SignInClientId, [AdminSignInOptions.SecretKey] = secret }, cancellationToken);
            }

            await services.GetRequiredService<IAuditWriter>().WriteAsync(new AuditRecord("application.admin_sign_in_client.create", new OrganizationId(organizationId), new EventActor("system", null), "provisioning", time.GetUtcNow(), new AuditTarget("application", created.Value.Id.ToString())), cancellationToken);
            await unit.CommitAsync(cancellationToken);
            return new ProvisionedClient(created.Value.Id, created.Value.ClientId);
        }
        catch
        {
            await unit.RollbackAsync(cancellationToken);
            throw;
        }
    }
}
