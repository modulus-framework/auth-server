#!/bin/sh
# Removes local copies that are old and already shipped (FR-OPS-002, gap G-39). The storage keeps its own retention; this frees the backup host.
#   BACKUP_DIR=/backup RETENTION_DAYS=30 KEEP_MIN=2 sh prune.sh
# Only items listed in shipped.list are removed. The newest KEEP_MIN base backups and OpenBao snapshots stay whatever their age. WAL
# segments are removed only when they are shipped and older than the oldest base backup that stays, by one day, because that backup
# needs only the segments after it. RETENTION_DAYS 30 is the proposal of backup-recovery-dr.md, not a measured value.
set -eu
: "${BACKUP_DIR:?set BACKUP_DIR}"
days=${RETENTION_DAYS:-30}
keep=${KEEP_MIN:-2}
ledger="$BACKUP_DIR/shipped.list"
[ -f "$ledger" ] || exit 0
now=$(date +%s)
shipped() { awk -v p="$1" '$2 == p { found = 1 } END { exit !found }' "$ledger"; }
oldest_kept=
for kind in openbao base; do
  [ -d "$BACKUP_DIR/$kind" ] || continue
  total=$(find "$BACKUP_DIR/$kind" -mindepth 1 -maxdepth 1 ! -name '*.partial' | wc -l)
  index=0
  for item in $(find "$BACKUP_DIR/$kind" -mindepth 1 -maxdepth 1 ! -name '*.partial' | sort); do
    index=$((index + 1))
    relative="$kind/${item##*/}"
    age=$(( (now - $(stat -c %Y "$item")) / 86400 ))
    if [ $((total - index)) -ge "$keep" ] && [ "$age" -ge "$days" ] && shipped "$relative"; then
      rm -rf "$item"
      echo "prune: removed $relative" >&2
    elif [ "$kind" = base ] && [ -z "$oldest_kept" ]; then
      oldest_kept=$item
    fi
  done
done
# Without a retained base backup nothing says which segments are still needed, so none is removed.
[ -n "$oldest_kept" ] && [ -d "$BACKUP_DIR/wal" ] || exit 0
minutes=$(( (now - $(stat -c %Y "$oldest_kept")) / 60 + 1440 ))
find "$BACKUP_DIR/wal" -mindepth 1 -maxdepth 1 -type f ! -name '*.partial' -mmin +"$minutes" | while read -r segment; do
  if shipped "wal/${segment##*/}"; then rm -f "$segment"; echo "prune: removed wal/${segment##*/}" >&2; fi
done
