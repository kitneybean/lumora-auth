from pathlib import Path
import unittest


DEPLOY = Path(__file__).resolve().parents[1]


class DeploymentPolicyTests(unittest.TestCase):
    def test_root_helper_requires_the_root_installed_staging_compose_file(self):
        helper = (DEPLOY / "lumora-deploy-helper").read_text(encoding="utf-8")
        installer = (DEPLOY / "install-deploy-helper.sh").read_text(encoding="utf-8")
        staging = (DEPLOY / "staging.sh").read_text(encoding="utf-8")

        self.assertIn('"$SCRIPT_DIR/docker-compose.staging.yml"', helper)
        self.assertIn('DEPLOY_SCRIPT="$SCRIPT_DIR/staging.sh"', helper)
        self.assertIn('LUMORA_DEPLOY_LOCK_HELD=1', helper)
        self.assertIn('install -o root -g root -m 644 "$SOURCE_DIR/docker-compose.staging.yml"', installer)
        self.assertIn('COMPOSE_FILE="$SCRIPT_ROOT/docker-compose.staging.yml"', staging)
        self.assertIn('flock -n 9', staging)
        self.assertIn('-f "$COMPOSE_FILE"', staging)
        self.assertNotIn('cd "$ROOT"', staging)
        self.assertNotIn('docker compose -p "$COMPOSE_PROJECT"', staging)
        self.assertIn('previous-image-restored', staging)
        self.assertIn('previous-image-rollback-failed', staging)
        self.assertIn('log_event previous-image-restored "$PREVIOUS_IMAGE"', staging)
        self.assertIn('"$SCRIPT_ROOT/quote-compose-secrets.py" "$STAGING_ENV_FILE"', staging)

    def test_production_and_backup_use_root_installed_compose(self):
        helper = (DEPLOY / "lumora-deploy-helper").read_text(encoding="utf-8")
        installer = (DEPLOY / "install-deploy-helper.sh").read_text(encoding="utf-8")
        promote = (DEPLOY / "promote.sh").read_text(encoding="utf-8")
        backup = (DEPLOY / "backup.sh").read_text(encoding="utf-8")
        restore = (DEPLOY / "restore.sh").read_text(encoding="utf-8")

        self.assertIn('SCRIPT_DIR="/usr/local/lib/lumora-deploy"', helper)
        self.assertIn('DEPLOY_SCRIPT="$SCRIPT_DIR/promote.sh"', helper)
        self.assertIn('"$SCRIPT_DIR/docker-compose.yml"', helper)
        self.assertIn('install -o root -g root -m 644 "$SOURCE_DIR/docker-compose.yml"', installer)
        self.assertIn('install -o root -g root -m 644 "$SOURCE_DIR/Caddyfile"', installer)
        self.assertIn('"$SCRIPT_DIR/quote-compose-secrets.py"', helper)
        self.assertIn('install -o root -g root -m 755 "$SOURCE_DIR/quote-compose-secrets.py"', installer)
        for script in (promote, backup, restore):
            self.assertIn('"$SCRIPT_ROOT/quote-compose-secrets.py" "$ENV_FILE"', script)
        self.assertIn('"$SCRIPT_DIR/restore.sh"', helper)
        self.assertIn('"$SCRIPT_DIR/validate-backup-tar.py"', helper)
        self.assertIn('install -o root -g root -m 755 "$SOURCE_DIR/restore.sh"', installer)
        self.assertIn('install -o root -g root -m 644 "$SOURCE_DIR/validate-backup-tar.py"', installer)
        self.assertIn('COMPOSE_FILE="$SCRIPT_ROOT/docker-compose.yml"', promote)
        self.assertIn('COMPOSE_FILE="$SCRIPT_ROOT/docker-compose.yml"', backup)
        self.assertIn('COMPOSE_FILE="$SCRIPT_ROOT/docker-compose.yml"', restore)
        self.assertIn('flock -n 9', backup)
        self.assertIn('flock -n 9', restore)
        self.assertIn('--project-directory "$SCRIPT_ROOT"', promote)
        self.assertIn('--project-directory "$SCRIPT_ROOT"', backup)
        self.assertIn('--project-directory "$SCRIPT_ROOT"', restore)
        self.assertIn('"$BACKUP_ROOT/"*', restore)
        self.assertIn('lumora-data-$DB_STAMP.tar.gz', restore)
        self.assertLess(restore.index('python3 "$VALIDATOR" "$DATA_TAR"'), restore.index('compose stop web'))
        self.assertNotIn('docker compose -p "$COMPOSE_PROJECT"', promote)
        self.assertNotIn('docker compose -p "$COMPOSE_PROJECT"', backup)
        self.assertIn('stat -c %s "$APPROVAL_HASH_FILE")" == 65', helper)
        self.assertIn('EXPECTED_APPROVAL_HASH" =~ ^[0-9a-f]{64}$', helper)
        self.assertIn('Backup timestamp collision; refusing to overwrite', backup)
        self.assertIn('PAIR_COMMITTED=0', backup)
        self.assertIn('rm -f -- "$DB_FINAL" "$DATA_FINAL"', backup)
        self.assertIn('PAIR_COMMITTED=1', backup)
        self.assertIn('tar czf - -C /data . > "$DATA_TMP"', backup)
        self.assertNotIn('"$(realpath "$TARGET")":/backup', backup)
        self.assertIn("tar -tzf - > /dev/null", restore)
        self.assertIn("tar xzf - -C /data", restore)
        self.assertNotIn('"$BACKUP_ROOT:/backup:ro"', restore)

    def test_staging_compose_uses_fixed_isolated_resources_and_loopback(self):
        compose = (DEPLOY / "docker-compose.staging.yml").read_text(encoding="utf-8")

        self.assertIn("name: lumora-staging-local", compose)
        self.assertIn('name: lumora-staging-local_staging-db-data', compose)
        self.assertIn('name: lumora-staging-local_lumora-staging-data', compose)
        self.assertIn('"127.0.0.1:8081:8080"', compose)
        self.assertIn('${LUMORA_STAGING_IMAGE:?set LUMORA_STAGING_IMAGE', compose)
        self.assertIn('${STAGING_POSTGRES_PASSWORD:?set STAGING_POSTGRES_PASSWORD', compose)
        self.assertNotIn("privileged: true", compose)
        self.assertNotIn("/var/run/docker.sock", compose)
        self.assertNotIn("/:/", compose)

    def test_existing_data_volumes_are_reowned_before_web_and_restore(self):
        production = (DEPLOY / "docker-compose.yml").read_text(encoding="utf-8")
        staging = (DEPLOY / "docker-compose.staging.yml").read_text(encoding="utf-8")
        backup = (DEPLOY / "backup.sh").read_text(encoding="utf-8")
        restore = (DEPLOY / "restore.sh").read_text(encoding="utf-8")

        for compose in (production, staging):
            self.assertIn("condition: service_completed_successfully", compose)
            self.assertIn('user: "0:0"', compose)
            self.assertIn('command: ["chown -R \\"$$APP_UID\\" /data"]', compose)
            self.assertIn("network_mode: none", compose)
            self.assertIn("read_only: true", compose)
            self.assertIn("cap_drop:\n      - ALL", compose)
            self.assertIn("- CHOWN", compose)
            self.assertIn("- DAC_OVERRIDE", compose)

        self.assertIn('--user 0:0 --entrypoint "" web', backup)
        self.assertIn('--user 0:0 --entrypoint /bin/sh web', restore)
        self.assertIn('chown -R "$APP_UID" /data', restore)


if __name__ == "__main__":
    unittest.main()
