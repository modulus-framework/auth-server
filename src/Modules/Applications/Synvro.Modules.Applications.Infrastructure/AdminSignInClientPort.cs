using Microsoft.Extensions.DependencyInjection;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Applications.Application;
using Synvro.Modules.Applications.Contracts;
using Synvro.Modules.Applications.Domain;

namespace Synvro.Modules.Applications.Infrastructure;

/// <summary>
/// FR-PLT-002, FR-APP-008: one unit of work that creates the public admin sign-in client and its audit event, found by its stored purpose on a repeat. It has no secret and no roles: whoever
/// signs in through it acts with their own roles. Its redirect addresses come from the installation's configuration and no administrator operation can change them.
/// </summary>
public sealed class AdminSignInClientPort(IServiceScopeFactory scopes, TimeProvider time) : IAdminSignInClientPort
{
    private const string Name = "Synvro admin sign-in";

    private static readonly string[] Scopes = ["openid", "profile", "email", AdminAccess.Scope];

    public bool AcceptsRedirectUris(IReadOnlyList<string> redirectUris)
    {
        ArgumentNullException.ThrowIfNull(redirectUris);
        return redirectUris.Count is > 0 and <= ReplaceApplicationUrisHandler.MaxUris && redirectUris.All(u => RedirectUriRules.Validate(u, ApplicationType.Spa).IsSuccess);
    }

    public async Task<ProvisionedClient> EnsureAsync(Guid organizationId, IReadOnlyList<string> redirectUris, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(redirectUris);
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

            var created = OAuthApplication.Create(organizationId, AdminAccess.SignInClientId, Name, ApplicationType.Spa, null, redirectUris, Scopes, true, null, SystemPurposes.AdminSignIn);
            if (created.IsFailure)
            {
                throw new InvalidOperationException("admin sign-in client refused: " + created.Error.Code);
            }

            if (!await store.AddAsync(created.Value, cancellationToken))
            {
                throw new InvalidOperationException("the admin sign-in client id is taken");
            }

            await services.GetRequiredService<IAuditWriter>().WriteAsync(new AuditRecord("application.admin_sign_in_client.create", new OrganizationId(organizationId), new EventActor("system", null), "provisioning", time.GetUtcNow()), cancellationToken);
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
