using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Infrastructure.Persistence;

namespace Synvro.Modules.KeyLifecycle.Infrastructure;

/// <summary>Where the operator's command connects, and with whose token. The token is a secret: never logged or put in a message.</summary>
public sealed record OpenBaoErasureOptions(string OperatorToken, string TransitMount = "transit", string KvMount = "secret")
{
    public override string ToString() => $"OpenBaoErasureOptions {{ TransitMount = {TransitMount}, KvMount = {KvMount} }}";
}

/// <summary>How many secrets and keys all runs for the organization destroyed.</summary>
public sealed record OpenBaoErasureResult(long Secrets, long Keys);

/// <summary>The command stopped: it destroyed no more and recorded no further step. The message holds paths, key names and status codes, never a token or a secret.</summary>
public sealed class ErasureRefusedException : Exception
{
    public ErasureRefusedException()
    {
    }

    public ErasureRefusedException(string message)
        : base(message)
    {
    }

    public ErasureRefusedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// FR-RLM-010 (4): destroys an organization's secrets and then its keys in OpenBao, with the operator's own token. No running service has the right to; this runs as a command.
/// <para>It starts only after every data step is complete. It destroys the KV secrets under the organization's two paths and every Transit key whose name starts with the
/// organization's id, with or without a record. A step is recorded only once what it destroyed is seen to be gone. Running it again is harmless.</para>
/// <para>An OpenBao that holds none of the recorded keys looks like one where they are already destroyed, and may simply be the wrong one: the command then destroys and records
/// nothing unless the operator confirms.</para>
/// </summary>
public sealed class OpenBaoErasure(NpgsqlDataSource eraser, HttpClient http, OpenBaoErasureOptions options, IClock clock)
{
    private const int MaxFolderDepth = 8;

    public async Task<OpenBaoErasureResult> RunAsync(Guid organizationId, bool acceptMissingKeys, CancellationToken cancellationToken)
    {
        await using var connection = await eraser.OpenConnectionAsync(cancellationToken);
        var (secretsDone, keysDone, references) = await InTransactionAsync(connection, organizationId, async tx =>
        {
            await using (var started = new NpgsqlCommand("SELECT organizations.erasure_started(@o)", connection, tx))
            {
                started.Parameters.AddWithValue("o", organizationId);
                if (!(bool)(await started.ExecuteScalarAsync(cancellationToken))!)
                {
                    throw new ErasureRefusedException("The erasure of this organization has not started.");
                }
            }

            foreach (var step in ErasureStepNames.Data)
            {
                if (await ErasureStepRecords.ReadAsync(tx, step, organizationId, cancellationToken) is not { Completed: true })
                {
                    throw new ErasureRefusedException($"The data step '{step}' is not complete. Stored data is erased first, and keys last.");
                }
            }

            var vaultRefs = new List<string>();
            await using (var command = new NpgsqlCommand("SELECT vault_ref FROM keys.key_versions WHERE organization_id = @o", connection, tx))
            {
                command.Parameters.AddWithValue("o", organizationId);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    vaultRefs.Add(reader.GetString(0));
                }
            }

            return (
                await ErasureStepRecords.ReadAsync(tx, ErasureStepNames.Secrets, organizationId, cancellationToken),
                await ErasureStepRecords.ReadAsync(tx, ErasureStepNames.Keys, organizationId, cancellationToken),
                vaultRefs);
        }, cancellationToken);
        if (secretsDone is { Completed: true } && keysDone is { Completed: true })
        {
            return new OpenBaoErasureResult(secretsDone.Items, keysDone.Items);
        }

        var prefix = $"{organizationId:N}-";
        if (references.Any(r => !r.StartsWith(prefix, StringComparison.Ordinal) || !IsPlainName(r)))
        {
            throw new ErasureRefusedException("A key record names a key that is not this organization's. Nothing was destroyed; find out how the record came to be.");
        }

