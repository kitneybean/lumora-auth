# Deploying Lumora Auth candidates

For the operator's Russian upgrade instructions, see [UPGRADE-RU.md](UPGRADE-RU.md).

This workflow builds immutable container candidates and can deploy them to the isolated staging slot. Production promotion is a separate manual action. Publishing a GitHub Release can start the image build, but never deploys the panel by itself.

## Host prerequisites

Prepare a Linux host with Docker Engine, the Compose plugin, `flock`, and `/usr/bin/python3`. Do not put the runner account in the `docker` group: it grants root-equivalent host access. The workflow uses a root-owned helper through one narrow sudo rule; the helper accepts only an allowlisted target, immutable image digest, operation ID and paths, and serializes deployment calls with a host lock. It copies only the GHCR `auths.ghcr.io.auth` value into a root-owned ephemeral Docker config and runs the deployment script with a fixed, cleared environment. Credential helpers, `DOCKER_HOST`, Compose overrides and other runner-supplied Docker settings are excluded before Docker runs as root. Never run untrusted pull-request jobs on this runner.

The auth filtering lives in `sanitize-docker-auth.py` and is installed as a root-owned deploy script. Its standard-library tests in `deploy/tests/` cover accepted GHCR auth, reject credential helpers/extra registries/duplicate JSON keys/invalid base64/symlink input, verify literal password handling, and pin the staging deployment to a root-installed Compose file with fixed volumes and a loopback-only port. The helper also rejects a symlinked deployment state directory and enforces root ownership with mode `0700`. These checks must pass before installing a changed helper.

1. Review and run `sudo bash deploy/install-deploy-helper.sh` from this repository on the host. It verifies all four existing production/staging volumes before creating the locked `lumora-deploy` account, installing root-owned deployment/backup/restore scripts, the restore archive validator, both Compose files, and the Caddyfile under `/usr/local/lib/lumora-deploy`, and permitting that account to invoke only `/usr/local/sbin/lumora-deploy`. Re-run it as root only after reviewing deployment-script changes.
2. Request a short-lived repository registration token and pipe it to `sudo bash deploy/install-runner.sh` on the host. The script verifies the official runner archive SHA-256, configures a repository-scoped service under `/home/lumora-deploy/actions-runner`, and adds the `lumora-deploy` label. Keep it out of the Docker group. The helper runs Docker operations as root after validating fixed paths and arguments.
3. Set environment variables separately: `staging` uses `LUMORA_DEPLOY_ROOT=/home/lumora-webops/lumora-staging`; `production` uses `LUMORA_DEPLOY_ROOT=/opt/lumora-auth`; both use `LUMORA_DEPLOY_STATE_DIR=/var/lib/lumora-deploy`. The staging directory supplies only its `.env`; Compose structure comes from root-owned files under `/usr/local/lib/lumora-deploy`, with fixed named volumes and loopback-only publishing. The root helper validates these values against its allowlist.
4. The repository environments must restrict deployments to `main`; `production` must require a reviewer. These settings are already configured: `kitneybean` is the production reviewer. Keep backups on a separate disk or off-host as well.
5. Make the GHCR image package visible to the repository's `GITHUB_TOKEN` with read access. Configure the panel's GitHub token only for the fixed repository/workflow and minimum required Actions permissions.

The production Compose project is pinned to `lumora-auth`, matching the existing host and its `lumora-auth_db-data` and `lumora-auth_lumora-data` volumes. Keep this project name when updating the root-installed Compose file; changing it creates fresh, empty volumes that make existing servers and files appear missing. Production promotion and backups use the root-installed Compose file with `/opt/lumora-auth/.env`; staging uses its separate root-installed Compose file, database, and `/data` volumes under `lumora-staging-local`. Quote password values in these Compose environment files with single quotes (for example `POSTGRES_PASSWORD='long-random-value'`). The deploy scripts safely normalize existing unquoted password entries before Compose reads them and preserve the password contents. Do not paste passwords into command arguments or logs. Restore validates the `/data` archive before stopping the web container or changing either store; it rejects links, special entries, unsafe, duplicate, or structurally conflicting paths, more than 100,000 entries, and more than 20 GiB expanded size. Never run `docker compose down -v` against either environment.

