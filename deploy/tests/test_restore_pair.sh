#!/usr/bin/env bash
# Exercise the same restore operation used by the privileged entry point,
# with temporary fictitious archives and a Compose recorder. Never runs Docker.
set -euo pipefail
here="$(cd "$(dirname "$0")/.." && pwd -P)"
if [[ "${1:-}" == --case ]]; then
  shift
  source "$here/restore.sh"
  SCRIPT_ROOT="$here"
  BACKUP_ROOT="$1"; stages="$2"; fail="$3"; shift 3
  # Ownership/mode are installation properties, not portable in rootless CI.
  stat() {
    if [[ "$1" == -c && "$2" == %u ]]; then printf '0\n'
    elif [[ "$1" == -c && "$2" == %a ]]; then
      if [[ -d "$3" ]]; then printf '700\n'; else printf '600\n'; fi
    else command stat "$@"; fi
  }
  if command -v py.exe >/dev/null; then python3() { py.exe -3 "$@"; }; fi
  compose() {
    local key content="" args=( "$@" )
    case "$1" in
      exec)
        if [[ " $* " == *" --file=/dev/null "* ]]; then key=db-check; else
          [[ " $* " == *" --single-transaction "* && " $* " == *" --exit-on-error "* ]] || return 86
          key=db-load
        fi
        content="$(cat)" ;;
      run)
        key="${args[${#args[@]}-1]}"
        case "$key" in
          preflight)
            [[ " $* " != *" -v "* && "$*" == *"tar -tzf -"* ]] || return 87
            key=data-check ;;
          restore)
            [[ " $* " != *" -v "* && "$*" == *"tar xzf - -C /data"* ]] || return 87
            key=data-load ;;
          *) return 88 ;;
        esac ;;
      stop|start) key="$1"; [[ "$2" == web ]] || return 89 ;;
      *) return 90 ;;
    esac
    printf '%s\n' "$key" >> "$stages"
    if [[ "$fail" == "signal-$key" ]]; then kill -TERM "$BASHPID"; return 0; fi
    [[ "$key" != "$fail" ]] || return 77
    case "$key" in
      db-check|db-load) [[ "$content" == mock-db ]] || return 76 ;;
      data-check|data-load)
        local input="$stages.input"
        cat > "$input"
        [[ "$(tar -xOzf "$input" marker.txt)" == 'synthetic marker' ]] || return 74
        rm -f -- "$input" ;;
    esac
    return 0
  }
  restore_pair "$@"
  exit
fi

tmp="$(mktemp -d)"; tmp="$(realpath "$tmp")"
root="$tmp/backups"; stamp=20000101-010101; db="lumora-db-$stamp.dump"; data="lumora-data-$stamp.tar.gz"
mkdir "$root" "$root/manual" "$root/other"
cleanup() {
  # Remove only these known synthetic files/directories, never recursive.
  local dir
  for dir in "$root" "$root/manual" "$root/other"; do rm -f -- "$dir/$db" "$dir/$data"; done
  rm -f -- "$tmp/marker.txt" "$tmp/stages" "$tmp/stages.input" "$tmp/result"
  rmdir -- "$root/manual" "$root/other" "$root" "$tmp"
}
trap cleanup EXIT
printf '%s\n' 'synthetic marker' > "$tmp/marker.txt"
for dir in "$root" "$root/manual" "$root/other"; do
  printf '%s\n' mock-db > "$dir/$db"
  tar -czf "$dir/$data" -C "$tmp" marker.txt
done
all='db-check data-check stop db-load data-load start'
n=0
check() {
  local label="$1" a="$2" b="$3" fail="$4" expected="$5" expected_status="$6" msg="${7:-}" rc=0
  : > "$tmp/stages"
  bash "$0" --case "$root" "$tmp/stages" "$fail" "$a" "$b" > "$tmp/result" 2>&1 || rc=$?
  local actual; actual="$(paste -sd' ' "$tmp/stages")"
  if [[ "$actual" != "$expected" || "$rc" != "$expected_status" ]] || { [[ -n "$msg" ]] && ! grep -Fq "$msg" "$tmp/result"; }; then
    printf 'FAIL %s: rc=%s stages=[%s]\n' "$label" "$rc" "$actual" >&2; cat "$tmp/result" >&2; exit 1
  fi
  printf 'PASS %s\n' "$label"; n=$((n+1))
}
check top "$root/$db" "$root/$data" none "$all" 0 'web start accepted. Readiness not verified.'
check manual "$root/manual/$db" "$root/manual/$data" none "$all" 0 'web start accepted. Readiness not verified.'
check mixed "$root/$db" "$root/manual/$data" none '' 1 'matching pair together'
check other "$root/other/$db" "$root/other/$data" none '' 1 'matching pair together'
check missing "$root/manual/missing.dump" "$root/manual/$data" none '' 1 'regular files'
check bad_db_view "$root/$db" "$root/$data" db-check 'db-check' 1 'no service was stopped'
check bad_container_view "$root/manual/$db" "$root/manual/$data" data-check 'db-check data-check' 1 'no service was stopped'
check stop_fails "$root/$db" "$root/$data" stop 'db-check data-check stop' 77 'Verify web service state'
check db_fails "$root/$db" "$root/$data" db-load 'db-check data-check stop db-load' 77 'during database'
check data_fails "$root/$db" "$root/$data" data-load 'db-check data-check stop db-load data-load' 77 'Database changes committed; /data may be incomplete.'
check start_fails "$root/$db" "$root/$data" start "$all" 77 'Web start or its outcome is unconfirmed'
check cancelled "$root/$db" "$root/$data" signal-db-load 'db-check data-check stop db-load' 143 'an interruption may leave its outcome unconfirmed.'
printf 'not a gzip' > "$root/manual/$data"
check damaged_tar "$root/manual/$db" "$root/manual/$data" none '' 1 'Backup archive rejected'
printf '%s synthetic restore checks passed; no Docker process was used.\n' "$n"
