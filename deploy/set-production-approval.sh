#!/usr/bin/env bash
# Root-only setup/rotation for the production GitHub environment approval key.
set -euo pipefail

[[ "$(id -u)" == 0 ]] || { echo "run with sudo/root" >&2; exit 1; }
IFS= read -r -s APPROVAL_TOKEN || { echo "approval key must be provided on stdin" >&2; exit 1; }
[[ "$APPROVAL_TOKEN" =~ ^[0-9a-fA-F]{64}$ ]] || { echo "expected a 64-character hex key" >&2; exit 1; }

install -d -o root -g root -m 700 /etc/lumora-deploy
tmp="$(mktemp /etc/lumora-deploy/production-approval.XXXXXX)"
trap 'rm -f "$tmp"' EXIT
printf '%s' "$APPROVAL_TOKEN" | sha256sum | cut -d ' ' -f 1 > "$tmp"
unset APPROVAL_TOKEN
install -o root -g root -m 600 "$tmp" /etc/lumora-deploy/production-approval.sha256
echo "Production deployment approval key configured."
