# Quickstart: Key lifecycle

Runs on a clean `docker compose up` stack. Each step is also an automated smoke test at the module checkpoint.

1. Create an organization; fetch its JWKS (one active signing key)
2. Trigger rotate; JWKS now has two keys; old tokens still validate
3. Revoke the old kid; tokens signed by it are rejected
