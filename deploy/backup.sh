#!/usr/bin/env bash
# Backs up the database and the data volume (signing key, skins, build files).
#   backup.sh [target-dir]        (default: /var/lib/lumora-deploy/backups)
# Keep the backups off this server too. The signing key in the data volume matters:
# without it game servers stop trusting skins until they are restarted with the new key.
set -euo pipefail
umask 077
COMPOSE_PROJECT=lumora-auth
SCRIPT_ROOT="$(cd "$(dirname "$0")" && pwd)"
[[ "$EUID" == 0 && "$SCRIPT_ROOT" == "/usr/local/lib/lumora-deploy" && ! -L "$SCRIPT_ROOT" ]] \
  || { echo "Backup must run from the root-installed deployment directory as root." >&2; exit 1; }
if [[ "${LUMORA_DEPLOY_LOCK_HELD:-}" != 1 ]]; then
  exec 9>/run/lock/lumora-deploy.lock
  flock -n 9 || { echo "Another deployment or backup operation is already running." >&2; exit 1; }
fi
ROOT="${LUMORA_DEPLOY_ROOT:-$SCRIPT_ROOT}"
[[ "$ROOT" == "/opt/lumora-auth" && -d "$ROOT" && ! -L "$ROOT" && "$(realpath -e "$ROOT")" == "$ROOT" ]] \
  || { echo "LUMORA_DEPLOY_ROOT must point to the canonical production directory." >&2; exit 1; }
cd "$ROOT"
COMPOSE_FILE="$SCRIPT_ROOT/docker-compose.yml"
ENV_FILE="$ROOT/.env"
[[ -f "$COMPOSE_FILE" && ! -L "$COMPOSE_FILE" ]] || { echo "Root-installed production Compose file is missing." >&2; exit 1; }
[[ -f "$ENV_FILE" && ! -L "$ENV_FILE" ]] || { echo "Production environment file is missing or is a symlink." >&2; exit 1; }
[[ "$(stat -c %s "$ENV_FILE")" -le 65536 ]] || { echo "Production environment file is too large." >&2; exit 1; }
/usr/bin/python3 -I "$SCRIPT_ROOT/quote-compose-secrets.py" "$ENV_FILE"
compose() {
  docker compose --project-directory "$SCRIPT_ROOT" --env-file "$ENV_FILE" \
    -f "$COMPOSE_FILE" -p "$COMPOSE_PROJECT" "$@"
}
STATE_DIR="${LUMORA_DEPLOY_STATE_DIR:-/var/lib/lumora-deploy}"
[[ -d "$STATE_DIR" && ! -L "$STATE_DIR" && "$(stat -c %u "$STATE_DIR")" == 0 && "$(stat -c %a "$STATE_DIR")" == 700 ]] \
  || { echo "Deployment state directory is unsafe." >&2; exit 1; }
BACKUP_ROOT="$STATE_DIR/backups"
TARGET="${1:-$BACKUP_ROOT}"
[[ "$TARGET" == "$BACKUP_ROOT" || "$TARGET" == "$BACKUP_ROOT/manual" ]] \
  || { echo "Backup target must be the deployment backup directory or its manual subdirectory." >&2; exit 1; }
[[ ! -L "$BACKUP_ROOT" && ! -L "$TARGET" ]] || { echo "Backup path must not contain a symlink." >&2; exit 1; }
mkdir -p -m 700 "$TARGET"
chown root:root "$TARGET"
chmod 700 "$TARGET"
STAMP="$(date +%Y%m%d-%H%M%S)"
DB_TMP="$TARGET/.lumora-db-$STAMP.dump.tmp"
DATA_TMP="$TARGET/.lumora-data-$STAMP.tar.gz.tmp"
DB_FINAL="$TARGET/lumora-db-$STAMP.dump"
DATA_FINAL="$TARGET/lumora-data-$STAMP.tar.gz"
for backup_path in "$DB_TMP" "$DATA_TMP" "$DB_FINAL" "$DATA_FINAL"; do
  [[ ! -e "$backup_path" && ! -L "$backup_path" ]] || {
    echo "Backup timestamp collision; refusing to overwrite $backup_path." >&2
    exit 1
  }
done
PAIR_COMMITTED=0
cleanup_temporary_backups() {
  rm -f -- "$DB_TMP" "$DATA_TMP"
  if [[ "$PAIR_COMMITTED" != 1 ]]; then
    rm -f -- "$DB_FINAL" "$DATA_FINAL"
  fi
}
trap cleanup_temporary_backups EXIT
OPERATION_ID="${OPERATION_ID:-manual}"
if [[ "$OPERATION_ID" != manual && ! "$OPERATION_ID" =~ ^[0-9a-f]{32}$ ]]; then
  echo "OPERATION_ID must be 32 lowercase hexadecimal characters." >&2
  exit 2
fi
if ! compose exec -T db pg_dump -U lumora -d lumora --format=custom > "$DB_TMP"; then
  echo "Database backup failed." >&2
  exit 1
fi
[[ -s "$DB_TMP" ]] || { echo "Database backup is empty." >&2; exit 1; }
if ! compose run --pull never --rm --no-deps -T --user 0:0 --entrypoint "" web \
  tar czf - -C /data . > "$DATA_TMP"; then
  echo "Data volume backup failed." >&2
  exit 1
fi
[[ -s "$DATA_TMP" ]] || { echo "Data backup is empty." >&2; exit 1; }
chmod 600 "$DB_TMP" "$DATA_TMP"
mv -f "$DB_TMP" "$DB_FINAL"
mv -f "$DATA_TMP" "$DATA_FINAL"
PAIR_COMMITTED=1
trap - EXIT

# Keep the last 14 backups of each kind.
ls -1t "$TARGET"/lumora-db-*.dump | tail -n +15 | xargs -r rm --
ls -1t "$TARGET"/lumora-data-*.tar.gz | tail -n +15 | xargs -r rm --
printf 'lumora_deploy operation_id=%s target=backup event=completed timestamp=%s path=%s\n' "$OPERATION_ID" "$STAMP" "$TARGET"
echo "Backup written to $TARGET ($STAMP)"
