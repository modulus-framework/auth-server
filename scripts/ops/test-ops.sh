#!/bin/sh
# Tests of ship.sh, prune.sh and backup-status.sh (FR-OPS-002, AS-OPS-02, gap G-39). No services needed: sh and coreutils.  Run: sh scripts/ops/test-ops.sh
set -eu
here=$(cd "$(dirname "$0")" && pwd)
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
fail=0
check() { if eval "$2"; then echo "ok   $1"; else echo "FAIL $1"; fail=1; fi; }
new() { rm -rf "$work/b" "$work/remote"; mkdir -p "$work/b/base/20261201T000000Z" "$work/b/openbao" "$work/b/wal" "$work/remote"; echo d > "$work/b/base/20261201T000000Z/f"; }
export BACKUP_DIR="$work/b"
copy='mkdir -p "$REMOTE/$(dirname "$2")" && cp -R "$1" "$REMOTE/$2"'
export REMOTE="$work/remote"

new; echo s > "$BACKUP_DIR/openbao/20261201T000100Z.snap"; echo w > "$BACKUP_DIR/wal/000000010000000000000001"
SHIP_COMMAND=$copy sh "$here/ship.sh" 2>/dev/null
check "ship stores a base backup, a snapshot and a segment" '[ -f "$REMOTE/base/20261201T000000Z/f" ] && [ -f "$REMOTE/openbao/20261201T000100Z.snap" ] && [ -f "$REMOTE/wal/000000010000000000000001" ]'
check "ship records all three" '[ "$(wc -l < "$BACKUP_DIR/shipped.list")" = 3 ]'
SHIP_COMMAND='echo called >> "$REMOTE/calls"; exit 0' sh "$here/ship.sh" 2>/dev/null
check "a shipped item is not shipped again" '[ ! -e "$REMOTE/calls" ]'

new; echo w > "$BACKUP_DIR/wal/000000010000000000000001"; : > "$BACKUP_DIR/wal/000000010000000000000002.partial"
status=0; SHIP_COMMAND='case $2 in wal/*1) exit 1;; esac; mkdir -p "$REMOTE/$(dirname "$2")"; cp -R "$1" "$REMOTE/$2"' sh "$here/ship.sh" 2>/dev/null || status=$?
check "a failing item makes ship exit 1 and is not recorded" '[ "$status" = 1 ] && ! grep -q wal/ "$BACKUP_DIR/shipped.list"'
check "the others still go" '[ -f "$REMOTE/base/20261201T000000Z/f" ]'
check "a partial file is never shipped" '[ ! -e "$REMOTE/wal/000000010000000000000002.partial" ]'

# prune: three base backups, 40, 35 and 1 day old; the newest 2 stay, so only the oldest may go, and only when shipped.
new; rm -rf "$BACKUP_DIR/base/20261201T000000Z"
for s in 20261101T000000Z:40 20261106T000000Z:35 20261215T000000Z:1; do mkdir "$BACKUP_DIR/base/${s%:*}"; touch -d "${s#*:} days ago" "$BACKUP_DIR/base/${s%:*}"; done
touch -d '50 days ago' "$BACKUP_DIR/wal/old-shipped" "$BACKUP_DIR/wal/old-unshipped"; touch -d '2 days ago' "$BACKUP_DIR/wal/recent"
printf '%s base/20261106T000000Z\n%s base/20261215T000000Z\n%s wal/old-shipped\n%s wal/recent\n' 1 1 1 1 > "$BACKUP_DIR/shipped.list"
sh "$here/prune.sh" 2>/dev/null
check "an unshipped old backup is kept" '[ -d "$BACKUP_DIR/base/20261101T000000Z" ]'
printf '1 base/20261101T000000Z\n' >> "$BACKUP_DIR/shipped.list"
sh "$here/prune.sh" 2>/dev/null
check "a shipped old backup is removed" '[ ! -d "$BACKUP_DIR/base/20261101T000000Z" ]'
check "the newest KEEP_MIN base backups stay" '[ -d "$BACKUP_DIR/base/20261106T000000Z" ] && [ -d "$BACKUP_DIR/base/20261215T000000Z" ]'
check "an old unshipped segment stays" '[ -f "$BACKUP_DIR/wal/old-unshipped" ]'
check "an old shipped segment older than the oldest kept backup goes" '[ ! -f "$BACKUP_DIR/wal/old-shipped" ]'
check "a recent shipped segment stays" '[ -f "$BACKUP_DIR/wal/recent" ]'

# prune with one base backup only: KEEP_MIN keeps it however old.
new; rm -rf "$BACKUP_DIR/base/20261201T000000Z"; mkdir "$BACKUP_DIR/base/20260101T000000Z"; touch -d '300 days ago' "$BACKUP_DIR/base/20260101T000000Z"
echo '1 base/20260101T000000Z' > "$BACKUP_DIR/shipped.list"; sh "$here/prune.sh" 2>/dev/null
check "the last base backup is never removed" '[ -d "$BACKUP_DIR/base/20260101T000000Z" ]'

# status
new; echo s > "$BACKUP_DIR/openbao/20261201T000100Z.snap"; touch -d '10 minutes ago' "$BACKUP_DIR/openbao/20261201T000100Z.snap"
touch -d "2 hours ago" "$BACKUP_DIR/base/20261201T000000Z"
shipped_at=$(stat -c %Y "$BACKUP_DIR/openbao/20261201T000100Z.snap")
echo "$shipped_at openbao/20261201T000100Z.snap" > "$BACKUP_DIR/shipped.list"
METRICS_FILE="$work/m.prom" sh "$here/backup-status.sh"
check "newest shipped snapshot is reported" 'grep -q "newest_shipped_timestamp_seconds{kind=\"openbao\"} $shipped_at\$" "$work/m.prom"'
check "no shipped base backup reports 0" 'grep -q "newest_shipped_timestamp_seconds{kind=\"base\"} 0\$" "$work/m.prom"'
check "the unshipped base backup is counted" 'grep -q "unshipped_files{kind=\"base\"} 1\$" "$work/m.prom" && grep -q "unshipped_files{kind=\"openbao\"} 0\$" "$work/m.prom"'
check "its age is reported" 'awk "/oldest_unshipped_age_seconds\{kind=\"base\"\}/ { exit !(\$2 > 0) }" "$work/m.prom"'
check "the file is replaced whole" '[ ! -e "$work/m.prom.tmp" ]'
[ "$fail" = 0 ] && echo "all passed"
exit "$fail"
