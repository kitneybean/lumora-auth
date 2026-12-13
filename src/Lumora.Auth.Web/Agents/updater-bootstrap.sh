#!/usr/bin/env bash
# One-time privilege bridge for agents installed before the remote updater.
set -euo pipefail

REPO="__AGENT_REPO__"
command -v systemctl >/dev/null || { echo "Нужен systemd." >&2; exit 1; }
command -v systemd-run >/dev/null || { echo "Нужен systemd-run." >&2; exit 1; }
command -v gh >/dev/null || { echo "Установите GitHub CLI gh для проверки attestations." >&2; exit 1; }
command -v python3 >/dev/null || { echo "Нужен python3 для чтения release metadata." >&2; exit 1; }
command -v curl >/dev/null || { echo "Нужен curl." >&2; exit 1; }
command -v tar >/dev/null || { echo "Нужен tar." >&2; exit 1; }
command -v stat >/dev/null || { echo "Нужен stat." >&2; exit 1; }
command -v visudo >/dev/null || { echo "Нужен visudo из пакета sudo." >&2; exit 1; }
gh attestation verify --help >/dev/null 2>&1 || { echo "Обновите GitHub CLI: требуется поддержка gh attestation verify." >&2; exit 1; }
[ "$(id -u)" = 0 ] || { echo "Запустите через sudo." >&2; exit 1; }
SERVICE="${1:-}"
if [ -z "$SERVICE" ]; then
  mapfile -t SERVICES < <(systemctl list-units --type=service --state=running --no-legend --plain \
    | awk '$1 ~ /^lumora-agent(-[a-z0-9-]+)?\.service$/ { print $1 }')
  [ "${#SERVICES[@]}" -eq 1 ] || {
    echo "Найдена ${#SERVICES[@]} активных служб Lumora Agent; укажите целевую службу: $0 lumora-agent-name.service" >&2
    exit 1
  }
  SERVICE="${SERVICES[0]}"
fi
[[ "$SERVICE" =~ ^lumora-agent(-[a-z0-9-]+)?\.service$ ]] || { echo "Недопустимое имя службы агента." >&2; exit 1; }
SERVICE_ID="${SERVICE%.service}"
INSTALL_DIR="/opt/$SERVICE_ID"
CONFIG_FILE="/etc/$SERVICE_ID/agent.json"
[ "$(systemctl show -p ActiveState --value "$SERVICE")" = active ] || { echo "Служба $SERVICE не запущена." >&2; exit 1; }
[ -x "$INSTALL_DIR/lumora-agent" ] && [ -f "$CONFIG_FILE" ] && [ ! -L "$CONFIG_FILE" ] \
  || { echo "Не найден установленный агент или root-конфигурация для $SERVICE." >&2; exit 1; }
[[ "$(stat -c '%U' "$CONFIG_FILE")" == root ]] || { echo "Конфигурация агента должна принадлежать root." >&2; exit 1; }
EXEC_START="$(systemctl show -p ExecStart --value "$SERVICE")"
[[ "$EXEC_START" == *"$INSTALL_DIR/lumora-agent"* && "$EXEC_START" == *"$CONFIG_FILE"* ]] \
  || { echo "Команда $SERVICE не совпадает с путём установки агента." >&2; exit 1; }
SERVICE_USER="$(systemctl show -p User --value "$SERVICE")"
[[ "$SERVICE_USER" =~ ^[a-z_][a-z0-9_-]*$ ]] || { echo "У службы $SERVICE не задан безопасный пользователь." >&2; exit 1; }

VERSION="$(curl -fsSL --max-time 20 -H 'Accept: application/vnd.github+json' \
  "https://api.github.com/repos/$REPO/releases/latest" | python3 -c 'import json,sys; print(json.load(sys.stdin)["tag_name"])')"
