using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Synvro.BuildingBlocks.Infrastructure.Configuration;
using Synvro.Modules.Notifications.Application;
using Synvro.Modules.Notifications.Infrastructure;

namespace Synvro.Notifications.Tests;

public sealed class FakeSmtpServer : IAsyncDisposable
{
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource stop = new();
    private readonly Task loop;

    public FakeSmtpServer(string rcptReply = "250 ok")
    {
        RcptReply = rcptReply;
        listener.Start();
        loop = Task.Run(AcceptAsync);
    }

    public string RcptReply { get; }

    public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;

    public List<string> Messages { get; } = [];

    private async Task AcceptAsync()
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(stop.Token);
                _ = Task.Run(() => HandleAsync(client));
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        using var c = client;
        var stream = c.GetStream();
        using var reader = new StreamReader(stream, Encoding.ASCII);
        async Task Say(string line) => await stream.WriteAsync(Encoding.ASCII.GetBytes(line + "\r\n"));
        await Say("220 fake ESMTP");
        var data = false;
        var body = new StringBuilder();
        while (await reader.ReadLineAsync() is { } line)
        {
            if (data)
            {
                if (line == ".")
                {
                    lock (Messages)
                    {
                        Messages.Add(body.ToString());
                    }

                    data = false;
                    await Say("250 queued");
                }
                else
                {
                    body.AppendLine(line);
                }

                continue;
            }

            var cmd = line.Split(' ')[0].ToUpperInvariant();
            switch (cmd)
            {
                case "EHLO": await Say("250 fake"); break;
                case "MAIL": await Say("250 ok"); break;
                case "RCPT": await Say(RcptReply); break;
                case "DATA": await Say("354 go"); data = true; break;
                case "QUIT": await Say("221 bye"); return;
                default: await Say("250 ok"); break;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        listener.Stop();
        await loop;
    }
}

public class SmtpTests
{
    private sealed class Overrides(EmailSettings? settings = null) : IEmailSettingsStore
    {
        public Task<EmailSettings?> FindEnabledAsync(Guid organizationId, CancellationToken cancellationToken) => Task.FromResult(settings);
    }

    private sealed class Secrets(string value) : ISecretResolver
    {
        public string? Asked;

        public Task<string> ResolveAsync(string reference, CancellationToken cancellationToken)
        {
            Asked = reference;
            return Task.FromResult(value);
        }
    }

    private static readonly Guid Org = Guid.CreateVersion7();

    private static OutgoingMessage Message(string recipient = "ada@example.test") => new(Org, recipient, "Reset", "<p>Hello</p>", "Hello");

    private static SmtpOptions Platform(int port) => new() { Host = "127.0.0.1", Port = port, Security = SmtpSecurity.None, FromAddress = "no-reply@synvro.test", TimeoutSeconds = 5 };

    private static SmtpNotificationChannel Channel(SmtpOptions options, IEmailSettingsStore? overrides = null, ISecretResolver? secrets = null) =>
        new(options, overrides ?? new Overrides(), secrets, NullLogger<SmtpNotificationChannel>.Instance);

