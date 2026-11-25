# Quickstart: Notifications

Runs on a clean `docker compose up` stack. Each step is also an automated smoke test at the module checkpoint.

1. Point SMTP to the Mailpit container in Compose
2. Trigger a verification email via registration and read it in Mailpit
3. Stop Mailpit; confirm retries then dead-letter and alert metric
