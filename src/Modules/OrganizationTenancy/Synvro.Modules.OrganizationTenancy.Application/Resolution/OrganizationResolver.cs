using System.Collections.Concurrent;
using Synvro.BuildingBlocks.Domain;
using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.Modules.OrganizationTenancy.Domain;

namespace Synvro.Modules.OrganizationTenancy.Application.Resolution;

/// <summary>Looks an organization up by hostname. The implementation reads through PlatformScope in a read-only transaction.</summary>
public interface IOrganizationDirectory
{
    Task<ResolvedOrganization?> FindByHostnameAsync(string hostname, CancellationToken cancellationToken);
}

public enum ResolutionKind
{
    Resolved,
    UnknownHost,
    NotServing,
}

public sealed record Resolution(ResolutionKind Kind, ResolvedOrganization? Organization)
{
    public static readonly Resolution Unknown = new(ResolutionKind.UnknownHost, null);
}

/// <summary>
/// FR-RLM-004 / F2: host → organization. The host is normalised first (lower-case IDNA, no port); a host that is not a valid DNS name is unknown without any lookup.
/// Results are cached in memory: found organizations for a short time so a suspension takes effect within 5 s (spec section 7), unknown hosts for 30 s so scanners cannot hammer the
/// database. Status changes can also invalidate explicitly. There is no fallback organization of any kind.
/// </summary>
public sealed class OrganizationResolver(IOrganizationDirectory directory, IClock clock)
{
    public static readonly TimeSpan PositiveTtl = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan NegativeTtl = TimeSpan.FromSeconds(30);

    private sealed record Entry(ResolvedOrganization? Organization, DateTimeOffset ExpiresAt);

    private readonly ConcurrentDictionary<string, Entry> _cache = new(StringComparer.Ordinal);

    public async Task<Resolution> ResolveAsync(string? rawHost, CancellationToken cancellationToken)
    {
        var host = Hostname.Create(rawHost);
        if (host.IsFailure)
        {
            return Resolution.Unknown;
        }

        var key = host.Value.Value;
        var now = clock.UtcNow;
        if (!_cache.TryGetValue(key, out var entry) || entry.ExpiresAt <= now)
        {
            var found = await directory.FindByHostnameAsync(key, cancellationToken);
            entry = new Entry(found, now + (found is null ? NegativeTtl : PositiveTtl));
            _cache[key] = entry;
        }

        return entry.Organization switch
        {
            null => Resolution.Unknown,
            { Status: nameof(OrganizationStatus.Active) } organization => new Resolution(ResolutionKind.Resolved, organization),
            var organization => new Resolution(ResolutionKind.NotServing, organization),
        };
    }

    /// <summary>Drops every cached entry of an organization (called when its status or hostnames change).</summary>
    public void Invalidate(Guid organizationId)
    {
        foreach (var (key, entry) in _cache)
        {
            if (entry.Organization?.OrganizationId == organizationId)
            {
                _cache.TryRemove(key, out _);
            }
        }
    }

    public void InvalidateHost(string hostname) => _cache.TryRemove(hostname, out _);
}
