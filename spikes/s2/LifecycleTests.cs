using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json;

namespace Synvro.Spikes.S2;

/// <summary>Key lifecycle of docs/architecture/state-machines.md on Transit, one Transit key per kid: Generated, Active, Retiring, Retired, Destroyed, Revoked.</summary>
public sealed class KeyLifecycle(Bao admin)
{
    public enum State { Generated, Active, Retiring, Retired, Revoked, Destroyed }

    public sealed record Key(string Organization, string Kid, State State);

    private readonly object _gate = new();
    private readonly List<Key> _keys = [];

    private static string Name(string org, string kid) => $"{org}-{kid}";

    public async Task<Key> GenerateAsync(string org)
    {
        var kid = Guid.NewGuid().ToString("N")[..12];
        await admin.PostAsync($"transit/keys/{Name(org, kid)}", new { type = "ecdsa-p256" });
        var key = new Key(org, kid, State.Generated);
        lock (_gate)
        {
            _keys.Add(key);
        }

        return key;
    }

    /// <summary>Atomically makes the key Active and the previous Active key Retiring. In production this is one PostgreSQL transaction guarded by a partial unique index.</summary>
    public void Activate(Key key)
    {
        lock (_gate)
        {
            for (var i = 0; i < _keys.Count; i++)
            {
                if (_keys[i].Organization == key.Organization && _keys[i].State == State.Active)
                {
                    _keys[i] = _keys[i] with { State = State.Retiring };
                }
            }

            var idx = _keys.FindIndex(k => k.Kid == key.Kid);
            _keys[idx] = _keys[idx] with { State = State.Active };
        }
    }

    public void Retire(string kid) => Set(kid, State.Retired);

    public void Revoke(string kid) => Set(kid, State.Revoked);

    private void Set(string kid, State state)
    {
        lock (_gate)
        {
            var idx = _keys.FindIndex(k => k.Kid == kid);
            _keys[idx] = _keys[idx] with { State = state };
        }
    }

    public async Task DestroyAsync(string kid)
    {
        Key key;
        lock (_gate)
        {
            key = _keys.Single(k => k.Kid == kid);
        }

        // Deletion must be allowed explicitly on the key (operator path), then the key is deleted; irreversible.
        await admin.PostAsync($"transit/keys/{Name(key.Organization, kid)}/config", new { deletion_allowed = true });
        var (status, _) = await admin.SendAsync(HttpMethod.Delete, $"transit/keys/{Name(key.Organization, kid)}");
        Assert.True(status is 200 or 204, $"delete returned {status}");
        Set(kid, State.Destroyed);
    }

    public IReadOnlyList<Key> Snapshot()
    {
        lock (_gate)
        {
            return [.. _keys];
        }
    }

    public IReadOnlyList<Key> Jwks(string org) => [.. Snapshot().Where(k => k.Organization == org && k.State is State.Active or State.Retiring)];
}

