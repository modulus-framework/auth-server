using System.Net.Sockets;
using System.Text;
using Npgsql;

namespace Synvro.BuildingBlocks.Infrastructure.Health;

public sealed class PostgresHealthComponent(string connectionString) : IHealthComponent
{
    public string Name => "postgres";

    public async Task<ComponentHealth> CheckAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(cancellationToken);
            await using var command = new NpgsqlCommand("SELECT 1", connection);
            await command.ExecuteScalarAsync(cancellationToken);
            return new ComponentHealth(Name, HealthState.Up, DateTimeOffset.UtcNow, null);
        }
        catch (Exception ex) when (ex is NpgsqlException or SocketException or IOException or TimeoutException or InvalidOperationException)
        {
            return new ComponentHealth(Name, HealthState.Down, null, "unreachable");
        }
    }
}

/// <summary>Valkey readiness through a plain RESP <c>PING</c> (no client library needed for the probe).</summary>
public sealed class ValkeyHealthComponent(string host, int port, string? password = null) : IHealthComponent
{
    public string Name => "valkey";

    public async Task<ComponentHealth> CheckAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(host, port, cancellationToken);
            var stream = client.GetStream();
            if (password is not null)
            {
                await stream.WriteAsync(Encode("AUTH", password), cancellationToken);
                if (!(await ReadLineAsync(stream, cancellationToken)).StartsWith('+'))
                {
                    return new ComponentHealth(Name, HealthState.Down, null, "authentication failed");
                }
            }

            await stream.WriteAsync(Encode("PING"), cancellationToken);
            var reply = await ReadLineAsync(stream, cancellationToken);
            return reply.StartsWith("+PONG", StringComparison.Ordinal)
                ? new ComponentHealth(Name, HealthState.Up, DateTimeOffset.UtcNow, null)
                : new ComponentHealth(Name, HealthState.Down, null, "unexpected reply");
        }
        catch (Exception ex) when (ex is SocketException or IOException or ObjectDisposedException)
        {
            return new ComponentHealth(Name, HealthState.Down, null, "unreachable");
        }
    }

    private static byte[] Encode(params string[] parts)
    {
        var builder = new StringBuilder().Append('*').Append(parts.Length).Append("\r\n");
        foreach (var part in parts)
        {
            builder.Append('$').Append(Encoding.UTF8.GetByteCount(part)).Append("\r\n").Append(part).Append("\r\n");
        }

        return Encoding.UTF8.GetBytes(builder.ToString());
    }

    private static async Task<string> ReadLineAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[128];
        var read = await stream.ReadAsync(buffer, cancellationToken);
        return Encoding.ASCII.GetString(buffer, 0, read);
    }
}

/// <summary>OpenBao readiness from <c>/v1/sys/health</c> (sealed, uninitialised and unreachable are down).</summary>
public sealed class OpenBaoHealthComponent(HttpClient client) : IHealthComponent
{
    public string Name => "openbao";

    public async Task<ComponentHealth> CheckAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var response = await client.GetAsync(new Uri("/v1/sys/health", UriKind.Relative), cancellationToken);
            return (int)response.StatusCode switch
            {
                200 or 429 or 472 or 473 => new ComponentHealth(Name, HealthState.Up, DateTimeOffset.UtcNow, null),
                501 => new ComponentHealth(Name, HealthState.Down, null, "not initialised"),
                503 => new ComponentHealth(Name, HealthState.Down, null, "sealed"),
                _ => new ComponentHealth(Name, HealthState.Down, null, "unexpected status"),
            };
        }
        catch (HttpRequestException)
        {
            return new ComponentHealth(Name, HealthState.Down, null, "unreachable");
        }
    }
}

public sealed class MigrationsHealthComponent(IPendingMigrationsProbe probe) : IHealthComponent
{
    public string Name => "migrations";

    public async Task<ComponentHealth> CheckAsync(CancellationToken cancellationToken)
    {
        var pending = await probe.GetPendingAsync(cancellationToken);
        return pending.Count == 0
            ? new ComponentHealth(Name, HealthState.Up, DateTimeOffset.UtcNow, null)
            : new ComponentHealth(Name, HealthState.Down, null, "pending migrations");
    }
}