    [Fact]
    [Trait("FR", "FR-NTF-001")]
    [Trait("AS", "AS-NTF-01")]
    public async Task Without_an_override_the_platform_server_is_used()
    {
        await using var server = new FakeSmtpServer();
        var result = await Channel(Platform(server.Port)).SendAsync(Message(), default);

        Assert.True(result.Succeeded);
        var mail = Assert.Single(server.Messages);
        Assert.Contains("Subject: Reset", mail, StringComparison.Ordinal);
        Assert.Contains("no-reply@synvro.test", mail, StringComparison.Ordinal);
        Assert.Contains("multipart/alternative", mail, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("FR", "FR-NTF-001")]
    [Trait("AS", "AS-NTF-01")]
    public async Task An_organization_override_is_used_instead_of_the_platform_server_when_private_hosts_are_allowed()
    {
        await using var platformServer = new FakeSmtpServer();
        await using var orgServer = new FakeSmtpServer();
        var options = Platform(platformServer.Port);
        options.AllowPrivateNetworks = true;
        var settings = new EmailSettings("127.0.0.1", orgServer.Port, SmtpSecurity.None, null, null, "mail@org.test", null);

        Assert.True((await Channel(options, new Overrides(settings)).SendAsync(Message(), default)).Succeeded);
        Assert.Single(orgServer.Messages);
        Assert.Empty(platformServer.Messages);
    }

    [Fact]
    [Trait("FR", "FR-NTF-001")]
    [Trait("AS", "AS-NTF-01")]
    public async Task An_organization_override_cannot_reach_private_addresses_by_default_and_never_falls_back_to_the_platform_server()
    {
        await using var platformServer = new FakeSmtpServer();
        var settings = new EmailSettings("127.0.0.1", platformServer.Port, SmtpSecurity.None, null, null, "mail@org.test", null);

        var result = await Channel(Platform(platformServer.Port), new Overrides(settings)).SendAsync(Message(), default);

        Assert.False(result.Succeeded);
        Assert.True(result.Permanent);
        Assert.Equal("blocked_address", result.Code);
        Assert.Empty(platformServer.Messages);
    }

    [Theory]
    [Trait("FR", "FR-NTF-001")]
    [InlineData("bao://secret/synvro/organizations/OTHER/smtp#password")]
    [InlineData("bao://secret/synvro/other#password")]
    public async Task A_password_reference_outside_the_organizations_own_path_is_refused_and_never_resolved(string reference)
    {
        var settings = new EmailSettings("smtp.example.test", 587, SmtpSecurity.StartTls, "user", reference.Replace("OTHER", Guid.CreateVersion7().ToString("D"), StringComparison.Ordinal), "mail@org.test", null);
        var secrets = new Secrets("pw");

        var result = await Channel(Platform(1), new Overrides(settings), secrets).SendAsync(Message(), default);

        Assert.Equal("smtp_secret_refused", result.Code);
        Assert.True(result.Permanent);
        Assert.Null(secrets.Asked);
    }

    [Fact]
    [Trait("FR", "FR-NTF-001")]
    public async Task Credentials_are_never_sent_without_encryption()
    {
        var options = Platform(1);
        options.Username = "user";
        options.Password = "pw";
        var result = await Channel(options).SendAsync(Message(), default);
        Assert.Equal("smtp_insecure_auth", result.Code);
        Assert.True(result.Permanent);
    }

    [Fact]
    [Trait("FR", "FR-NTF-002")]
    public async Task A_rejected_recipient_is_permanent_a_busy_server_is_transient_and_a_closed_port_is_transient()
    {
        await using (var rejecting = new FakeSmtpServer("550 no such user"))
        {
            var result = await Channel(Platform(rejecting.Port)).SendAsync(Message(), default);
            Assert.True(result.Permanent);
            Assert.Equal("smtp_550", result.Code);
        }

        await using (var busy = new FakeSmtpServer("451 try later"))
        {
            var result = await Channel(Platform(busy.Port)).SendAsync(Message(), default);
            Assert.False(result.Permanent);
            Assert.Equal("smtp_451", result.Code);
        }

        var closed = new TcpListener(IPAddress.Loopback, 0);
        closed.Start();
        var port = ((IPEndPoint)closed.LocalEndpoint).Port;
        closed.Stop();
        var refused = await Channel(Platform(port)).SendAsync(Message(), default);
        Assert.False(refused.Permanent);
        Assert.Equal("connect_failed", refused.Code);
    }

    [Fact]
    [Trait("FR", "FR-NTF-001")]
    public async Task An_invalid_recipient_or_a_missing_server_never_opens_a_connection()
    {
        Assert.Equal("recipient_invalid", (await Channel(Platform(1)).SendAsync(Message("not an address"), default)).Code);
        var none = await Channel(new SmtpOptions()).SendAsync(Message(), default);
        Assert.Equal("smtp_not_configured", none.Code);
        Assert.False(none.Permanent);
    }

    [Fact]
    [Trait("FR", "FR-NTF-001")]
    public async Task Line_breaks_in_the_subject_cannot_add_headers()
    {
        await using var server = new FakeSmtpServer();
        var message = Message() with { Subject = "Hi\r\nBcc: evil@example.test" };
        Assert.True((await Channel(Platform(server.Port)).SendAsync(message, default)).Succeeded);
        Assert.DoesNotContain("\nBcc:", server.Messages.Single(), StringComparison.Ordinal);
    }

    [Theory]
    [Trait("FR", "FR-NTF-001")]
    [InlineData("10.0.0.1", false)]
    [InlineData("127.0.0.1", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("192.168.1.1", false)]
    [InlineData("::1", false)]
    [InlineData("fd00::1", false)]
    [InlineData("8.8.8.8", true)]
    public void Only_public_addresses_pass_the_outbound_guard(string address, bool expected) => Assert.Equal(expected, SmtpNotificationChannel.IsPublic(IPAddress.Parse(address)));
}
