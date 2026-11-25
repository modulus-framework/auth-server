using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Synvro.Modules.Notifications.Application;
using Synvro.Modules.Notifications.Infrastructure;

namespace Synvro.Notifications.Tests;

/// <summary>An SMTP server that offers TLS (STARTTLS or from the first byte) with the given certificate, or a self-signed one nobody trusts, and records every command it sees.</summary>
internal sealed class TlsSmtpServer : IAsyncDisposable
{
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource stop = new();
    private readonly X509Certificate2 certificate;
    private readonly bool implicitTls;
    private readonly Task loop;

    private readonly SslStreamCertificateContext context;

    public TlsSmtpServer(bool implicitTls, X509Certificate2? serverCertificate = null, params X509Certificate2[] intermediates)
    {
        this.implicitTls = implicitTls;
        certificate = serverCertificate ?? SelfSigned();
        context = SslStreamCertificateContext.Create(certificate, [.. intermediates], offline: true);
        listener.Start();
        loop = Task.Run(AcceptAsync);
    }

    private static X509Certificate2 SelfSigned()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=127.0.0.1", key, HashAlgorithmName.SHA256);
        using var self = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        return X509CertificateLoader.LoadPkcs12(self.Export(X509ContentType.Pfx), null);
    }

    private Task AuthenticateAsync(SslStream ssl) => ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificateContext = context });

    public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;

    /// <summary>Every command line the client got to send after (or without) TLS.</summary>
    public List<string> Commands { get; } = [];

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
        try
        {
            using var c = client;
            Stream stream = c.GetStream();
            if (implicitTls)
            {
                var ssl = new SslStream(stream);
                await AuthenticateAsync(ssl);
                stream = ssl;
            }

            var reader = new StreamReader(stream, Encoding.ASCII);
            async Task Say(string line) => await stream.WriteAsync(Encoding.ASCII.GetBytes(line + "\r\n"));
            await Say("220 untrusted ESMTP");
            while (await reader.ReadLineAsync() is { } line)
            {
                lock (Commands)
                {
                    Commands.Add(line.Split(' ')[0].ToUpperInvariant());
                }

                switch (line.Split(' ')[0].ToUpperInvariant())
                {
                    case "EHLO":
                        await Say("250-untrusted");
                        await Say(implicitTls ? "250 AUTH PLAIN" : "250-STARTTLS");
                        if (!implicitTls)
                        {
                            await Say("250 AUTH PLAIN");
                        }

                        break;
                    case "STARTTLS":
                        await Say("220 go ahead");
                        var ssl = new SslStream(stream);
                        await AuthenticateAsync(ssl);
                        stream = ssl;
                        reader = new StreamReader(stream, Encoding.ASCII);
                        break;
                    case "QUIT":
                        await Say("221 bye");
                        return;
                    case "AUTH":
                        await Say("235 accepted");
                        break;
                    case "DATA":
                        await Say("354 go on");
                        while (await reader.ReadLineAsync() is { } data && data != ".")
                        {
                        }

                        await Say("250 queued");
                        break;
                    default:
                        await Say("250 ok");
                        break;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or System.Security.Authentication.AuthenticationException or ObjectDisposedException or SocketException)
        {
            // The client walked away because it does not trust the certificate: that is the expected outcome.
        }
    }

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        listener.Stop();
        await loop;
        certificate.Dispose();
    }
}

public class TlsSmtpTests
{
    private sealed class NoOverrides : IEmailSettingsStore
    {
        public Task<EmailSettings?> FindEnabledAsync(Guid organizationId, CancellationToken cancellationToken) => Task.FromResult<EmailSettings?>(null);
    }

    private static SmtpNotificationChannel Channel(int port, SmtpSecurity security) =>
        new(new SmtpOptions { Host = "127.0.0.1", Port = port, Security = security, Username = "user", Password = "correct-horse", FromAddress = "no-reply@synvro.test", TimeoutSeconds = 5 }, new NoOverrides(), null, NullLogger<SmtpNotificationChannel>.Instance);

    private static OutgoingMessage Message() => new(Guid.CreateVersion7(), "ada@example.test", "Reset", "<p>Hello</p>", "Hello");

    [Theory]
    [InlineData(SmtpSecurity.StartTls, false)]
    [InlineData(SmtpSecurity.Tls, true)]
    [Trait("FR", "FR-NTF-001")]
    [Trait("AB", "AB-16")]
    public async Task A_server_with_an_untrusted_certificate_is_refused_and_never_sees_credentials_or_mail(SmtpSecurity security, bool implicitTls)
    {
        await using var server = new TlsSmtpServer(implicitTls);

        var result = await Channel(server.Port, security).SendAsync(Message(), default);

        Assert.False(result.Permanent);
        Assert.Equal("smtp_tls_failed", result.Code);
        string[] seen;
        lock (server.Commands)
        {
            seen = [.. server.Commands];
        }

        Assert.DoesNotContain("AUTH", seen);
        Assert.DoesNotContain("MAIL", seen);
        Assert.DoesNotContain("DATA", seen);
    }
}
