#!/usr/bin/env bash
# One-time privilege bridge for agents installed before the remote updater.
set -euo pipefail

REPO="__AGENT_REPO__"
command -v systemctl >/dev/null || { echo "Нужен systemd." >&2; exit 1; }
command -v systemd-run >/dev/null || { echo "Нужен systemd-run." >&2; exit 1; }
command -v gh >/dev/null || { echo "Установите GitHub CLI gh для проверки attestations." >&2; exit 1; }
command -v python3 >/dev/null || { echo "Нужен python3 для чтения release metadata." >&2; exit 1; }
command -v curl >/dev/null || { echo "Нужен curl." >&2; exit 1; }
command -v timeout >/dev/null || { echo "Нужен timeout." >&2; exit 1; }
command -v sha256sum >/dev/null || { echo "Нужен sha256sum." >&2; exit 1; }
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
[[ "$REPO" =~ ^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$ ]] || { echo "Недопустимый GitHub repository." >&2; exit 1; }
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

TMP="$(mktemp -d /var/tmp/lumora-agent-bootstrap.XXXXXX)"
chmod 700 "$TMP"
trap 'rm -rf "$TMP"' EXIT
mkdir "$TMP/payload"
download_limited() {
  local url="$1" destination="$2" limit="$3" duration="$4"
  if ! curl -fsSL --max-time "$duration" -H 'Accept: application/vnd.github+json' "$url" \
    | python3 -c '
import os, sys
destination, limit = sys.argv[1], int(sys.argv[2])
copied = 0
try:
    with open(destination, "xb") as output:
        while True:
            chunk = sys.stdin.buffer.read(65536)
            if not chunk:
                break
            if len(chunk) > limit - copied:
                raise ValueError("download exceeds configured byte limit")
            output.write(chunk)
            copied += len(chunk)
except BaseException:
    try:
        os.unlink(destination)
    except FileNotFoundError:
        pass
    raise
' "$destination" "$limit"; then
    echo "Не удалось скачать файл в пределах лимита: $url" >&2
    exit 1
  fi
  [[ -s "$destination" ]] || { echo "Скачанный файл пуст: $url" >&2; exit 1; }
}
download_limited "https://api.github.com/repos/$REPO/releases/latest" "$TMP/release.json" $((4 * 1024 * 1024)) 20
VERSION="$(python3 - "$TMP/release.json" <<'PY'
import json, sys
with open(sys.argv[1], encoding="utf-8") as source:
    print(json.load(source)["tag_name"])
PY
)"
[[ "$VERSION" =~ ^v[0-9]{1,6}\.[0-9]{1,6}\.[0-9]{1,6}$ ]] || { echo "Некорректный последний релиз." >&2; exit 1; }
case "$(uname -m)" in
  x86_64|amd64) RID=linux-x64 ;;
  aarch64|arm64) RID=linux-arm64 ;;
  *) echo "Архитектура не поддерживается." >&2; exit 1 ;;
esac
ASSET="lumora-agent-$RID.tar.gz"
BASE="https://github.com/$REPO/releases/download/$VERSION"
download_limited "$BASE/$ASSET" "$TMP/$ASSET" $((512 * 1024 * 1024)) 120
download_limited "$BASE/checksums.txt" "$TMP/checksums.txt" $((64 * 1024)) 30
download_limited "$BASE/$ASSET.attestation.jsonl" "$TMP/$ASSET.attestation.jsonl" $((16 * 1024 * 1024)) 30
awk -v asset="$ASSET" '$2 == asset { print $1 "  " $2; found=1 } END { exit !found }' "$TMP/checksums.txt" \
  | (cd "$TMP" && sha256sum --check --status -) || { echo "Контрольная сумма релиза не совпала." >&2; exit 1; }
timeout --kill-after=10s 120s gh attestation verify "$TMP/$ASSET" --repo "$REPO" --bundle "$TMP/$ASSET.attestation.jsonl" \
  --signer-workflow "$REPO/.github/workflows/release.yml" --source-ref "refs/tags/$VERSION" >/dev/null \
  || { echo "Проверка provenance не прошла." >&2; exit 1; }
python3 - "$TMP/$ASSET" "$TMP/payload" <<'PY'
import os
import sys
import tarfile
import gzip

archive_path, payload_dir = sys.argv[1:]
expected = {"./lumora-agent", "./lumora-agent-updater", "./lumora-agent-updater-apply"}
seen = set()
total_size = 0
entry_count = 0
max_total_size = 1024 * 1024 * 1024
max_expanded_archive_size = 1024 * 1024 * 1024
max_entry_size = 512 * 1024 * 1024
max_entry_count = 20_000

def fail(message):
    raise SystemExit(message)

def drain(source, size, destination=None):
    remaining = size
    while remaining:
        chunk = source.read(min(65536, remaining))
        if not chunk:
            fail("release archive entry ended before its declared size")
        if destination is not None:
            destination.write(chunk)
        remaining -= len(chunk)

class BoundedReader:
    def __init__(self, source, limit):
        self.source = source
        self.limit = limit
        self.total = 0

    def read(self, size=-1):
        if size < 0:
            size = self.limit - self.total + 1
        chunk = self.source.read(size)
        self.total += len(chunk)
        if self.total > self.limit:
            fail("expanded release archive exceeds its stream limit")
        return chunk

with open(archive_path, "rb") as raw_archive:
  with gzip.GzipFile(fileobj=raw_archive, mode="rb") as expanded_archive:
    bounded_archive = BoundedReader(expanded_archive, max_expanded_archive_size)
    with tarfile.open(fileobj=bounded_archive, mode="r|") as package:
      for member in package:
          entry_count += 1
          if entry_count > max_entry_count:
              fail("release archive contains too many entries")
          if member.name in {".", "./"} and member.isdir():
              continue
          if member.name not in expected or not member.isfile() or member.name in seen:
              fail("release archive contains an unexpected, linked, or duplicate entry")
          if member.size < 0 or member.size > max_entry_size:
              fail("release archive entry exceeds its size limit")
          seen.add(member.name)
          total_size += member.size
          if total_size > max_total_size:
              fail("release archive exceeds the expanded size limit")
          source = package.extractfile(member)
          if source is None:
              fail("release archive entry could not be read")
          destination = None
          if member.name != "./lumora-agent":
              destination = open(os.path.join(payload_dir, member.name[2:]), "xb")
          with source:
              if destination is None:
                  drain(source, member.size)
              else:
                  with destination:
                      drain(source, member.size, destination)

if seen != expected:
    fail("release archive is missing required files")
for name in ("lumora-agent-updater", "lumora-agent-updater-apply"):
    os.chmod(os.path.join(payload_dir, name), 0o755)
PY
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