[[ "$VERSION" =~ ^v[0-9]{1,6}\.[0-9]{1,6}\.[0-9]{1,6}$ ]] || { echo "Некорректный последний релиз." >&2; exit 1; }
case "$(uname -m)" in
  x86_64|amd64) RID=linux-x64 ;;
  aarch64|arm64) RID=linux-arm64 ;;
  *) echo "Архитектура не поддерживается." >&2; exit 1 ;;
esac
ASSET="lumora-agent-$RID.tar.gz"
BASE="https://github.com/$REPO/releases/download/$VERSION"
TMP="$(mktemp -d)"
trap 'rm -rf "$TMP"' EXIT
mkdir "$TMP/payload"
curl -fsSL --max-time 120 -o "$TMP/$ASSET" "$BASE/$ASSET"
curl -fsSL --max-time 30 -o "$TMP/checksums.txt" "$BASE/checksums.txt"
curl -fsSL --max-time 30 -o "$TMP/$ASSET.attestation.jsonl" "$BASE/$ASSET.attestation.jsonl"
awk -v asset="$ASSET" '$2 == asset { print $1 "  " $2; found=1 } END { exit !found }' "$TMP/checksums.txt" \
  | (cd "$TMP" && sha256sum --check --status -) || { echo "Контрольная сумма релиза не совпала." >&2; exit 1; }
gh attestation verify "$TMP/$ASSET" --repo "$REPO" --bundle "$TMP/$ASSET.attestation.jsonl" \
  --signer-workflow "$REPO/.github/workflows/release.yml" --source-ref "refs/tags/$VERSION" >/dev/null \
  || { echo "Проверка provenance не прошла." >&2; exit 1; }
tar -tzf "$TMP/$ASSET" | awk '
  $0 == "./" { next }
  $0 == "./lumora-agent" { binary=1; next }
  $0 == "./lumora-agent-updater" { helper=1; next }
  $0 == "./lumora-agent-updater-apply" { worker=1; next }
  { exit 1 }
  END { if (!binary || !helper || !worker) exit 1 }
' || { echo "В релизном архиве нет проверенного updater или есть лишние файлы." >&2; exit 1; }
tar -xzf "$TMP/$ASSET" -C "$TMP/payload" ./lumora-agent-updater ./lumora-agent-updater-apply
install -o root -g root -m 755 "$TMP/payload/lumora-agent-updater" /usr/local/sbin/lumora-agent-updater
install -d -o root -g root -m 755 /usr/local/libexec
install -o root -g root -m 755 "$TMP/payload/lumora-agent-updater-apply" /usr/local/libexec/lumora-agent-updater-apply

SUDOERS_FILE="/etc/sudoers.d/lumora-agent-updater-$SERVICE_ID"
printf '%s ALL=(root) NOPASSWD: /usr/local/sbin/lumora-agent-updater\n' "$SERVICE_USER" > "$SUDOERS_FILE"
chmod 440 "$SUDOERS_FILE"
visudo -cf "$SUDOERS_FILE" >/dev/null
install -d -o root -g root -m 755 "/etc/systemd/system/$SERVICE.d"
cat > "/etc/systemd/system/$SERVICE.d/20-updater.conf" <<'UNIT'
[Service]
# Permit only the sudoers-allowlisted updater to gain root privileges.
NoNewPrivileges=false
UNIT
cat > "/etc/systemd/system/$SERVICE.d/30-test-cgroups.conf" <<'UNIT'
[Service]
# Delegate only the controllers used to constrain isolated test-server processes.
Delegate=cpu memory pids
UNIT
systemctl daemon-reload
systemctl restart "$SERVICE"
systemctl is-active --quiet "$SERVICE" || { echo "Агент не запустился после настройки updater." >&2; exit 1; }
SUDO_USER="$SERVICE_USER" /usr/local/sbin/lumora-agent-updater "$VERSION" "$SERVICE"
echo "Updater установлен для $SERVICE. Запрошено обновление до $VERSION; дождитесь переподключения агента."
