# Synvro.ResourceServer: checking Synvro access tokens in your API

For an organization's own API (a *resource*). FR-OID-009, FR-OID-010; owner decisions 2026-12-06 (sensitive operations) and 2026-12-08 (resources and audiences).

## Before you start

1. In the Admin API (or Console), register your API as a **resource**: its identifier (for example `https://orders.example.com`) and the scopes it owns (for example `orders.read`). Access tokens that carry one of those scopes have `aud` set to the identifier.
2. For sensitive operations, create a **confidential client** for the API and set it as the resource's `introspectionClientId`. Only that client is told about tokens meant for your API (with their scopes).

## Configure

```csharp
var options = new ResourceServerOptions
{
    Audience = "https://orders.example.com",           // the resource identifier, exactly
    RevocationCheck = RevocationCheck.Introspect,       // or None
    ClientId = "orders-api",                            // the resource's introspection client
    ClientSecret = configuration["Synvro:ClientSecret"], // never in source control
};
options.Issuers.Add("https://acme.auth.example.com/");  // exactly as the discovery document gives it

services.AddSingleton(sp => new ResourceServerTokenValidator(options, sp.GetRequiredService<IHttpClientFactory>().CreateClient("synvro")));
```

Keep one validator for the application's life: it caches the issuer's keys and positive introspection answers. A wrong configuration throws at start-up (no issuer, an `http` issuer, no audience, introspection without the client's credentials). `RevocationCheck.SessionFeed` is not built in this release and throws.

## Check a request

```csharp
var result = isSensitive
    ? await validator.ValidateSensitiveAsync(bearerToken, ct)
    : await validator.ValidateAsync(bearerToken, ct);
if (!result.IsValid) { /* 401 invalid_token, or 503 for IntrospectionUnavailable / KeysUnavailable */ }
var subject = result.Principal!.FindFirst("sub")?.Value;
```

**Every check** (`ValidateAsync`): the issuer is in your list, `aud` contains your identifier, `typ` is `at+jwt` (an ID token is refused), `exp`/`nbf` with 30 s of skew, and the signature with the issuer's published keys. A token from an issuer that is not listed or for another audience is refused before any network call. An unknown `kid` reads the keys again at most once every 30 seconds; the keys are read again every 10 minutes anyway.

**Which operations are sensitive is your decision**: for example payments, changing an e-mail address, deleting data, anything an administrator does.

## What a token tells you, and for how long

- An access token lives **10 minutes**, or less where the organization or the application chose a shorter lifetime (`expires_in` says which). A token ended at the server (sign-out, ended session, suspended user or application, a sign-out of everyone, a revoked refresh family) **still passes the ordinary check until it expires**. That is the window for ordinary operations.
- For sensitive operations (`ValidateSensitiveAsync` with `RevocationCheck.Introspect`) the server is asked. A positive answer is reused for **at most 30 seconds**, and never past the token's `exp`; a negative answer is never reused.
- If introspection does not answer (timeout, 5xx, `429`, a refused client), the sensitive operation is **refused** (fail closed). Ordinary operations are not affected.
- Introspection is limited to 600 successful calls a minute per client; with the 30 s cache one busy user costs at most two calls a minute.

## Not covered

- Scope checks: read `scope` from `result.Principal` and decide per operation.
- Encrypted (JWE) access tokens are refused; Synvro issues signed ones.
- Nothing is logged by the helper; never log a token yourself.
