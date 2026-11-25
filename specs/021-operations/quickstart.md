# Quickstart: Operations

Runs on a clean `docker compose up` stack. Each step is also an automated smoke test at the module checkpoint.

1. Run `scripts/ops/backup.ps1`; destroy the stack; run `scripts/ops/restore.ps1`; verify sign-in and JWKS kids unchanged
2. Start three web instances; run the integration suite against the proxy
