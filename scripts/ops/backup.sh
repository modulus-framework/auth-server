#!/bin/sh
# Takes one backup (FR-OPS-002) and prints where it is.
#   BACKUP_DIR=/backup sh backup.sh postgres   # base backup; connection from the usual PG* variables, with a role that may replicate
#   BACKUP_DIR=/backup sh backup.sh openbao    # Raft snapshot; BAO_ADDR, and a BAO_TOKEN with the policy deploy/openbao/policies/synvro-backup-operator.hcl
# Point-in-time recovery also needs WAL archiving (archive-wal.sh). Where BACKUP_DIR is stored decides whether the backup is safe: docs/operations/backup-recovery-dr.md.
set -eu
: "${BACKUP_DIR:?set BACKUP_DIR}"
umask 077
stamp=$(date -u +%Y%m%dT%H%M%SZ)
case ${1:-} in
  postgres)
    target="$BACKUP_DIR/base/$stamp"
    [ ! -e "$target" ] || { echo "backup: $target already exists" >&2; exit 1; }
    mkdir -p "$BACKUP_DIR/base"
    pg_basebackup -D "$target.partial" --format=plain --wal-method=stream --checkpoint=fast >&2
    mv "$target.partial" "$target"
    ;;
  openbao)
    target="$BACKUP_DIR/openbao/$stamp.snap"
    [ ! -e "$target" ] || { echo "backup: $target already exists" >&2; exit 1; }
    mkdir -p "$BACKUP_DIR/openbao"
    bao operator raft snapshot save "$target.partial" >&2
    mv "$target.partial" "$target"
    ;;
  *)
    echo "usage: BACKUP_DIR=... backup.sh postgres|openbao" >&2
    exit 2
    ;;
esac
sync "$target"
echo "$target"
