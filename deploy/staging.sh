#!/usr/bin/env bash
set -euo pipefail
# Reuse the isolated staging stack and its existing database and /data volumes.
# The production project name here would create a second, empty staging database.
COMPOSE_PROJECT=lumora-staging-local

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
log_event() { printf 'lumora_deploy operation_id=%s target=staging event=%s image=%s\n' "$OPERATION_ID" "$1" "$IMAGE"; }
on_error() { local status=$?; printf 'lumora_deploy operation_id=%s target=staging event=failed exit_code=%s image=%s\n' "$OPERATION_ID" "$status" "$IMAGE" >&2; exit "$status"; }
trap on_error ERR
log_event started

SCRIPT_ROOT="$(cd "$(dirname "$0")" && pwd)"
ROOT="${LUMORA_DEPLOY_ROOT:-$SCRIPT_ROOT}"
cd "$ROOT"
[[ -f docker-compose.yml ]] || { echo "LUMORA_DEPLOY_ROOT must point to the live deploy directory." >&2; exit 1; }
STATE_DIR="${LUMORA_DEPLOY_STATE_DIR:-/var/lib/lumora-deploy}"
mkdir -p "$STATE_DIR"
export LUMORA_STAGING_IMAGE="$IMAGE"
for volume in lumora-staging-local_staging-db-data lumora-staging-local_lumora-staging-data; do
  docker volume inspect "$volume" >/dev/null 2>&1 || {
    echo "Refusing staging deployment: expected existing volume '$volume' is missing." >&2
    exit 1
  }
done
docker compose -p "$COMPOSE_PROJECT" --profile staging pull web-staging
docker compose -p "$COMPOSE_PROJECT" --profile staging up -d --no-build db-staging web-staging

for _ in {1..60}; do
  CONTAINER="$(docker compose -p "$COMPOSE_PROJECT" --profile staging ps -q web-staging)"
  if [[ -n "$CONTAINER" ]]; then
    HEALTH="$(docker inspect --format '{{.State.Health.Status}}' "$CONTAINER" 2>/dev/null || true)"
    if [[ "$HEALTH" == healthy ]]; then
      printf '%s\n' "$IMAGE" > "$STATE_DIR/staging-image.digest.tmp"
      mv -f "$STATE_DIR/staging-image.digest.tmp" "$STATE_DIR/staging-image.digest"
      log_event healthy
      echo "Staging is healthy at http://127.0.0.1:8081/healthz ($IMAGE)"
      exit 0
    fi
    if [[ "$HEALTH" == unhealthy ]]; then
      log_event health-check-failed
      echo "Staging health check failed; the candidate is still isolated from production." >&2
      exit 1
    fi
  fi
  sleep 2
done

log_event health-check-timeout
echo "Staging did not become healthy within 120 seconds; production was not changed." >&2
exit 1
