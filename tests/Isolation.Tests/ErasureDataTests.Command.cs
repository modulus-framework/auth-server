using Microsoft.Extensions.Configuration;
using Npgsql;
using Synvro.Modules.KeyLifecycle.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>FR-RLM-010 (4): the operator's command of the Worker image. It uses the token the operator gives it and never the Worker's own sign-in.</summary>
public partial class ErasureDataTests
{
    private IConfiguration CommandSettings(string? operatorToken = PostgresFixture.OpenBaoToken, string? eraser = "default") =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Database:EraserConnectionString"] = eraser == "default"
                ? new NpgsqlConnectionStringBuilder(pg.AdminConnectionString) { Options = "-c role=synvro_eraser", MaxPoolSize = 2 }.ConnectionString
                : eraser,
            ["OpenBao:Address"] = pg.OpenBaoAddress,
            // What the Worker itself is configured with: here a token that could do everything, which the command must not touch.
            ["OpenBao:Token"] = PostgresFixture.OpenBaoToken,
            ["Organizations:Erasure:OperatorToken"] = operatorToken,
        }).Build();

    private static async Task<(int Code, string Text)> RunCommandAsync(IConfiguration settings, params string[] arguments)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var code = await EraseSecretsCli.RunAsync(arguments, settings, output, error, default);
        return (code, output.ToString() + error);
    }

    [Fact]
    [Trait("AS", "AS-RLM-39")]
    public async Task The_command_destroys_and_reports_counts_without_showing_a_token_or_a_secret()
    {
        var id = await WithKeyAsync();
        var keys = await StockOpenBaoAsync(id);
        await EraseAsync(id, 500);

        var (code, text) = await RunCommandAsync(CommandSettings(), id.ToString());

        Assert.True(code == 0, text);
        Assert.Contains("3 secrets", text, StringComparison.Ordinal);
        Assert.Contains("2 keys", text, StringComparison.Ordinal);
        Assert.DoesNotContain(PostgresFixture.OpenBaoToken, text, StringComparison.Ordinal);
        Assert.DoesNotContain("sentinel-secret-value", text, StringComparison.Ordinal);
        Assert.False(await ExistsAsync("transit/keys/" + keys.Recorded));
    }

    [Fact]
    [Trait("AS", "AS-RLM-39")]
    public async Task Without_an_operator_token_the_command_does_nothing_although_the_worker_has_a_sign_in()
    {
        var id = await WithKeyAsync();
        var keys = await StockOpenBaoAsync(id);
        await EraseAsync(id, 500);

        var (code, text) = await RunCommandAsync(CommandSettings(operatorToken: null), id.ToString());

        Assert.Equal(2, code);
        Assert.Contains("Organizations:Erasure:OperatorToken", text, StringComparison.Ordinal);
        await AssertOpenBaoUntouchedAsync(id, keys);
    }

    [Theory]
    [Trait("AS", "AS-RLM-39")]
    [InlineData()]
    [InlineData("not-an-id")]
    [InlineData("0190c9a0-0000-7000-8000-000000000001", "--force")]
    public async Task Wrong_arguments_show_the_usage_and_do_nothing(params string[] arguments)
    {
        var (code, text) = await RunCommandAsync(CommandSettings(), arguments);

        Assert.Equal(2, code);
        Assert.Contains("erase-secrets <organization-id>", text, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("AS", "AS-RLM-39")]
    public async Task A_refusal_ends_with_its_reason_and_the_confirmation_is_a_flag()
    {
        var id = await WithKeyAsync();
        await StockOpenBaoAsync(id);
        await SqlAsync($"UPDATE keys.key_versions SET vault_ref = '{id:N}-held-elsewhere' WHERE organization_id = @o", id);
        await EraseAsync(id, 500);

        var (refused, why) = await RunCommandAsync(CommandSettings(), id.ToString());
        var (confirmed, text) = await RunCommandAsync(CommandSettings(), id.ToString(), "--keys-already-destroyed");

        Assert.Equal(1, refused);
        Assert.Contains("none of the organization's recorded keys", why, StringComparison.Ordinal);
        Assert.True(confirmed == 0, text);
    }

    [Fact]
    [Trait("AS", "AS-RLM-39")]
    public async Task A_database_that_cannot_be_reached_ends_without_showing_the_password()
    {
        var (code, text) = await RunCommandAsync(
            CommandSettings(eraser: "Host=127.0.0.1;Port=1;Database=x;Username=synvro_eraser;Password=sentinel-db-password;Timeout=2"), Guid.CreateVersion7().ToString());

        Assert.Equal(1, code);
        Assert.DoesNotContain("sentinel-db-password", text, StringComparison.Ordinal);
    }
}
