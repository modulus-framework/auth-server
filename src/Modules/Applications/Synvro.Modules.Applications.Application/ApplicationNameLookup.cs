using Synvro.BuildingBlocks.Application.Commands;
using Synvro.Modules.Applications.Contracts;

namespace Synvro.Modules.Applications.Application;

/// <summary>Reads names inside a read-only unit of work, so row-level security applies. At most 100 ids are looked up.</summary>
public sealed class ApplicationNameLookup(IApplicationStore store, IUnitOfWork unitOfWork) : IApplicationNames
{
    public async Task<IReadOnlyDictionary<Guid, string>> NamesAsync(IReadOnlyCollection<Guid> applicationIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(applicationIds);
        var names = new Dictionary<Guid, string>();
        await unitOfWork.BeginAsync(cancellationToken);
        try
        {
            foreach (var id in applicationIds.Distinct().Take(100))
            {
                if (await store.FindAsync(id, cancellationToken) is { } application)
                {
                    names[id] = application.Name;
                }
            }
        }
        finally
        {
            await unitOfWork.RollbackAsync(cancellationToken);
        }

        return names;
    }
}

/// <summary><see cref="IApplicationCatalog"/> over the store, in the unit of work of the caller.</summary>
public sealed class ApplicationCatalog(IApplicationStore store) : IApplicationCatalog
{
    public async Task<bool> ExistsAsync(Guid applicationId, CancellationToken cancellationToken) => await store.FindAsync(applicationId, cancellationToken) is not null;
}
