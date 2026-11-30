using System.Net;
using System.Net.Sockets;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Logging;
using MimeKit;
using Npgsql;
using Synvro.BuildingBlocks.Infrastructure.Configuration;
using Synvro.Modules.Notifications.Application;

namespace Synvro.Modules.Notifications.Infrastructure;

/// <summary>Platform default SMTP server and limits (<c>Notifications:Smtp</c>). The password comes from the environment or an OpenBao reference, never from a file.</summary>
public sealed class SmtpOptions
{
    public const string Section = "Notifications:Smtp";

    public string? Host { get; set; }

    [System.ComponentModel.DataAnnotations.Range(1, 65535)]
    public int Port { get; set; } = 587;

    public SmtpSecurity Security { get; set; } = SmtpSecurity.StartTls;

    public string? Username { get; set; }

    public string? Password { get; set; }

    public string FromAddress { get; set; } = "no-reply@localhost";

    public string? FromName { get; set; }

    [System.ComponentModel.DataAnnotations.Range(1, 120)]
    public int TimeoutSeconds { get; set; } = 30;

    /// <summary>Optional PEM file of private certificate authorities (mounted read-only), trusted in addition to the system ones for every SMTP connection. See <see cref="SmtpTrust"/>.</summary>
    public string? TrustedCaBundlePath { get; set; }

    /// <summary>Development and tests: lets an organization's own SMTP host resolve to a private or loopback address. Off by default (AB-16, SSRF). The platform server is operator-configured and always allowed.</summary>
    public bool AllowPrivateNetworks { get; set; }

    /// <summary>Where an organization's SMTP password may be read from; <c>{organizationId}</c> is replaced. A reference outside this prefix is refused, so an organization cannot point at another's secret.</summary>
    public string OrganizationSecretPrefix { get; set; } = "bao://secret/synvro/organizations/{organizationId}/smtp#";
}

public sealed class PostgresEmailSettingsStore(NpgsqlDataSource dataSource) : IEmailSettingsStore
{
    public async Task<EmailSettings?> FindEnabledAsync(Guid organizationId, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken);
        await using (var setup = new NpgsqlCommand("SELECT set_config('app.organization_id', @org, true)", connection, tx))
        {
            setup.Parameters.AddWithValue("org", organizationId.ToString());
            await setup.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var cmd = new NpgsqlCommand("SELECT host, port, security, username, password_ref, from_address, from_name FROM notify.email_settings WHERE organization_id = @org AND enabled", connection, tx);
        cmd.Parameters.AddWithValue("org", organizationId);
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await r.ReadAsync(cancellationToken))
        {
            return null;
        }

        var security = r.GetString(2) switch { "tls" => SmtpSecurity.Tls, "starttls" => SmtpSecurity.StartTls, _ => SmtpSecurity.None };
        return new EmailSettings(r.GetString(0), r.GetInt32(1), security, r.IsDBNull(3) ? null : r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4), r.GetString(5), r.IsDBNull(6) ? null : r.GetString(6));
    }
}

