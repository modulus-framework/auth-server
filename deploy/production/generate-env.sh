#!/bin/sh
# Writes a new .env with random secrets next to compose.yaml (or to the file named). Never overwrites one: losing the keys in it loses data (docs/operations/backup-recovery-dr.md 1.2).
# Then edit the settings in its first block.
set -eu
here=$(dirname "$0")
target=${1:-$here/.env}
[ ! -e "$target" ] || { echo "generate-env: $target exists; nothing was changed" >&2; exit 1; }
password() { openssl rand -hex 24; }
key() { openssl rand -base64 "$1"; }
umask 077
{
  cat "$here/.env.example" | sed -n '/^# --- generated ---$/q;p'
  echo "# --- generated ---"
  echo "POSTGRES_SUPERUSER_PASSWORD=$(password)"
  echo "MIGRATOR_DB_PASSWORD=$(password)"
  echo "APP_DB_PASSWORD=$(password)"
  echo "RETENTION_DB_PASSWORD=$(password)"
  echo "VALKEY_PASSWORD=$(password)"
  echo "NOTIFICATIONS_PAYLOAD_KEY=$(key 32)"
  echo "NOTIFICATIONS_RECIPIENT_SALT=$(key 16)"
  echo "APPLICATIONS_SECRET_PEPPER=$(key 32)"
  echo "MFA_SECRET_KEY=$(key 32)"
  echo "CONSOLE_SESSION_KEY=$(key 32)"
  echo "ACCOUNT_SESSION_KEY=$(key 32)"
  echo "# --- from OpenBao, after it is set up (README.md step 4) ---"
  echo "OPENBAO_WEB_ROLE_ID="
  echo "OPENBAO_WEB_SECRET_ID="
  echo "OPENBAO_WORKER_ROLE_ID="
  echo "OPENBAO_WORKER_SECRET_ID="
} > "$target"
echo "Wrote $target. Edit its first block, and keep a copy of the keys somewhere that is not this machine."
