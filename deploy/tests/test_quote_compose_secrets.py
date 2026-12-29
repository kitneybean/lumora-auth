import json
import os
import shutil
import stat
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path


SCRIPT = Path(__file__).resolve().parents[1] / "quote-compose-secrets.py"


class QuoteComposeSecretsTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.root = Path(self.temp.name)
        self.env = self.root / ".env"

    def tearDown(self):
        self.temp.cleanup()

    def write_env(self, content):
        self.env.write_text(content, encoding="utf-8")
        self.env.chmod(0o600)

    def normalize(self):
        return subprocess.run(
            [sys.executable, str(SCRIPT), str(self.env)],
            capture_output=True,
            text=True,
            check=False,
        )

    def test_password_values_are_quoted_without_printing_them(self):
        secrets = {
            "POSTGRES_PASSWORD": "first$UnexpandedPart",
            "STAGING_POSTGRES_PASSWORD": "slash\\and'quote$AnotherPart",
            "LUMORA_ADMIN_PASSWORD": "admin$NeverExpanded",
        }
        self.write_env("# retained comment\nLUMORA_DOMAIN=auth.example.test\n" + "".join(
            f"{key}={value}\n" for key, value in secrets.items()
        ))

        result = self.normalize()

        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertNotIn("UnexpandedPart", result.stdout + result.stderr)
        self.assertNotIn("AnotherPart", result.stdout + result.stderr)
        if os.name != "nt":
            self.assertEqual(stat.S_IMODE(self.env.stat().st_mode), 0o600)
        written = self.env.read_text(encoding="utf-8")
        self.assertIn("# retained comment\nLUMORA_DOMAIN=auth.example.test\n", written)
        self.assertIn("POSTGRES_PASSWORD='first$UnexpandedPart'\n", written)
        self.assertIn(
            "STAGING_POSTGRES_PASSWORD='" + secrets["STAGING_POSTGRES_PASSWORD"].replace("'", "\\'") + "'\n",
            written,
        )

    def test_single_quoted_values_are_idempotent(self):
        self.write_env("POSTGRES_PASSWORD='already$literal'\n")
        original = self.env.read_bytes()

        first = self.normalize()
        second = self.normalize()

        self.assertEqual(first.returncode, 0, first.stderr)
        self.assertEqual(second.returncode, 0, second.stderr)
        self.assertEqual(self.env.read_bytes(), original)
        self.assertNotIn("already$literal", first.stdout + first.stderr)

    def test_duplicate_and_ambiguous_values_fail_closed(self):
        self.write_env("POSTGRES_PASSWORD=one\nPOSTGRES_PASSWORD=two\n")
        duplicate = self.normalize()
        self.assertNotEqual(duplicate.returncode, 0)
        self.assertEqual(self.env.read_text(encoding="utf-8"), "POSTGRES_PASSWORD=one\nPOSTGRES_PASSWORD=two\n")

        self.write_env('POSTGRES_PASSWORD="ambiguous$value"\n')
        quoted = self.normalize()
        self.assertNotEqual(quoted.returncode, 0)
        self.assertNotIn("ambiguous$value", quoted.stdout + quoted.stderr)

    @unittest.skipUnless(shutil.which("docker"), "Docker Compose is unavailable")
    def test_docker_compose_receives_exact_literal_password_without_warning(self):
        secret = "literal$Name\\and'quote"
        self.write_env(f"POSTGRES_PASSWORD={secret}\n")
        result = self.normalize()
        self.assertEqual(result.returncode, 0, result.stderr)

        compose_file = self.root / "compose.yml"
        compose_file.write_text(
            "services:\n  app:\n    image: alpine:3.20\n    environment:\n"
            "      PASSWORD: ${POSTGRES_PASSWORD}\n"
            '    command: ["/bin/sh", "-c", "printf %s \\\"$$PASSWORD\\\""]\n',
            encoding="utf-8",
        )
        config = subprocess.run(
            ["docker", "compose", "--env-file", str(self.env), "-f", str(compose_file), "config", "--format", "json"],
            capture_output=True,
            text=True,
            check=False,
        )

        self.assertEqual(config.returncode, 0, config.stderr)
        self.assertNotIn("variable", config.stderr.lower())
        parsed = json.loads(config.stdout)
        self.assertEqual(parsed["services"]["app"]["environment"]["PASSWORD"], secret.replace("$", "$$"))

        if subprocess.run(["docker", "info"], capture_output=True, check=False).returncode != 0:
            self.skipTest("Docker daemon is unavailable")
        run = subprocess.run(
            ["docker", "compose", "--env-file", str(self.env), "-f", str(compose_file), "run", "--rm", "app"],
            capture_output=True,
            text=True,
            check=False,
        )
        self.assertEqual(run.returncode, 0, run.stderr)
        self.assertEqual(run.stdout, secret)


if __name__ == "__main__":
    unittest.main()
