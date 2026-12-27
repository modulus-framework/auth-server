using Npgsql;
using NpgsqlTypes;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.Modules.PlatformBootstrap.Application.FeatureFlags;
using Synvro.Modules.PlatformBootstrap.Contracts;

namespace Synvro.Modules.PlatformBootstrap.Infrastructure;

/// <summary><c>platform.feature_flags</c>, in PlatformScope (ADR-002).</summary>
public sealed class PostgresFeatureFlagStore(IDbSession session, PlatformScope platformScope) : IFeatureFlagStore
{
    private Guid? _scopeEnteredIn;

    public async Task<IReadOnlyList<FeatureFlagDto>> ListAsync(string? afterKey, int limit, CancellationToken cancellationToken)
    {
        await EnterAsync("platform.feature_flags.read", cancellationToken);
        await using var cmd = Command("SELECT key, enabled, description FROM platform.feature_flags WHERE (@after::text IS NULL OR key > @after::text) ORDER BY key LIMIT @limit");
        cmd.Parameters.Add(new NpgsqlParameter("after", NpgsqlDbType.Text) { Value = (object?)afterKey ?? DBNull.Value });
        cmd.Parameters.AddWithValue("limit", limit);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        var flags = new List<FeatureFlagDto>();
        while (await reader.ReadAsync(cancellationToken))
        {
            flags.Add(new FeatureFlagDto(reader.GetString(0), reader.GetBoolean(1), reader.IsDBNull(2) ? null : reader.GetString(2)));
        }

        return flags;
    }

    public async Task ReplaceAsync(IReadOnlyList<FeatureFlagDto> flags, Guid? updatedBy, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(flags);
        await EnterAsync("platform.feature_flags.replace", cancellationToken);

        // Held to the end of the transaction: without it two replacements at once could leave a mixture of both sets.
        await using (var exclusive = Command("SELECT pg_advisory_xact_lock(hashtextextended('platform.feature_flags', 0))"))
        {
            await exclusive.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var remove = Command("DELETE FROM platform.feature_flags WHERE NOT key = ANY(@keys)"))
        {
            remove.Parameters.AddWithValue("keys", flags.Select(f => f.Key).ToArray());
            await remove.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var flag in flags)
        {
            // An unchanged flag keeps who changed it last, and when.
            await using var upsert = Command(
                "INSERT INTO platform.feature_flags AS f (key, enabled, description, updated_by) VALUES (@key, @enabled, @description, @by) "
                + "ON CONFLICT (key) DO UPDATE SET enabled = EXCLUDED.enabled, description = EXCLUDED.description, updated_by = EXCLUDED.updated_by, updated_at = now() "
                + "WHERE (f.enabled, f.description) IS DISTINCT FROM (EXCLUDED.enabled, EXCLUDED.description)");
            upsert.Parameters.AddWithValue("key", flag.Key);
            upsert.Parameters.AddWithValue("enabled", flag.Enabled);
            upsert.Parameters.Add(new NpgsqlParameter("description", NpgsqlDbType.Text) { Value = (object?)flag.Description ?? DBNull.Value });
            upsert.Parameters.Add(new NpgsqlParameter("by", NpgsqlDbType.Uuid) { Value = (object?)updatedBy ?? DBNull.Value });
            await upsert.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private async Task EnterAsync(string reason, CancellationToken cancellationToken)
    {
        if (_scopeEnteredIn == session.TransactionId)
        {
            return;
        }

        await platformScope.EnterAsync(reason, cancellationToken);
        _scopeEnteredIn = session.TransactionId;
    }

    private NpgsqlCommand Command(string sql) => new(sql, session.Connection, session.Transaction);
}
