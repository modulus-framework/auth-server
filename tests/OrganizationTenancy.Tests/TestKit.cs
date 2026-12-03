using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.OrganizationTenancy.Application;
using Synvro.Modules.OrganizationTenancy.Application.Ownership;
using Synvro.Modules.OrganizationTenancy.Application.Settings;
using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.Modules.OrganizationTenancy.Domain;

namespace Synvro.Modules.OrganizationTenancy.Tests;

/// <summary>In-memory implementation of the organization port shared by the unit tests.</summary>
internal sealed class InMemoryOrganizationRepository : IOrganizationRepository
{
    public Dictionary<Guid, Organization> Items { get; } = [];

    public List<Organization> Added { get; } = [];

    public HashSet<string> Reserved { get; } = ["admin", "auth", "api", "www"];

    public HashSet<string> TombstonedSlugs { get; } = [];

    public int Updates { get; private set; }

    public List<(Guid Id, DateTimeOffset ReservedUntil)> Tombstones { get; } = [];

    public Dictionary<(Guid Id, string Step), ProvisioningStep> Steps { get; } = [];

    public Task<IReadOnlySet<string>> ReservedSlugsAsync(CancellationToken ct) => Task.FromResult<IReadOnlySet<string>>(Reserved);

    public Task<bool> SlugExistsAsync(string slug, CancellationToken ct) => Task.FromResult(TombstonedSlugs.Contains(slug) || Items.Values.Any(o => o.Slug.Value == slug));

    public Task<bool> HostnameExistsAsync(string hostname, CancellationToken ct) => Task.FromResult(Items.Values.Any(o => o.PrimaryHostname.Value == hostname));

    public Task AddAsync(Organization organization, CancellationToken ct)
    {
        Items[organization.Id.Value] = organization;
        Added.Add(organization);
        foreach (var name in ProvisioningPlan.All)
        {
            Steps[(organization.Id.Value, name)] = new ProvisioningStep(name, ProvisioningPlan.CompletedAtCreation.Contains(name) ? ProvisioningStepState.Done : ProvisioningStepState.Pending, 0);
        }

        return Task.CompletedTask;
    }

    public Dictionary<Guid, OwnerInvitationState> OwnerInvitations { get; } = [];

    public Task AddOwnerInvitationAsync(OrganizationId id, string email, Guid requestId, DateTimeOffset now, CancellationToken ct)
    {
        OwnerInvitations[id.Value] = new OwnerInvitationState(requestId, email, false);
        return Task.CompletedTask;
    }

    public Task<OwnerInvitationState?> LockOwnerInvitationAsync(OrganizationId id, CancellationToken ct) => Task.FromResult(OwnerInvitations.GetValueOrDefault(id.Value));

    public Task RenewOwnerInvitationAsync(OrganizationId id, string? newEmail, Guid requestId, DateTimeOffset now, CancellationToken ct)
    {
        var current = OwnerInvitations[id.Value];
        OwnerInvitations[id.Value] = current with { RequestId = requestId, Email = newEmail ?? current.Email };
        return Task.CompletedTask;
    }

    public Task<Organization?> FindAsync(OrganizationId id, CancellationToken ct) => Task.FromResult(Items.GetValueOrDefault(id.Value));

    public Task<Organization?> LockAsync(OrganizationId id, CancellationToken ct) => FindAsync(id, ct);

    public Task UpdateLegalHoldAsync(Organization organization, CancellationToken ct) => Task.CompletedTask;

    public Task UpdateStatusAsync(Organization organization, CancellationToken ct)
    {
        Updates++;
        return Task.CompletedTask;
    }

    public Task<int> RecentHoldReleasesAsync(CancellationToken cancellationToken) => Task.FromResult(0);

