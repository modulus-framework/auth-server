using System.Text.Json;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.Modules.PlatformBootstrap.Contracts;

namespace Synvro.Modules.UsersCredentials.Application;

/// <summary>
/// FR-PLT-003, AS-PLT-22: mails the invitation of a platform administrator. The event carries no address; it is read from module 002, and only while the administrator is
/// <c>Invited</c>. Throws while the Platform Organization is not yet <c>Active</c>, so that the outbox retries.
/// </summary>
public sealed class PlatformAdminInvitationConsumer(IEnumerable<IPlatformAdminInvitations> admins, IOrganizationIssuers issuers, InvitationService invitations) : IIntegrationEventConsumer
{
    public string Consumer => "users.platform-admin-invitation";

    public string EventType => PlatformEventTypes.AdminInvitationRequested;

    public async Task HandleAsync(EventMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var requested = message.Data.Deserialize<PlatformAdminInvitationRequested>(JsonSerializerOptions.Web) ?? throw new InvalidOperationException(message.Type + " without data");
        var port = admins.FirstOrDefault() ?? throw new InvalidOperationException("Platform administrator invitations are not available.");
        if (await port.FindOpenAsync(requested.AdminId, cancellationToken) is { } open)
        {
            var issuer = await issuers.FindActiveAsync(open.PlatformOrganizationId, cancellationToken)
                ?? throw new InvalidOperationException("The Platform Organization is not Active.");
            await invitations.SendPlatformAdminAsync(open, issuer, cancellationToken);
        }
    }
}