        // Everything that can show a wrong address or mount is looked at before anything is destroyed.
        await RequireMountAsync(options.KvMount, "kv", cancellationToken);
        await RequireMountAsync(options.TransitMount, "transit", cancellationToken);
        var keys = await KeyNamesAsync(prefix, cancellationToken);
        if (references.Count > 0 && !references.Any(keys.Contains) && keysDone is not { Items: > 0 } && !acceptMissingKeys)
        {
            throw new ErasureRefusedException(
                "This OpenBao holds none of the organization's recorded keys. Check the address and the Transit mount. If the keys really were destroyed before, run again and confirm it.");
        }

        var secrets = secretsDone is { Completed: true } ? secretsDone : await DestroySecretsAsync(connection, organizationId, cancellationToken);
        var destroyed = keysDone is { Completed: true } ? keysDone : await DestroyKeysAsync(connection, organizationId, prefix, keys, references, cancellationToken);
        return new OpenBaoErasureResult(secrets.Items, destroyed.Items);
    }

    private async Task<ErasureStepResult> DestroySecretsAsync(NpgsqlConnection connection, Guid organizationId, CancellationToken cancellationToken)
    {
        foreach (var path in await SecretPathsAsync(organizationId, cancellationToken))
        {
            await ExpectAsync(HttpMethod.Delete, $"{options.KvMount}/metadata/{path}", null, cancellationToken); // removes every version
            await CountAsync(connection, organizationId, ErasureStepNames.Secrets, cancellationToken);
        }

        if ((await SecretPathsAsync(organizationId, cancellationToken)).Count > 0)
        {
            throw new ErasureRefusedException("Secrets of the organization are still there after deleting them.");
        }

        return await CompleteAsync(connection, organizationId, ErasureStepNames.Secrets, cancellationToken);
    }

    private async Task<ErasureStepResult> DestroyKeysAsync(
        NpgsqlConnection connection, Guid organizationId, string prefix, IReadOnlyList<string> keys, IReadOnlyList<string> references, CancellationToken cancellationToken)
    {
        foreach (var key in keys)
        {
            await ExpectAsync(HttpMethod.Post, $"{options.TransitMount}/keys/{key}/config", """{"deletion_allowed":true}""", cancellationToken);
            await ExpectAsync(HttpMethod.Delete, $"{options.TransitMount}/keys/{key}", null, cancellationToken);
            await CountAsync(connection, organizationId, ErasureStepNames.Keys, cancellationToken);
        }

        foreach (var key in keys.Union(references, StringComparer.Ordinal))
        {
            var (status, _) = await SendAsync(HttpMethod.Get, $"{options.TransitMount}/keys/{key}", null, cancellationToken);
            if (status != HttpStatusCode.NotFound)
            {
                throw new ErasureRefusedException($"The key '{key}' is not shown to be gone ({(int)status}).");
            }
        }

        if ((await KeyNamesAsync(prefix, cancellationToken)).Count > 0)
        {
            throw new ErasureRefusedException("Keys of the organization are still there after deleting them.");
        }

        return await CompleteAsync(connection, organizationId, ErasureStepNames.Keys, cancellationToken);
    }

    private async Task RequireMountAsync(string mount, string type, CancellationToken cancellationToken)
    {
        var body = await ExpectAsync(HttpMethod.Get, $"sys/mounts/{mount}", null, cancellationToken);
        var data = body?["data"] ?? body;
        if ((string?)data?["type"] != type || (type == "kv" && (string?)data?["options"]?["version"] != "2"))
        {
            throw new ErasureRefusedException($"The mount '{mount}' is not a {(type == "kv" ? "KV version 2" : "Transit")} engine.");
        }
    }

    private async Task<List<string>> KeyNamesAsync(string prefix, CancellationToken cancellationToken)
    {
        var names = (await ListAsync($"{options.TransitMount}/keys", cancellationToken)).Where(n => n.StartsWith(prefix, StringComparison.Ordinal)).ToList();
        return names.All(IsPlainName) ? names : throw new ErasureRefusedException("A key of the organization has a name that cannot be used in a path.");
    }

    private async Task<List<string>> SecretPathsAsync(Guid organizationId, CancellationToken cancellationToken)
    {
        var paths = new List<string>();
        foreach (var root in (string[])[$"organizations/{organizationId:D}/", $"synvro/organizations/{organizationId:D}/"])
        {
            await WalkAsync(root, 0, paths, cancellationToken);
        }

        return paths;
    }

