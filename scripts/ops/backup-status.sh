#!/bin/sh
# Writes backup health as Prometheus metrics (FR-OPS-002/003, gap G-39), for the node exporter's textfile collector on the backup host.
#   BACKUP_DIR=/backup METRICS_FILE=/var/lib/node_exporter/synvro-backup.prom sh backup-status.sh
# Run it every minute. With the usual PG* variables set (a role that may read pg_stat_archiver) it also reports failed WAL archiving.
# "Shipped" counts: a backup that only exists on the host the attacker holds is not a backup (deploy/prometheus/backup-alerts.yml).
set -eu
: "${BACKUP_DIR:?set BACKUP_DIR}"
file=${METRICS_FILE:-$BACKUP_DIR/synvro-backup.prom}
ledger="$BACKUP_DIR/shipped.list"
now=$(date +%s)
touch "$ledger"
{
  echo '# TYPE synvro_backup_newest_shipped_timestamp_seconds gauge'
  for kind in base openbao; do
    newest=$(awk -v k="$kind/" 'index($2, k) == 1 && $1 > m { m = $1 } END { print m + 0 }' "$ledger")
    echo "synvro_backup_newest_shipped_timestamp_seconds{kind=\"$kind\"} $newest"
  done
  echo '# TYPE synvro_backup_unshipped_files gauge'
  echo '# TYPE synvro_backup_oldest_unshipped_age_seconds gauge'
  for kind in base openbao wal; do
    count=0 oldest=0
    if [ -d "$BACKUP_DIR/$kind" ]; then
      for item in "$BACKUP_DIR/$kind"/*; do
        [ -e "$item" ] || continue
        case $item in *.partial) continue ;; esac
        if ! awk -v p="$kind/${item##*/}" '$2 == p { found = 1 } END { exit !found }' "$ledger"; then
          count=$((count + 1))
          age=$((now - $(stat -c %Y "$item")))
          [ "$age" -le "$oldest" ] || oldest=$age
        fi
      done
    fi
    echo "synvro_backup_unshipped_files{kind=\"$kind\"} $count"
    echo "synvro_backup_oldest_unshipped_age_seconds{kind=\"$kind\"} $oldest"
  done
  if [ -n "${PGHOST:-}${PGSERVICE:-}" ] && failed=$(psql -XAt -c 'select failed_count from pg_stat_archiver' 2>/dev/null) && [ -n "$failed" ]; then
    echo '# TYPE synvro_wal_archive_failed_count gauge'
    echo "synvro_wal_archive_failed_count $failed"
  fi
  echo '# TYPE synvro_backup_status_last_run_timestamp_seconds gauge'
  echo "synvro_backup_status_last_run_timestamp_seconds $now"
} > "$file.tmp"
mv "$file.tmp" "$file"
