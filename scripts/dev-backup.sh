#!/usr/bin/env bash
# Snapshot the FT-TAK dev state so nothing is ever lost — even to
# `docker compose down -v`.
#
#   ./scripts/dev-backup.sh            # writes backups/<timestamp>/
#   ./scripts/dev-backup.sh restore backups/2026-11-27_1045   # restore a snapshot
#
# What it captures:
#   - .data/            the CA, issued client certs, settings.json, data packages
#                       (already host-visible; copied for a point-in-time archive)
#   - db.sql            a pg_dump of the Postgres database (EUDs, CoT, missions,
#                       users, groups, …), which lives in a named volume
set -euo pipefail
cd "$(dirname "$0")/.."

cmd="${1:-backup}"

if [ "$cmd" = "restore" ]; then
  src="${2:?usage: dev-backup.sh restore <backup-dir>}"
  echo "Restoring from $src ..."
  [ -d "$src/data" ] && { rm -rf .data && cp -a "$src/data" .data && echo "  .data restored"; }
  if [ -f "$src/db.sql" ]; then
    docker compose up -d postgres >/dev/null
    until docker compose exec -T postgres pg_isready -U fttak -d fttak >/dev/null 2>&1; do sleep 1; done
    docker compose exec -T postgres psql -U fttak -d fttak -c 'DROP SCHEMA public CASCADE; CREATE SCHEMA public;' >/dev/null
    docker compose exec -T postgres psql -U fttak -d fttak < "$src/db.sql" >/dev/null
    echo "  database restored"
  fi
  echo "Done. Start the stack with: docker compose up -d"
  exit 0
fi

# Timestamp is passed in because scripts can't read the clock portably; use date.
stamp="$(date +%Y-%m-%d_%H%M)"
dest="backups/$stamp"
mkdir -p "$dest"

echo "Backing up to $dest ..."
cp -a .data "$dest/data"
echo "  .data archived"

if docker compose ps postgres --status running >/dev/null 2>&1; then
  docker compose exec -T postgres pg_dump -U fttak fttak > "$dest/db.sql"
  echo "  database dumped ($(wc -l < "$dest/db.sql") lines)"
else
  echo "  postgres not running — skipped db.sql (start it and re-run to include the DB)"
fi

echo "Done. Restore later with: ./scripts/dev-backup.sh restore $dest"
