using Microsoft.AspNetCore.Http;

namespace Synvro.BuildingBlocks.Infrastructure.Http;

/// <summary>
/// A path that is served before any organization exists or without one (for example first-run setup). Organization resolution lets exempt paths through with no organization
/// context, so the endpoint must be single-purpose and protect itself (Constitution I: it must never read tenant data).
/// </summary>
public interface IOrganizationResolutionExemption
{
    bool Exempts(PathString path);
}