[Trait("Spike", "S2")]
public class LifecycleTests
{
    // E4: one Transit key per kid. Exactly one Active key per organization even under concurrent rotation; JWKS lists Active and Retiring only;
    // deletion needs an explicit allow and is irreversible.
    [Fact]
    public async Task E4_one_active_key_under_concurrent_rotation_and_explicit_irreversible_destroy()
    {
        var admin = new Bao();
        await Bao.EnsureTransitAsync(admin);
        var life = new KeyLifecycle(admin);
        var org = "org" + Guid.NewGuid().ToString("N")[..6];

        var first = await life.GenerateAsync(org);
        life.Activate(first);

        var keys = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => life.GenerateAsync(org)));
        await Task.WhenAll(keys.Select(k => Task.Run(() => life.Activate(k))));
        var snap = life.Snapshot().Where(k => k.Organization == org).ToList();
        Assert.Single(snap, k => k.State == KeyLifecycle.State.Active);
        Assert.Equal(20, snap.Count(k => k.State == KeyLifecycle.State.Retiring) );

        var active = snap.Single(k => k.State == KeyLifecycle.State.Active);
        var retiring = snap.First(k => k.State == KeyLifecycle.State.Retiring);
        life.Retire(retiring.Kid);
        life.Revoke(snap.Last(k => k.State == KeyLifecycle.State.Retiring).Kid);
        Assert.DoesNotContain(life.Jwks(org), k => k.Kid == retiring.Kid);
        Assert.Contains(life.Jwks(org), k => k.Kid == active.Kid);
        Assert.All(life.Jwks(org), k => Assert.True(k.State is KeyLifecycle.State.Active or KeyLifecycle.State.Retiring));

        // Transit refuses deletion until it is explicitly allowed on the key.
        var name = $"{org}-{retiring.Kid}";
        var (status, _) = await admin.SendAsync(HttpMethod.Delete, $"transit/keys/{name}");
        Assert.NotEqual(204, status);
        await life.DestroyAsync(retiring.Kid);

        // Irreversible: the key no longer exists and cannot sign.
        var (afterStatus, _) = await admin.SendAsync(HttpMethod.Post, $"transit/sign/{name}", new { input = Bao.B64([1, 2, 3]) });
        Assert.True(afterStatus is 404 or 400, $"sign after destroy returned {afterStatus}");
    }

    // E8: per-organization isolation. (i) one mount, per-organization key-name prefix and policy; measured for 100 organizations.
    [Fact]
    public async Task E8_prefix_policies_isolate_organizations_on_one_transit_mount()
    {
        var admin = new Bao();
        await Bao.EnsureTransitAsync(admin);
        var run = Guid.NewGuid().ToString("N")[..6];
        var sw = Stopwatch.StartNew();
        var tokens = new Dictionary<string, string>();
        for (var i = 0; i < 100; i++)
        {
            var org = $"o{run}x{i}";
            var policy = $$"""
                path "transit/sign/{{org}}-*" { capabilities = ["update"] }
                path "transit/keys/{{org}}-*" { capabilities = ["read"] }
                """;
            await admin.PostAsync($"sys/policies/acl/{org}", new { policy });
            await admin.PostAsync($"transit/keys/{org}-k1", new { type = "ecdsa-p256" });
            var tok = await admin.PostRootAsync("auth/token/create", new { policies = new[] { org }, no_parent = true, ttl = "1h" });
            tokens[org] = tok.GetProperty("auth").GetProperty("client_token").GetString()!;
        }

        var setup = sw.Elapsed;
        var a = $"o{run}x0";
        var b = $"o{run}x1";
        var asA = new Bao(tokens[a]);
        var input = Bao.B64([1, 2, 3]);

        Assert.Equal(200, (await asA.SendAsync(HttpMethod.Post, $"transit/sign/{a}-k1", new { input })).Status);
        Assert.Equal(403, (await asA.SendAsync(HttpMethod.Post, $"transit/sign/{b}-k1", new { input })).Status);
        Assert.Equal(403, (await asA.SendAsync(HttpMethod.Get, $"transit/keys/{b}-k1")).Status);
        Assert.Equal(403, (await asA.SendAsync(HttpMethod.Get, "transit/keys?list=true")).Status);
        Assert.Equal(403, (await asA.SendAsync(HttpMethod.Post, $"transit/keys/{a}-k2", new { type = "ecdsa-p256" })).Status);        // cannot create or rotate keys
        Assert.Equal(403, (await asA.SendAsync(HttpMethod.Post, $"transit/keys/{a}-k1/rotate")).Status);
        Assert.Equal(403, (await asA.SendAsync(HttpMethod.Post, $"transit/keys/{a}-k1/config", new { deletion_allowed = true })).Status);
        Assert.Equal(403, (await asA.SendAsync(HttpMethod.Get, $"transit/export/signing-key/{a}-k1/1")).Status);                    // cannot export
        Assert.Equal(403, (await asA.SendAsync(HttpMethod.Post, $"sys/policies/acl/{a}", new { policy = "path \"*\" { capabilities = [\"sudo\"] }" })).Status);

        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"S2-E8 (i) one mount + prefix policy + token per organization: 100 organizations provisioned in {setup.TotalSeconds:F1} s ({setup.TotalMilliseconds / 100:F0} ms each), 100 policies, cross-organization sign/read/list/create/rotate/export/policy-change all 403"));
    }

    // E8 (ii) and (iii): mount per organization, namespace per organization. Setup cost and availability only.
    [Fact]
    public async Task E8_mount_per_organization_and_namespaces_cost()
    {
        var admin = new Bao();
        var run = Guid.NewGuid().ToString("N")[..6];
        var sw = Stopwatch.StartNew();
        for (var i = 0; i < 20; i++)
        {
            await admin.PostAsync($"sys/mounts/t{run}x{i}", new { type = "transit" });
            await admin.PostAsync($"t{run}x{i}/keys/k1", new { type = "ecdsa-p256" });
        }

        var mounts = sw.Elapsed;
        var (nsStatus, nsBody) = await admin.SendAsync(HttpMethod.Post, $"sys/namespaces/n{run}");
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"S2-E8 (ii) mount per organization: {mounts.TotalMilliseconds / 20:F0} ms each for mount + key | (iii) namespaces: create returned {nsStatus} {(nsBody is null ? string.Empty : nsBody.RootElement.ToString()[..Math.Min(120, nsBody.RootElement.ToString().Length)])}"));
        Assert.True(mounts.TotalSeconds < 60);
    }
}

