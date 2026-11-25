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
/// The first admin client (FR-PLT-002, stands in for the Identity Console client until the console exists): an <c>m2m</c> application with scope <c>admin</c>, created in its own unit of work with
/// an audit event, found by name on a repeat. The secret exists only in the result of the creating call; without a configured pepper this throws and nothing is created.
/// </summary>
public sealed class BootstrapClientPort(IServiceScopeFactory scopes, TimeProvider time) : IBootstrapClientPort
{
    public async Task<BootstrapClient> EnsureAdminClientAsync(Guid organizationId, string name, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        services.GetRequiredService<IOrganizationContextSetter>().Set(new EventOrganizationContext(new OrganizationId(organizationId)));
        var unit = services.GetRequiredService<IUnitOfWork>();
        await unit.BeginAsync(cancellationToken);
        try
        {
            var store = services.GetRequiredService<IApplicationStore>();
            if ((await store.ListAsync(200, null, cancellationToken)).FirstOrDefault(a => a.Name == name) is { } existing)
            {
                await unit.RollbackAsync(cancellationToken);
                return new BootstrapClient(existing.Id, existing.ClientId, null);
            }

            var clientId = ClientSecrets.Base64Url(System.Security.Cryptography.RandomNumberGenerator.GetBytes(18));
            if (!ApplicationTypes.TryParse("m2m", out var type))
            {
                throw new InvalidOperationException("application type m2m is unknown");
            }

            var created = OAuthApplication.Create(organizationId, clientId, name, type, null, null, [AdminScope], true, null);
            if (created.IsFailure)
            {
                throw new InvalidOperationException("bootstrap client refused: " + created.Error.Code);
            }

            var now = time.GetUtcNow();
            var issued = services.GetRequiredService<ClientSecrets>().Issue(now) ?? throw new InvalidOperationException("bootstrap client needs a configured client secret pepper");
            created.Value.AddCredential(issued.Credential);
            if (!await store.AddAsync(created.Value, cancellationToken))
            {
                throw new InvalidOperationException("bootstrap client id collision");
            }

            await services.GetRequiredService<IAuditWriter>().WriteAsync(new AuditRecord("application.bootstrap_client.create", new OrganizationId(organizationId), new EventActor("system", null), "bootstrap", now), cancellationToken);
            await unit.CommitAsync(cancellationToken);
            return new BootstrapClient(created.Value.Id, clientId, issued.Secret);
        }
        catch
        {
            await unit.RollbackAsync(cancellationToken);
            throw;
        }
    }

    private const string AdminScope = "admin";
}
