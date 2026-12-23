using Microsoft.Extensions.DependencyInjection;
using Synvro.Modules.Protocol.Contracts;
using Synvro.Modules.UnitsGroups.Contracts;

namespace Synvro.Modules.Protocol.Infrastructure;

/// <summary>FR-APP-004, AS-APP-08: an application that requires an assignment serves only the people assigned to it. Without module 005 nobody is (fail closed).</summary>
internal static class AssignmentGate
{
    public static async Task<bool> AllowsAsync(IServiceProvider services, ProtocolApplication? application, Guid organizationId, Guid userId, CancellationToken cancellationToken) =>
        application is not { AssignmentRequired: true }
        || (application.ApplicationId is { } applicationId
            && services.GetService<IGroupDirectory>() is { } groups
            && await groups.IsAssignedToApplicationAsync(organizationId, userId, applicationId, cancellationToken));
}
