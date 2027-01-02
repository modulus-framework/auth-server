using Synvro.Modules.Authorization.Contracts;
using Synvro.Modules.Protocol.Contracts;

namespace Synvro.Modules.Protocol.Infrastructure;

/// <summary>
/// AS-APP-38: the scopes a person may be granted. A scope naming permissions is left out unless the person holds one of them; asked at authorization and at every code and refresh
/// exchange, so losing the permission takes the scope, its claims and its audience away. Without module 013 nobody holds any (deny by default). Machine clients are not asked about.
/// </summary>
internal static class ScopePermissionGate
{
    public static async Task<IReadOnlyList<string>> AllowedAsync(
        IServiceProvider services, Guid organizationId, Guid userId, IReadOnlyCollection<string> scopes, CancellationToken cancellationToken)
    {
        if (services.GetService(typeof(IScopeRequirements)) is not IScopeRequirements requirements)
        {
            return [.. scopes];
        }

        var required = await requirements.ForScopesAsync(organizationId, scopes, cancellationToken);
        if (required.Count == 0)
        {
            return [.. scopes];
        }

        var held = services.GetService(typeof(IScopePermissionCheck)) is IScopePermissionCheck check
            ? await check.HeldAsync(organizationId, userId, cancellationToken)
            : new HashSet<string>(StringComparer.Ordinal);
        return [.. scopes.Where(s => !required.TryGetValue(s, out var any) || any.Any(held.Contains))];
    }
}
