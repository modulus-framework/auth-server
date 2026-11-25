# Quickstart: Platform bootstrap and administrators

Runs on a clean `docker compose up` stack. Each step is also an automated smoke test at the module checkpoint.

1. Start with an empty database; read setup token from the console log
2. `POST /setup/owner` with token creates the owner; repeat call returns 409
3. Log into the Console as the owner (MFA enrollment forced)
