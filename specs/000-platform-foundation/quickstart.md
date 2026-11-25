# Quickstart: Platform foundation

Runs on a clean `docker compose up` stack. Each step is also an automated smoke test at the module checkpoint.

1. `docker compose up -d` and wait for `/health/ready` = 200
2. Stop PostgreSQL; `/health/ready` returns 503 with failing component named
3. `dotnet test tests/Architecture.Tests` is green
