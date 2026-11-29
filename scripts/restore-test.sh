#!/usr/bin/env bash
# Usage: scripts/restore-test.sh devjamin_YYYYMMDD_HHMMSS.sql.gz
# Download a backup from the Storage Box, restore it into a scratch Postgres,
# and compare every table (row count and an md5 over all rows) with live.
set -euo pipefail
cd "$(git rev-parse --show-toplevel)"
sb_user=$(grep -E '^STORAGE_BOX_USER=' .env | cut -d= -f2)
sb_host=$(grep -E '^STORAGE_BOX_HOST=' .env | cut -d= -f2)
sb="$sb_user@$sb_host"
f=${1:?give a backup file name, see: echo "ls postgres" | sftp -P 23 -i secrets/storage_box_key $sb}
d=$(mktemp -d)
trap 'docker rm -f restore-test >/dev/null 2>&1 || true; rm -rf "$d"' EXIT
sftp -q -P 23 -i secrets/storage_box_key -o BatchMode=yes "$sb:postgres/$f" "$d/" >/dev/null
echo "downloaded $f ($(stat -c %s "$d/$f") bytes)"
docker rm -f restore-test >/dev/null 2>&1 || true
docker run -d --name restore-test -e POSTGRES_PASSWORD=scratch postgres:18-alpine >/dev/null
for i in $(seq 30); do docker exec restore-test pg_isready -U postgres -h 127.0.0.1 >/dev/null 2>&1 && break; sleep 2; done
gunzip -c "$d/$f" | docker exec -i restore-test psql -q -U postgres -v ON_ERROR_STOP=1 >/dev/null
echo "restored into a scratch container"
summary() {  # $@ = psql command
  local tables
  tables=$("$@" -X -A -t -c "select tablename from pg_tables where schemaname='public' order by 1")
  for t in $tables; do
    "$@" -X -A -t -c "select '$t', count(*), md5(coalesce(string_agg(x::text, '|' order by x::text), '')) from \"$t\" x"
  done
}
summary docker compose exec -T db psql -U devjamin -d devjamin > "$d/live.txt"
summary docker exec restore-test psql -U postgres -d postgres > "$d/restored.txt"
column -t -s '|' "$d/live.txt"
if diff "$d/live.txt" "$d/restored.txt"; then echo "RESTORE MATCHES LIVE: every table, every row"; else echo "RESTORE DIFFERS FROM LIVE"; exit 1; fi
