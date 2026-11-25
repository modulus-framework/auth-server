using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;

namespace Synvro.Modules.Notifications.Infrastructure;

/// <summary>
/// FR-NTF-001: the operator's private certificate authorities, trusted for SMTP <em>in addition to</em> the system ones. A certificate the system accepts stays accepted; otherwise it must chain
/// to a CA of the bundle and be within its validity period, valid for server authentication and issued for the host that was dialled. Nothing here can switch validation off.
/// </summary>
public sealed partial class SmtpTrust
{
    private const string Setting = SmtpOptions.Section + ":" + nameof(SmtpOptions.TrustedCaBundlePath);
    private const string ServerAuthentication = "1.3.6.1.5.5.7.3.1";
    private const string AuthorityInformationAccess = "1.3.6.1.5.5.7.1.1";
    private const string CrlDistributionPoints = "2.5.29.31";

    private readonly X509Certificate2Collection authorities;

    private SmtpTrust(X509Certificate2Collection authorities) => this.authorities = authorities;

    /// <summary>Reads the bundle once. Null when none is configured. Throws, so that startup fails, when the configured one cannot be used exactly as written.</summary>
    public static SmtpTrust? Load(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        string text;
        try
        {
            text = File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            throw Invalid("the file cannot be read", ex);
        }

        var labels = PemBegin().Matches(text).Select(m => m.Groups[1].Value).ToList();
        if (labels.Count == 0)
        {
            throw Invalid("it holds no certificate");
        }

        if (labels.Any(l => l != "CERTIFICATE"))
        {
            throw Invalid("it may hold certificates only (never a private key)");
        }

        var loaded = new X509Certificate2Collection();
        try
        {
            loaded.ImportFromPem(text);
        }
        catch (CryptographicException ex)
        {
            throw Invalid("a certificate in it is malformed", ex);
        }

        if (loaded.Count != labels.Count)
        {
            throw Invalid("a certificate in it is malformed");
        }

        var now = DateTime.Now; // NotBefore and NotAfter are local times
        foreach (var certificate in loaded)
        {
            if (certificate.Extensions.OfType<X509BasicConstraintsExtension>().FirstOrDefault() is not { CertificateAuthority: true })
            {
                throw Invalid("a certificate in it is not a certificate authority");
            }

            if (now < certificate.NotBefore || now > certificate.NotAfter)
            {
                throw Invalid("a certificate in it is expired or not yet valid");
            }
        }

        return new SmtpTrust(loaded);
    }

    /// <summary>The TLS validation callback.</summary>
    public bool Validate(object sender, X509Certificate? certificate, X509Chain? presented, SslPolicyErrors errors)
    {
        if (errors == SslPolicyErrors.None)
        {
            return true; // trusted by the system
        }

        // Only an untrusted chain can be repaired by a private CA. A wrong host name or a missing certificate never can.
        if (errors != SslPolicyErrors.RemoteCertificateChainErrors || certificate is not X509Certificate2 leaf)
        {
            return false;
        }

        // Revocation is checked as soon as any certificate says where to ask, and then an unknown answer refuses. A private CA that publishes nothing gives nothing to check.
        var sent = presented?.ChainElements.Select(e => e.Certificate).ToArray() ?? [];
        var publishesRevocation = sent.Append(leaf).Any(c => c.Extensions.Any(e => e.Oid?.Value is CrlDistributionPoints or AuthorityInformationAccess));

        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.AddRange(authorities);
        chain.ChainPolicy.ExtraStore.AddRange(authorities);
        chain.ChainPolicy.ExtraStore.AddRange(sent); // intermediates the server sent; they are never trust anchors
        chain.ChainPolicy.ApplicationPolicy.Add(new Oid(ServerAuthentication));
        chain.ChainPolicy.RevocationMode = publishesRevocation ? X509RevocationMode.Online : X509RevocationMode.NoCheck;
        chain.ChainPolicy.RevocationFlag = X509RevocationFlag.ExcludeRoot;
        chain.ChainPolicy.VerificationFlags = X509VerificationFlags.NoFlag;
        return chain.Build(leaf);
    }

    private static InvalidOperationException Invalid(string reason, Exception? inner = null) =>
        new($"{Setting} is set but cannot be used: {reason}.", inner);

    [GeneratedRegex("-----BEGIN ([A-Z0-9 ]+)-----")]
    private static partial Regex PemBegin();
}
