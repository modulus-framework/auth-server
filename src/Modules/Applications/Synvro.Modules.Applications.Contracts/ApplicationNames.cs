namespace Synvro.Modules.Applications.Contracts;

/// <summary>The display names of applications of the current organization, for pages that show a person which application they dealt with. An unknown id has no entry.</summary>
public interface IApplicationNames
{
    Task<IReadOnlyDictionary<Guid, string>> NamesAsync(IReadOnlyCollection<Guid> applicationIds, CancellationToken cancellationToken);
}