[Trait("Spike", "S2")]
public class IsolationPitfallTests
{
    // Pitfall to avoid: a key-name prefix with a separator that can also appear inside an organization id lets one organization sign with another's keys.
    // Rule for spec 006: key names are `<organization uuid without dashes>-<kid>` (fixed length, no separator inside the id).
    [Fact]
    public async Task E8_variable_length_prefixes_collide_and_fixed_length_ids_do_not()
    {
        var admin = new Bao();
        await Bao.EnsureTransitAsync(admin);
        var run = Guid.NewGuid().ToString("N")[..6];
        var shortOrg = $"p{run}";
        var longOrg = $"p{run}-evil";
        await admin.PostAsync($"sys/policies/acl/{shortOrg}", new { policy = $"path \"transit/sign/{shortOrg}-*\" {{ capabilities = [\"update\"] }}" });
        await admin.PostAsync($"transit/keys/{longOrg}-k1", new { type = "ecdsa-p256" });
        var tok = (await admin.PostRootAsync("auth/token/create", new { policies = new[] { shortOrg }, no_parent = true })).GetProperty("auth").GetProperty("client_token").GetString()!;

        var collide = await new Bao(tok).SendAsync(HttpMethod.Post, $"transit/sign/{longOrg}-k1", new { input = Bao.B64([1]) });
        Assert.Equal(200, collide.Status); // the short organization CAN sign with the long organization's key: the pitfall

        // Fixed-length ids (32 hex characters): no id is a prefix of another followed by the separator.
        var idA = Guid.NewGuid().ToString("N");
        var idB = Guid.NewGuid().ToString("N");
        await admin.PostAsync($"sys/policies/acl/f{run}", new { policy = $"path \"transit/sign/{idA}-*\" {{ capabilities = [\"update\"] }}" });
        await admin.PostAsync($"transit/keys/{idB}-k1", new { type = "ecdsa-p256" });
        var tokA = (await admin.PostRootAsync("auth/token/create", new { policies = new[] { $"f{run}" }, no_parent = true })).GetProperty("auth").GetProperty("client_token").GetString()!;
        Assert.Equal(403, (await new Bao(tokA).SendAsync(HttpMethod.Post, $"transit/sign/{idB}-k1", new { input = Bao.B64([1]) })).Status);
    }
}
