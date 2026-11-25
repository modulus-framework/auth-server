using System.Text.Json;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.Modules.OrganizationTenancy.Contracts;

namespace Synvro.Modules.UsersCredentials.Application;

/// <summary>
/// FR-RLM-001, AS-RLM-15: when a new organization becomes Active, invite its future owner. The events carry no address; it is read from module 001, and only while nobody has accepted.
/// </summary>
public sealed class OwnerInvitationOnActivationConsumer(IOrganizationOwnerInvitations owners, InvitationService invitations) : IIntegrationEventConsumer
{
    public string Consumer => "users.owner-invitation.activation";

    public string EventType => OrganizationEventTypes.StatusChanged;

    public async Task HandleAsync(EventMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var changed = message.Data.Deserialize<OrganizationStatusChanged>(JsonSerializerOptions.Web) ?? throw new InvalidOperationException("status event without data");
        // Only the end of provisioning; a later re-activation sends nothing.
        if (changed.From == "Provisioning" && changed.To == "Active" && await owners.FindOpenAsync(changed.OrganizationId, cancellationToken) is { } open)
        {
            await invitations.SendOwnerAsync(changed.OrganizationId, open, cancellationToken);
        }
    }
}

/// <summary>FR-RLM-001, AS-RLM-16: send the owner invitation again, to the current address, after a resend or a replacement.</summary>
public sealed class OwnerInvitationRequestedConsumer(IOrganizationOwnerInvitations owners, InvitationService invitations) : IIntegrationEventConsumer
{
    public string Consumer => "users.owner-invitation.requested";

    public string EventType => OrganizationEventTypes.OwnerInvitationRequested;

    public async Task HandleAsync(EventMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var requested = message.Data.Deserialize<OrganizationOwnerInvitationRequested>(JsonSerializerOptions.Web) ?? throw new InvalidOperationException("owner invitation event without data");
        // Nothing while Provisioning (activation sends it) or once accepted.
        if (await owners.FindOpenAsync(requested.OrganizationId, cancellationToken) is { } open)
        {
            await invitations.SendOwnerAsync(requested.OrganizationId, open, cancellationToken);
        }
    }
}
