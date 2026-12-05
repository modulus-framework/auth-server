# Quickstart: Operations

Runs on a clean `docker compose up` stack. Each step is also an automated smoke test at the module checkpoint.

1. `python3 scripts/compose-restore-check.py`: back up with `scripts/ops/backup.sh`, destroy the data, restore with `scripts/ops/restore.sh`; verify sign-in and JWKS kids unchanged (shell scripts, run on the servers' Linux, in place of the `.ps1` names first written here)
2. `python3 scripts/compose-multi-instance-check.py`, then `SCALE=3 PROXY=haproxy python3 scripts/compose-console-check.py`: three web instances and a worker behind HAProxy (the .NET integration suite runs against one in-process host and cannot be pointed at a proxy)
