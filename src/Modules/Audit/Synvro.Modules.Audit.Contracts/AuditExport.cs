using System.Text.Json.Serialization;

namespace Synvro.Modules.Audit.Contracts;

/// <summary><c>JobRef</c> of the contract. <c>ResultUrl</c> is there only while the file can be fetched.</summary>
public sealed record ExportJobDto(Guid JobId, string Status, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ResultUrl);

/// <summary>Data of <see cref="AuditEventTypes.ExportRequested"/>: the job's id only.</summary>
public sealed record AuditExportRequested(Guid JobId);

/// <summary>A built export, as downloaded.</summary>
public sealed record ExportFile(byte[] Content, string ContentType, string Name);