    private async Task WalkAsync(string folder, int depth, List<string> paths, CancellationToken cancellationToken)
    {
        foreach (var name in await ListAsync($"{options.KvMount}/metadata/{folder}", cancellationToken))
        {
            var isFolder = name.EndsWith('/');
            var segment = isFolder ? name[..^1] : name;
            // A name such as ".." would lead the delete out of the organization's folder.
            if (!IsPlainName(segment) || depth >= MaxFolderDepth)
            {
                throw new ErasureRefusedException($"A secret under '{folder}' has a name or depth the command does not handle. Delete it by hand and run again.");
            }

            if (isFolder)
            {
                await WalkAsync(folder + segment + "/", depth + 1, paths, cancellationToken);
            }
            else
            {
                paths.Add(folder + segment);
            }
        }
    }

    private static bool IsPlainName(string name) =>
        name.Length > 0 && name is not ("." or "..") && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    private async Task<IReadOnlyList<string>> ListAsync(string path, CancellationToken cancellationToken)
    {
        var (status, body) = await SendAsync(HttpMethod.Get, path.TrimEnd('/') + "?list=true", null, cancellationToken);
        return status switch
        {
            HttpStatusCode.NotFound => [], // an empty folder
            HttpStatusCode.OK when body?["data"]?["keys"] is JsonArray keys => [.. keys.Select(k => (string)k!)],
            _ => throw new ErasureRefusedException($"OpenBao did not list '{path}' ({(int)status})."),
        };
    }

    private async Task<JsonNode?> ExpectAsync(HttpMethod method, string path, string? json, CancellationToken cancellationToken)
    {
        var (status, body) = await SendAsync(method, path, json, cancellationToken);
        return status is HttpStatusCode.OK or HttpStatusCode.NoContent ? body : throw new ErasureRefusedException($"OpenBao refused {method} '{path}' ({(int)status}).");
    }

    private async Task<(HttpStatusCode Status, JsonNode? Body)> SendAsync(HttpMethod method, string path, string? json, CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(method, "v1/" + path);
            request.Headers.Add("X-Vault-Token", options.OperatorToken);
            if (json is not null)
            {
                request.Content = new StringContent(json, Encoding.UTF8, "application/json");
            }

            using var response = await http.SendAsync(request, cancellationToken);
            var text = await response.Content.ReadAsStringAsync(cancellationToken);
            return (response.StatusCode, response.IsSuccessStatusCode && text.Length > 0 ? JsonNode.Parse(text) : null);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw new ErasureRefusedException($"OpenBao could not be asked: {method} '{path}' ({ex.GetType().Name}).");
        }
        catch (FormatException)
        {
            // The exception is left out: it would quote the header, which is the token.
            throw new ErasureRefusedException("The operator token is not a usable header value.");
        }
    }

    private static Task<bool> CountAsync(NpgsqlConnection connection, Guid organizationId, string step, CancellationToken cancellationToken) =>
        InTransactionAsync(connection, organizationId, async tx =>
        {
            await ErasureStepRecords.AddAsync(tx, step, organizationId, 1, null, cancellationToken);
            return true;
        }, cancellationToken);

    private Task<ErasureStepResult> CompleteAsync(NpgsqlConnection connection, Guid organizationId, string step, CancellationToken cancellationToken) =>
        InTransactionAsync(connection, organizationId, async tx =>
        {
            await ErasureStepRecords.AddAsync(tx, step, organizationId, 0, clock.UtcNow, cancellationToken);
            return (await ErasureStepRecords.ReadAsync(tx, step, organizationId, cancellationToken))!;
        }, cancellationToken);

    private static Task<T> InTransactionAsync<T>(NpgsqlConnection connection, Guid organizationId, Func<NpgsqlTransaction, Task<T>> work, CancellationToken cancellationToken) =>
        ErasureStepRecords.InTransactionAsync(connection, organizationId, work, cancellationToken);
}
