using Npgsql;
using NpgsqlTypes;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.Modules.Audit.Application;

namespace Synvro.Modules.Audit.Infrastructure;

/// <summary><paramref name="platformScope"/> is null for the Worker's job, whose transaction already has the platform role; <paramref name="commandTimeoutSeconds"/> lets it read a long chain.</summary>
internal sealed class PostgresAuditChainStore(IDbSession session, PlatformScope? platformScope, int? commandTimeoutSeconds = null) : IAuditChainStore
{
    private NpgsqlCommand Command(string sql, string scope)
    {
        var command = new NpgsqlCommand(sql, session.Connection, session.Transaction);
        command.Parameters.AddWithValue("scope", scope);
        if (commandTimeoutSeconds is { } seconds)
        {
            command.CommandTimeout = seconds;
        }

        return command;
    }

    public Task EnterPlatformScopeAsync(CancellationToken cancellationToken) =>
        (platformScope ?? throw new InvalidOperationException("This store has no platform scope to enter.")).EnterAsync("audit.verify.platform", cancellationToken);

    public async Task<ChainSpan> SpanAsync(string scope, DateTimeOffset? from, DateTimeOffset? to, CancellationToken cancellationToken)
    {
        // Times are set by the writers and the numbers at commit, so the two orders can differ slightly: the span takes the wider of "next to the range" and "around what is in it".
        await using var command = Command(
            """
            SELECT
              CASE WHEN @from IS NULL THEN 1 ELSE greatest(1, least(
                coalesce((SELECT max(seq) FROM audit.audit_events WHERE scope_key = @scope AND occurred_at < @from), 1),
                (SELECT min(seq) - 1 FROM audit.audit_events WHERE scope_key = @scope AND occurred_at >= @from AND (@to IS NULL OR occurred_at <= @to)))) END,
              CASE WHEN a.after IS NULL THEN NULL ELSE greatest(a.after,
                (SELECT max(seq) + 1 FROM audit.audit_events WHERE scope_key = @scope AND occurred_at <= @to AND (@from IS NULL OR occurred_at >= @from))) END,
              -- Retention removes from the start of a chain; anchors of what it removed no longer count.
              coalesce((SELECT pruned_seq + 1 FROM audit.chain_starts WHERE scope_key = @scope), 1)
            FROM (SELECT (SELECT min(seq) FROM audit.audit_events WHERE scope_key = @scope AND occurred_at > @to) AS after) a
            """,
            scope);
        command.Parameters.Add(new NpgsqlParameter("from", NpgsqlDbType.TimestampTz) { Value = (object?)from ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("to", NpgsqlDbType.TimestampTz) { Value = (object?)to ?? DBNull.Value });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return new ChainSpan(Math.Max(reader.GetInt64(0), reader.GetInt64(2)), reader.IsDBNull(1) ? null : reader.GetInt64(1));
    }

    public async Task<ChainCheck> CheckAsync(string scope, ChainSpan span, CancellationToken cancellationToken)
    {
        await using var command = Command("SELECT checked, broken_seq, broken_id FROM audit.verify_span(@scope, @first, @last)", scope);
        command.Parameters.AddWithValue("first", span.First);
        command.Parameters.Add(new NpgsqlParameter("last", NpgsqlDbType.Bigint) { Value = (object?)span.Last ?? DBNull.Value });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return new ChainCheck(reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetInt64(1), reader.IsDBNull(2) ? null : reader.GetGuid(2));
    }

    public async Task<IReadOnlyDictionary<long, string>> HashesAsync(string scope, IReadOnlyCollection<long> sequences, CancellationToken cancellationToken)
    {
        var hashes = new Dictionary<long, string>();
        if (sequences.Count == 0)
        {
            return hashes;
        }

        await using var command = Command("SELECT seq, encode(hash, 'hex') FROM audit.audit_events WHERE scope_key = @scope AND seq = ANY(@seqs)", scope);
        command.Parameters.AddWithValue("seqs", sequences.ToArray());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            hashes[reader.GetInt64(0)] = reader.GetString(1);
        }

        return hashes;
    }

    public async Task<IReadOnlyList<ExportedAnchor>> ExportedAsync(string scope, CancellationToken cancellationToken)
    {
        await using var command = Command("SELECT day, last_seq FROM audit.anchors WHERE scope_key = @scope AND exported_at IS NOT NULL", scope);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var exported = new List<ExportedAnchor>();
        while (await reader.ReadAsync(cancellationToken))
        {
            exported.Add(new ExportedAnchor(reader.GetFieldValue<DateOnly>(0), reader.GetInt64(1)));
        }

        return exported;
    }
}
