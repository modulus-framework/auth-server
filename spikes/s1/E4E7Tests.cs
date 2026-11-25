using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Synvro.Spikes.S1;

[Trait("Spike", "S1")]
public class E4E7Tests
{
    private static async Task<string> TokenAsync(HttpClient client, string clientId, string secret)
    {
        var r = await client.PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials", ["client_id"] = clientId, ["client_secret"] = secret,
        }));
        var body = await r.Content.ReadAsStringAsync();
        Assert.True(r.StatusCode == HttpStatusCode.OK, body);
        return JsonDocument.Parse(body).RootElement.GetProperty("access_token").GetString()!;
    }

    private static async Task<IList<SecurityKey>> JwksAsync(HttpClient client)
    {
        using var doc = JsonDocument.Parse(await client.GetStringAsync("/connect/jwks"));
        return new JsonWebKeySet(doc.RootElement.GetRawText()).GetSigningKeys();
    }

    // E4: rotate organization A's key while tokens are issued continuously. A validator holds a JWKS snapshot taken after publication
    // (the overlap window), so tokens signed with the new key validate against it; the old key stays until tokens signed with it have expired.
    [Fact]
    public async Task E4_rotation_under_load_has_no_validation_failures_and_does_not_touch_B()
    {
        using var host = await OrgHostFactory.StartAsync();
        var clients = host.Services.GetRequiredService<OrgClients>();
        var keys = host.Services.GetRequiredService<OrgKeyStore>();
        var cache = host.Services.GetRequiredService<OrgOptionsCache>();
        clients.Register("a", "c", "s");
        clients.Register("b", "c", "s");
        var a = OrgHostFactory.ClientFor(host, "a");
        var b = OrgHostFactory.ClientFor(host, "b");
        var handler = new JsonWebTokenHandler();
        var oldKid = keys.KeyId("a");
        var bKidBefore = keys.KeyId("b");

        IList<SecurityKey> snapshot = await JwksAsync(a);
        var failures = 0;
        var issuedWithNew = 0;
        string? newKid = null;
        using var stop = new CancellationTokenSource();

        var load = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                var token = await TokenAsync(a, "c", "s");
                var kid = new JsonWebToken(token).Kid;
                var snap = Volatile.Read(ref snapshot);
                var result = await handler.ValidateTokenAsync(token, new TokenValidationParameters
                {
                    ValidIssuer = "https://a.auth.localhost/", IssuerSigningKeys = snap, ValidateAudience = false,
                });
                if (!result.IsValid)
                {
                    Interlocked.Increment(ref failures);
                }

                if (kid == newKid)
                {
                    Interlocked.Increment(ref issuedWithNew);
                }

                await Task.Delay(5);
            }
        });

        await Task.Delay(300);
        newKid = keys.Publish("a");                      // 1. publish: in JWKS, not signing
        cache.Invalidate("a");
        Volatile.Write(ref snapshot, await JwksAsync(a)); // validators refresh and now know the new key
        Assert.Equal(2, snapshot.Count);
        await Task.Delay(300);
        Assert.NotEqual(newKid, new JsonWebToken(await TokenAsync(a, "c", "s")).Kid); // still signing with the old key before activation

        keys.Activate("a", newKid);                       // 2. activate
        cache.Invalidate("a");
        await Task.Delay(400);
        Assert.Equal(newKid, new JsonWebToken(await TokenAsync(a, "c", "s")).Kid);

        keys.Retire("a", oldKid);                         // 3. retire after the retention window (tokens signed with the old key have expired)
        cache.Invalidate("a");
        await Task.Delay(300);
        stop.Cancel();
        await load;

        Assert.Equal(0, failures);
        Assert.True(issuedWithNew > 0);
        Assert.Equal(bKidBefore, new JsonWebToken(await TokenAsync(b, "c", "s")).Kid); // B unchanged
        Assert.Single(await JwksAsync(a));
    }

    // E7 (in-process, ES256 with in-memory keys): 100 organizations, token endpoint under concurrency. Informative: the budget for signing is S2's.
    [Fact]
    public async Task E7_token_endpoint_latency_with_100_organizations_and_cached_options()
    {
        var orgs = Enumerable.Range(0, 100).Select(i => $"o{i}").ToArray();
        using var host = await OrgHostFactory.StartAsync(hosts: orgs);
        var clients = host.Services.GetRequiredService<OrgClients>();
        foreach (var o in orgs)
        {
            clients.Register(o, "c", "s");
        }

        var cache = host.Services.GetRequiredService<OrgOptionsCache>();
        foreach (var o in orgs.Take(5)) // warm a few so the run mixes cold and warm organizations
        {
            await TokenAsync(OrgHostFactory.ClientFor(host, o), "c", "s");
        }

        var latencies = new System.Collections.Concurrent.ConcurrentBag<double>();
        using var gate = new SemaphoreSlim(64);
        var sw = Stopwatch.StartNew();
        await Task.WhenAll(Enumerable.Range(0, 5000).Select(async _ =>
        {
            await gate.WaitAsync();
            try
            {
                var o = orgs[Random.Shared.Next(orgs.Length)];
                var t = Stopwatch.StartNew();
                await TokenAsync(OrgHostFactory.ClientFor(host, o), "c", "s");
                latencies.Add(t.Elapsed.TotalMilliseconds);
            }
            finally
            {
                gate.Release();
            }
        }));
        sw.Stop();
        var sorted = latencies.Order().ToArray();
        double P(double q) => sorted[(int)(q * (sorted.Length - 1))];
        Console.WriteLine(string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"S1-E7 | 100 organizations | 5000 token requests, concurrency 64 | {5000 / sw.Elapsed.TotalSeconds:F0} req/s | p50 {P(0.5):F1} ms | p95 {P(0.95):F1} ms | p99 {P(0.99):F1} ms | options builds {cache.Builds} | GC mem {GC.GetTotalMemory(false) / 1024 / 1024} MB"));
        Assert.Equal(100, cache.Builds);
        Assert.True(P(0.95) < 150, "NFR-PERF-002: p95 < 150 ms");
    }
}
