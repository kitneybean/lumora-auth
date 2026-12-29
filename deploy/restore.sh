#!/usr/bin/env bash
# Restore a matching database/data archive pair produced by backup.sh.
set -euo pipefail

# All persistent checks run before stopping web. On a failed/aborted restore
# never automatically restart the service against a partly restored pair.
restore_pair() (
  set -euo pipefail
  local DB_DUMP DATA_TAR DB_NAME DATA_NAME DB_STAMP PAIR_DIR archive
  DB_DUMP="${1:?path to lumora-db-*.dump under the deployment backup directory}"
  DATA_TAR="${2:?path to matching lumora-data-*.tar.gz under the deployment backup directory}"
  [[ -f "$DB_DUMP" && ! -L "$DB_DUMP" && -f "$DATA_TAR" && ! -L "$DATA_TAR" ]] \
    || { echo "Both backup archives must be regular files, not symlinks." >&2; exit 1; }
  DB_DUMP="$(realpath -e "$DB_DUMP")"
  DATA_TAR="$(realpath -e "$DATA_TAR")"
  [[ "$DB_DUMP" == "$BACKUP_ROOT/"* && "$DATA_TAR" == "$BACKUP_ROOT/"* ]] \
    || { echo "Backup archives must be inside $BACKUP_ROOT." >&2; exit 1; }
  PAIR_DIR="${DATA_TAR%/*}"
  [[ "${DB_DUMP%/*}" == "$PAIR_DIR" && ( "$PAIR_DIR" == "$BACKUP_ROOT" || "$PAIR_DIR" == "$BACKUP_ROOT/manual" ) ]] \
    || { echo "Use a matching pair together in backups/ or backups/manual/." >&2; exit 1; }
  [[ "$(stat -c %u "$PAIR_DIR")" == 0 && "$(stat -c %a "$PAIR_DIR")" == 700 ]] \
    || { echo "The selected backup directory must be root-owned with mode 700." >&2; exit 1; }
  DB_NAME="${DB_DUMP##*/}"
  DATA_NAME="${DATA_TAR##*/}"
  [[ "$DB_NAME" =~ ^lumora-db-([0-9]{8}-[0-9]{6})\.dump$ ]] \
    || { echo "Database backup name is invalid." >&2; exit 1; }
  DB_STAMP="${BASH_REMATCH[1]}"
  [[ "$DATA_NAME" == "lumora-data-$DB_STAMP.tar.gz" ]] \
    || { echo "Database and data archives must have matching timestamps." >&2; exit 1; }
  for archive in "$DB_DUMP" "$DATA_TAR"; do
    [[ "$(stat -c %u "$archive")" == 0 && "$(stat -c %a "$archive")" == 600 && "$(stat -c %s "$archive")" -gt 0 ]] \
      || { echo "Backup archives must be non-empty, root-owned files with mode 600." >&2; exit 1; }
  done

  local VALIDATOR="$SCRIPT_ROOT/validate-backup-tar.py"
  [[ -f "$VALIDATOR" && ! -L "$VALIDATOR" ]] \
    || { echo "Root-installed backup archive validator is missing." >&2; exit 1; }
  python3 "$VALIDATOR" "$DATA_TAR"
  # Read/decompress the complete custom dump without connecting to a database.
  compose exec -T db pg_restore --format=custom --file=/dev/null < "$DB_DUMP" \
    || { echo "Database archive failed preflight; no service was stopped." >&2; exit 1; }
  # Stream through stdin because backup storage is root-only and the app user
  # must not receive access to that host directory.
  compose run --pull never --rm --no-deps -T --entrypoint /bin/sh web \
    -c 'set -eu; tar -tzf - > /dev/null' preflight < "$DATA_TAR" \
    || { echo "Data archive failed container preflight; no service was stopped." >&2; exit 1; }

  local PHASE=stop
  on_exit() {
    local status=$?
    if (( status != 0 )); then
      printf 'Restore incomplete during %s (exit %s). No automatic rollback was attempted.\n' "$PHASE" "$status" >&2
      case "$PHASE" in
        stop)
          echo "No data changes were attempted. Verify web service state before retrying." >&2 ;;
        database)
          echo "The database restore was transactional, but an interruption may leave its outcome unconfirmed. /data was not changed by this run." >&2 ;;
        data)
          echo "Database changes committed; /data may be incomplete. Web was not restarted by this run." >&2 ;;
        start)
          echo "Database and /data restore commands completed. Web start or its outcome is unconfirmed; verify web state and keep traffic blocked." >&2 ;;
      esac
      if [[ "$PHASE" != stop ]]; then
        echo "Keep web stopped until the database and /data are confirmed to match. If recovery is needed, restore both from one previously verified and approved matching pair. Do not start web on partial data or retry blindly." >&2
      fi
    fi
    return "$status"
  }
  trap on_exit EXIT
  trap 'exit 130' INT
  trap 'exit 143' TERM
  trap 'exit 129' HUP

  compose stop web
  PHASE=database
  compose exec -T db pg_restore -U lumora -d lumora --single-transaction --exit-on-error --clean --if-exists < "$DB_DUMP"
  PHASE=data
  compose run --pull never --rm --no-deps -T --user 0:0 --entrypoint /bin/sh web \
    -c 'set -e; find /data -mindepth 1 -maxdepth 1 -exec rm -rf -- {} +; tar xzf - -C /data; chown -R "$APP_UID" /data' \
    restore < "$DATA_TAR"
  PHASE=start
  compose start web
  trap - EXIT INT TERM HUP
  echo "Database and /data restore commands completed for backup $DB_STAMP; web start accepted. Readiness not verified."
  echo "Before serving traffic, verify application health, a test login, and known restored data. This script does not gate traffic."
)

