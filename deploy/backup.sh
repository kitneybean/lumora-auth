#!/usr/bin/env bash
# Backs up the database and the data volume (signing key, skins, build files).
#   deploy/backup.sh [target-dir]        (default: deploy/backups)
# Keep the backups off this server too. The signing key in the data volume matters:
# without it game servers stop trusting skins until they are restarted with the new key.
set -euo pipefail
COMPOSE_PROJECT=lumora-auth
SCRIPT_ROOT="$(cd "$(dirname "$0")" && pwd)"
ROOT="${LUMORA_DEPLOY_ROOT:-$SCRIPT_ROOT}"
cd "$ROOT"
[[ -f docker-compose.yml ]] || { echo "LUMORA_DEPLOY_ROOT must point to the live deploy directory." >&2; exit 1; }
TARGET="${1:-./backups}"
STAMP="$(date +%Y%m%d-%H%M%S)"
OPERATION_ID="${OPERATION_ID:-manual}"
if [[ "$OPERATION_ID" != manual && ! "$OPERATION_ID" =~ ^[0-9a-f]{32}$ ]]; then
  echo "OPERATION_ID must be 32 lowercase hexadecimal characters." >&2
  exit 2
fi
mkdir -p "$TARGET"

docker compose -p "$COMPOSE_PROJECT" exec -T db pg_dump -U lumora -d lumora --format=custom > "$TARGET/lumora-db-$STAMP.dump"
docker compose -p "$COMPOSE_PROJECT" run --rm --no-deps -v "$(realpath "$TARGET")":/backup --entrypoint "" web \
  tar czf "/backup/lumora-data-$STAMP.tar.gz" -C /data .

# Keep the last 14 backups of each kind.
ls -1t "$TARGET"/lumora-db-*.dump | tail -n +15 | xargs -r rm --
ls -1t "$TARGET"/lumora-data-*.tar.gz | tail -n +15 | xargs -r rm --
printf 'lumora_deploy operation_id=%s target=backup event=completed timestamp=%s path=%s\n' "$OPERATION_ID" "$STAMP" "$TARGET"
echo "Backup written to $TARGET ($STAMP)"
