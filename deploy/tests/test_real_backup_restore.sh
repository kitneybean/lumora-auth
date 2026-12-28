#!/usr/bin/env bash
# Isolated PostgreSQL + /data backup/restore acceptance. Never uses production volumes.
set -euo pipefail

ROOT="$(cd "$(dirname "$0")/../.." && pwd -P)"
IMAGE="${LUMORA_TEST_IMAGE:-lumora-auth:l05-local}"
host_path() {
  if command -v cygpath >/dev/null; then cygpath -w "$1"; else printf '%s' "$1"; fi
}
docker() { MSYS_NO_PATHCONV=1 command docker "$@"; }
docker info >/dev/null
docker image inspect "$IMAGE" >/dev/null || {
  echo "Test image '$IMAGE' is missing. Build the Auth Dockerfile or set LUMORA_TEST_IMAGE." >&2
  exit 2
}
APP_UID="$(docker image inspect --format '{{.Config.User}}' "$IMAGE")"
[[ "$APP_UID" =~ ^[0-9]+(:[0-9]+)?$ ]] || { echo "Image user must be numeric, got '$APP_UID'." >&2; exit 2; }
APP_UID="${APP_UID%%:*}"
if command -v py.exe >/dev/null; then python3() { py.exe -3 "$@"; }; fi

PROJECT="lumora-backup-test-${RANDOM}-${RANDOM}"
PORT="$((20000 + RANDOM % 20000))"
TMP="$(mktemp -d)"
COMPOSE_FILE="$TMP/compose.yml"
ENV_FILE="$TMP/.env"
COMPOSE_FILE_ARG="$(host_path "$COMPOSE_FILE")"
ENV_FILE_ARG="$(host_path "$ENV_FILE")"
cleanup() {
  docker compose --project-name "$PROJECT" --env-file "$ENV_FILE_ARG" -f "$COMPOSE_FILE_ARG" down --volumes --remove-orphans >/dev/null 2>&1 || true
  rm -rf -- "$TMP"
}
trap cleanup EXIT INT TERM

sed \
  -e "s/name: lumora-staging-local$/name: $PROJECT/" \
  -e "s/name: lumora-staging-local_staging-db-data/name: ${PROJECT}_staging-db-data/" \
  -e "s/name: lumora-staging-local_lumora-staging-data/name: ${PROJECT}_lumora-staging-data/" \
  -e "s/127.0.0.1:8081:8080/127.0.0.1:${PORT}:8080/" \
  "$ROOT/deploy/docker-compose.staging.yml" > "$COMPOSE_FILE"
cat > "$ENV_FILE" <<EOF
LUMORA_STAGING_IMAGE=$IMAGE
STAGING_POSTGRES_PASSWORD=$(openssl rand -hex 24)
STAGING_ADMIN_EMAIL=backup-acceptance@example.invalid
STAGING_ADMIN_PASSWORD=$(openssl rand -hex 24)
EOF
chmod 600 "$ENV_FILE"
compose() {
  docker compose --project-name "$PROJECT" --env-file "$ENV_FILE_ARG" -f "$COMPOSE_FILE_ARG" "$@"
}

wait_healthy() {
  local container health
  for _ in {1..60}; do
    container="$(compose ps -q web-staging)"
    if [[ -n "$container" ]]; then
      health="$(docker inspect --format '{{.State.Health.Status}}' "$container" 2>/dev/null || true)"
      [[ "$health" == healthy ]] && return 0
      [[ "$health" == unhealthy ]] && return 1
    fi
    sleep 2
  done
  return 1
}

compose up -d --no-build db-staging web-staging
wait_healthy || { compose logs --no-color web-staging >&2; echo 'Isolated app did not become healthy.' >&2; exit 1; }
compose exec -T db-staging psql -U lumora_staging -d lumora_staging -v ON_ERROR_STOP=1 \
  -c 'CREATE TABLE backup_acceptance (id integer primary key, value text not null); INSERT INTO backup_acceptance VALUES (1, '\''original'\'');' >/dev/null
WEB="$(compose ps -q web-staging)"
docker exec --user 0:0 "$WEB" /bin/sh -ec 'printf original-data > /data/backup-acceptance.txt; chmod 600 /data/backup-acceptance.txt'

DB_BACKUP="$TMP/database.dump"
DATA_BACKUP="$TMP/data.tar.gz"
compose exec -T db-staging pg_dump -U lumora_staging -d lumora_staging --format=custom > "$DB_BACKUP"
compose run --pull never --rm --no-deps -T --user 0:0 --entrypoint "" web-staging \
  tar czf - -C /data . > "$DATA_BACKUP"
[[ -s "$DB_BACKUP" && -s "$DATA_BACKUP" ]]
python3 "$(host_path "$ROOT/deploy/validate-backup-tar.py")" "$(host_path "$DATA_BACKUP")"

compose exec -T db-staging psql -U lumora_staging -d lumora_staging -v ON_ERROR_STOP=1 \
  -c "UPDATE backup_acceptance SET value = 'mutated' WHERE id = 1" >/dev/null
docker exec --user 0:0 "$WEB" /bin/sh -ec 'printf mutated-data > /data/backup-acceptance.txt'
compose stop web-staging >/dev/null
compose exec -T db-staging pg_restore -U lumora_staging -d lumora_staging --single-transaction --exit-on-error --clean --if-exists < "$DB_BACKUP"
compose run --pull never --rm --no-deps -T --user 0:0 --entrypoint /bin/sh web-staging \
  -c 'set -e; find /data -mindepth 1 -maxdepth 1 -exec rm -rf -- {} +; tar xzf - -C /data; chown -R "$APP_UID" /data' \
  restore < "$DATA_BACKUP"
compose start web-staging >/dev/null
wait_healthy || { compose logs --no-color web-staging >&2; echo 'Restored app did not become healthy.' >&2; exit 1; }

VALUE="$(compose exec -T db-staging psql -U lumora_staging -d lumora_staging -Atc 'SELECT value FROM backup_acceptance WHERE id = 1')"
[[ "$VALUE" == original ]] || { echo "Restored PostgreSQL value mismatch: $VALUE" >&2; exit 1; }
WEB="$(compose ps -q web-staging)"
DATA="$(docker exec --user "$APP_UID:0" "$WEB" /bin/sh -ec 'cat /data/backup-acceptance.txt')"
[[ "$DATA" == original-data ]] || { echo "Restored /data value mismatch: $DATA" >&2; exit 1; }
docker exec --user 0:0 "$WEB" /usr/bin/stat -c 'restored /data owner=%u:%g mode=%a' /data/backup-acceptance.txt
echo "PASS isolated database + /data backup/restore; HTTP health, restored DB row, file contents and app-user access confirmed. project=$PROJECT"
