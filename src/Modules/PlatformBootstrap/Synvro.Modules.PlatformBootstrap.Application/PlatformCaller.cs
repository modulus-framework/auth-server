using Synvro.BuildingBlocks.Application.Commands;

namespace Synvro.Modules.PlatformBootstrap.Application;

/// <summary>
/// The real <see cref="IPlatformCaller"/> (replaces the deny-all default): true only when the request is served by the <b>Platform Organization</b> and the actor is an active
/// platform administrator. An organization administrator is never a platform caller, whatever permissions they hold (BR-019).
/// </summary>
public sealed class PlatformCaller(IOrganizationContextAccessor context, ICurrentActor actor, IPlatformDirectory directory) : IPlatformCaller
{
    public async Task<bool> IsPlatformCallerAsync(CancellationToken cancellationToken)
    {
        if (context.Current is not { } current || actor.Actor.Id is not { } userRef || actor.Actor.Type != "platform_admin")
        {
            return false;
        }

        var platform = await directory.PlatformOrganizationIdAsync(cancellationToken);
        return platform == current.OrganizationId.Value && await directory.IsActiveAdminAsync(userRef, cancellationToken);
    }
}
