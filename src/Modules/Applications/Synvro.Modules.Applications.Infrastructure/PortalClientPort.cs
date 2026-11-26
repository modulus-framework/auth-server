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
/// ADR-007 / spike S4: the confidential first-party client of an organization's Account Portal BFF. One unit of work: create the client, issue its secret, write the secret to the vault, audit,
/// commit. A vault failure rolls everything back, so a retry starts clean; a commit failure after the vault write is also safe because the retry overwrites the vault with the new secret.
/// </summary>
public sealed class PortalClientPort(IServiceScopeFactory scopes, TimeProvider time) : IPortalClientPort
{
    public async Task<ProvisionedClient> EnsurePortalClientAsync(Guid organizationId, string name, IReadOnlyList<string> redirectUris, Func<string, string, CancellationToken, Task> storeSecret, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(redirectUris);
        ArgumentNullException.ThrowIfNull(storeSecret);
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        services.GetRequiredService<IOrganizationContextSetter>().Set(new EventOrganizationContext(new OrganizationId(organizationId)));
        var unit = services.GetRequiredService<IUnitOfWork>();
        await unit.BeginAsync(cancellationToken);
        try
        {
            var store = services.GetRequiredService<IApplicationStore>();
            // Found by its stored purpose, never by name: an administrator may have a client with the same display name.
            if (await store.FindBySystemPurposeAsync(SystemPurposes.AccountPortal, cancellationToken) is { } existing)
            {
                await unit.RollbackAsync(cancellationToken);
                return new ProvisionedClient(existing.Id, existing.ClientId);
            }

            var clientId = ClientSecrets.Base64Url(System.Security.Cryptography.RandomNumberGenerator.GetBytes(18));
            var created = OAuthApplication.Create(organizationId, clientId, name, ApplicationType.Web, null, redirectUris, ["openid", "profile", "email"], true, null);
            if (created.IsFailure)
            {
                throw new InvalidOperationException("portal client refused: " + created.Error.Code);
            }

            created.Value.MarkSystemManaged(SystemPurposes.AccountPortal);
            var now = time.GetUtcNow();
            var issued = services.GetRequiredService<ClientSecrets>().Issue(now) ?? throw new InvalidOperationException("portal client needs a configured client secret pepper");
            created.Value.AddCredential(issued.Credential);
            if (!await store.AddAsync(created.Value, cancellationToken))
            {
                throw new InvalidOperationException("portal client id collision");
            }

            await storeSecret(clientId, issued.Secret, cancellationToken);
            await services.GetRequiredService<IAuditWriter>().WriteAsync(new AuditRecord("application.portal_client.create", new OrganizationId(organizationId), new EventActor("system", null), "provisioning", now, new AuditTarget("application", created.Value.Id.ToString())), cancellationToken);
            await unit.CommitAsync(cancellationToken);
            return new ProvisionedClient(created.Value.Id, clientId);
        }
        catch
        {
            await unit.RollbackAsync(cancellationToken);
            throw;
        }
    }
}
