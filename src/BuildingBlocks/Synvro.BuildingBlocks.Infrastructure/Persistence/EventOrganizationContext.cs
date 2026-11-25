using Synvro.BuildingBlocks.Organizations;

namespace Synvro.BuildingBlocks.Infrastructure.Persistence;

/// <summary>
/// The organization context of code that runs without a request (an event consumer, a bootstrap step): only the id is known, which is all the unit of work and row-level security need. The
/// slug and issuer are placeholders, so code that builds links or names from them must read the organization instead.
/// </summary>
public sealed record EventOrganizationContext(OrganizationId OrganizationId) : IOrganizationContext
{
    public string Slug => "event";

    public Uri Issuer { get; } = new("https://event.invalid/");
}
