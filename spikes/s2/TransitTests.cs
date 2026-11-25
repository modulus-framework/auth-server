using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Synvro.Spikes.S2;

[Trait("Spike", "S2")]
public class TransitTests
{
    private static readonly Bao Admin = new();

    private static byte[] SigningInput() =>
        Encoding.ASCII.GetBytes(Bao.B64Url("""{"alg":"ES256","kid":"k1"}"""u8.ToArray()) + "." + Bao.B64Url("""{"iss":"https://a.auth.localhost/","sub":"u"}"""u8.ToArray()));

    private static async Task<byte[]> SignAsync(Bao bao, string key, byte[] input, string algorithm)
    {
        object body = algorithm switch
        {
            "ES256" => new { input = Bao.B64(input), hash_algorithm = "sha2-256", marshaling_algorithm = "jws" },
            "RS256" => new { input = Bao.B64(input), hash_algorithm = "sha2-256", signature_algorithm = "pkcs1v15" },
            _ => new { input = Bao.B64(input) },
        };
        var data = await bao.PostAsync($"transit/sign/{key}", body);
        var sig = data.GetProperty("signature").GetString()!;
        return Bao.FromB64Url(sig[(sig.LastIndexOf(':') + 1)..]);
    }

    // E1: which algorithms Transit offers, and whether the output is a valid JWS signature verified by an independent verifier (.NET primitives).
    [Fact]
    public async Task E1_transit_signs_ES256_and_RS256_as_valid_JWS_and_EdDSA_is_available_but_not_in_dotnet_jwt()
    {
        await Bao.EnsureTransitAsync(Admin);
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var input = SigningInput();

        // ES256: Transit offers marshaling_algorithm=jws, so the signature is already raw R||S.
        await Admin.PostAsync($"transit/keys/es-{suffix}", new { type = "ecdsa-p256" });
        var es = await SignAsync(Admin, $"es-{suffix}", input, "ES256");
        Assert.Equal(64, es.Length);
        var esKey = (await Admin.GetAsync($"transit/keys/es-{suffix}")).GetProperty("keys").GetProperty("1").GetProperty("public_key").GetString()!;
        using var ec = ECDsa.Create();
        ec.ImportFromPem(esKey);
        Assert.True(ec.VerifyData(input, es, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));

        // RS256: PKCS#1 v1.5 with SHA-256.
        await Admin.PostAsync($"transit/keys/rs-{suffix}", new { type = "rsa-2048" });
        var rs = await SignAsync(Admin, $"rs-{suffix}", input, "RS256");
        var rsKey = (await Admin.GetAsync($"transit/keys/rs-{suffix}")).GetProperty("keys").GetProperty("1").GetProperty("public_key").GetString()!;
        using var rsa = RSA.Create();
        rsa.ImportFromPem(rsKey);
        Assert.True(rsa.VerifyData(input, rs, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));

        // EdDSA: Transit signs and verifies (ed25519). .NET has no Ed25519 primitive, so the independent check is Transit's own verify endpoint.
        await Admin.PostAsync($"transit/keys/ed-{suffix}", new { type = "ed25519" });
        var edSig = (await Admin.PostAsync($"transit/sign/ed-{suffix}", new { input = Bao.B64(input) })).GetProperty("signature").GetString()!;
        var verify = await Admin.PostAsync($"transit/verify/ed-{suffix}", new { input = Bao.B64(input), signature = edSig });
        Assert.True(verify.GetProperty("valid").GetBoolean());

        // Private keys are not exportable unless explicitly allowed at creation.
        var (status, _) = await Admin.SendAsync(HttpMethod.Get, $"transit/export/signing-key/es-{suffix}/1");
        Assert.NotEqual(200, status);
    }

