#!/usr/bin/env bash
# Run once as root after reviewing this checkout. Installs the fixed deploy
# scripts and grants the dedicated runner account access only to the helper.
set -euo pipefail

fail() { echo "install-deploy-helper: $*" >&2; exit 1; }
[[ "$(id -u)" == 0 ]] || fail "run with sudo/root"

SOURCE_DIR="$(cd "$(dirname "$0")" && pwd)"
PRODUCTION_ROOT="/opt/lumora-auth"
STAGING_ROOT="/home/lumora-webops/lumora-staging"
TRUSTED_DEPLOY_DIR="/usr/local/lib/lumora-deploy"
RUNNER_USER="lumora-deploy"
RUNNER_HOME="/home/$RUNNER_USER"

[[ -f "$PRODUCTION_ROOT/.env" ]] || fail "production .env is missing"
[[ -f "$STAGING_ROOT/.env" && ! -L "$STAGING_ROOT/.env" ]] || fail "staging .env is missing or is a symlink"
[[ -f "$SOURCE_DIR/docker-compose.staging.yml" && ! -L "$SOURCE_DIR/docker-compose.staging.yml" ]] || fail "trusted staging Compose file is missing"
[[ -f "$SOURCE_DIR/docker-compose.yml" && ! -L "$SOURCE_DIR/docker-compose.yml" ]] || fail "trusted production Compose file is missing"
[[ -f "$SOURCE_DIR/Caddyfile" && ! -L "$SOURCE_DIR/Caddyfile" ]] || fail "trusted Caddyfile is missing"
[[ -f "$SOURCE_DIR/validate-backup-tar.py" && ! -L "$SOURCE_DIR/validate-backup-tar.py" ]] || fail "trusted backup archive validator is missing"
[[ -f "$SOURCE_DIR/quote-compose-secrets.py" && ! -L "$SOURCE_DIR/quote-compose-secrets.py" ]] || fail "Compose secret quoting helper is missing"
command -v visudo >/dev/null || fail "visudo is required"
command -v docker >/dev/null || fail "Docker is required"
command -v flock >/dev/null || fail "flock is required to serialize deployments"
[[ -x /usr/bin/python3 ]] || fail "/usr/bin/python3 is required to sanitize Docker credentials"
for volume in lumora-auth_db-data lumora-auth_lumora-data lumora-staging-local_staging-db-data lumora-staging-local_lumora-staging-data; do
  docker volume inspect "$volume" >/dev/null 2>&1 || fail "expected existing volume is missing: $volume"
done

if ! id "$RUNNER_USER" >/dev/null 2>&1; then
  useradd --create-home --home-dir "$RUNNER_HOME" --user-group --shell /bin/bash "$RUNNER_USER"
  passwd --lock "$RUNNER_USER" >/dev/null
fi
if id -nG "$RUNNER_USER" | tr ' ' '\n' | grep -qx docker; then
  fail "$RUNNER_USER must not be a member of the docker group"
fi

install -d -o "$RUNNER_USER" -g "$RUNNER_USER" -m 750 "$RUNNER_HOME/actions-runner"
chmod 750 "$RUNNER_HOME"
install -d -o "$RUNNER_USER" -g "$RUNNER_USER" -m 700 "$RUNNER_HOME/actions-runner/_work"
install -d -o root -g root -m 755 "$TRUSTED_DEPLOY_DIR"
chown root:root "$TRUSTED_DEPLOY_DIR"
chmod 755 "$TRUSTED_DEPLOY_DIR"
install -o root -g root -m 755 "$SOURCE_DIR/staging.sh" "$TRUSTED_DEPLOY_DIR/staging.sh"
install -o root -g root -m 755 "$SOURCE_DIR/promote.sh" "$TRUSTED_DEPLOY_DIR/promote.sh"
install -o root -g root -m 755 "$SOURCE_DIR/backup.sh" "$TRUSTED_DEPLOY_DIR/backup.sh"
install -o root -g root -m 755 "$SOURCE_DIR/restore.sh" "$TRUSTED_DEPLOY_DIR/restore.sh"
install -o root -g root -m 644 "$SOURCE_DIR/validate-backup-tar.py" "$TRUSTED_DEPLOY_DIR/validate-backup-tar.py"
install -o root -g root -m 755 "$SOURCE_DIR/quote-compose-secrets.py" "$TRUSTED_DEPLOY_DIR/quote-compose-secrets.py"
install -o root -g root -m 755 "$SOURCE_DIR/sanitize-docker-auth.py" "$TRUSTED_DEPLOY_DIR/sanitize-docker-auth.py"
install -o root -g root -m 644 "$SOURCE_DIR/docker-compose.yml" "$TRUSTED_DEPLOY_DIR/docker-compose.yml"
install -o root -g root -m 644 "$SOURCE_DIR/docker-compose.staging.yml" "$TRUSTED_DEPLOY_DIR/docker-compose.staging.yml"
install -o root -g root -m 644 "$SOURCE_DIR/Caddyfile" "$TRUSTED_DEPLOY_DIR/Caddyfile"
install -o root -g root -m 755 "$SOURCE_DIR/lumora-deploy-helper" /usr/local/sbin/lumora-deploy
install -o root -g root -m 755 "$SOURCE_DIR/set-production-approval.sh" /usr/local/sbin/lumora-deploy-set-approval
install -d -o root -g root -m 700 /var/lib/lumora-deploy
install -d -o root -g root -m 700 /etc/lumora-deploy

SUDOERS_TMP="$(mktemp /etc/sudoers.d/lumora-deploy.XXXXXX)"
trap 'rm -f "$SUDOERS_TMP"' EXIT
printf '%s\n' 'Defaults:lumora-deploy !setenv' 'lumora-deploy ALL=(root) NOPASSWD: /usr/local/sbin/lumora-deploy' > "$SUDOERS_TMP"
chmod 440 "$SUDOERS_TMP"
chown root:root "$SUDOERS_TMP"
visudo -cf "$SUDOERS_TMP" >/dev/null || fail "sudoers validation failed"
mv -f "$SUDOERS_TMP" /etc/sudoers.d/lumora-deploy
trap - EXIT

echo "Installed root-owned deploy helper and sudo rule for $RUNNER_USER."
echo "The runner account is not in the docker group; register the GitHub runner under $RUNNER_HOME/actions-runner."
