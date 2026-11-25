using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Synvro.Modules.Notifications.Application;
using Synvro.Modules.Notifications.Infrastructure;

namespace Synvro.Notifications.Tests;

/// <summary>A throw-away certificate authority that exists only inside one test.</summary>
internal sealed class TestCa : IDisposable
{
    private static readonly Oid ServerAuth = new("1.3.6.1.5.5.7.3.1");
    private readonly ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);

    public TestCa(string name = "Synvro test CA", TestCa? issuer = null, DateTimeOffset? notAfter = null)
    {
        var request = new CertificateRequest("CN=" + name, key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        var from = DateTimeOffset.UtcNow.AddDays(-10);
        var to = notAfter ?? DateTimeOffset.UtcNow.AddDays(10);
        if (issuer is null)
        {
            Certificate = request.CreateSelfSigned(from, to);
        }
        else
        {
            using var signed = request.Create(issuer.Certificate, from.AddMinutes(1), to.AddMinutes(-1), RandomNumberGenerator.GetBytes(12));
            Certificate = signed.CopyWithPrivateKey(key);
        }
    }

    public X509Certificate2 Certificate { get; }

    public string Pem => Certificate.ExportCertificatePem() + "\n";

    /// <summary>A server (leaf) certificate with its private key, for <paramref name="san"/>.</summary>
    public X509Certificate2 Issue(string san = "127.0.0.1", DateTimeOffset? notAfter = null, Oid? purpose = null, string? crlUrl = null)
    {
        using var leafKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=" + san, leafKey, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([purpose ?? ServerAuth], false));
        var names = new SubjectAlternativeNameBuilder();
        if (System.Net.IPAddress.TryParse(san, out var ip))
        {
            names.AddIpAddress(ip);
        }
        else
        {
            names.AddDnsName(san);
        }

        request.CertificateExtensions.Add(names.Build());
        if (crlUrl is not null)
        {
            request.CertificateExtensions.Add(CertificateRevocationListBuilder.BuildCrlDistributionPointExtension([crlUrl]));
        }

        var to = notAfter ?? DateTimeOffset.UtcNow.AddDays(5);
        using var signed = request.Create(Certificate, DateTimeOffset.UtcNow.AddDays(-5), to, RandomNumberGenerator.GetBytes(12));
        using var withKey = signed.CopyWithPrivateKey(leafKey);
        return X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pfx), null);
    }

    public void Dispose()
    {
        Certificate.Dispose();
        key.Dispose();
    }
}

