using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Synvro.Modules.Notifications.Application;
using Synvro.Modules.Notifications.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>
/// Encrypted SMTP against a real server (T007, FR-NTF-002, AB-16): Mailpit offers STARTTLS and implicit TLS with a self-signed certificate. The production channel validates certificates
/// with the platform defaults, so it must refuse that server and deliver nothing, never fall back to plain text.
/// </summary>
[Trait("Category", "Isolation")]
public sealed class SmtpTlsTests : IAsyncLifetime
{
    private readonly string _cli = File.Exists("/usr/bin/podman") ? "podman" : "docker";
    private readonly string _name = "synvro-mailpit-tls-" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "synvro-tls-" + Guid.NewGuid().ToString("N")[..8]);
    private int _smtp;
    private Uri _api = null!;

    private sealed class NoOverrides : IEmailSettingsStore
    {
        public Task<EmailSettings?> FindEnabledAsync(Guid organizationId, CancellationToken cancellationToken) => Task.FromResult<EmailSettings?>(null);
    }

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        await RunAsync("openssl", $"req -x509 -newkey rsa:2048 -nodes -days 1 -subj /CN=localhost -addext subjectAltName=DNS:localhost,IP:127.0.0.1 -keyout {_dir}/k.pem -out {_dir}/c.pem");
        await RunAsync("chmod", $"644 {_dir}/k.pem {_dir}/c.pem");

        await RunAsync(_cli, $"run -d --name {_name} -v {_dir}:/tls:ro,z -e MP_SMTP_TLS_CERT=/tls/c.pem -e MP_SMTP_TLS_KEY=/tls/k.pem -e MP_SMTP_AUTH_ACCEPT_ANY=1 -p 127.0.0.1::1025 -p 127.0.0.1::8025 docker.io/axllent/mailpit:v1.21");
        _smtp = int.Parse((await RunAsync(_cli, $"port {_name} 1025/tcp")).Trim().Split('\n')[0].Split(':')[^1], System.Globalization.CultureInfo.InvariantCulture);
        _api = new Uri($"http://127.0.0.1:{(await RunAsync(_cli, $"port {_name} 8025/tcp")).Trim().Split('\n')[0].Split(':')[^1]}/");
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
            catch (Exception e) when (e is HttpRequestException or System.Net.Sockets.SocketException)
            {
                // Not listening yet. A connection dropped while it opens can surface as a bare socket error.
            }

            await Task.Delay(100);
        }

        throw new InvalidOperationException("Mailpit did not start.");
    }

    public async Task DisposeAsync()
    {
        await RunAsync(_cli, $"rm -f {_name}");
        Directory.Delete(_dir, recursive: true);
    }

    private static async Task<string> RunAsync(string exe, string args)
    {
        using var p = Process.Start(new ProcessStartInfo(exe, args) { RedirectStandardOutput = true, RedirectStandardError = true }) ?? throw new InvalidOperationException("no cli");
        var output = await p.StandardOutput.ReadToEndAsync();
        var error = await p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        return p.ExitCode == 0 ? output : throw new InvalidOperationException($"{exe} {args} failed: {error}");
    }

    private SmtpNotificationChannel Channel(SmtpSecurity security, string? user = null) =>
        new(new SmtpOptions { Host = "127.0.0.1", Port = _smtp, Security = security, Username = user, Password = user is null ? null : "pw", FromAddress = "no-reply@synvro.test", AllowPrivateNetworks = true, TimeoutSeconds = 5 }, new NoOverrides(), null, NullLogger<SmtpNotificationChannel>.Instance);

    private async Task<int> StoredAsync()
    {
        using var http = new HttpClient();
        return (await http.GetFromJsonAsync<JsonElement>(new Uri(_api, "api/v1/messages"))).GetProperty("total").GetInt32();
    }

    [Theory]
    [InlineData(SmtpSecurity.StartTls)]
    [InlineData(SmtpSecurity.Tls)]
    [Trait("FR", "FR-NTF-002")]
    public async Task A_server_with_an_untrusted_certificate_is_refused_and_nothing_is_delivered(SmtpSecurity security)
    {
        var result = await Channel(security, "user").SendAsync(new OutgoingMessage(Guid.CreateVersion7(), "ada@mail.example", "s", "<p>b</p>", null), default);
        Assert.False(result.Succeeded);
        Assert.Equal(0, await StoredAsync());
    }

    [Fact]
    [Trait("FR", "FR-NTF-002")]
    public async Task Credentials_are_never_sent_over_an_unencrypted_connection()
    {
        var result = await Channel(SmtpSecurity.None, "user").SendAsync(new OutgoingMessage(Guid.CreateVersion7(), "ada@mail.example", "s", "<p>b</p>", null), default);
        Assert.False(result.Succeeded);
        Assert.True(result.Permanent);
        Assert.Equal("smtp_insecure_auth", result.Code);
        Assert.Equal(0, await StoredAsync());
    }
}
