#!/usr/bin/env python3
"""Fail-closed validation for a Lumora /data backup before restore."""

from __future__ import annotations

import sys
import tarfile
from pathlib import PurePosixPath

MAX_ENTRIES = 100_000
MAX_EXPANDED_BYTES = 20 * 1024 * 1024 * 1024


def validate(path: str) -> None:
    seen: dict[str, bool] = {}
    expanded = 0
    count = 0
    with tarfile.open(path, mode="r:gz") as archive:
        for member in archive:
            count += 1
            if count > MAX_ENTRIES:
                raise ValueError("archive contains too many entries")
            name = member.name
            if not name or "\\" in name or "\x00" in name:
                raise ValueError("archive contains an invalid path")
            # Tar writers may encode the root as '.' or './'; descendants may
            # retain the './' prefix. Accept only the directory root itself.
            if name in (".", "./"):
                if not member.isdir() or "." in seen:
                    raise ValueError("archive contains an invalid root entry")
                seen["."] = True
                continue
            relative_name = name[2:] if name.startswith("./") else name
            if not relative_name:
                if not member.isdir() or "." in seen:
                    raise ValueError("archive contains an invalid root entry")
                seen["."] = True
                continue
            candidate = PurePosixPath(relative_name)
            raw_parts = relative_name.rstrip("/").split("/")
            if candidate.is_absolute() or any(part in ("", ".", "..") for part in raw_parts):
                raise ValueError("archive contains an unsafe path")
            normalized = candidate.as_posix().rstrip("/")
            if not normalized or normalized in seen:
                raise ValueError("archive contains an empty or duplicate path")
            if not (member.isfile() or member.isdir()):
                raise ValueError("archive contains a link or special file")
            parts = normalized.split("/")
            for end in range(1, len(parts)):
                parent = "/".join(parts[:end])
                if parent in seen and not seen[parent]:
                    raise ValueError("archive uses a regular file as a parent directory")
            if member.isfile() and any(existing.startswith(normalized + "/") for existing in seen):
                raise ValueError("archive places a regular file above another path")
            seen[normalized] = member.isdir()
            if member.size < 0:
                raise ValueError("archive contains an invalid file size")
            expanded += member.size
            if expanded > MAX_EXPANDED_BYTES:
                raise ValueError("archive expands beyond the configured limit")


if __name__ == "__main__":
    if len(sys.argv) != 2:
        raise SystemExit("usage: validate-backup-tar.py ARCHIVE")
    try:
        validate(sys.argv[1])
    except (OSError, tarfile.TarError, ValueError) as error:
        print(f"Backup archive rejected: {error}", file=sys.stderr)
        raise SystemExit(1) from error
