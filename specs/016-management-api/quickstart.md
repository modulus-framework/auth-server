# Quickstart: Management API and platform services

Runs on a clean `docker compose up` stack. Each step is also an automated smoke test at the module checkpoint.

1. Fetch the OpenAPI document and generate a client
2. Create a webhook to a local receiver; trigger user.created; verify the HMAC signature
3. Replay a delivery; the receiver dedupes by event id
