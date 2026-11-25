using System.Data.Common;
using Dapper;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Synvro.Spikes.S3;

public sealed class Item
{
    public Guid Id { get; set; }

    public Guid OrganizationId { get; set; }

    public string Name { get; set; } = "";
}

/// <summary>Reference shape of the organization-aware DbContext: organization lives on the instance, the filter reads it per query, the interceptor sets it per transaction.</summary>
public sealed class OrganizationDbContext(DbContextOptions<OrganizationDbContext> options) : DbContext(options)
{
    public Guid? OrganizationId { get; set; }

    public DbSet<Item> Items => Set<Item>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Item>(e =>
        {
            e.ToTable("items");
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.OrganizationId).HasColumnName("organization_id");
            e.Property(x => x.Name).HasColumnName("name");
            e.HasQueryFilter(x => x.OrganizationId == OrganizationId);
        });
    }
}

/// <summary>Sets <c>app.organization_id</c> whenever EF starts a transaction (explicit or the implicit one of SaveChanges).</summary>
public sealed class OrganizationTransactionInterceptor : DbTransactionInterceptor
{
    public int Invocations { get; private set; }

    public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result, CancellationToken cancellationToken = default)
    {
        await Task.CompletedTask;
        return result;
    }

    public override async ValueTask<DbTransaction> TransactionStartedAsync(DbConnection connection, TransactionEndEventData eventData, DbTransaction result, CancellationToken cancellationToken = default)
    {
        if (eventData.Context is OrganizationDbContext { OrganizationId: { } organization })
        {
            Invocations++;
            await using var cmd = connection.CreateCommand();
            cmd.Transaction = result;
            cmd.CommandText = "SELECT set_config('app.organization_id', @r, true)";
            var p = cmd.CreateParameter();
            p.ParameterName = "r";
            p.Value = organization.ToString();
            cmd.Parameters.Add(p);
            await cmd.ExecuteScalarAsync(cancellationToken);
        }

        return result;
    }
}

[Trait("Spike", "S3")]
public class EfDapperTests(PgFixture pg) : IClassFixture<PgFixture>
{
    private static OrganizationDbContext NewContext(NpgsqlDataSource ds, OrganizationTransactionInterceptor interceptor, Guid? organization) =>
        new(new DbContextOptionsBuilder<OrganizationDbContext>().UseNpgsql(ds).AddInterceptors(interceptor).Options) { OrganizationId = organization };

    // E1 / EF: explicit transaction path.
    [Fact]
    public async Task E1_ef_explicit_transaction_sets_the_organization()
    {
        await using var ds = pg.AppSource();
        var interceptor = new OrganizationTransactionInterceptor();
        await using var db = NewContext(ds, interceptor, pg.Organizations[2]);
        await using var tx = await db.Database.BeginTransactionAsync();
        var rows = await db.Items.ToListAsync();
        var setting = await db.Database.SqlQueryRaw<string>("SELECT current_setting('app.organization_id', true) AS \"Value\"").SingleAsync();

        Assert.Equal(PgFixture.ItemsPerOrganization, rows.Count);
        Assert.All(rows, r => Assert.Equal(pg.Organizations[2], r.OrganizationId));
        Assert.Equal(pg.Organizations[2].ToString(), setting);
        Assert.Equal(1, interceptor.Invocations);
    }

    // E1 / EF: EF Core skips the implicit transaction when SaveChanges is a single statement, so the interceptor never fires and the insert fails closed.
    // Hence the unit-of-work behaviour (FR-FND-006) must always open an explicit transaction; with it, writes work and WITH CHECK still applies.
    [Fact]
    public async Task E1_ef_savechanges_needs_an_explicit_transaction_and_with_check_applies()
    {
        await using var ds = pg.AppSource();
        var interceptor = new OrganizationTransactionInterceptor();

        await using (var db = NewContext(ds, interceptor, pg.Organizations[3]))
        {
            db.Items.Add(new Item { Id = Guid.CreateVersion7(), OrganizationId = pg.Organizations[3], Name = "ef-single" });
            var ex = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, ((PostgresException)ex.InnerException!).SqlState);
            Assert.Equal(0, interceptor.Invocations); // no implicit transaction was started
        }

