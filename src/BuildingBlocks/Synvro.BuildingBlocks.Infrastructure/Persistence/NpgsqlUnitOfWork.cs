using Npgsql;
using Synvro.BuildingBlocks.Application.Commands;

namespace Synvro.BuildingBlocks.Infrastructure.Persistence;

/// <summary>The current database session of a request or job: one connection, one transaction.</summary>
public interface IDbSession
{
    NpgsqlConnection Connection { get; }

    NpgsqlTransaction Transaction { get; }

    /// <summary>
    /// New for every transaction. Whatever lasts only as long as a transaction, such as the platform role, is remembered under it: one request can run several transactions,
    /// and the driver may hand out the same transaction object again.
    /// </summary>
    Guid TransactionId { get; }
}

/// <summary>
/// Unit of work over one Npgsql transaction (ADR-002 constraints 1-2): every access runs inside an explicit transaction, and when an organization context exists
/// <c>app.organization_id</c> is set with <c>set_config(..., true)</c> (transaction-local) before anything else runs. No context means no setting: RLS then returns nothing.
/// </summary>
public sealed class NpgsqlUnitOfWork(NpgsqlDataSource dataSource, IOrganizationContextAccessor accessor) : IUnitOfWork, IDbSession, IAsyncDisposable
{
    private NpgsqlConnection? _connection;
    private NpgsqlTransaction? _transaction;

    public NpgsqlConnection Connection => _connection ?? throw new InvalidOperationException("No unit of work is active.");

    public NpgsqlTransaction Transaction => _transaction ?? throw new InvalidOperationException("No unit of work is active.");

    public Guid TransactionId { get; private set; }

    public async Task BeginAsync(CancellationToken cancellationToken)
    {
        if (_transaction is not null)
        {
            throw new InvalidOperationException("A unit of work is already active.");
        }

        _connection = await dataSource.OpenConnectionAsync(cancellationToken);
        _transaction = await _connection.BeginTransactionAsync(cancellationToken);
        TransactionId = Guid.CreateVersion7();
        if (accessor.Current is { } organization)
        {
            await using var set = new NpgsqlCommand("SELECT set_config('app.organization_id', @id, true)", _connection, _transaction);
            set.Parameters.AddWithValue("id", organization.OrganizationId.ToString());
            await set.ExecuteScalarAsync(cancellationToken);
        }
    }

    public async Task CommitAsync(CancellationToken cancellationToken)
    {
        await Transaction.CommitAsync(cancellationToken);
        await ReleaseAsync();
    }

    public async Task RollbackAsync(CancellationToken cancellationToken)
    {
        if (_transaction is not null)
        {
            await _transaction.RollbackAsync(cancellationToken);
        }

        await ReleaseAsync();
    }

    public ValueTask DisposeAsync() => ReleaseAsync();

    private async ValueTask ReleaseAsync()
    {
        if (_transaction is not null)
        {
            await _transaction.DisposeAsync();
            _transaction = null;
        }

        if (_connection is not null)
        {
            await _connection.DisposeAsync();
            _connection = null;
        }
    }
}
