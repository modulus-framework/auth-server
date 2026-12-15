#!/bin/sh
# Moves backups off the host (FR-OPS-002, gap G-39). Runs on the backup side, never as the web host or the Worker.
#   BACKUP_DIR=/backup SHIP_COMMAND='rclone copyto "$1" offsite:synvro/"$2"' sh ship.sh
# SHIP_COMMAND is run through sh once per item that is not shipped yet: $1 is the item's absolute path (a directory for a base backup),
# $2 its path below BACKUP_DIR (base/<time>, openbao/<time>.snap, wal/<segment>). Exit status 0 means the item is stored where the hosts
# cannot change or delete it, with its own credentials: only then is it written to $BACKUP_DIR/shipped.list. A failing item is retried at
# the next run and the others still go; the exit status is 1 if any failed. Nothing is ever removed here (prune.sh does that) and the
# storage's own rules (object lock, a write-only account) decide what can be changed there.
set -eu
: "${BACKUP_DIR:?set BACKUP_DIR}"
: "${SHIP_COMMAND:?set SHIP_COMMAND}"
ledger="$BACKUP_DIR/shipped.list"
touch "$ledger"
failed=0
for kind in wal openbao base; do
  [ -d "$BACKUP_DIR/$kind" ] || continue
  for item in "$BACKUP_DIR/$kind"/*; do
    [ -e "$item" ] || continue
    case $item in *.partial) continue ;; esac
    relative="$kind/${item##*/}"
    if awk -v p="$relative" '$2 == p { found = 1 } END { exit !found }' "$ledger"; then continue; fi
    if sh -c "$SHIP_COMMAND" ship "$item" "$relative" >&2; then
      printf '%s %s\n' "$(stat -c %Y "$item")" "$relative" >> "$ledger"
    else
      echo "ship: $relative was not stored" >&2
      failed=1
    fi
  done
done
exit "$failed"
