#!/usr/bin/env bash
set -euo pipefail
# Reuse the isolated staging stack and its existing database and /data volumes.
# The production project name here would create a second, empty staging database.
COMPOSE_PROJECT=lumora-staging-local
SCRIPT_ROOT="$(cd "$(dirname "$0")" && pwd)"
[[ "$EUID" == 0 && "$SCRIPT_ROOT" == "/usr/local/lib/lumora-deploy" && ! -L "$SCRIPT_ROOT" ]] \
  || { echo "Staging deploy must run from the root-installed deployment directory as root." >&2; exit 1; }
if [[ "${LUMORA_DEPLOY_LOCK_HELD:-}" != 1 ]]; then
  exec 9>/run/lock/lumora-deploy.lock
  flock -n 9 || { echo "Another deployment or backup operation is already running." >&2; exit 1; }
fi
EXPECTED_ROOT="/home/lumora-webops/lumora-staging"
COMPOSE_FILE="$SCRIPT_ROOT/docker-compose.staging.yml"
STAGING_ENV_FILE="$EXPECTED_ROOT/.env"

IMAGE="${1:-}"
if [[ ! "$IMAGE" =~ ^ghcr\.io/kitneybean/lumora-auth@sha256:[0-9a-f]{64}$ ]]; then
  echo "usage: deploy/staging.sh ghcr.io/kitneybean/lumora-auth@sha256:<64 lowercase hex chars>" >&2
  exit 2
fi
OPERATION_ID="${OPERATION_ID:-manual}"
if [[ "$OPERATION_ID" != manual && ! "$OPERATION_ID" =~ ^[0-9a-f]{32}$ ]]; then
  echo "OPERATION_ID must be 32 lowercase hexadecimal characters." >&2
  exit 2
fi
log_event() { printf 'lumora_deploy operation_id=%s target=staging event=%s image=%s\n' "$OPERATION_ID" "$1" "${2:-$IMAGE}"; }
on_error() { local status=$?; printf 'lumora_deploy operation_id=%s target=staging event=failed exit_code=%s image=%s\n' "$OPERATION_ID" "$status" "$IMAGE" >&2; exit "$status"; }
trap on_error ERR
log_event started

ROOT="${LUMORA_DEPLOY_ROOT:-$EXPECTED_ROOT}"
[[ "$ROOT" == "$EXPECTED_ROOT" && -d "$ROOT" && ! -L "$ROOT" && "$(realpath -e "$ROOT")" == "$EXPECTED_ROOT" ]] \
  || { echo "LUMORA_DEPLOY_ROOT must point to the canonical staging directory." >&2; exit 1; }
[[ -f "$COMPOSE_FILE" && ! -L "$COMPOSE_FILE" ]] || { echo "Root-installed staging Compose file is missing." >&2; exit 1; }
[[ -f "$STAGING_ENV_FILE" && ! -L "$STAGING_ENV_FILE" ]] || { echo "Staging environment file is missing or is a symlink." >&2; exit 1; }
[[ "$(realpath -e "$STAGING_ENV_FILE")" == "$STAGING_ENV_FILE" ]] || { echo "Staging environment path is not canonical." >&2; exit 1; }
[[ "$(stat -c %s "$STAGING_ENV_FILE")" -le 65536 ]] || { echo "Staging environment file is too large." >&2; exit 1; }
/usr/bin/python3 -I "$SCRIPT_ROOT/quote-compose-secrets.py" "$STAGING_ENV_FILE"
STATE_DIR="${LUMORA_DEPLOY_STATE_DIR:-/var/lib/lumora-deploy}"
[[ "$STATE_DIR" == "/var/lib/lumora-deploy" && -d "$STATE_DIR" && ! -L "$STATE_DIR" \
  && "$(stat -c %u "$STATE_DIR")" == 0 && "$(stat -c %a "$STATE_DIR")" == 700 ]] \
  || { echo "Deployment state directory is unsafe." >&2; exit 1; }
STATE_FILE="$STATE_DIR/staging-image.digest"
PREVIOUS_IMAGE=""
if [[ -e "$STATE_FILE" ]]; then
  [[ -f "$STATE_FILE" && ! -L "$STATE_FILE" && "$(stat -c %u "$STATE_FILE")" == 0 \
    && "$(stat -c %a "$STATE_FILE")" == 600 && "$(stat -c %s "$STATE_FILE")" -le 128 ]] \
    || { echo "Staging image state file is unsafe." >&2; exit 1; }
  PREVIOUS_IMAGE="$(cat "$STATE_FILE")"
  [[ "$PREVIOUS_IMAGE" =~ ^ghcr\.io/kitneybean/lumora-auth@sha256:[0-9a-f]{64}$ ]] \
    || { echo "Staging image state file contains an invalid digest." >&2; exit 1; }
fi
compose() {
  docker compose --project-directory "$SCRIPT_ROOT" --env-file "$STAGING_ENV_FILE" \
    -f "$COMPOSE_FILE" -p "$COMPOSE_PROJECT" "$@"
}
for volume in lumora-staging-local_staging-db-data lumora-staging-local_lumora-staging-data; do
  docker volume inspect "$volume" >/dev/null 2>&1 || {
    echo "Refusing staging deployment: expected existing volume '$volume' is missing." >&2
    exit 1
  }
done
wait_for_healthy() {
  local container health
  for _ in {1..60}; do
    if ! container="$(compose ps -q web-staging)"; then
      return 1
    fi
    if [[ -n "$container" ]]; then
      health="$(docker inspect --format '{{.State.Health.Status}}' "$container" 2>/dev/null || true)"
      [[ "$health" == healthy ]] && return 0
      [[ "$health" == unhealthy ]] && return 1
    fi
    sleep 2
  done
  return 1
}

deploy_image() {
  export LUMORA_STAGING_IMAGE="$1"
  compose pull web-staging && compose up -d --no-build db-staging web-staging && wait_for_healthy
}

record_healthy_image() {
  local image="$1" tmp
  tmp="$(mktemp "$STATE_DIR/.staging-image.digest.XXXXXX")"
  printf '%s\n' "$image" > "$tmp"
  chown root:root "$tmp"
  chmod 600 "$tmp"
  mv -f "$tmp" "$STATE_FILE"
}

if deploy_image "$IMAGE"; then
  record_healthy_image "$IMAGE"
  log_event healthy
  echo "Staging is healthy at http://127.0.0.1:8081/healthz ($IMAGE)"
  exit 0
fi

log_event candidate-health-check-failed
echo "Staging candidate failed its health check." >&2
if [[ -n "$PREVIOUS_IMAGE" ]]; then
  if deploy_image "$PREVIOUS_IMAGE"; then
    log_event previous-image-restored "$PREVIOUS_IMAGE"
    echo "Previous healthy staging image restored: $PREVIOUS_IMAGE" >&2
  else
    log_event previous-image-rollback-failed "$PREVIOUS_IMAGE"
    echo "Previous staging image did not recover; staging needs manual inspection." >&2
  fi
else
  log_event no-previous-image
  echo "No previously healthy staging digest is recorded; staging needs manual inspection." >&2
fi
exit 1
