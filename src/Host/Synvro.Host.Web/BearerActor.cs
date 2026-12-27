using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.Modules.PlatformBootstrap.Application;
using Synvro.Modules.Protocol.Contracts;

namespace Synvro.Host.Web;

/// <summary>The actor of the current request: anonymous until the admin bearer middleware identified a user (FR-API-002).</summary>
internal sealed class RequestActor : ICurrentActor
{
    public EventActor Actor { get; set; } = new("anonymous", null);
}

/// <summary>The scope of an outbox message has no request, so its actor is the system: that is what lets a consumer run system commands.</summary>
internal sealed class SystemEventScope : IEventScopeInitializer
{
    public void Initialize(IServiceProvider scopedServices, EventMessage message) =>
        scopedServices.GetRequiredService<RequestActor>().Actor = new EventActor(ISystemCommand.SystemActorType, null);
}

internal static class BearerActorExtensions
{
    /// <summary>
    /// After <c>UseAdminBearer</c>: a caller who is an active platform administrator, acting in the Platform Organization, is a <c>platform_admin</c>; everyone else is a <c>user</c>.
    /// RBAC (013) and the platform-caller check (002) verify the same facts again, so a wrong type here can only lose permissions, never add them.
    /// </summary>
    public static IApplicationBuilder UseBearerActor(this IApplicationBuilder app) =>
        app.Use(async (http, next) =>
        {
            var services = http.RequestServices;
            if (services.GetRequiredService<IAdminCallerAccessor>().Current is { } caller)
            {
                var type = caller.IsClient ? "client" : "user";
                if (!caller.IsClient && services.GetRequiredService<IOrganizationContextAccessor>().Current is { } organization)
                {
                    var directory = services.GetRequiredService<IPlatformDirectory>();
                    if (await directory.PlatformOrganizationIdAsync(http.RequestAborted) == organization.OrganizationId.Value && await directory.IsActiveAdminAsync(caller.UserId, http.RequestAborted))
                    {
                        type = "platform_admin";
                    }
                }

                services.GetRequiredService<RequestActor>().Actor = new EventActor(type, caller.UserId);
            }

            // A person acting through the Account Portal's token is a user in the organization of the host; the account bearer already proved who and which session.
            if (services.GetRequiredService<IAccountCallerAccessor>().Current is { } account)
            {
                services.GetRequiredService<RequestActor>().Actor = new EventActor("user", account.UserId);
            }

            // A resource server calling the evaluate API (FR-AZ-004) is a client: the decision log names the calling application.
            if (services.GetRequiredService<IEvaluateCallerAccessor>().ApplicationId is { } application)
            {
                services.GetRequiredService<RequestActor>().Actor = new EventActor("client", application);
            }

            await next(http);
        });
}
