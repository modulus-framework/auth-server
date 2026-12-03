using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Application.Secrets;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Applications.Application;
using Synvro.Modules.Applications.Contracts;
using Synvro.Modules.Applications.Domain;

namespace Synvro.Modules.Applications.Infrastructure;

/// <summary>
/// FR-APP-009. The row version is checked before the vault is written, so of two replacements at once only one reaches the vault; the vault is written before the commit, so a failed commit
/// leaves the vault ahead of the database and running the command again repairs it. The client is found by its stored purpose, never by name or id from the request.
/// </summary>
public sealed class SystemClientSecretRotator(IServiceScopeFactory scopes, TimeProvider time) : ISystemClientSecretRotator
{
    public async Task<Result<SystemClientSecretRotatedDto>> RotateAsync(Guid platformOrganizationId, Guid organizationId, string client, int overlapHours, EventActor actor, string correlationId, CancellationToken cancellationToken)
    {
        var purpose = client switch
        {
            RotateSystemClientSecretCommand.Console => SystemPurposes.AdminSignIn,
            RotateSystemClientSecretCommand.AccountPortal => SystemPurposes.AccountPortal,
            _ => null,
        };
        if (purpose is null)
        {
            return NoClient();
        }

        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        if (services.GetService<ISecretVault>() is not { } vault)
        {
            return Result.Failure<SystemClientSecretRotatedDto>(Error.Unavailable("vault.unavailable", "The secret vault is not available, so nothing was changed."));
        }

        services.GetRequiredService<IOrganizationContextSetter>().Set(new EventOrganizationContext(new OrganizationId(organizationId)));
        var unit = services.GetRequiredService<IUnitOfWork>();
        await unit.BeginAsync(cancellationToken);
        var committed = false;
        try
        {
            var store = services.GetRequiredService<IApplicationStore>();
            if (await store.FindBySystemPurposeAsync(purpose, cancellationToken) is not { } application)
            {
                return NoClient();
            }

            var now = time.GetUtcNow();
            if (services.GetRequiredService<ClientSecrets>().Issue(now) is not { } issued)
            {
                return Result.Failure<SystemClientSecretRotatedDto>(Error.Unavailable("application.pepper_unavailable", "Client secrets cannot be issued: no secret pepper is configured."));
            }

            var rotated = application.RotateSystemSecret(issued.Credential, TimeSpan.FromHours(overlapHours), now);
            if (rotated.IsFailure)
            {
                return Result.Failure<SystemClientSecretRotatedDto>(rotated.Error);
            }

            if (!await store.UpdateAsync(application, cancellationToken, application.RowVersion))
            {
                return Result.Failure<SystemClientSecretRotatedDto>(Error.Conflict("application.stale_version", "The client was changed at the same time. Nothing was changed here; try again."));
            }

            await services.GetRequiredService<IEventOutbox>().EnqueueAsync(
                EventEnvelope.Create(ApplicationEventTypes.ClientSecretRotated, new OrganizationId(organizationId), correlationId, actor, new ClientSecretRotated(application.Id, issued.Credential.Id), services.GetRequiredService<IClock>()),
                cancellationToken);
            await services.GetRequiredService<IAuditWriter>().WriteAsync(
                new AuditRecord("application.system_client.secret.rotate", new OrganizationId(organizationId), actor, correlationId, now, new AuditTarget("application", application.Id.ToString())),
                cancellationToken);
            await vault.PutAsync(PathOf(purpose, organizationId, organizationId == platformOrganizationId, out var key), new Dictionary<string, string> { ["client_id"] = application.ClientId, [key] = issued.Secret }, cancellationToken);
            await unit.CommitAsync(cancellationToken);
            committed = true;
            return Result.Success(new SystemClientSecretRotatedDto(client, rotated.Value));
        }
        finally
        {
            if (!committed)
            {
                await unit.RollbackAsync(CancellationToken.None);
            }
        }
    }

    private static string PathOf(string purpose, Guid organizationId, bool platform, out string key)
    {
        key = AdminSignInOptions.SecretKey;
        if (purpose == SystemPurposes.AccountPortal)
        {
            return $"organizations/{organizationId}/account-portal-client";
        }

        return platform ? AdminSignInOptions.SecretPath : AdminSignInOptions.TenantSecretPath(organizationId);
    }

    private static Result<SystemClientSecretRotatedDto> NoClient() =>
        Result.Failure<SystemClientSecretRotatedDto>(Error.NotFound("application.system_client_not_found", "This organization has no such platform-managed client."));
}