public sealed class PrivateCaSmtpTests : IDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory("synvro-ca-").FullName;

    public void Dispose() => Directory.Delete(directory, true);

    private string Bundle(string content)
    {
        var path = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".pem");
        File.WriteAllText(path, content);
        return path;
    }

    private sealed class NoOverrides : IEmailSettingsStore
    {
        public Task<EmailSettings?> FindEnabledAsync(Guid organizationId, CancellationToken cancellationToken) => Task.FromResult<EmailSettings?>(null);
    }

    private static async Task<(ChannelResult Result, string[] Seen)> SendAsync(TlsSmtpServer server, SmtpSecurity security, string? bundlePath)
    {
        var options = new SmtpOptions { Host = "127.0.0.1", Port = server.Port, Security = security, Username = "user", Password = "correct-horse", FromAddress = "no-reply@synvro.test", TimeoutSeconds = 10, TrustedCaBundlePath = bundlePath };
        var channel = new SmtpNotificationChannel(options, new NoOverrides(), null, NullLogger<SmtpNotificationChannel>.Instance, SmtpTrust.Load(bundlePath));
        var result = await channel.SendAsync(new OutgoingMessage(Guid.CreateVersion7(), "ada@example.test", "Reset", "<p>Hello</p>", "Hello"), default);
        lock (server.Commands)
        {
            return (result, [.. server.Commands]);
        }
    }

    private static void AssertRefused((ChannelResult Result, string[] Seen) sent)
    {
        Assert.Equal("smtp_tls_failed", sent.Result.Code);
        Assert.DoesNotContain("AUTH", sent.Seen);
        Assert.DoesNotContain("MAIL", sent.Seen);
        Assert.DoesNotContain("DATA", sent.Seen);
    }

    [Theory]
    [InlineData(SmtpSecurity.StartTls, false)]
    [InlineData(SmtpSecurity.Tls, true)]
    [Trait("FR", "FR-NTF-001")]
    [Trait("AS", "AS-NTF-07")]
    public async Task A_certificate_under_a_trusted_private_ca_is_accepted_and_the_mail_is_sent_with_authentication(SmtpSecurity security, bool implicitTls)
    {
        using var ca = new TestCa();
        using var other = new TestCa("Another CA");
        await using var server = new TlsSmtpServer(implicitTls, ca.Issue());

        var sent = await SendAsync(server, security, Bundle(other.Pem + ca.Pem));

        Assert.Null(sent.Result.Code);
        Assert.Contains("AUTH", sent.Seen);
        Assert.Contains("DATA", sent.Seen);
    }

    [Fact]
    [Trait("FR", "FR-NTF-001")]
    [Trait("AS", "AS-NTF-07")]
    public async Task An_intermediate_sent_by_the_server_completes_the_chain_to_the_trusted_root()
    {
        using var root = new TestCa();
        using var intermediate = new TestCa("Intermediate", root);
        await using var server = new TlsSmtpServer(true, intermediate.Issue(), intermediate.Certificate);

        var sent = await SendAsync(server, SmtpSecurity.Tls, Bundle(root.Pem));

        Assert.Null(sent.Result.Code);
    }

    [Theory]
    [InlineData("no-bundle")]
    [InlineData("another-ca")]
    [InlineData("expired")]
    [InlineData("wrong-host")]
    [InlineData("client-certificate")]
    [InlineData("revocation-unobtainable")]
    [Trait("FR", "FR-NTF-001")]
    [Trait("AS", "AS-NTF-08")]
    [Trait("AB", "AB-16")]
    public async Task A_certificate_that_should_not_be_trusted_is_refused_before_credentials_or_mail(string problem)
    {
        using var ca = new TestCa();
        using var other = new TestCa("Another CA");
        var leaf = problem switch
        {
            "expired" => ca.Issue(notAfter: DateTimeOffset.UtcNow.AddDays(-1)),
            "wrong-host" => ca.Issue("mail.elsewhere.test"),
            "client-certificate" => ca.Issue(purpose: new Oid("1.3.6.1.5.5.7.3.2")),
            "revocation-unobtainable" => ca.Issue(crlUrl: "http://127.0.0.1:1/ca.crl"),
            _ => ca.Issue(),
        };
        await using var server = new TlsSmtpServer(true, leaf);

        AssertRefused(await SendAsync(server, SmtpSecurity.Tls, problem == "no-bundle" ? null : Bundle(problem == "another-ca" ? other.Pem : ca.Pem)));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("empty")]
    [InlineData("text")]
    [InlineData("malformed")]
    [InlineData("private-key")]
    [InlineData("not-a-ca")]
    [InlineData("expired-ca")]
    [InlineData("directory")]
    [Trait("FR", "FR-NTF-001")]
    [Trait("AS", "AS-NTF-08")]
    public void An_unreadable_or_invalid_bundle_stops_startup_with_or_without_a_platform_server(string problem)
    {
        using var ca = new TestCa();
        using var expired = new TestCa("Old CA", notAfter: DateTimeOffset.UtcNow.AddDays(-1));
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var path = problem switch
        {
            "missing" => Path.Combine(directory, "nowhere.pem"),
            "empty" => Bundle(string.Empty),
            "text" => Bundle("not a certificate"),
            "malformed" => Bundle(ca.Pem + "-----BEGIN CERTIFICATE-----\nAAAA\n-----END CERTIFICATE-----\n"),
            "private-key" => Bundle(ca.Pem + key.ExportPkcs8PrivateKeyPem() + "\n"),
            "not-a-ca" => Bundle(ca.Issue().ExportCertificatePem()),
            "expired-ca" => Bundle(ca.Pem + expired.Pem),
            _ => directory,
        };

        foreach (var host in new[] { "smtp.example.test", "" })
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Notifications:Smtp:Host"] = host, ["Notifications:Smtp:TrustedCaBundlePath"] = path }).Build();
            var error = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddSmtpChannel(configuration));
            Assert.Contains("Notifications:Smtp:TrustedCaBundlePath", error.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    [Trait("FR", "FR-NTF-001")]
    public void Without_a_bundle_nothing_changes_the_default_certificate_checks()
    {
        Assert.Null(SmtpTrust.Load(null));
        Assert.Null(SmtpTrust.Load("  "));
    }

    [Fact]
    [Trait("FR", "FR-NTF-001")]
    [Trait("AS", "AS-NTF-07")]
    public void A_certificate_the_system_already_trusts_stays_accepted_when_a_bundle_is_configured()
    {
        using var ca = new TestCa();
        using var anything = ca.Issue("mail.example.test");

        Assert.True(SmtpTrust.Load(Bundle(ca.Pem))!.Validate(this, anything, null, System.Net.Security.SslPolicyErrors.None));
    }
}
