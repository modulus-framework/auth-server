using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.Modules.KeyLifecycle.Infrastructure;
using Synvro.Modules.OrganizationTenancy.Application.Erasure;
using Synvro.Modules.OrganizationTenancy.Infrastructure;
using Synvro.Modules.OrganizationTenancy.Infrastructure.Resolution;

namespace Synvro.Isolation.Tests;

/// <summary>FR-RLM-010: the operator destroys the secrets and keys in a real OpenBao, and only then can the erasure be completed (AS-RLM-39, AS-RLM-40).</summary>
public partial class ErasureDataTests
{
    private static readonly string[] SecretNames = ["account-portal-client", "console-client"];

    private HttpClient Bao(HttpMessageHandler? handler = null)
    {
        var client = handler is null ? new HttpClient() : new HttpClient(handler);
        client.BaseAddress = new Uri(pg.OpenBaoAddress + "/");
        return client;
    }

    private async Task<(HttpStatusCode Status, string Body)> BaoAsync(HttpMethod method, string path, string? json = null, string token = PostgresFixture.OpenBaoToken)
    {
        using var client = Bao();
        using var request = new HttpRequestMessage(method, "v1/" + path);
        request.Headers.Add("X-Vault-Token", token);
        if (json is not null)
        {
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        using var response = await client.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private static IReadOnlyList<string> SecretPaths(Guid organization) =>
        [.. SecretNames.Select(n => $"organizations/{organization:D}/{n}"), $"synvro/organizations/{organization:D}/smtp"];

    /// <summary>The secrets of an organization and its Transit keys: one with a record and one without, as a creation under way at the start of an erasure leaves it.</summary>
    private async Task<(string Recorded, string Unrecorded)> StockOpenBaoAsync(Guid organization)
    {
        await BaoAsync(HttpMethod.Post, "sys/mounts/transit", """{"type":"transit"}"""); // 400 once it is mounted
        foreach (var path in SecretPaths(organization))
        {
            Assert.Equal(HttpStatusCode.OK, (await BaoAsync(HttpMethod.Post, "secret/data/" + path, """{"data":{"client_secret":"sentinel-secret-value"}}""")).Status);
        }

        var keys = ($"{organization:N}-recorded", $"{organization:N}-unrecorded");
        foreach (var name in new[] { keys.Item1, keys.Item2 })
        {
            Assert.True((await BaoAsync(HttpMethod.Post, "transit/keys/" + name, """{"type":"ecdsa-p256"}""")).Status is HttpStatusCode.OK or HttpStatusCode.NoContent);
        }

        await SqlAsync($"UPDATE keys.key_versions SET vault_ref = '{keys.Item1}' WHERE organization_id = @o", organization);
        return keys;
    }

    private async Task<bool> ExistsAsync(string path) => (await BaoAsync(HttpMethod.Get, path)).Status == HttpStatusCode.OK;

    private async Task AssertOpenBaoUntouchedAsync(Guid organization, (string Recorded, string Unrecorded) keys)
    {
        foreach (var path in SecretPaths(organization))
        {
            Assert.True(await ExistsAsync("secret/data/" + path), path);
        }

        Assert.True(await ExistsAsync("transit/keys/" + keys.Recorded));
        Assert.True(await ExistsAsync("transit/keys/" + keys.Unrecorded));
    }

    /// <summary>A seeded organization with one key record. The record is written before the start, because afterwards the database refuses it.</summary>
    private async Task<Guid> WithKeyAsync()
    {
        var id = await SeededAsync();
        await SqlAsync(KeyRow, id);
        await SqlAsync("INSERT INTO keys.key_events (id, organization_id, kid, event, at) VALUES (gen_random_uuid(), @o, 'k', 'generated', now())", id);
        return id;
    }

    private async Task<OpenBaoErasureResult> DestroyAsync(Guid organization, bool acceptMissingKeys = false, string token = PostgresFixture.OpenBaoToken, HttpMessageHandler? handler = null)
    {
        await using var eraser = Eraser();
        using var client = Bao(handler);
        return await new OpenBaoErasure(eraser, client, new OpenBaoErasureOptions(token), new TestClock()).RunAsync(organization, acceptMissingKeys, default);
    }

    private async Task<List<string>> RecordedStepsAsync(Guid organization) =>
        [.. (await RowsAsync("organizations.erasure_steps", organization)).Select(r => JsonNode.Parse(r)!).Where(r => r["completed_at"] is not null).Select(r => (string)r["step"]!)];

    private sealed class SystemActor : ICurrentActor
    {
        public EventActor Actor { get; } = new("system", null);
    }

    private sealed class ItCorrelation : ICorrelationContext
    {
        public string Id => "it-erasure";
    }

    private async Task<Result<ErasureCompletion>> CompleteAsync(Guid organization)
    {
        await using var eraser = Eraser();
        var services = new ServiceCollection();
        services.AddSynvroCommands();
        services.AddSynvroPersistence(pg.AppConnectionString);
        services.AddOrganizationTenancy();
        services.AddSingleton<IErasureVerifier>(new ErasureFinalCheck(eraser, [.. Steps, KeyRecordsErasure.Step]));
        services.AddSingleton<ICurrentActor, SystemActor>();
        services.AddSingleton<ICorrelationContext, ItCorrelation>();
        services.AddSingleton<IClock, TestClock>();
        services.AddSingleton<IIdempotencyStore, InMemoryIdempotencyStore>();
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ICommandBus>().SendAsync(new CompleteErasureCommand(organization));
    }

    private async Task<ErasureStepResult> EraseKeyRecordsAsync(Guid organization)
    {
        await using var eraser = Eraser();
        return await new ErasureStepRunner(eraser, new TestClock(), 1).RunAsync(KeyRecordsErasure.Step, organization, default);
    }

    private async Task<string> StatusAsync(Guid organization)
    {
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("SELECT coalesce((SELECT status FROM organizations.organizations WHERE id = @o), 'gone')", c);
        cmd.Parameters.AddWithValue("o", organization);
        return (string)(await cmd.ExecuteScalarAsync())!;
    }

    [Fact]
    public void The_data_step_names_are_those_of_the_modules_steps() =>
        Assert.Equal(Steps.Select(s => s.Name).Order(StringComparer.Ordinal), ErasureStepNames.Data.Order(StringComparer.Ordinal));

    [Fact]
    [Trait("AS", "AS-RLM-32")]
    public async Task The_operator_destroys_every_secret_and_key_of_the_organization_and_nothing_of_another()
    {
        var id = await WithKeyAsync();
        var other = await WithKeyAsync();
        var mine = await StockOpenBaoAsync(id);
        var theirs = await StockOpenBaoAsync(other);
        // A secret nobody named in advance, one level deeper.
        await BaoAsync(HttpMethod.Post, $"secret/data/organizations/{id:D}/extra/one", """{"data":{"a":"b"}}""");
        await EraseAsync(id, 500);

        var result = await DestroyAsync(id);

        Assert.Equal(new OpenBaoErasureResult(4, 2), result);
        foreach (var path in SecretPaths(id).Append($"organizations/{id:D}/extra/one"))
        {
            Assert.False(await ExistsAsync("secret/metadata/" + path), path);
        }

        Assert.False(await ExistsAsync("transit/keys/" + mine.Recorded));
        Assert.False(await ExistsAsync("transit/keys/" + mine.Unrecorded));
        await AssertOpenBaoUntouchedAsync(other, theirs);
        Assert.Contains(ErasureStepNames.Secrets, await RecordedStepsAsync(id));
        Assert.Contains(ErasureStepNames.Keys, await RecordedStepsAsync(id));

        var recorded = await RowsAsync("organizations.erasure_steps", id);
        Assert.Equal(result, await DestroyAsync(id)); // again: harmless, same answer
        Assert.Equal(recorded, await RowsAsync("organizations.erasure_steps", id));
    }

    [Fact]
    [Trait("AS", "AS-RLM-37")]
    public async Task Nothing_in_OpenBao_is_destroyed_before_every_data_step_is_complete()
    {
        var id = await WithKeyAsync();
        var keys = await StockOpenBaoAsync(id);
        await SqlAsync(Event("Pending"), id); // keeps one data step open
        await EraseAsync(id, 500);

        await Assert.ThrowsAsync<ErasureRefusedException>(() => DestroyAsync(id));

        await AssertOpenBaoUntouchedAsync(id, keys);
    }

    [Fact]
    [Trait("AS", "AS-RLM-34")]
    public async Task Nothing_in_OpenBao_is_destroyed_for_an_organization_whose_erasure_has_not_started()
    {
        var id = await SeededAsync(started: false);
        var keys = await StockOpenBaoAsync(id);

        await Assert.ThrowsAsync<ErasureRefusedException>(() => DestroyAsync(id));

        await AssertOpenBaoUntouchedAsync(id, keys);
        Assert.Empty(await RowsAsync("organizations.erasure_steps", id));
    }

    [Fact]
    [Trait("AS", "AS-RLM-39")]
    public async Task A_token_without_the_right_records_nothing_and_no_message_shows_it()
    {
        var id = await WithKeyAsync();
        var keys = await StockOpenBaoAsync(id);
        await EraseAsync(id, 500);

        var refused = await Assert.ThrowsAsync<ErasureRefusedException>(() => DestroyAsync(id, token: "wrong-operator-token-value"));

        Assert.DoesNotContain("wrong-operator-token-value", refused.ToString(), StringComparison.Ordinal);
        await AssertOpenBaoUntouchedAsync(id, keys);
        Assert.DoesNotContain(ErasureStepNames.Secrets, await RecordedStepsAsync(id));
        Assert.DoesNotContain(ErasureStepNames.Keys, await RecordedStepsAsync(id));
    }

    /// <summary>Answers success to every delete under <paramref name="part"/> without passing it on.</summary>
    private sealed class Swallowing(string part) : DelegatingHandler(new HttpClientHandler())
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            request.Method == HttpMethod.Delete && request.RequestUri!.AbsolutePath.Contains(part, StringComparison.Ordinal)
                ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent))
                : base.SendAsync(request, cancellationToken);
    }

    [Theory]
    [Trait("AS", "AS-RLM-39")]
    [InlineData("/secret/metadata/", ErasureStepNames.Secrets)]
    [InlineData("/transit/keys/", ErasureStepNames.Keys)]
    public async Task A_step_is_recorded_only_once_what_it_destroys_is_seen_to_be_gone(string deletes, string step)
    {
        var id = await WithKeyAsync();
        await StockOpenBaoAsync(id);
        await EraseAsync(id, 500);

        await Assert.ThrowsAsync<ErasureRefusedException>(() => DestroyAsync(id, handler: new Swallowing(deletes)));

        Assert.DoesNotContain(step, await RecordedStepsAsync(id));
    }

    [Fact]
    [Trait("AS", "AS-RLM-39")]
    public async Task An_OpenBao_that_holds_none_of_the_recorded_keys_is_refused_unless_the_operator_confirms()
    {
        var id = await WithKeyAsync();
        var keys = await StockOpenBaoAsync(id);
        await SqlAsync($"UPDATE keys.key_versions SET vault_ref = '{id:N}-held-elsewhere' WHERE organization_id = @o", id);
        await EraseAsync(id, 500);

        await Assert.ThrowsAsync<ErasureRefusedException>(() => DestroyAsync(id));

        await AssertOpenBaoUntouchedAsync(id, keys);
        Assert.DoesNotContain(ErasureStepNames.Keys, await RecordedStepsAsync(id));
        await DestroyAsync(id, acceptMissingKeys: true);
        Assert.Contains(ErasureStepNames.Keys, await RecordedStepsAsync(id));
    }

    [Fact]
    [Trait("AS", "AS-RLM-32")]
    public async Task A_key_record_naming_another_organizations_key_stops_the_command()
    {
        var id = await WithKeyAsync();
        var other = await WithKeyAsync();
        var keys = await StockOpenBaoAsync(id);
        var theirs = await StockOpenBaoAsync(other);
        await SqlAsync($"UPDATE keys.key_versions SET vault_ref = '{theirs.Recorded}' WHERE organization_id = @o", id);
        await EraseAsync(id, 500);

        await Assert.ThrowsAsync<ErasureRefusedException>(() => DestroyAsync(id, acceptMissingKeys: true));

        await AssertOpenBaoUntouchedAsync(id, keys);
        await AssertOpenBaoUntouchedAsync(other, theirs);
    }

    [Fact]
    [Trait("AS", "AS-RLM-39")]
    public async Task Until_the_keys_are_destroyed_the_key_records_stay_and_the_organization_is_not_deleted()
    {
        var id = await WithKeyAsync();
        await EraseAsync(id, 500);

        var records = await EraseKeyRecordsAsync(id);
        var completion = await CompleteAsync(id);

        Assert.False(records.Completed);
        Assert.NotEmpty(await RowsAsync("keys.key_versions", id));
        Assert.NotEmpty(await RowsAsync("keys.key_events", id));
        Assert.True(completion.IsFailure);
        Assert.Equal("organization.erasure_incomplete", completion.Error.Code);
        Assert.Contains(ErasureStepNames.Keys, completion.Error.Message, StringComparison.Ordinal);
        Assert.Equal("PendingDeletion", await StatusAsync(id));
        Assert.Empty(await RowsAsync("organizations.organization_tombstones", id));
    }

    [Fact]
    [Trait("AS", "AS-RLM-40")]
    public async Task A_completed_erasure_leaves_a_tombstone_a_verifiable_chain_and_no_secret_or_address()
    {
        var id = await WithKeyAsync();
        await StockOpenBaoAsync(id);
        await EraseAsync(id, 500);
        await DestroyAsync(id);
        Assert.True((await EraseKeyRecordsAsync(id)).Completed);
        var host = await TextAsync("SELECT primary_hostname FROM organizations.organizations WHERE id = @o", id);

        var completion = await CompleteAsync(id);

        Assert.True(completion.IsSuccess, completion.IsFailure ? completion.Error.Message : null);
        Assert.Equal("gone", await StatusAsync(id));
        foreach (var table in Named.Concat(ErasedAtCompletion))
        {
            Assert.True(table == "core.outbox_messages" || (await RowsAsync(table, id)).Count == 0, table);
        }

        Assert.Contains("organization.deleted", Assert.Single(await RowsAsync("core.outbox_messages", id), r => r.Contains("organization.deleted", StringComparison.Ordinal)), StringComparison.Ordinal);
        Assert.Single(await RowsAsync("organizations.organization_tombstones", id));
        Assert.Null(await new PostgresOrganizationDirectory(pg.App).FindByHostnameAsync(host, default));
        Assert.Equal("0", await TextAsync("SELECT count(*)::text FROM audit.verify_chain(@o::text)", id));

        // One platform record per completed step, with what it removed, and one for the completion.
        var steps = await TextAsync(
            "SELECT string_agg((data_jsonb->>'step') || '=' || (data_jsonb->>'items'), ',' ORDER BY data_jsonb->>'step') FROM audit.audit_events WHERE organization_id IS NULL AND target_id = @o::text AND action = 'organization.erasure.step_completed'", id);
        var counted = steps.Split(',').Select(s => s.Split('=')).ToDictionary(s => s[0], s => long.Parse(s[1], System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(ErasureStepNames.Data.Concat([ErasureStepNames.Secrets, ErasureStepNames.Keys, ErasureStepNames.KeyRecords]).Order(StringComparer.Ordinal), counted.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(3, counted[ErasureStepNames.Secrets]);
        Assert.Equal(2, counted[ErasureStepNames.Keys]);
        Assert.Equal(2, counted[ErasureStepNames.KeyRecords]);
        Assert.Equal("1", await TextAsync("SELECT count(*)::text FROM audit.audit_events WHERE organization_id IS NULL AND target_id = @o::text AND action = 'organization.erasure.complete'", id));

        var written = await TextAsync(
            """
            SELECT coalesce(string_agg(t, ' '), '') FROM (
              SELECT to_jsonb(a)::text AS t FROM audit.audit_events a WHERE a.target_id = @o::text OR a.organization_id = @o
              UNION ALL SELECT m.payload::text FROM core.outbox_messages m WHERE m.organization_id = @o OR m.payload::text LIKE '%' || @o::text || '%') x
            """, id);
        foreach (var forbidden in new[] { "example.test", "sentinel-secret-value", "Erasable" })
        {
            Assert.DoesNotContain(forbidden, written, StringComparison.Ordinal);
        }
    }

    [Fact]
    [Trait("AS", "AS-RLM-37")]
    public async Task A_row_that_appeared_after_its_step_stops_the_completion_and_is_removed_by_the_next_run()
    {
        var id = await WithKeyAsync();
        await StockOpenBaoAsync(id);
        await EraseAsync(id, 500);
        await DestroyAsync(id);
        await EraseKeyRecordsAsync(id);
        // As a write already under way when the erasure started would leave it.
        await SqlAsync("INSERT INTO users.users (id, organization_id, username, status) VALUES (gen_random_uuid(), @o, 'late', 'Active')", id);

        var refused = await CompleteAsync(id);

        Assert.Equal("organization.erasure_incomplete", refused.Error.Code);
        Assert.Contains("users.users", refused.Error.Message, StringComparison.Ordinal);
        Assert.Equal("PendingDeletion", await StatusAsync(id));
        Assert.DoesNotContain("users", await RecordedStepsAsync(id));
        await EraseAsync(id, 500);
        Assert.Empty(await RowsAsync("users.users", id));
        var completion = await CompleteAsync(id);
        Assert.True(completion.IsSuccess, completion.IsFailure ? completion.Error.Message : null);
    }

    /// <summary>A table the eraser has no rule for would look empty to it, so the check refuses what it cannot see.</summary>
    [Theory]
    [Trait("AS", "AS-RLM-33")]
    [InlineData("")]
    [InlineData("GRANT USAGE ON SCHEMA it_unchecked TO synvro_eraser; GRANT SELECT ON it_unchecked.forgotten TO synvro_eraser; ALTER TABLE it_unchecked.forgotten ENABLE ROW LEVEL SECURITY;")]
    public async Task A_table_the_final_check_cannot_see_into_stops_the_completion(string grants)
    {
        var id = await WithKeyAsync();
        await StockOpenBaoAsync(id);
        await EraseAsync(id, 500);
        await DestroyAsync(id);
        await EraseKeyRecordsAsync(id);
        await SqlAsync("CREATE SCHEMA it_unchecked; CREATE TABLE it_unchecked.forgotten (organization_id uuid NOT NULL)", id);
        try
        {
            if (grants.Length > 0)
            {
                await SqlAsync(grants, id);
            }

            var refused = await CompleteAsync(id);

            Assert.True(refused.IsFailure);
            Assert.Contains("it_unchecked.forgotten", refused.Error.Message, StringComparison.Ordinal);
            Assert.Equal("PendingDeletion", await StatusAsync(id));
        }
        finally
        {
            await SqlAsync("DROP SCHEMA it_unchecked CASCADE", id);
        }
    }

    private async Task<string> TextAsync(string sql, Guid organization)
    {
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        cmd.Parameters.AddWithValue("o", organization);
        return Convert.ToString(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture)!;
    }
}
