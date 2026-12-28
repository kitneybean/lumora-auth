#!/usr/bin/env bash
# Lumora Agent installer for Linux (systemd). The site fills in its address.
# Usage: curl -fsSL __SITE_URL__/agent/install.sh | sudo bash -s -- --token <token> [--name <name>] [--version v0.2.0]
set -euo pipefail
umask 077

SITE_URL="__SITE_URL__"
REPO="__AGENT_REPO__"
TOKEN=""
NAME=""
VERSION="latest"
while [ $# -gt 0 ]; do
  case "$1" in
    --token) TOKEN="${2:-}"; shift 2 ;;
    --name) NAME="${2:-}"; shift 2 ;;
    --version) VERSION="${2:-}"; shift 2 ;;
    *) echo "Неизвестный параметр: $1" >&2; exit 1 ;;
  esac
done

[ -n "$TOKEN" ] || { echo "Нужен --token: возьмите команду в админке (Агенты → Добавить агента)." >&2; exit 1; }
[ "$(id -u)" = 0 ] || { echo "Запустите через sudo." >&2; exit 1; }
command -v systemctl >/dev/null || { echo "Нужен systemd." >&2; exit 1; }
for tool in curl sha256sum gh python3 visudo timeout; do
  command -v "$tool" >/dev/null || { echo "Не найдена программа $tool." >&2; exit 1; }
done
gh attestation verify --help >/dev/null 2>&1 || { echo "Обновите GitHub CLI: требуется поддержка gh attestation verify." >&2; exit 1; }

if [ "$VERSION" = latest ]; then
  VERSION="$(curl --fail --silent --show-error --location --max-time 20 -H 'Accept: application/vnd.github+json' \
    "https://api.github.com/repos/$REPO/releases/latest" | python3 -c '
import json, sys
limit = 4 * 1024 * 1024
data = sys.stdin.buffer.read(limit + 1)
if len(data) > limit:
    raise SystemExit("release metadata exceeds configured byte limit")
print(json.loads(data)["tag_name"])
')"
fi
[[ "$VERSION" =~ ^v[0-9]{1,6}\.[0-9]{1,6}\.[0-9]{1,6}$ ]] || { echo "Некорректная версия релиза." >&2; exit 1; }

case "$(uname -m)" in
  x86_64|amd64) RID=linux-x64 ;;
  aarch64|arm64) RID=linux-arm64 ;;
  *) echo "Архитектура $(uname -m) не поддерживается." >&2; exit 1 ;;
esac

ASSET="lumora-agent-$RID.tar.gz"
BASE="https://github.com/$REPO/releases/download/$VERSION"

TMP="$(mktemp -d)"
trap 'rm -rf "$TMP"' EXIT
download_limited() {
  local url="$1" destination="$2" limit="$3" timeout="$4"
  if ! curl --fail --silent --show-error --location --max-time "$timeout" "$url" \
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
    echo "Загрузка превышает допустимый размер или завершилась ошибкой: $url" >&2
    exit 1
  fi
  [ -s "$destination" ] || { echo "Загруженный файл пуст: $url" >&2; exit 1; }
}

echo "Скачиваю агента ($RID, $VERSION)…"
download_limited "$BASE/$ASSET" "$TMP/$ASSET" $((512 * 1024 * 1024)) 120
download_limited "$BASE/checksums.txt" "$TMP/checksums.txt" $((64 * 1024)) 30
download_limited "$BASE/$ASSET.attestation.jsonl" "$TMP/$ASSET.attestation.jsonl" $((16 * 1024 * 1024)) 30
awk -v asset="$ASSET" '$2 == asset { print $1 "  " $2; found++ } END { if (found != 1) exit 1 }' "$TMP/checksums.txt" \
  | (cd "$TMP" && sha256sum --check --status -) || { echo "Контрольная сумма не совпала." >&2; exit 1; }
timeout 120s gh attestation verify "$TMP/$ASSET" --repo "$REPO" --bundle "$TMP/$ASSET.attestation.jsonl" \
  --signer-workflow "$REPO/.github/workflows/release.yml" --source-ref "refs/tags/$VERSION" >/dev/null \
  || { echo "Проверка происхождения релизного пакета не прошла." >&2; exit 1; }

mkdir "$TMP/payload"
python3 - "$TMP/$ASSET" "$TMP/payload" <<'PY'
import os
import sys
import tarfile