main() {
[[ "$EUID" == 0 ]] || { echo "Restore must run as root." >&2; exit 1; }
SCRIPT_ROOT="$(cd "$(dirname "$0")" && pwd)"
[[ "$SCRIPT_ROOT" == "/usr/local/lib/lumora-deploy" && ! -L "$SCRIPT_ROOT" ]] \
  || { echo "Restore must run from the root-installed deployment directory." >&2; exit 1; }
if [[ "${LUMORA_DEPLOY_LOCK_HELD:-}" != 1 ]]; then
  exec 9>/run/lock/lumora-deploy.lock
  flock -n 9 || { echo "Another deployment or backup operation is already running." >&2; exit 1; }
fi
ROOT="${LUMORA_DEPLOY_ROOT:-/opt/lumora-auth}"
[[ "$ROOT" == "/opt/lumora-auth" && -d "$ROOT" && ! -L "$ROOT" && "$(realpath -e "$ROOT")" == "$ROOT" ]] \
  || { echo "LUMORA_DEPLOY_ROOT must point to the canonical production directory." >&2; exit 1; }
STATE_DIR="${LUMORA_DEPLOY_STATE_DIR:-/var/lib/lumora-deploy}"
[[ -d "$STATE_DIR" && ! -L "$STATE_DIR" && "$(stat -c %u "$STATE_DIR")" == 0 && "$(stat -c %a "$STATE_DIR")" == 700 ]] \
  || { echo "Deployment state directory is unsafe." >&2; exit 1; }
BACKUP_ROOT="$STATE_DIR/backups"
[[ -d "$BACKUP_ROOT" && ! -L "$BACKUP_ROOT" && "$(stat -c %u "$BACKUP_ROOT")" == 0 && "$(stat -c %a "$BACKUP_ROOT")" == 700 ]] \
  || { echo "Backup directory is unsafe." >&2; exit 1; }

COMPOSE_FILE="$SCRIPT_ROOT/docker-compose.yml"
ENV_FILE="$ROOT/.env"
[[ -f "$COMPOSE_FILE" && ! -L "$COMPOSE_FILE" ]] || { echo "Root-installed production Compose file is missing." >&2; exit 1; }
[[ -f "$ENV_FILE" && ! -L "$ENV_FILE" && "$(stat -c %s "$ENV_FILE")" -le 65536 ]] \
  || { echo "Production environment file is missing or invalid." >&2; exit 1; }
/usr/bin/python3 -I "$SCRIPT_ROOT/quote-compose-secrets.py" "$ENV_FILE"
compose() {
  docker compose --project-directory "$SCRIPT_ROOT" --env-file "$ENV_FILE" \
    -f "$COMPOSE_FILE" -p lumora-auth "$@"
}
restore_pair "$@"
}

if [[ "${BASH_SOURCE[0]}" == "$0" ]]; then main "$@"; fi
