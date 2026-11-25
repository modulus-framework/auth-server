using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Organizations;

namespace Synvro.BuildingBlocks.Infrastructure.Persistence;

/// <summary>Writes the organization of the current request or job. Only organization resolution (module 001) and explicit jobs set it; handlers only read it.</summary>
public interface IOrganizationContextSetter
{
    void Set(IOrganizationContext context);
}

/// <summary>Scoped holder of the current organization context. Without a value, <see cref="Current"/> is null and organization-scoped commands fail closed.</summary>
public sealed class OrganizationContextAccessor : IOrganizationContextAccessor, IOrganizationContextSetter
{
    public IOrganizationContext? Current { get; private set; }

    public void Set(IOrganizationContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (Current is not null)
        {
            throw new InvalidOperationException("The organization context of a request cannot be replaced once it is set.");
        }

        Current = context;
    }
}
