#!/usr/bin/env bash
set -euo pipefail
COMPOSE_PROJECT=lumora-auth
SCRIPT_ROOT="$(cd "$(dirname "$0")" && pwd)"
[[ "$EUID" == 0 && "$SCRIPT_ROOT" == "/usr/local/lib/lumora-deploy" && ! -L "$SCRIPT_ROOT" ]] \
  || { echo "Promotion must run from the root-installed deployment directory as root." >&2; exit 1; }
if [[ "${LUMORA_DEPLOY_LOCK_HELD:-}" != 1 ]]; then
  exec 9>/run/lock/lumora-deploy.lock
  flock -n 9 || { echo "Another deployment or backup operation is already running." >&2; exit 1; }
fi

IMAGE="${1:-}"
if [[ ! "$IMAGE" =~ ^ghcr\.io/kitneybean/lumora-auth@sha256:[0-9a-f]{64}$ ]]; then
  echo "usage: deploy/promote.sh ghcr.io/kitneybean/lumora-auth@sha256:<64 lowercase hex chars>" >&2
  exit 2
fi
OPERATION_ID="${OPERATION_ID:-manual}"
if [[ "$OPERATION_ID" != manual && ! "$OPERATION_ID" =~ ^[0-9a-f]{32}$ ]]; then
  echo "OPERATION_ID must be 32 lowercase hexadecimal characters." >&2
  exit 2
fi
log_event() { printf 'lumora_deploy operation_id=%s target=production event=%s image=%s\n' "$OPERATION_ID" "$1" "$IMAGE"; }
on_error() { local status=$?; printf 'lumora_deploy operation_id=%s target=production event=failed exit_code=%s image=%s\n' "$OPERATION_ID" "$status" "$IMAGE" >&2; exit "$status"; }
trap on_error ERR
log_event started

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
[[ ! -L "$STATE_DIR" && -d "$STATE_DIR" ]] || { echo "Deployment state directory is unsafe." >&2; exit 1; }
STAGED="$(cat "$STATE_DIR/staging-image.digest" 2>/dev/null || true)"
[[ "$STAGED" == "$IMAGE" ]] || { echo "This exact digest has not passed staging on this host." >&2; exit 1; }

# Refuse to promote if Compose would attach production to new/empty volumes.
DB_CONTAINER="$(compose ps -q db)"
WEB_CONTAINER="$(compose ps -q web)"
[[ -n "$DB_CONTAINER" && -n "$WEB_CONTAINER" ]] || { echo "Production db and web containers must already be running under project $COMPOSE_PROJECT." >&2; exit 1; }
DB_VOLUME="$(docker inspect --format '{{range .Mounts}}{{if eq .Destination "/var/lib/postgresql/data"}}{{.Name}}{{end}}{{end}}' "$DB_CONTAINER")"
DATA_VOLUME="$(docker inspect --format '{{range .Mounts}}{{if eq .Destination "/data"}}{{.Name}}{{end}}{{end}}' "$WEB_CONTAINER")"
[[ "$DB_VOLUME" == "${COMPOSE_PROJECT}_db-data" ]] || { echo "Refusing promotion: unexpected production database volume '$DB_VOLUME'. Expected ${COMPOSE_PROJECT}_db-data." >&2; exit 1; }
[[ "$DATA_VOLUME" == "${COMPOSE_PROJECT}_lumora-data" ]] || { echo "Refusing promotion: unexpected production data volume '$DATA_VOLUME'. Expected ${COMPOSE_PROJECT}_lumora-data." >&2; exit 1; }

STAMP="$(date +%Y%m%d-%H%M%S)"
BACKUP_ROOT="$STATE_DIR/backups"
[[ ! -L "$BACKUP_ROOT" ]] || { echo "Deployment backup directory must not be a symlink." >&2; exit 1; }
mkdir -p -m 700 "$BACKUP_ROOT"
chown root:root "$BACKUP_ROOT"
chmod 700 "$BACKUP_ROOT"
BACKUP_DIR="$BACKUP_ROOT"
bash "$SCRIPT_ROOT/backup.sh" "$BACKUP_DIR"
log_event backup-created

OLD_IMAGE="$(sed -n 's/^LUMORA_IMAGE=//p' "$ENV_FILE" | tail -n 1)"
if [[ -z "$OLD_IMAGE" ]]; then
  OLD_IMAGE="lumora-auth:rollback-$STAMP"
  RUNNING_IMAGE="$(docker inspect --format '{{.Image}}' "$WEB_CONTAINER")"
  docker tag "$RUNNING_IMAGE" "$OLD_IMAGE"
fi

write_image() {
  local image="$1" tmp
  tmp="$(mktemp .env.image.XXXXXX)"
  awk -v image="$image" 'BEGIN { written=0 } /^LUMORA_IMAGE=/ { if (!written) print "LUMORA_IMAGE=" image; written=1; next } { print } END { if (!written) print "LUMORA_IMAGE=" image }' .env > "$tmp"
  chmod --reference="$ENV_FILE" "$tmp"
  mv -f "$tmp" "$ENV_FILE"
}

health_check() {
  local container health
  for _ in {1..60}; do
    container="$(compose ps -q web)"
    if [[ -n "$container" ]]; then
      health="$(docker inspect --format '{{.State.Health.Status}}' "$container" 2>/dev/null || true)"
      [[ "$health" == healthy ]] && return 0
      [[ "$health" == unhealthy ]] && return 1
    fi
    sleep 2
  done
  return 1
}

docker pull "$IMAGE"
write_image "$IMAGE"
if compose up -d --no-build web && health_check; then
  printf '%s\n' "$IMAGE" > "$STATE_DIR/production-image.digest.tmp"
  mv -f "$STATE_DIR/production-image.digest.tmp" "$STATE_DIR/production-image.digest"
  log_event healthy
  echo "Production is healthy on $IMAGE. Backup: $BACKUP_DIR"
  exit 0
fi

log_event candidate-health-check-failed
echo "Candidate failed health check; restoring the previous web image." >&2
write_image "$OLD_IMAGE"
compose up -d --no-build web || true
if health_check; then
  log_event previous-image-restored
  echo "Previous web image is healthy again. Database backup retained at $BACKUP_DIR." >&2
else
  log_event rollback-health-check-failed
  echo "Previous web image did not recover; database backup retained at $BACKUP_DIR." >&2
fi
exit 1
