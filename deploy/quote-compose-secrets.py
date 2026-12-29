#!/usr/bin/env python3
"""Quote Compose password values literally without printing them."""

from __future__ import annotations

import os
import re
import stat
import sys
import tempfile
from pathlib import Path


SECRET_KEYS = {
    "POSTGRES_PASSWORD",
    "STAGING_POSTGRES_PASSWORD",
    "LUMORA_ADMIN_PASSWORD",
    "STAGING_ADMIN_PASSWORD",
}
KEY_LINE = re.compile(r"^([A-Za-z_][A-Za-z0-9_]*)=(.*?)(\r?\n)?$")
MAX_BYTES = 65536


def fail(message: str) -> "NoReturn":
    print(f"quote-compose-secrets: {message}", file=sys.stderr)
    raise SystemExit(2)


def single_quoted(value: str) -> str:
    return "'" + value.replace("'", "\\'") + "'"


def normalized_value(raw: str, key: str) -> tuple[str, bool]:
    if raw.startswith("'"):
        if not raw.endswith("'") or len(raw) < 2:
            fail(f"{key} has invalid single-quote syntax; refusing to change it")
        return raw, False
    if raw.startswith('"') or raw.endswith('"'):
        fail(f"{key} uses double quotes; refusing an ambiguous conversion")

    # Compose trims unquoted outer whitespace and treats a space followed by # as a comment.
    value = raw.strip()
    comment = value.find(" #")
    if comment >= 0:
        value = value[:comment].rstrip()
    if not value:
        fail(f"{key} is empty; refusing to rewrite it")
    if "\x00" in value or "\n" in value or "\r" in value:
        fail(f"{key} is not a single-line value; refusing to rewrite it")
    return single_quoted(value), True


def normalize(path: Path) -> bool:
    if path.is_symlink() or not path.is_file():
        fail("environment file must be a regular, non-symlink file")
    info = path.stat()
    if info.st_size > MAX_BYTES:
        fail("environment file is too large")
    if os.name != "nt" and stat.S_IMODE(info.st_mode) & 0o077:
        fail("environment file permissions must not grant group or other access")

    try:
        text = path.read_text(encoding="utf-8")
    except (OSError, UnicodeError):
        fail("environment file is unreadable or is not UTF-8")

    output: list[str] = []
    seen: set[str] = set()
    changed = False
    for line in text.splitlines(keepends=True):
        match = KEY_LINE.fullmatch(line)
        if not match or match.group(1) not in SECRET_KEYS:
            output.append(line)
            continue
        key, raw, newline = match.groups()
        if key in seen:
            fail(f"duplicate {key} entries; refusing to change the file")
        seen.add(key)
        value, rewrite = normalized_value(raw, key)
        changed |= rewrite
        output.append(f"{key}={value}{newline or ''}")

    if not changed:
        return False

    content = "".join(output).encode("utf-8")
    fd, temporary = tempfile.mkstemp(prefix=f".{path.name}.lumora-", dir=path.parent)
    try:
        if hasattr(os, "fchmod"):
            os.fchmod(fd, stat.S_IMODE(info.st_mode))
        else:
            os.chmod(temporary, stat.S_IMODE(info.st_mode))
        if hasattr(os, "fchown"):
            os.fchown(fd, info.st_uid, info.st_gid)
        with os.fdopen(fd, "wb", closefd=True) as stream:
            stream.write(content)
            stream.flush()
            os.fsync(stream.fileno())
        os.replace(temporary, path)
    except Exception:
        try:
            os.close(fd)
        except OSError:
            pass
        try:
            os.unlink(temporary)
        except OSError:
            pass
        raise
    return True


def main() -> int:
    if len(sys.argv) != 2:
        print("usage: quote-compose-secrets.py <environment-file>", file=sys.stderr)
        return 2
    try:
        changed = normalize(Path(sys.argv[1]))
    except SystemExit as error:
        return int(error.code)
    except OSError:
        print("quote-compose-secrets: could not safely update the environment file", file=sys.stderr)
        return 2
    print("Compose password values are safely quoted." if changed else "Compose password values were already quoted.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
