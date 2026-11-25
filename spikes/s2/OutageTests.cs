using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Synvro.Spikes.S2;

[Trait("Spike", "S2")]
public class OutageTests
{
    private static readonly string[] DefaultPolicy = ["default"];

    private static void Docker(string verb)
    {
        using var p = Process.Start(new ProcessStartInfo("docker", $"{verb} synvro-s2-bao") { RedirectStandardOutput = true, RedirectStandardError = true })!;
        p.WaitForExit();
        Assert.Equal(0, p.ExitCode);
    }

    // E5: OpenBao unreachable (container paused: connections hang, as with a network partition). Transit signing stops at once and resumes
    // without a restart; KV signing continues from the in-memory key; verification with a cached public key never needs OpenBao.
    [Fact]
    public async Task E5_outage_stops_transit_signing_immediately_and_recovers_without_restart()
    {
        var admin = new Bao();
        await Bao.EnsureTransitAsync(admin);
        var key = "out-" + Guid.NewGuid().ToString("N")[..8];
        await admin.PostAsync($"transit/keys/{key}", new { type = "ecdsa-p256" });
        var publicKey = (await admin.GetAsync($"transit/keys/{key}")).GetProperty("keys").GetProperty("1").GetProperty("public_key").GetString()!;
        using var ec = ECDsa.Create();
        ec.ImportFromPem(publicKey); // what the application holds for JWKS and validation (from PostgreSQL in production)
        using var kvKey = ECDsa.Create(ECCurve.NamedCurves.nistP256); // what KV mode holds in memory
        var input = Encoding.ASCII.GetBytes("header.payload");
        var fast = new Bao(timeout: TimeSpan.FromSeconds(2));

        var sigText = (await fast.PostAsync($"transit/sign/{key}", new { input = Bao.B64(input), hash_algorithm = "sha2-256", marshaling_algorithm = "jws" })).GetProperty("signature").GetString()!;
        var sig = Bao.FromB64Url(sigText[(sigText.LastIndexOf(':') + 1)..]);
        Docker("pause");
        try
        {
            var sw = Stopwatch.StartNew();
            await Assert.ThrowsAnyAsync<Exception>(() => fast.PostAsync($"transit/sign/{key}", new { input = Bao.B64(input), hash_algorithm = "sha2-256", marshaling_algorithm = "jws" }));
            var failedAfter = sw.Elapsed;

            Assert.True(ec.VerifyData(input, sig, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)); // validation: no OpenBao needed
            Assert.NotEmpty(kvKey.SignData(input, HashAlgorithmName.SHA256)); // KV mode keeps signing during the outage (until the cache TTL)
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"S2-E5 | OpenBao unreachable: Transit sign failed after {failedAfter.TotalSeconds:F1} s (client timeout 2 s); verification with cached public key OK; KV-mode local signing OK"));
        }
        finally
        {
            Docker("unpause");
        }

        var again = await new Bao().PostAsync($"transit/sign/{key}", new { input = Bao.B64(input), hash_algorithm = "sha2-256", marshaling_algorithm = "jws" });
        Assert.StartsWith("vault:v1:", again.GetProperty("signature").GetString());

        // Token expiry/renewal failure behaves like an outage: a revoked token is refused with 403 (fail closed), never a weaker path.
        var tok = (await admin.PostRootAsync("auth/token/create", new { policies = DefaultPolicy, ttl = "1h" })).GetProperty("auth").GetProperty("client_token").GetString()!;
        await admin.PostAsync("auth/token/revoke", new { token = tok });
        Assert.Equal(403, (await new Bao(tok).SendAsync(HttpMethod.Post, $"transit/sign/{key}", new { input = Bao.B64(input) })).Status);
    }
}
