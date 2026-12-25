namespace Synvro.Modules.Audit.Contracts;

/// <summary>Integration events of module 015 (<c>contracts/contracts.md</c>).</summary>
public static class AuditEventTypes
{
    public const string SecurityEventRaised = "security.event_raised";

    public const string ExportRequested = "audit.export_requested";
}

/// <summary>Data of <see cref="AuditEventTypes.SecurityEventRaised"/>: ids and codes only (Constitution IV). Queued by the database when it raises the event.</summary>
public sealed record SecurityEventRaised(Guid SecurityEventId, string Type, string Severity, string? Subject);
