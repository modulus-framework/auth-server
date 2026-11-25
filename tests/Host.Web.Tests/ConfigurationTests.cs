using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using HostFactory = Microsoft.Extensions.Hosting.Host;
using Synvro.BuildingBlocks.Infrastructure.Configuration;

namespace Synvro.Host.Web.Tests;

public sealed class DatabaseOptions
{
    [Required]
    public string ConnectionString { get; set; } = string.Empty;

    [Range(1, 65535)]
    public int Port { get; set; } = 5432;

    public string? Password { get; set; }
}

public class ConfigurationTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("synvro-config").FullName;
    private readonly List<string> _envKeys = [];

    public void Dispose()
    {
        foreach (var key in _envKeys)
        {
            Environment.SetEnvironmentVariable(key, null);
        }

        Directory.Delete(_dir, recursive: true);
        GC.SuppressFinalize(this);
    }

    private string WriteJson(string name, string json)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, json);
        return path;
    }

    private void SetEnv(string key, string value)
    {
        Environment.SetEnvironmentVariable(key, value);
        _envKeys.Add(key);
    }

    private sealed class FakeResolver(Dictionary<string, string> secrets) : ISecretResolver
    {
        public Task<string> ResolveAsync(string reference, CancellationToken cancellationToken) =>
            secrets.TryGetValue(reference, out var v) ? Task.FromResult(v) : throw new KeyNotFoundException("no such secret");
    }

    // --- AS-FND-06 (layering): defaults -> file -> environment -> OpenBao references, later layers win.
    [Fact]
    [Trait("FR", "FR-FND-005")]
    [Trait("AS", "AS-FND-06")]
    public async Task Layers_apply_in_order_defaults_then_file_then_environment()
    {
        var file = WriteJson("appsettings.json", """{ "App": { "Name": "from-file", "Region": "file-region" } }""");
        SetEnv("SYNVROLAYER_App__Name", "from-env");
        var defaults = new Dictionary<string, string?> { ["App:Name"] = "from-default", ["App:Region"] = "default-region", ["App:Only"] = "default-only" };

        var config = await ConfigurationLoader.LoadAsync(defaults, [file], "SYNVROLAYER_", resolver: null, CancellationToken.None);

        Assert.Equal("from-env", config["App:Name"]);
        Assert.Equal("file-region", config["App:Region"]);
        Assert.Equal("default-only", config["App:Only"]);
    }

    [Fact]
    [Trait("FR", "FR-FND-005")]
    [Trait("AS", "AS-FND-06")]
    public async Task OpenBao_references_are_resolved_last_and_replace_the_reference()
    {
        var file = WriteJson("appsettings.json", """{ "Database": { "Password": "bao://secret/synvro#db_password" } }""");
        var resolver = new FakeResolver(new() { ["bao://secret/synvro#db_password"] = "s3cr3t-value" });

        var config = await ConfigurationLoader.LoadAsync(new Dictionary<string, string?>(), [file], "SYNVROX_", resolver, CancellationToken.None);

        Assert.Equal("s3cr3t-value", config["Database:Password"]);
    }

    [Fact]
    [Trait("FR", "FR-FND-005")]
    [Trait("AS", "AS-FND-06")]
    public async Task A_plaintext_secret_in_a_file_is_rejected_naming_the_setting_but_not_the_value()
    {
        var file = WriteJson("appsettings.json", """{ "Database": { "Password": "hunter2" } }""");

        var ex = await Assert.ThrowsAsync<ConfigurationException>(() =>
            ConfigurationLoader.LoadAsync(new Dictionary<string, string?>(), [file], "SYNVROX_", null, CancellationToken.None));

        Assert.Contains("Database:Password", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("FR", "FR-FND-005")]
    [Trait("AS", "AS-FND-06")]
    public async Task A_connection_string_with_an_inline_password_in_a_file_is_rejected()
    {
        var file = WriteJson("appsettings.json", """{ "ConnectionStrings": { "Postgres": "Host=db;Username=u;Password=hunter2;Database=d" } }""");

        var ex = await Assert.ThrowsAsync<ConfigurationException>(() =>
            ConfigurationLoader.LoadAsync(new Dictionary<string, string?>(), [file], "SYNVROX_", null, CancellationToken.None));

        Assert.Contains("ConnectionStrings:Postgres", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("FR", "FR-FND-005")]
    [Trait("AS", "AS-FND-06")]
    public async Task Secrets_may_come_from_the_environment()
    {
        SetEnv("SYNVROENV_Database__Password", "from-environment");

        var config = await ConfigurationLoader.LoadAsync(new Dictionary<string, string?>(), [], "SYNVROENV_", null, CancellationToken.None);

        Assert.Equal("from-environment", config["Database:Password"]);
    }

    [Fact]
    [Trait("FR", "FR-FND-005")]
    [Trait("AS", "AS-FND-06")]
    public async Task An_unresolvable_reference_fails_fast_naming_the_setting_without_secret_text()
    {
        var file = WriteJson("appsettings.json", """{ "Database": { "Password": "bao://secret/synvro#missing" } }""");

        var ex = await Assert.ThrowsAsync<ConfigurationException>(() =>
            ConfigurationLoader.LoadAsync(new Dictionary<string, string?>(), [file], "SYNVROX_", new FakeResolver([]), CancellationToken.None));

        Assert.Contains("Database:Password", ex.Message, StringComparison.Ordinal);
    }

    // --- AS-FND-06: a required setting missing or invalid -> the host fails fast naming the setting, exposing no secret values.
    [Fact]
    [Trait("FR", "FR-FND-005")]
    [Trait("AS", "AS-FND-06")]
    public async Task Host_start_fails_fast_naming_the_missing_or_invalid_setting_and_no_secret()
    {
        var settings = new Dictionary<string, string?> { ["Database:Port"] = "0", ["Database:Password"] = "hunter2" };
        var builder = HostFactory.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(settings);
        builder.Services.AddValidatedOptions<DatabaseOptions>("Database");

        using var host = builder.Build();
        var ex = await Assert.ThrowsAsync<OptionsStartupException>(() => host.StartAsync());

        Assert.Contains("Database:ConnectionString", ex.Message, StringComparison.Ordinal);
        Assert.Contains("Database:Port", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("FR", "FR-FND-005")]
    [Trait("AS", "AS-FND-06")]
    public async Task Valid_options_start_normally()
    {
        var builder = HostFactory.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Database:ConnectionString"] = "x", ["Database:Port"] = "5432" });
        builder.Services.AddValidatedOptions<DatabaseOptions>("Database");

        using var host = builder.Build();
        await host.StartAsync();

        Assert.Equal(5432, host.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<DatabaseOptions>>().Value.Port);
    }

    [Fact]
    [Trait("FR", "FR-FND-005")]
    [Trait("AS", "AS-FND-06")]
    public async Task OpenBao_resolver_reads_a_KV_v2_secret_by_reference()
    {
        var handler = new RecordingHandler("""{ "data": { "data": { "db_password": "from-bao" } } }""");
        var resolver = new OpenBaoSecretResolver(new HttpClient(handler) { BaseAddress = new Uri("http://openbao.test") }, () => "test-token");

        var value = await resolver.ResolveAsync("bao://secret/synvro#db_password", CancellationToken.None);

        Assert.Equal("from-bao", value);
        Assert.Equal("/v1/secret/data/synvro", handler.LastPath);
        Assert.Equal("test-token", handler.LastToken);
    }

    private sealed class RecordingHandler(string body) : HttpMessageHandler
    {
        public string? LastPath { get; private set; }

        public string? LastToken { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastPath = request.RequestUri!.AbsolutePath;
            LastToken = request.Headers.TryGetValues("X-Vault-Token", out var v) ? v.Single() : null;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }
}
