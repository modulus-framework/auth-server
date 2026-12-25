using Npgsql;
using Synvro.BuildingBlocks.Application.Commands;

namespace Synvro.BuildingBlocks.Infrastructure.Persistence;

/// <summary>
/// FR-RLM-010 (5): the check before an erasure may be completed. Every step must be recorded as complete, and no table that is erased may still hold a row of the organization.
/// <para>The tables come from the database's catalogue, not from the steps: every one with an <c>organization_id</c>, except what is kept and what completion itself removes. The eraser sees
/// no row of a table it has no rule for, which would look like an empty table, so a table it cannot be shown to see into counts against completion.</para>
/// <para>A step whose table has rows again (a write already under way when the erasure started) is reopened, so that the next run removes them.</para>
/// </summary>
public sealed class ErasureFinalCheck(NpgsqlDataSource eraser, IEnumerable<IOrganizationErasureStep> steps) : IErasureVerifier
{
    /// <summary>Kept for good or under their own rules (data-model.md, erasure inventory).</summary>
    private static readonly string[] Kept = ["audit.audit_events", "audit.event_addresses", "audit.security_events", "organizations.organization_tombstones"];

    /// <summary>Module 001's own rows, which the completing transaction removes.</summary>
    private static readonly string[] RemovedAtCompletion =
    [
        "organizations.organization_domains", "organizations.provisioning_runs", "organizations.owner_invitations", "organizations.owner_recoveries", "organizations.erasure_steps",
    ];

    // Each table, and whether the eraser sees every row it could be asked about: it may read the column, and where row-level security applies it has a rule for reading.
    private const string Tables =
        """
        SELECT format('%I.%I', n.nspname, k.relname), n.nspname || '.' || k.relname,
               CASE WHEN NOT has_schema_privilege('synvro_eraser', n.oid, 'USAGE') THEN false
                    WHEN NOT has_column_privilege('synvro_eraser', k.oid, a.attnum, 'SELECT') THEN false
                    WHEN NOT k.relrowsecurity THEN true
                    ELSE EXISTS (SELECT 1 FROM pg_policy p JOIN pg_roles r ON r.oid = ANY (p.polroles)
                                 WHERE p.polrelid = k.oid AND r.rolname = 'synvro_eraser' AND p.polpermissive AND p.polcmd IN ('r', '*'))
               END
        FROM pg_attribute a JOIN pg_class k ON k.oid = a.attrelid JOIN pg_namespace n ON n.oid = k.relnamespace
        WHERE a.attname = 'organization_id' AND NOT a.attisdropped AND k.relkind IN ('r', 'p', 'm', 'f') AND NOT k.relispartition
          AND n.nspname NOT IN ('pg_catalog', 'information_schema') AND n.nspname !~ '^pg_(toast|temp)'
        ORDER BY 2
        """;

    private readonly IOrganizationErasureStep[] _steps = [.. steps];

    public async Task<IReadOnlyList<string>> OutstandingAsync(Guid organizationId, CancellationToken cancellationToken)
    {
        await using var connection = await eraser.OpenConnectionAsync(cancellationToken);
        var tables = new List<(string Quoted, string Name, bool Visible)>();
        await using (var command = new NpgsqlCommand(Tables, connection))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                tables.Add((reader.GetString(0), reader.GetString(1), reader.GetBoolean(2)));
            }
        }

        return await ErasureStepRecords.InTransactionAsync<IReadOnlyList<string>>(connection, organizationId, async tx =>
        {
            var outstanding = new List<string>();
            var reopen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (quoted, name, visible) in tables)
            {
                if (Kept.Contains(name) || RemovedAtCompletion.Contains(name))
                {
                    continue;
                }

                if (!visible)
                {
                    outstanding.Add($"the table {name} cannot be checked");
                    continue;
                }

                // The name comes from the catalogue, quoted by the database.
                await using var rows = new NpgsqlCommand($"SELECT EXISTS (SELECT 1 FROM {quoted} AS t WHERE t.organization_id = @o)", connection, tx);
                rows.Parameters.AddWithValue("o", organizationId);
                if ((bool)(await rows.ExecuteScalarAsync(cancellationToken))!)
                {
                    outstanding.Add($"rows remain in {name}");
                    reopen.UnionWith(_steps.Where(s => s.Tables.Any(t => t.Name == name)).Select(s => s.Name));
                }
            }

            foreach (var step in ErasureStepNames.Data.Concat([ErasureStepNames.Secrets, ErasureStepNames.Keys, ErasureStepNames.KeyRecords]))
            {
                if (reopen.Contains(step))
                {
                    await ErasureStepRecords.ReopenAsync(tx, step, organizationId, cancellationToken);
                }

                if (await ErasureStepRecords.ReadAsync(tx, step, organizationId, cancellationToken) is not { Completed: true })
                {
                    outstanding.Add($"the step {step} is not complete");
                }
            }

            return outstanding;
        }, cancellationToken);
    }
}
