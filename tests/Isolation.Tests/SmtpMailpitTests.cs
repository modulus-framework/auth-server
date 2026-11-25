using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Synvro.Modules.Notifications.Application;
using Synvro.Modules.Notifications.Contracts;
using Synvro.Modules.Notifications.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>Real SMTP delivery (T007, FR-NTF-001/002): the production <see cref="SmtpNotificationChannel"/> talks to a real server (Mailpit in a container) and the message arrives intact.</summary>
[Trait("Category", "Isolation")]
public sealed class SmtpMailpitTests : IAsyncLifetime
{
    private readonly string _cli = File.Exists("/usr/bin/podman") ? "podman" : "docker";
    private readonly string _name = "synvro-mailpit-" + Guid.NewGuid().ToString("N")[..8];
    private int _smtp;
    private Uri _api = null!;

    private sealed class NoOverrides : IEmailSettingsStore
    {
        public Task<EmailSettings?> FindEnabledAsync(Guid organizationId, CancellationToken cancellationToken) => Task.FromResult<EmailSettings?>(null);
    }

    public async Task InitializeAsync()
    {
        await RunAsync($"run -d --name {_name} -p 127.0.0.1::1025 -p 127.0.0.1::8025 docker.io/axllent/mailpit:v1.21");
        _smtp = int.Parse((await RunAsync($"port {_name} 1025/tcp")).Trim().Split('\n')[0].Split(':')[^1], System.Globalization.CultureInfo.InvariantCulture);
        var web = (await RunAsync($"port {_name} 8025/tcp")).Trim().Split('\n')[0].Split(':')[^1];
        _api = new Uri($"http://127.0.0.1:{web}/");
        using var http = new HttpClient();
        for (var i = 0; i < 100; i++)
        {
            try
            {
                if ((await http.GetAsync(new Uri(_api, "api/v1/messages"))).IsSuccessStatusCode)
                {
                    return;
                }
            }
            catch (HttpRequestException)
            {
            }

            await Task.Delay(100);
        }

        throw new InvalidOperationException("Mailpit did not start.");
    }

    public async Task DisposeAsync() => await RunAsync($"rm -f {_name}");

    private async Task<string> RunAsync(string args)
    {
        using var p = Process.Start(new ProcessStartInfo(_cli, args) { RedirectStandardOutput = true, RedirectStandardError = true }) ?? throw new InvalidOperationException("no cli");
        var output = await p.StandardOutput.ReadToEndAsync();
        var error = await p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        return p.ExitCode == 0 ? output : throw new InvalidOperationException($"{_cli} {args} failed: {error}");
    }

    private sealed class CaptureLog : ILogger<SmtpNotificationChannel>
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Add(formatter(state, exception) + " " + exception);
    }

    private static SmtpNotificationChannel Channel(int port, ILogger<SmtpNotificationChannel>? log = null) =>
        new(new SmtpOptions { Host = "127.0.0.1", Port = port, Security = SmtpSecurity.None, FromAddress = "no-reply@synvro.test", FromName = "Synvro", AllowPrivateNetworks = true, TimeoutSeconds = 5 }, new NoOverrides(), null, log ?? NullLogger<SmtpNotificationChannel>.Instance);

    [Fact]
    [Trait("FR", "FR-NTF-001")]
    [Trait("FR", "FR-NTF-002")]
    public async Task A_rendered_reset_message_reaches_a_real_smtp_server_intact()
    {
        var rendered = TemplateEngine.Render(TemplateKeys.Reset, SystemTemplates.Find(TemplateKeys.Reset, "en")!, new Dictionary<string, string> { ["link"] = "https://t.auth.localhost/auth/reset-password?token=abc123", ["expires_in_minutes"] = "60", ["display_name"] = "Ada" });
        var result = await Channel(_smtp).SendAsync(new OutgoingMessage(Guid.CreateVersion7(), "ada@mail.example", rendered.Subject, rendered.BodyHtml, rendered.BodyText), default);
        Assert.True(result.Succeeded, result.Code);

        using var http = new HttpClient();
        var list = await http.GetFromJsonAsync<JsonElement>(new Uri(_api, "api/v1/messages"));
        Assert.Equal(1, list.GetProperty("total").GetInt32());
        var summary = list.GetProperty("messages")[0];
        Assert.Equal("ada@mail.example", summary.GetProperty("To")[0].GetProperty("Address").GetString());
        Assert.Equal("no-reply@synvro.test", summary.GetProperty("From").GetProperty("Address").GetString());
        Assert.Equal(rendered.Subject, summary.GetProperty("Subject").GetString());
        var full = await http.GetFromJsonAsync<JsonElement>(new Uri(_api, "api/v1/message/" + summary.GetProperty("ID").GetString()));
        Assert.Contains("token=abc123", full.GetProperty("HTML").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    [Trait("FR", "FR-NTF-002")]
    public async Task An_unreachable_server_is_a_transient_failure_so_the_message_is_retried()
    {
        var result = await Channel(1).SendAsync(new OutgoingMessage(Guid.CreateVersion7(), "ada@mail.example", "s", "<p>b</p>", null), default);
        Assert.False(result.Succeeded);
        Assert.False(result.Permanent);
    }

    [Fact]
    [Trait("FR", "FR-NTF-002")]
    [Trait("NFR", "NFR-SEC-redaction")]
    public async Task The_channels_own_logs_never_contain_the_address_or_the_token_on_success_or_failure()
    {
        const string Address = "canary.person@mail.example";
        const string Token = "CANARY-TOKEN-9f3b7c";
        var log = new CaptureLog();
        var body = $"<p>https://t.auth.localhost/auth/reset-password?token={Token}</p>";

        Assert.True((await Channel(_smtp, log).SendAsync(new OutgoingMessage(Guid.CreateVersion7(), Address, "s", body, Token), default)).Succeeded);
        Assert.False((await Channel(1, log).SendAsync(new OutgoingMessage(Guid.CreateVersion7(), Address, "s", body, Token), default)).Succeeded);

        Assert.NotEmpty(log.Lines);
        var all = string.Join('\n', log.Lines);
        Assert.DoesNotContain(Address, all, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("canary.person", all, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Token, all, StringComparison.Ordinal);
    }
}
