# Quickstart: Operations

Runs on a clean `docker compose up` stack. Each step is also an automated smoke test at the module checkpoint.

1. `python3 scripts/compose-restore-check.py`: back up with `scripts/ops/backup.sh`, destroy the data, restore with `scripts/ops/restore.sh`; verify sign-in and JWKS kids unchanged (shell scripts, run on the servers' Linux, in place of the `.ps1` names first written here)
2. Start three web instances; run the integration suite against the proxy