archive_path, output_directory = sys.argv[1:]
limits = {
    "./lumora-agent": 512 * 1024 * 1024,
    "./lumora-agent-updater": 1024 * 1024,
    "./lumora-agent-updater-apply": 32 * 1024 * 1024,
}
seen = set()
expanded = 0
entries = 0

def fail(message):
    raise SystemExit(message)

with tarfile.open(archive_path, mode="r|gz") as package:
    for member in package:
        entries += 1
        if entries > 20_000:
            fail("release archive contains too many entries")
        if member.name == "./" and member.isdir():
            continue
        if member.name not in limits or not member.isfile() or member.name in seen:
            fail("release archive contains an unexpected, linked, or duplicate entry")
        if member.size < 0 or member.size > limits[member.name]:
            fail("release archive entry exceeds its size limit")
        expanded += member.size
        if expanded > 1024 * 1024 * 1024:
            fail("release archive exceeds the expanded size limit")
        source = package.extractfile(member)
        if source is None:
            fail("release archive entry could not be read")
        destination = os.path.join(output_directory, member.name[2:])
        written = 0
        with source, open(destination, "xb") as output:
            while written < member.size:
                chunk = source.read(min(65536, member.size - written))
                if not chunk:
                    fail("release archive entry ended before its declared size")
                output.write(chunk)
                written += len(chunk)
        seen.add(member.name)

if seen != set(limits):
    fail("release archive is missing required files")
for name in limits:
    os.chmod(os.path.join(output_directory, name[2:]), 0o755)
PY
[ -f "$TMP/payload/lumora-agent" ] && [ ! -L "$TMP/payload/lumora-agent" ] \
  || { echo "Исполняемый файл агента не найден в проверенном архиве." >&2; exit 1; }

id lumora >/dev/null 2>&1 || useradd --system --home-dir /var/lib/lumora-agent --shell /usr/sbin/nologin lumora
systemctl stop lumora-agent 2>/dev/null || true
install -d -m 755 /opt/lumora-agent
install -m 755 "$TMP/payload/lumora-agent" /opt/lumora-agent/lumora-agent
NO_NEW_PRIVILEGES=true
if [ -f "$TMP/payload/lumora-agent-updater" ]; then
  install -o root -g root -m 755 "$TMP/payload/lumora-agent-updater" /usr/local/sbin/lumora-agent-updater
  install -d -o root -g root -m 755 /usr/local/libexec
  install -o root -g root -m 755 "$TMP/payload/lumora-agent-updater-apply" /usr/local/libexec/lumora-agent-updater-apply
  printf '%s ALL=(root) NOPASSWD: /usr/local/sbin/lumora-agent-updater\n' lumora > /etc/sudoers.d/lumora-agent-updater
  chmod 440 /etc/sudoers.d/lumora-agent-updater
  visudo -cf /etc/sudoers.d/lumora-agent-updater
  NO_NEW_PRIVILEGES=false
fi
install -d -o lumora -g lumora -m 750 /var/lib/lumora-agent
install -d -o root -g lumora -m 750 /etc/lumora-agent

echo "Регистрирую агента на $SITE_URL…"
/opt/lumora-agent/lumora-agent register --url "$SITE_URL" --token "$TOKEN" ${NAME:+--name "$NAME"} \
  --config /etc/lumora-agent/agent.json --data /var/lib/lumora-agent
chown root:lumora /etc/lumora-agent/agent.json
chmod 640 /etc/lumora-agent/agent.json

cat > /etc/systemd/system/lumora-agent.service <<UNIT
[Unit]
Description=Lumora Agent (game servers)
After=network-online.target
Wants=network-online.target

[Service]
User=lumora
Group=lumora
ExecStart=/opt/lumora-agent/lumora-agent run --config /etc/lumora-agent/agent.json
Restart=always
RestartSec=5
# The agent stops game servers itself (save, "stop", wait) when systemd stops it.
KillMode=mixed
TimeoutStopSec=180
NoNewPrivileges=$NO_NEW_PRIVILEGES
Delegate=cpu memory pids
ProtectSystem=strict
ProtectHome=true
PrivateTmp=true
ReadWritePaths=/var/lib/lumora-agent
LimitNOFILE=65536

[Install]
WantedBy=multi-user.target
UNIT

systemctl daemon-reload
systemctl enable --now lumora-agent
echo "Готово: агент запущен и появится в админке через несколько секунд."
echo "Журнал: journalctl -u lumora-agent -f"
