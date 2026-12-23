using Microsoft.Extensions.DependencyInjection;
using Synvro.Modules.UnitsGroups.Contracts;

namespace Synvro.Modules.Protocol.Infrastructure;

/// <summary>FR-ORG-005: a sign-in without a second factor gives nothing to someone whose units require one, a sign-in made before the rule or before they joined included.</summary>
internal static class UnitMfaGate
{
    public static async Task<bool> AllowsAsync(IServiceProvider services, IEnumerable<string> amr, Guid organizationId, Guid userId, CancellationToken cancellationToken) =>
        amr.Contains("mfa", StringComparer.Ordinal)
        || services.GetService<IUnitSignInPolicy>() is not { } policy
        || !await policy.IsMfaRequiredAsync(organizationId, userId, cancellationToken);
}
