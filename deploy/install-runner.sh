#!/usr/bin/env bash
# Run as root with a short-lived GitHub repository runner-registration token on stdin.
set -euo pipefail

fail() { echo "install-runner: $*" >&2; exit 1; }
[[ "$(id -u)" == 0 ]] || fail "run with sudo/root"
id lumora-deploy >/dev/null 2>&1 || fail "install the restricted deploy account first"
id -nG lumora-deploy | tr ' ' '\n' | grep -qx docker && fail "runner account must not be in the docker group"
[[ -x /usr/local/sbin/lumora-deploy && -f /etc/sudoers.d/lumora-deploy ]] || fail "restricted deploy helper is not installed"

RUNNER_USER=lumora-deploy
RUNNER_HOME=/home/$RUNNER_USER
RUNNER_DIR=$RUNNER_HOME/actions-runner
RUNNER_NAME=lumora-web-deploy-103
RUNNER_VERSION=2.339.0
RUNNER_SHA256=f0838d46be1acab720e7d01fdb60ff7b3b5b6c763c3de9d045aadfcbbb4a1599
RUNNER_URL="https://github.com/actions/runner/releases/download/v${RUNNER_VERSION}/actions-runner-linux-x64-${RUNNER_VERSION}.tar.gz"
UNIT="/etc/systemd/system/actions.runner.kitneybean-lumora-auth.${RUNNER_NAME}.service"

[[ -d "$RUNNER_DIR" && ! -L "$RUNNER_DIR" ]] || fail "runner directory is missing or symlinked"
[[ "$(stat -c %U "$RUNNER_DIR")" == "$RUNNER_USER" ]] || fail "runner directory must belong to $RUNNER_USER"

if [[ ! -f "$RUNNER_DIR/.runner" ]]; then
  IFS= read -r REGISTRATION_TOKEN || fail "runner registration token is required on stdin"
  REGISTRATION_TOKEN="${REGISTRATION_TOKEN%$'\r'}"
  [[ "$REGISTRATION_TOKEN" =~ ^[A-Za-z0-9_-]+$ ]] || fail "invalid runner registration token format"
  archive="$(mktemp /tmp/actions-runner.XXXXXX.tar.gz)"
  trap 'rm -f "$archive"; unset REGISTRATION_TOKEN' EXIT
  curl --fail --location --silent --show-error --retry 3 --connect-timeout 15 --max-time 600 "$RUNNER_URL" -o "$archive"
  printf '%s  %s\n' "$RUNNER_SHA256" "$archive" | sha256sum --check --status || fail "GitHub runner archive checksum mismatch"
  tar -xzf "$archive" -C "$RUNNER_DIR"
  chown -R "$RUNNER_USER:$RUNNER_USER" "$RUNNER_DIR"
  runuser -u "$RUNNER_USER" -- env RUNNER_REGISTRATION_TOKEN="$REGISTRATION_TOKEN" /bin/bash -c \
    "cd '$RUNNER_DIR' && ./config.sh --url https://github.com/kitneybean/lumora-auth --token \"\$RUNNER_REGISTRATION_TOKEN\" --name '$RUNNER_NAME' --labels lumora-deploy --work _work --unattended"
  unset REGISTRATION_TOKEN
  rm -f "$archive"
  trap - EXIT
else
  unset REGISTRATION_TOKEN
fi

if [[ ! -x "$RUNNER_DIR/runsvc.sh" ]]; then
  [[ -f "$RUNNER_DIR/bin/runsvc.sh" ]] || fail "runner service entry point is missing"
  install -o "$RUNNER_USER" -g "$RUNNER_USER" -m 755 "$RUNNER_DIR/bin/runsvc.sh" "$RUNNER_DIR/runsvc.sh"
fi
if [[ ! -f "$UNIT" ]]; then
  (cd "$RUNNER_DIR" && ./svc.sh install "$RUNNER_USER")
else
  systemctl daemon-reload
  systemctl enable "$(basename "$UNIT")"
fi
(cd "$RUNNER_DIR" && ./svc.sh start)
systemctl is-active --quiet "$(basename "$UNIT")" || fail "runner service did not become active"
echo "Installed repository-scoped GitHub Actions runner ($RUNNER_NAME)."
