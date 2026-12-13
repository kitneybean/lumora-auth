#!/usr/bin/env bash
# Run once as root after reviewing this checkout. Installs the fixed deploy
# scripts and grants the dedicated runner account access only to the helper.
set -euo pipefail

fail() { echo "install-deploy-helper: $*" >&2; exit 1; }
[[ "$(id -u)" == 0 ]] || fail "run with sudo/root"

SOURCE_DIR="$(cd "$(dirname "$0")" && pwd)"
PRODUCTION_ROOT="/opt/lumora-auth"
STAGING_ROOT="/home/lumora-webops/lumora-staging"
RUNNER_USER="lumora-deploy"
RUNNER_HOME="/home/$RUNNER_USER"

[[ -f "$PRODUCTION_ROOT/docker-compose.yml" ]] || fail "production compose file is missing"
[[ -f "$PRODUCTION_ROOT/.env" ]] || fail "production .env is missing"
[[ -f "$STAGING_ROOT/docker-compose.yml" && -f "$STAGING_ROOT/.env" ]] || fail "staging compose or .env is missing"
command -v visudo >/dev/null || fail "visudo is required"
command -v docker >/dev/null || fail "Docker is required"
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
install -d -o root -g root -m 755 "$PRODUCTION_ROOT/deploy"
install -o root -g root -m 755 "$SOURCE_DIR/staging.sh" "$PRODUCTION_ROOT/deploy/staging.sh"
install -o root -g root -m 755 "$SOURCE_DIR/promote.sh" "$PRODUCTION_ROOT/deploy/promote.sh"
install -o root -g root -m 755 "$SOURCE_DIR/backup.sh" "$PRODUCTION_ROOT/deploy/backup.sh"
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