    // E2: sign latency at 200 tokens/s (30 s window instead of 5 min), single calls versus batch_input.
    [Fact]
    public async Task E2_sign_latency_at_200_per_second_single_and_batched()
    {
        await Bao.EnsureTransitAsync(Admin);
        var key = "lat-" + Guid.NewGuid().ToString("N")[..8];
        await Admin.PostAsync($"transit/keys/{key}", new { type = "ecdsa-p256" });
        var input = SigningInput();

        static string Pct(List<double> l, double q) => l.Order().ToArray()[(int)(q * (l.Count - 1))].ToString("F1", CultureInfo.InvariantCulture);

        // single remote call per token, open-loop 200/s for 30 s
        var single = new System.Collections.Concurrent.ConcurrentBag<double>();
        var sw = Stopwatch.StartNew();
        var tasks = new List<Task>();
        for (var i = 0; i < 6000; i++)
        {
            var due = TimeSpan.FromMilliseconds(i * 5);
            var wait = due - sw.Elapsed;
            if (wait > TimeSpan.Zero)
            {
                await Task.Delay(wait);
            }

            tasks.Add(Task.Run(async () =>
            {
                var t = Stopwatch.StartNew();
                await SignAsync(Admin, key, input, "ES256");
                single.Add(t.Elapsed.TotalMilliseconds);
            }));
        }

        await Task.WhenAll(tasks);
        var s = single.ToList();

        // micro-batching: collect requests for 5 ms windows, one batch_input call each
        var batched = new System.Collections.Concurrent.ConcurrentBag<double>();
        var queue = new System.Collections.Concurrent.ConcurrentQueue<(TaskCompletionSource Done, Stopwatch Timer)>();
        using var stop = new CancellationTokenSource();
        var pump = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested || !queue.IsEmpty)
            {
                await Task.Delay(5);
                var batch = new List<(TaskCompletionSource Done, Stopwatch Timer)>();
                while (queue.TryDequeue(out var item))
                {
                    batch.Add(item);
                }

                if (batch.Count == 0)
                {
                    continue;
                }

                var data = await Admin.PostAsync($"transit/sign/{key}", new
                {
                    batch_input = batch.Select(_ => new { input = Bao.B64(input) }).ToArray(),
                    hash_algorithm = "sha2-256",
                    marshaling_algorithm = "jws",
                });
                Assert.Equal(batch.Count, data.GetProperty("batch_results").GetArrayLength());
                foreach (var (done, timer) in batch)
                {
                    batched.Add(timer.Elapsed.TotalMilliseconds);
                    done.SetResult();
                }
            }
        });
        sw.Restart();
        tasks.Clear();
        for (var i = 0; i < 6000; i++)
        {
            var due = TimeSpan.FromMilliseconds(i * 5);
            var wait = due - sw.Elapsed;
            if (wait > TimeSpan.Zero)
            {
                await Task.Delay(wait);
            }

            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            queue.Enqueue((tcs, Stopwatch.StartNew()));
            tasks.Add(tcs.Task);
        }

        await Task.WhenAll(tasks);
        stop.Cancel();
        await pump;
        var b = batched.ToList();

        Console.WriteLine($"S2-E2 | OpenBao 2.7.3 dev, loopback | 6000 ES256 signatures at 200/s | single call: p50 {Pct(s, 0.5)} p95 {Pct(s, 0.95)} p99 {Pct(s, 0.99)} ms | 5 ms micro-batch: p50 {Pct(b, 0.5)} p95 {Pct(b, 0.95)} p99 {Pct(b, 0.99)} ms");
        Assert.True(s.Order().ToArray()[(int)(0.95 * (s.Count - 1))] < 100, "single-call p95 within the 150 ms /connect/token budget");
    }

    // E3: KV alternative: key material read from KV v2, signing in process.
    [Fact]
    public async Task E3_kv_signing_keeps_the_private_key_in_process_memory()
    {
        var path = "secret/data/s2/kv-" + Guid.NewGuid().ToString("N")[..8];
        using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        await Admin.PostAsync(path, new { data = new { pkcs8 = Bao.B64(ec.ExportPkcs8PrivateKey()) } });

        var sw = Stopwatch.StartNew();
        var read = (await Admin.GetAsync(path)).GetProperty("data").GetProperty("pkcs8").GetString()!;
        var load = sw.Elapsed.TotalMilliseconds;
        using var local = ECDsa.Create();
        local.ImportPkcs8PrivateKey(Convert.FromBase64String(read), out _);

        var input = SigningInput();
        var latencies = new List<double>();
        for (var i = 0; i < 5000; i++)
        {
            var t = Stopwatch.StartNew();
            _ = local.SignData(input, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            latencies.Add(t.Elapsed.TotalMilliseconds);
        }

        var sorted = latencies.Order().ToArray();
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"S2-E3 | KV load {load:F1} ms once per TTL | local ES256 sign p50 {sorted[2500]:F3} ms p95 {sorted[4749]:F3} ms | key bytes live in the process (exportable from a memory dump)"));
        Assert.True(local.VerifyData(input, local.SignData(input, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
    }
}
