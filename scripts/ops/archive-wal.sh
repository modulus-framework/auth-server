#!/bin/sh
# PostgreSQL archive_command (FR-OPS-002): archive_command = 'sh /path/archive-wal.sh "%p" "%f" /backup/wal'
# Never replaces an archived segment with different content. Exits non-zero until the copy is complete, so PostgreSQL keeps the segment and tries again.
set -eu
source_file=$1 name=$2 directory=$3
target="$directory/$name"
if [ -e "$target" ]; then
  cmp -s "$source_file" "$target" && exit 0
  echo "archive-wal: $name is already archived with other content" >&2
  exit 1
fi
umask 077
cp "$source_file" "$target.partial"
sync "$target.partial"
mv "$target.partial" "$target"
sync "$directory"
