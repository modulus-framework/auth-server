using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.Modules.PlatformBootstrap.Application.FeatureFlags;
using Synvro.Modules.PlatformBootstrap.Contracts;
using Synvro.Modules.PlatformBootstrap.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary><c>platform.feature_flags</c> (FR-API-006, AS-API-08): platform scope only, and every instance reads what was last committed.</summary>
[Collection("postgres")]
public class FeatureFlagStoreTests(PostgresFixture pg)
{
    private sealed class UtcClock : IClock
    {
        public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
    }

    private sealed class SystemTestActor : ICurrentActor
    {
        public EventActor Actor { get; } = new("system", null);
    }

    private sealed class Correlation : ICorrelationContext
    {
        public string Id => "it-flags";
    }

    private ServiceProvider Instance()
    {
        var s = new ServiceCollection();
        s.AddLogging();
        s.AddSynvroCommands();
        s.AddSynvroPersistence(pg.AppConnectionString);
        s.AddSingleton<IClock, UtcClock>();
        s.AddSingleton<ICurrentActor, SystemTestActor>();
        s.AddSingleton<ICorrelationContext, Correlation>();
        s.AddScoped<IFeatureFlagStore, PostgresFeatureFlagStore>();
        return s.BuildServiceProvider();
    }

    private static async Task<T> InTransactionAsync<T>(ServiceProvider sp, Func<IFeatureFlagStore, Task<T>> action)
    {
        await using var scope = sp.CreateAsyncScope();
        var uow = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
        await uow.BeginAsync(default);
        var result = await action(scope.ServiceProvider.GetRequiredService<IFeatureFlagStore>());
        await uow.CommitAsync(default);
        return result;
    }

    private static Task<bool> ReplaceAsync(ServiceProvider sp, params FeatureFlagDto[] flags) =>
        InTransactionAsync(sp, async store =>
        {
            await store.ReplaceAsync(flags, Guid.CreateVersion7(), default);
            return true;
        });

    private static Task<IReadOnlyList<FeatureFlagDto>> ListAsync(ServiceProvider sp) => InTransactionAsync(sp, store => store.ListAsync(null, 200, default));

    private async Task<object?> ScalarAsync(string sql)
    {
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        return await cmd.ExecuteScalarAsync();
    }

    [Fact]
    [Trait("FR", "FR-API-006")]
    [Trait("AS", "AS-API-08")]
    public async Task Another_instance_reads_a_change_at_once_and_an_unchanged_flag_keeps_its_time()
    {
        await using var first = Instance();
        await using var second = Instance();
        await ReplaceAsync(first, new FeatureFlagDto("a", true, "one"), new FeatureFlagDto("b", false), new FeatureFlagDto("gone", true));
        var stamped = await ScalarAsync("SELECT updated_at FROM platform.feature_flags WHERE key = 'a'");
        Assert.Equal(3, (await ListAsync(second)).Count);

        await ReplaceAsync(first, new FeatureFlagDto("b", true), new FeatureFlagDto("a", true, "one"));

        var seen = await ListAsync(second);
        Assert.Equal([new FeatureFlagDto("a", true, "one"), new FeatureFlagDto("b", true)], seen);
        Assert.Equal(stamped, await ScalarAsync("SELECT updated_at FROM platform.feature_flags WHERE key = 'a'"));
    }

    [Fact]
    [Trait("FR", "FR-API-006")]
    public async Task The_application_role_has_no_access_of_its_own()
    {
        Assert.Equal(false, await ScalarAsync("SELECT has_table_privilege('synvro_app', 'platform.feature_flags', 'SELECT, INSERT, UPDATE, DELETE')"));
    }
}
