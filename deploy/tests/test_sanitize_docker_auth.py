import base64
import importlib.util
import json
import os
import tempfile
import unittest
from pathlib import Path


SCRIPT = Path(__file__).resolve().parents[1] / "sanitize-docker-auth.py"
SPEC = importlib.util.spec_from_file_location("sanitize_docker_auth", SCRIPT)
SANITIZER = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(SANITIZER)


@unittest.skipUnless(hasattr(os, "O_NOFOLLOW") and hasattr(os, "getuid"), "Linux/POSIX file checks")
class DockerAuthSanitizerTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.root = Path(self.temp.name)
        self.source = self.root / "runner-config.json"
        self.destination = self.root / "root-config.json"

    def tearDown(self):
        self.temp.cleanup()

    def write_source(self, config):
        self.source.write_text(json.dumps(config), encoding="utf-8")
        self.source.chmod(0o600)

    def sanitize(self):
        SANITIZER.sanitize(str(self.source), str(self.destination), os.getuid())

    def test_copies_only_valid_ghcr_auth(self):
        encoded = base64.b64encode(b"kitneybean:read-token").decode("ascii")
        self.write_source({"auths": {"ghcr.io": {"auth": encoded}}})

        self.sanitize()

        self.assertEqual({"auths": {"ghcr.io": {"auth": encoded}}}, json.loads(self.destination.read_text()))
        self.assertEqual(0o600, self.destination.stat().st_mode & 0o777)

    def test_rejects_credential_helpers_and_other_docker_settings(self):
        self.write_source({"auths": {"ghcr.io": {"auth": "dTpw"}}, "credsStore": "evil"})

        with self.assertRaisesRegex(ValueError, "only the auths"):
            self.sanitize()

        self.assertFalse(self.destination.exists())

    def test_rejects_other_registry(self):
        self.write_source({"auths": {"ghcr.io": {"auth": "dTpw"}, "docker.io": {"auth": "dTpw"}}})

        with self.assertRaisesRegex(ValueError, "only ghcr.io"):
            self.sanitize()

    def test_rejects_duplicate_json_keys(self):
        self.source.write_text('{"auths":{"ghcr.io":{"auth":"dTpw"}},"auths":{}}', encoding="utf-8")
        self.source.chmod(0o600)

        with self.assertRaisesRegex(ValueError, "duplicate JSON key"):
            self.sanitize()

    def test_rejects_invalid_base64(self):
        self.write_source({"auths": {"ghcr.io": {"auth": "%%%"}}})

        with self.assertRaisesRegex(ValueError, "not valid base64"):
            self.sanitize()

    def test_rejects_source_symlink(self):
        target = self.root / "real.json"
        target.write_text('{"auths":{"ghcr.io":{"auth":"dTpw"}}}', encoding="utf-8")
        target.chmod(0o600)
        self.source.symlink_to(target)

        with self.assertRaises(OSError):
            self.sanitize()


if __name__ == "__main__":
    unittest.main()
