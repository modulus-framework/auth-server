# Quickstart: OIDC / OAuth 2.0 protocol layer

Runs on a clean `docker compose up` stack. Each step is also an automated smoke test at the module checkpoint.

1. Run the test SPA in `tests/Conformance.Tests/spa`; sign in with PKCE
2. `curl` client credentials against `/connect/token`
3. Replay a rotated refresh token; observe family revocation and security event
