namespace Synvro.Modules.Applications.Contracts;

/// <summary>Whether the current organization has an application, asked inside the caller's unit of work (module 005 assigns groups to applications).</summary>
public interface IApplicationCatalog
{
    Task<bool> ExistsAsync(Guid applicationId, CancellationToken cancellationToken);
}