/// <summary>
/// SMTP provider (FR-NTF-001) on MailKit. The organization's override is used when it has one, otherwise the platform server; a broken override never falls back to the platform server, which
/// would send the organization's mail through someone else's. A platform-only message (FR-RLM-012) always uses the platform server. Failure codes are short (<c>smtp_550</c>, <c>timeout</c>), never recipients, content or server text.
/// </summary>
public sealed partial class SmtpNotificationChannel(SmtpOptions platform, IEmailSettingsStore overrides, ISecretResolver? secrets, ILogger<SmtpNotificationChannel> logger, SmtpTrust? trust = null) : INotificationChannel
{
    public async Task<ChannelResult> SendAsync(OutgoingMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (!string.IsNullOrWhiteSpace(platform.TrustedCaBundlePath) && trust is null)
        {
            throw new InvalidOperationException("a private CA bundle is configured but was not loaded"); // never send with other trust than configured
        }

        if (!MailboxAddress.TryParse(message.Recipient, out var to) || to is null)
        {
            return ChannelResult.PermanentFailure("recipient_invalid");
        }

        EmailSettings settings;
        var isOverride = false;
        if (!message.PlatformOnly && await overrides.FindEnabledAsync(message.OrganizationId, cancellationToken) is { } own)
        {
            settings = own;
            isOverride = true;
        }
        else if (!string.IsNullOrWhiteSpace(platform.Host))
        {
            settings = new EmailSettings(platform.Host, platform.Port, platform.Security, platform.Username, null, platform.FromAddress, platform.FromName);
        }
        else
        {
            return ChannelResult.Transient("smtp_not_configured");
        }

        string? password = isOverride ? null : platform.Password;
        if (isOverride && settings.PasswordRef is { Length: > 0 } reference)
        {
            var prefix = platform.OrganizationSecretPrefix.Replace("{organizationId}", message.OrganizationId.ToString("D"), StringComparison.Ordinal);
            if (!reference.StartsWith(prefix, StringComparison.Ordinal) || secrets is null)
            {
                return ChannelResult.PermanentFailure("smtp_secret_refused");
            }

            try
            {
                password = await secrets.ResolveAsync(reference, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return ChannelResult.Transient("smtp_secret_unavailable");
            }
        }

        if (settings.Security == SmtpSecurity.None && (!string.IsNullOrEmpty(settings.Username) || !string.IsNullOrEmpty(password)))
        {
            return ChannelResult.PermanentFailure("smtp_insecure_auth"); // credentials never travel unencrypted
        }

        if (!MailboxAddress.TryParse(settings.FromAddress, out var from) || from is null)
        {
            return ChannelResult.PermanentFailure("from_invalid");
        }

        var mime = Build(message, from, settings.FromName, to);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(platform.TimeoutSeconds));
            using var client = new SmtpClient { Timeout = platform.TimeoutSeconds * 1000 };
            if (trust is not null)
            {
                client.ServerCertificateValidationCallback = trust.Validate;
            }

            using var socket = await ConnectAsync(settings.Host, settings.Port, allowPrivate: !isOverride || platform.AllowPrivateNetworks, timeout.Token);
            await client.ConnectAsync(socket, settings.Host, settings.Port, settings.Security switch { SmtpSecurity.Tls => SecureSocketOptions.SslOnConnect, SmtpSecurity.StartTls => SecureSocketOptions.StartTls, _ => SecureSocketOptions.None }, timeout.Token);
            if (!string.IsNullOrEmpty(settings.Username))
            {
                await client.AuthenticateAsync(settings.Username, password ?? string.Empty, timeout.Token);
            }

            await client.SendAsync(mime, timeout.Token);
            await client.DisconnectAsync(true, CancellationToken.None);
            return ChannelResult.Success;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return ChannelResult.Transient("timeout");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var result = Map(ex);
            LogFailed(logger, message.OrganizationId, result.Code ?? "unknown", ex.GetType().Name);
            return result;
        }
    }

    /// <summary>A 5xx reply to a recipient, sender or message is permanent, a 4xx reply is transient, authentication and network problems are transient (an operator can fix them before the last attempt).</summary>
    public static ChannelResult Map(Exception ex) => ex switch
    {
        SmtpCommandException { StatusCode: >= SmtpStatusCode.MailboxUnavailable } c when (int)c.StatusCode >= 500 => ChannelResult.PermanentFailure($"smtp_{(int)c.StatusCode}"),
        SmtpCommandException c => ChannelResult.Transient($"smtp_{(int)c.StatusCode}"),
        AuthenticationException => ChannelResult.Transient("smtp_auth_failed"),
        SslHandshakeException => ChannelResult.Transient("smtp_tls_failed"),
        SmtpProtocolException => ChannelResult.Transient("smtp_protocol"),
        SocketException or IOException => ChannelResult.Transient("connect_failed"),
        BlockedAddressException => ChannelResult.PermanentFailure("blocked_address"),
        _ => ChannelResult.Transient("smtp_error"),
    };

    private static MimeMessage Build(OutgoingMessage message, MailboxAddress from, string? fromName, MailboxAddress to)
    {
        var mime = new MimeMessage();
        mime.From.Add(string.IsNullOrWhiteSpace(fromName) ? from : new MailboxAddress(fromName.Replace('\r', ' ').Replace('\n', ' '), from.Address));
        mime.To.Add(to);
        mime.Subject = message.Subject.Replace('\r', ' ').Replace('\n', ' ');
        var body = new BodyBuilder { HtmlBody = message.BodyHtml, TextBody = message.BodyText };
        mime.Body = body.ToMessageBody();
        return mime;
    }

    /// <summary>Resolves the name here and connects to a checked address itself, so a DNS answer cannot change between the check and the connect (AB-16).</summary>
    private static async Task<Socket> ConnectAsync(string host, int port, bool allowPrivate, CancellationToken cancellationToken)
    {
        var addresses = IPAddress.TryParse(host, out var literal) ? [literal] : await Dns.GetHostAddressesAsync(host, cancellationToken);
        var allowed = addresses.Where(a => allowPrivate || IsPublic(a)).ToArray();
        if (allowed.Length == 0)
        {
            throw new BlockedAddressException();
        }

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(allowed, port, cancellationToken);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public static bool IsPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any) || address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast)
        {
            return false;
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            return (address.GetAddressBytes()[0] & 0xFE) != 0xFC;
        }

        var b = address.GetAddressBytes();
        return !(b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254) || (b[0] == 100 && b[1] is >= 64 and <= 127)
            || (b[0] == 192 && b[1] == 0 && b[2] == 0) || (b[0] == 198 && b[1] is 18 or 19) || b[0] >= 224 || b[0] == 0);
    }

    [LoggerMessage(EventId = 37, Level = LogLevel.Warning, Message = "SMTP send failed for organization {OrganizationId}: {Code} ({ErrorType})")]
    private static partial void LogFailed(ILogger logger, Guid organizationId, string code, string errorType);
}

internal sealed class BlockedAddressException : Exception;
