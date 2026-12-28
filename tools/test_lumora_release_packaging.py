"""Local fixture regression tests: no real repository mutations, builds, network, or tags published."""
import hashlib
import json
import os
from pathlib import Path
import shutil
import struct
import subprocess
import sys
import tempfile
import unittest

WORKSPACE = Path(__file__).resolve().parents[2]


def git(root, *args):
    return subprocess.check_output(["git", "-C", str(root), *args], encoding="utf-8",
                                   stderr=subprocess.DEVNULL).strip()


def init(root):
    root.mkdir()
    git(root, "-c", "init.templateDir=", "init", "-q")
    git(root, "config", "user.name", "Lumora fixture")
    git(root, "config", "user.email", "fixture@example.invalid")
    git(root, "config", "commit.gpgsign", "false")
    git(root, "config", "tag.gpgsign", "false")
    git(root, "config", "core.hooksPath", str(root / ".git" / "disabled-hooks"))


def commit(root):
    git(root, "add", ".")
    git(root, "commit", "-qm", "Synthetic fixture")
    return git(root, "rev-parse", "HEAD")


def write_sums(root, names):
    lines = [f"{hashlib.sha256((root / name).read_bytes()).hexdigest()}  {name}\n" for name in sorted(names)]
    (root / "checksums.txt").write_text("".join(lines), encoding="ascii")