Both Compose files run a one-shot `data-permissions` container before the web service. It runs as root with no network, a read-only container filesystem, and only the capabilities needed to change ownership of the mounted `/data` volume to the candidate image's `APP_UID`. Backup and restore use a root process for the data archive; restore reapplies the app UID before starting the web service. This supports existing root-owned volumes when moving to the non-root image without changing file contents or volume names.

## Candidate and staging flow

1. Build a candidate in either of two ways: manually run **Build Lumora Auth candidate image** with a full commit SHA reachable from `main`, or publish a GitHub Release whose tag points to a commit on `main`. Both paths run `dotnet test`, publish an image addressed by digest, and write its immutable reference to the job summary. The release path only builds/publishes the image; it does not deploy it.
2. In **Admin → Deployments**, select that `ghcr.io/kitneybean/lumora-auth@sha256:…` digest and deploy to `staging`. The runner uses a separate PostgreSQL database and `/data` volume, binds staging to `127.0.0.1:8081`, and records the digest only after `/healthz` is healthy. If the candidate fails health-check, it attempts to redeploy the previous recorded healthy digest and logs whether rollback succeeded.
3. Validate the candidate from the host with `curl -fsS http://127.0.0.1:8081/healthz`, then exercise login, launcher metadata, file download/range requests, and an isolated test server. Do not put real player data in staging.

### Local isolated staging with Docker

For local UI, MCP, and upload checks, build the current working tree and use the staging profile with a separate Compose project:

```bash
cp deploy/.env.example deploy/.env.staging.local
# Set unique POSTGRES_PASSWORD and STAGING_POSTGRES_PASSWORD values,
# STAGING_ADMIN_EMAIL, STAGING_ADMIN_PASSWORD, and LUMORA_STAGING_IMAGE=lumora-auth:staging-local.
REVISION="$(git rev-parse HEAD)"
if [[ -n "$(git status --porcelain)" ]]; then REVISION="${REVISION}-dirty"; fi
docker build --build-arg "LUMORA_IMAGE_REVISION=${REVISION}" \
  -t lumora-auth:staging-local -f src/Lumora.Auth.Web/Dockerfile .
docker compose -p lumora-staging-local --env-file deploy/.env.staging.local -f deploy/docker-compose.staging.yml up -d db-staging web-staging
curl -fsS http://127.0.0.1:8081/healthz
```

Set `LUMORA_STAGING_IMAGE=lumora-auth:staging-local` in the local staging env file. The separate staging Compose file binds only to loopback and uses named volumes prefixed with `lumora-staging-local`. Stop it with the same Compose arguments and `down`; omit `-v` to preserve its database and files. Never use production credentials or data in this profile.

For a disposable local backup/restore acceptance, build an Auth image, then run `LUMORA_TEST_IMAGE=lumora-auth:staging-local bash deploy/tests/test_real_backup_restore.sh`. The script creates uniquely named PostgreSQL and `/data` volumes, backs up both, mutates them, restores both, checks application health and restored values, then removes only its own test containers and volumes.

## Production promotion and rollback rehearsal

Promotion accepts only the exact digest recorded as healthy in staging. The host takes PostgreSQL and `/data` backups before replacing the web image, then checks `/healthz`; failure restores the previous image. On a non-production clone, deliberately promote an image that fails health-check and verify the previous image returns healthy and both backups remain usable. Record the run URL, digest, backup paths, and observed rollback result.

Do not use the production environment until a staging rehearsal succeeds. A GitHub environment approval is still required for every production run; no release or deployment is published automatically by this repository guide.
