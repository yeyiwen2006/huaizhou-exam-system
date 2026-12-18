#!/bin/bash
# PostgreSQL passes %p relative to PGDATA. Publish a complete file without replacing an earlier receipt.
set -euo pipefail
umask 077
export LC_ALL=C
[[ $# == 3 ]] || exit 2
source_path=$1 name=$2 root=$3
[[ $name =~ ^([0-9A-F]{24}(\.partial|\.[0-9A-F]{8}\.backup)?|[0-9A-F]{8}\.history)$ ]] || exit 2
[[ $source_path == "pg_wal/$name" && -f $source_path && ! -L $source_path && ! -L pg_wal ]] || exit 2
[[ $root == /* && $root != / && -d $root && $(realpath -e -- "$root") == "$root" ]] || exit 2
target="$root/$name"
if [[ ! -e $target && ! -L $target ]]; then
    temp=$(mktemp -- "$root/.$name.XXXXXXXX")
    trap 'rm -f -- "$temp"' EXIT
    cat -- "$source_path" > "$temp"
    sync -- "$temp"
    ln -T -- "$temp" "$target" || [[ -f $target ]]
fi
[[ -f $target && ! -L $target ]]
cmp -s -- "$source_path" "$target"
sync -- "$root"