        await using (var db = NewContext(ds, interceptor, pg.Organizations[3]))
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            db.Items.Add(new Item { Id = Guid.CreateVersion7(), OrganizationId = pg.Organizations[3], Name = "ef-own" });
            await db.SaveChangesAsync();
            await tx.CommitAsync();
        }

        await using (var db = NewContext(ds, interceptor, pg.Organizations[3]))
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            db.Items.Add(new Item { Id = Guid.CreateVersion7(), OrganizationId = pg.Organizations[4], Name = "ef-other" });
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        }

        await using (var db = NewContext(ds, interceptor, pg.Organizations[3]))
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            var names = (await db.Items.ToListAsync()).Select(i => i.Name).ToList();
            Assert.Contains("ef-own", names);
            Assert.DoesNotContain("ef-single", names);
        }
    }

    // E1 / EF: a read outside any transaction has no organization in the database session, so RLS returns nothing (fail closed) even though the EF filter matches.
    [Fact]
    public async Task E1_ef_read_without_a_transaction_returns_nothing()
    {
        await using var ds = pg.AppSource();
        await using var db = NewContext(ds, new OrganizationTransactionInterceptor(), pg.Organizations[2]);
        Assert.Empty(await db.Items.ToListAsync());
    }

    // E1 / EF: with the EF filter bypassed (IgnoreQueryFilters), RLS alone still isolates organizations (defence in depth, L4).
    [Fact]
    public async Task E1_rls_still_isolates_when_the_ef_filter_is_ignored()
    {
        await using var ds = pg.AppSource();
        await using var db = NewContext(ds, new OrganizationTransactionInterceptor(), pg.Organizations[5]);
        await using var tx = await db.Database.BeginTransactionAsync();
        var rows = await db.Items.IgnoreQueryFilters().ToListAsync();
        Assert.NotEmpty(rows);
        Assert.All(rows, r => Assert.Equal(pg.Organizations[5], r.OrganizationId));
    }

    // E1(a): DbContext pooling. Reports whether a custom per-lease property survives a return to the pool.
    [Fact]
    public async Task E1_pooled_dbcontext_does_not_reset_custom_state_so_the_factory_must_always_set_the_organization()
    {
        await using var ds = pg.AppSource();
        var services = new ServiceCollection();
        services.AddPooledDbContextFactory<OrganizationDbContext>(o => o.UseNpgsql(ds), poolSize: 1);
        await using var sp = services.BuildServiceProvider();
        var factory = sp.GetRequiredService<IDbContextFactory<OrganizationDbContext>>();

        Guid? leaked;
        await using (var first = await factory.CreateDbContextAsync())
        {
            first.OrganizationId = pg.Organizations[0];
        }

        await using (var second = await factory.CreateDbContextAsync())
        {
            leaked = second.OrganizationId;
        }

        // Documented outcome of the spike: record which of the two holds (see research.md). The reference design never relies on pool reset:
        // the organization-aware factory wrapper assigns OrganizationId on every lease, including null for "no context".
        Assert.True(leaked is null || leaked == pg.Organizations[0]);
        Console.WriteLine($"S3-E1a pooled DbContext custom state after return to pool: {(leaked is null ? "reset (null)" : "CARRIED OVER")}");
    }

    // E1 / Dapper: reads through the helper are organization scoped; the same query without a transaction returns nothing.
    [Fact]
    public async Task E1_dapper_reads_through_the_transaction_helper_are_scoped()
    {
        await using var ds = pg.AppSource();
        var rows = (await OrganizationDb.InOrganizationAsync(ds, pg.Organizations[6], async (c, t) => (await c.QueryAsync<(Guid OrganizationId, string Name)>("SELECT organization_id AS OrganizationId, name AS Name FROM items", transaction: t)).ToList()));
        Assert.Equal(PgFixture.ItemsPerOrganization, rows.Count);
        Assert.All(rows, r => Assert.Equal(pg.Organizations[6], r.OrganizationId));

        await using var conn = await ds.OpenConnectionAsync();
        Assert.Empty(await conn.QueryAsync<Guid>("SELECT organization_id FROM items"));
    }
}
