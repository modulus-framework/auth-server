using System.Data.Common;

namespace Synvro.BuildingBlocks.Application.Reports;

/// <summary>
/// A report a module can produce. <c>DataPermission</c> is what reading the same data needs, asked of the requester besides the report permissions. <c>Filters</c> names what may be
/// filtered on and the values each takes.
/// </summary>
public sealed record ReportDefinition(string Type, string DataPermission, IReadOnlyDictionary<string, IReadOnlyList<string>> Filters);

public sealed record ReportTable(IReadOnlyList<string> Columns, IReadOnlyList<IReadOnlyList<string?>> Rows);

/// <summary>
/// FR-API-007: implemented by the module that owns the data; module 016 owns the jobs. The transaction runs as the application role inside <c>organization</c>. Return at most
/// <c>limit</c> + 1 rows, in a stable order: the extra row says the report is too large.
/// </summary>
public interface IReportGenerator
{
    ReportDefinition Definition { get; }

    Task<ReportTable> GenerateAsync(DbTransaction transaction, Guid organization, IReadOnlyDictionary<string, string> filters, int limit, CancellationToken cancellationToken);
}