    public Task<IReadOnlyList<ErasureCandidate>> ErasureCandidatesAsync(DateTimeOffset now, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ErasureCandidate>>(Items.Values.Where(o => o.Status == OrganizationStatus.PendingDeletion && o.DeleteAfter <= now)
            .Select(o => new ErasureCandidate(o.Id.Value, o.ErasureStartedAt, o.LegalHoldReason is not null)).ToList());

    public Task DeleteWithTombstoneAsync(Organization organization, DateTimeOffset slugReservedUntil, CancellationToken ct)
    {
        Items.Remove(organization.Id.Value);
        Tombstones.Add((organization.Id.Value, slugReservedUntil));
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<ProvisioningStep>> GetProvisioningStepsAsync(OrganizationId id, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ProvisioningStep>>(Steps.Where(k => k.Key.Id == id.Value).Select(k => k.Value).ToList());

    public Task SetProvisioningStepAsync(OrganizationId id, string step, ProvisioningStepState state, string? error, DateTimeOffset now, CancellationToken ct)
    {
        var current = Steps[(id.Value, step)];
        Steps[(id.Value, step)] = current with { State = state, Attempts = current.Attempts + (state == ProvisioningStepState.Failed ? 1 : 0) };
        return Task.CompletedTask;
    }

    public Task DiscardAsync(Organization organization, CancellationToken ct)
    {
        Items.Remove(organization.Id.Value);
        foreach (var key in Steps.Keys.Where(k => k.Id == organization.Id.Value).ToList())
        {
            Steps.Remove(key);
        }

        return Task.CompletedTask;
    }

    public Dictionary<Guid, (string Json, int RowVersion)> Settings { get; } = [];

    public Task<StoredSettings?> GetSettingsAsync(OrganizationId id, CancellationToken ct) =>
        Task.FromResult(Items.ContainsKey(id.Value) ? (Settings.TryGetValue(id.Value, out var s) ? new StoredSettings(s.Json, s.RowVersion) : new StoredSettings("{}", 1)) : null);

    public Task<bool> UpdateSettingsAsync(OrganizationId id, string json, int expectedRowVersion, DateTimeOffset now, CancellationToken ct)
    {
        var current = Settings.TryGetValue(id.Value, out var s) ? s.RowVersion : 1;
        if (current != expectedRowVersion)
        {
            return Task.FromResult(false);
        }

        Settings[id.Value] = (json, current + 1);
        return Task.FromResult(true);
    }

    public List<ReservedSlugDto> ReservedList { get; private set; } = [];

    public Task<IReadOnlyList<ReservedSlugDto>> ListReservedSlugsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<ReservedSlugDto>>(ReservedList);

    public Task LockReservedSlugsAsync(CancellationToken ct) => Task.CompletedTask;

    public Task ReplaceReservedSlugsAsync(IReadOnlyList<ReservedSlugDto> slugs, CancellationToken ct)
    {
        ReservedList = [.. slugs];
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<Organization>> ListAsync(int limit, Guid? afterId, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<Organization>>(Items.Values.Where(o => afterId is null || o.Id.Value.CompareTo(afterId.Value) > 0).OrderBy(o => o.Id.Value).Take(limit).ToList());

    public Task<bool> UpdateNameAsync(OrganizationId id, string name, int expectedRowVersion, DateTimeOffset now, CancellationToken ct) =>
        Task.FromResult(Items.ContainsKey(id.Value) && expectedRowVersion == 1);
}

internal sealed class InMemoryOwnerRecoveryRepository : IOwnerRecoveryRepository
{
    private readonly List<StoredOwnerRecovery> _items = [];

    public Task<bool> AddAsync(Guid id, OrganizationId organization, OwnerRecovery recovery, IReadOnlyList<Guid> requestedOwners, CancellationToken ct)
    {
        if (_items.Exists(s => s.Organization == organization && s.Recovery.IsOpen))
        {
            return Task.FromResult(false);
        }

        _items.Add(new StoredOwnerRecovery(id, organization, recovery, 1, requestedOwners));
        return Task.FromResult(true);
    }

    public Task<StoredOwnerRecovery?> LockAsync(OrganizationId organization, Guid id, CancellationToken ct) => Task.FromResult(_items.Find(s => s.Organization == organization && s.Id == id));

    public Task<IReadOnlyList<StoredOwnerRecovery>> ListAsync(OrganizationId organization, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<StoredOwnerRecovery>>([.. _items.Where(s => s.Organization == organization).Reverse()]);

    public Task<IReadOnlyList<DueOwnerRecovery>> DueAsync(DateTimeOffset now, CancellationToken ct) => Task.FromResult<IReadOnlyList<DueOwnerRecovery>>([]);

    public Task<bool> UpdateAsync(StoredOwnerRecovery stored, DateTimeOffset now, CancellationToken ct) => Task.FromResult(true);
}