class ReleaseFixtures(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory(prefix="lumora-release-fixture-")
        self.addCleanup(self.tmp.cleanup)
        self.root = Path(self.tmp.name)
        self.auth = self.root / "lumora-auth"
        init(self.auth)
        for n in ("Lumora.Shared", "Lumora.Contracts"):
            p = self.auth / "src" / n
            p.mkdir(parents=True)
            (p / f"{n}.csproj").write_text("<Project/>", encoding="ascii")
        self.auth_repo = "fixture-org/lumora-auth"
        git(self.auth, "remote", "add", "origin", f"https://github.com/{self.auth_repo}")
        self.pin = {"schema_version": 1, "version": "1.2.3", "auth_repository": self.auth_repo,
                    "auth_revision": commit(self.auth),
                    "dotnet_sdk": subprocess.check_output(["dotnet", "--version"], encoding="utf-8").strip()}
        self.tag = "v1.2.3"

    def source(self, repo, override=None):
        self.name = repo
        self.src = self.root / repo
        init(self.src)
        target = self.src / "build"
        target.mkdir()
        real = WORKSPACE / repo / "build"
        helpers = ("release_pin.py", "release_artifacts.py",
                   "finalize_launcher_release.py" if repo == "lumora-launcher" else "verify_agent_release.py")
        for name in helpers:
            shutil.copyfile(real / name, target / name)
        (target / "release-lock.json").write_text(json.dumps(self.pin if override is None else override), encoding="ascii")
        revision = commit(self.src)
        self.env = {**os.environ, "GITHUB_REF_TYPE": "tag", "GITHUB_REF_NAME": self.tag,
                    "GITHUB_REPOSITORY": f"fixture-org/{repo}", "GITHUB_SHA": revision,
                    "GITHUB_OUTPUT": str(self.root / "outputs.txt")}
        self.own = {"schema_version": 1, "tag": self.tag, "source_revision": revision,
                    "source_repository": self.env["GITHUB_REPOSITORY"],
                    **{key: self.pin[key] for key in self.pin if key != "schema_version"}}

    def run_cmd(self, file, *args, okay=True, message=None):
        p = subprocess.run([sys.executable, "-B", str(self.src / "build" / file), *map(str, args)],
                           cwd=self.root, env=self.env, text=True, encoding="utf-8", capture_output=True)
        self.assertEqual(p.returncode == 0, okay, p.stdout + p.stderr)
        if message:
            self.assertIn(message, p.stderr)
        return p

    def read(self, *args, **kwargs):
        return self.run_cmd("release_pin.py", "read", "--source", self.src, *args, **kwargs)

    def verify(self, **kwargs):
        return self.run_cmd("release_pin.py", "verify", "--source", self.src, "--auth", self.auth,
                            "--kind", "gameserver-agent", "--receipt", self.root / "pin-receipt.json", **kwargs)

    def assets(self):
        area = self.root / "assets"
        area.mkdir()
        if self.name == "lumora-launcher":
            names = {f"Lumora-1.2.3-{rid}.zip" for rid in ("win-x64", "linux-x64", "osx-x64", "osx-arm64")}
            kind = "launcher-archives"
            self.installer = area / "Lumora-Setup-1.2.3-win-x64.exe"
            # DOS stub + 32-bit Inno-style PE signatures; not executed.
            pe = bytearray(640)
            pe[:2] = b"MZ"
            struct.pack_into("<I", pe, 60, 128)
            pe[128:132] = b"PE\0\0"
            struct.pack_into("<HH", pe, 132, 0x14c, 1)
            struct.pack_into("<H", pe, 148, 224)
            struct.pack_into("<H", pe, 152, 0x10b)
            self.installer.write_bytes(pe)
            (area / "release-revisions-windows-installer.json").write_text(
                json.dumps({**self.own, "kind": "launcher-windows-installer"}), encoding="ascii")
        else:
            names = {"lumora-agent-linux-x64.tar.gz", "lumora-agent-linux-arm64.tar.gz", "lumora-agent-win-x64.zip"}
            kind = "gameserver-agent"
            for name in names:
                (area / (name + ".attestation.jsonl")).write_text('{"bundle": {"fixture": true}}\n', encoding="ascii")
        for name in names:
            (area / name).write_bytes(f"synthetic package {name}".encode())
        write_sums(area, names)
        self.receipt = area / "release-revisions.json"
        self.receipt.write_text(json.dumps({**self.own, "kind": kind}), encoding="ascii")
        return area, names

    def finalize(self, area, **kwargs):
        f = "finalize_launcher_release.py" if self.name == "lumora-launcher" else "verify_agent_release.py"
        return self.run_cmd(f, area, self.src, **kwargs)

    def test_exact_pin_annotated_tag_sdk_and_receipt(self):
        self.source("lumora-gameserver")
        git(self.src, "tag", "-a", self.tag, "-m", "fixture tag")
        self.env["GITHUB_SHA"] = git(self.src, "rev-parse", self.tag)
        self.read("--select-sdk")
        selected = json.loads((self.root / "global.json").read_text(encoding="utf-8"))
        self.assertEqual(selected["sdk"], {"version": self.pin["dotnet_sdk"], "rollForward": "disable"})
        self.assertIn("auth_revision=" + self.pin["auth_revision"], Path(self.env["GITHUB_OUTPUT"]).read_text())
        self.verify()
        record = json.loads((self.root / "pin-receipt.json").read_text(encoding="utf-8"))
        self.assertEqual(record, {**self.own, "kind": "gameserver-agent"})

    def test_unconfigured_lock_rejected_without_outputs(self):
        self.source("lumora-launcher", {"schema_version": 1, "version": None, "auth_repository": None,
                                       "auth_revision": None, "dotnet_sdk": None})
        self.read(okay=False, message="version is unset")
        self.assertFalse(Path(self.env["GITHUB_OUTPUT"]).exists())

    def test_non_stable_tag_rejected(self):
        self.source("lumora-launcher")
        self.env["GITHUB_REF_NAME"] = "v1.2.3-preview"
        self.read(okay=False, message="Expected a stable")

    def test_dirty_checkout_rejected(self):
        self.source("lumora-launcher")
        (self.src / "uncommitted.txt").touch()
        self.read(okay=False, message="Checkout is not clean")

    def test_wrong_auth_sha_rejected(self):
        self.source("lumora-gameserver", {**self.pin, "auth_revision": "1" * 40})
        self.verify(okay=False, message="does not match the lock")

    def test_wrong_auth_origin_rejected(self):
        self.source("lumora-gameserver")
        git(self.auth, "remote", "set-url", "origin", "https://github.com/fixture-org/other")
        self.verify(okay=False, message="repository does not match the lock")

    def test_launcher_complete_assets_and_checksum_manifest(self):
        self.source("lumora-launcher")
        area, _ = self.assets()
        self.finalize(area)
        after = (area / "checksums.txt").read_text()
        self.assertIn(self.installer.name, after)
        self.assertIn("release-revisions-windows-installer.json", after)

    def test_launcher_two_matching_fabricated_receipts_fail_against_lock(self):
        self.source("lumora-launcher")
        area, _ = self.assets()
        for f in area.glob("release-revisions*.json"):
            stale = json.loads(f.read_text())
            stale["auth_revision"] = "f" * 40
            stale["dotnet_sdk"] = "10.0.999"
            f.write_text(json.dumps(stale))
        self.finalize(area, okay=False, message="disagrees with")

    def test_launcher_missing_or_empty_or_invalid_exe_rejected(self):
        self.source("lumora-launcher")
        area, _ = self.assets()
        self.installer.unlink()
        self.finalize(area, okay=False, message="Missing or unexpected")
        self.installer.touch()
        self.finalize(area, okay=False, message="nonempty regular")
        self.installer.write_bytes(b"not an installer")
        self.finalize(area, okay=False, message="Invalid Windows installer")

    def test_agent_complete_then_tampered_package_rejected(self):
        self.source("lumora-gameserver")
        area, names = self.assets()
        self.finalize(area)
        (area / min(names)).write_bytes(b"changed package")
        self.finalize(area, okay=False, message="does not match its build checksum")

    def test_agent_extra_then_missing_asset_rejected(self):
        self.source("lumora-gameserver")
        area, names = self.assets()
        extra = area / "not-a-release-input"
        extra.touch()
        self.finalize(area, okay=False, message="Missing or unexpected")
        extra.unlink()
        (area / (min(names) + ".attestation.jsonl")).unlink()
        self.finalize(area, okay=False, message="Missing or unexpected")

    def test_agent_receipt_and_empty_attestation_rejected(self):
        self.source("lumora-gameserver")
        area, names = self.assets()
        record = json.loads(self.receipt.read_text())
        self.receipt.write_text(json.dumps({**record, "auth_revision": "a" * 40}))
        self.finalize(area, okay=False, message="disagrees with")
        self.receipt.write_text(json.dumps(record))
        (area / (min(names) + ".attestation.jsonl")).write_text("  ")
        self.finalize(area, okay=False, message="Invalid exported attestation")


if __name__ == "__main__":
    unittest.main()
