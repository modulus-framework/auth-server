#!/bin/sh
# Restores one backup (FR-OPS-002).
#   sh restore.sh postgres <base-backup-directory> <wal-directory> <empty-PGDATA> [recovery-target-time]
#     Prepares the data directory; then start PostgreSQL on it. It replays the archive up to the target time (all of it without one) and promotes itself.
#     Run it as the account PostgreSQL runs as.
#   sh restore.sh openbao <snapshot-file>
#     BAO_ADDR and BAO_TOKEN of a NEW, initialised and unsealed cluster. Afterwards the cluster is sealed: unseal it with the shares of the ORIGINAL cluster.
set -eu
case ${1:-} in
  postgres)
    base=${2:?base backup directory} wal=${3:?WAL directory} data=${4:?data directory} until=${5:-}
    [ -f "$base/PG_VERSION" ] || { echo "restore: $base is not a base backup" >&2; exit 1; }
    [ -d "$wal" ] || { echo "restore: no WAL directory $wal" >&2; exit 1; }
    mkdir -p "$data"
    [ -z "$(ls -A "$data")" ] || { echo "restore: $data is not empty; nothing was changed" >&2; exit 1; }
    case "$wal$until" in *\'*) echo "restore: a quote in the WAL directory or the target time is not supported" >&2; exit 1 ;; esac
    cp -a "$base/." "$data/"
    chmod 700 "$data"
    # A base backup of a cluster that was itself restored carries that restore's recovery settings. An old target time left in place would silently drop everything after it.
    if [ -f "$data/postgresql.auto.conf" ]; then
      sed -i '/^[[:space:]]*\(restore_command\|recovery_target[a-z_]*\)[[:space:]]*=/d' "$data/postgresql.auto.conf"
    fi
    {
      echo "restore_command = 'cp \"$wal/%f\" \"%p\"'"
      if [ -n "$until" ]; then echo "recovery_target_time = '$until'"; fi
      echo "recovery_target_action = 'promote'"
    } >> "$data/postgresql.auto.conf"
    touch "$data/recovery.signal"
    ;;
  openbao)
    snapshot=${2:?snapshot file}
    [ -s "$snapshot" ] || { echo "restore: no snapshot $snapshot" >&2; exit 1; }
    bao operator raft snapshot restore -force "$snapshot"
    ;;
  *)
    echo "usage: restore.sh postgres <base> <wal> <PGDATA> [time] | restore.sh openbao <snapshot>" >&2
    exit 2
    ;;
esac
