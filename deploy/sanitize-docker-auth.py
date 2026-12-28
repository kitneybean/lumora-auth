#!/usr/bin/python3
"""Copy only a validated GHCR auth value into a root-owned Docker config."""

import base64
import binascii
import json
import os
import stat
import sys


def _unique_object(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError("duplicate JSON key")
        result[key] = value
    return result


def sanitize(source, destination, runner_uid):
    flags = os.O_RDONLY | os.O_CLOEXEC | os.O_NOFOLLOW
    fd = os.open(source, flags)
    with os.fdopen(fd, "rb") as stream:
        metadata = os.fstat(stream.fileno())
        if not stat.S_ISREG(metadata.st_mode) or metadata.st_uid != runner_uid:
            raise ValueError("Docker auth must be a regular file owned by lumora-deploy")
        if stat.S_IMODE(metadata.st_mode) != 0o600 or metadata.st_size > 65536:
            raise ValueError("Docker auth file has unsafe permissions or size")
        raw = stream.read(65537)
        if len(raw) > 65536:
            raise ValueError("Docker auth file is too large")

    try:
        config = json.loads(raw.decode("utf-8"), object_pairs_hook=_unique_object)
    except (UnicodeDecodeError, json.JSONDecodeError, ValueError) as error:
        raise ValueError(f"Docker auth JSON is invalid: {error}") from error

    if not isinstance(config, dict) or set(config) != {"auths"}:
        raise ValueError("Docker auth config may contain only the auths object")
    auths = config["auths"]
    if not isinstance(auths, dict) or set(auths) != {"ghcr.io"}:
        raise ValueError("Docker auth config must contain only ghcr.io")
    registry_auth = auths["ghcr.io"]
    if not isinstance(registry_auth, dict) or set(registry_auth) != {"auth"}:
        raise ValueError("GHCR config must contain only the auth field")
    encoded_auth = registry_auth["auth"]
    if not isinstance(encoded_auth, str) or not encoded_auth or len(encoded_auth) > 8192:
        raise ValueError("GHCR auth value is invalid")
    try:
        decoded_auth = base64.b64decode(encoded_auth, validate=True)
    except (ValueError, binascii.Error) as error:
        raise ValueError("GHCR auth value is not valid base64") from error
    username, separator, token = decoded_auth.partition(b":")
    if not separator or not username or not token or any(
        byte < 0x20 or byte == 0x7F for byte in decoded_auth
    ):
        raise ValueError("GHCR auth value must contain a non-empty username and token")

    output_flags = os.O_WRONLY | os.O_CREAT | os.O_EXCL | os.O_CLOEXEC | os.O_NOFOLLOW
    output_fd = os.open(destination, output_flags, 0o600)
    with os.fdopen(output_fd, "w", encoding="utf-8") as output:
        json.dump({"auths": {"ghcr.io": {"auth": encoded_auth}}}, output, separators=(",", ":"))
        output.write("\n")


def main():
    if len(sys.argv) != 3:
        raise SystemExit("usage: sanitize-docker-auth.py SOURCE DESTINATION")
    try:
        import pwd

        runner_uid = pwd.getpwnam("lumora-deploy").pw_uid
        sanitize(sys.argv[1], sys.argv[2], runner_uid)
    except (OSError, ValueError) as error:
        raise SystemExit(str(error)) from error


if __name__ == "__main__":
    main()
