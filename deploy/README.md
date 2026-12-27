# Deploying Lumora Auth candidates

This workflow builds immutable container candidates and can deploy them to the isolated staging slot. Production promotion is a separate manual action. Publishing a GitHub Release can start the image build, but never deploys the panel by itself.

## Host prerequisites

Prepare a Linux host with Docker Engine and the Compose plugin. Do not put the runner account in the `docker` group: it grants root-equivalent host access. The workflow uses a root-owned helper through one narrow sudo rule; the helper accepts only an allowlisted target, immutable image digest, operation ID, paths, and runner-owned temporary Docker login config. Never run untrusted pull-request jobs on this runner.

1. Review and run `sudo bash deploy/install-deploy-helper.sh` from this repository on the host. It verifies all four existing production/staging volumes before creating the locked `lumora-deploy` account, installing root-owned deploy scripts under `/opt/lumora-auth/deploy`, and permitting that account to invoke only `/usr/local/sbin/lumora-deploy`. Re-run it as root only after reviewing deployment-script changes.
2. Request a short-lived repository registration token and pipe it to `sudo bash deploy/install-runner.sh` on the host. The script verifies the official runner archive SHA-256, configures a repository-scoped service under `/home/lumora-deploy/actions-runner`, and adds the `lumora-deploy` label. Keep it out of the Docker group. The helper runs Docker operations as root after validating fixed paths and arguments.
3. Set environment variables separately: `staging` uses `LUMORA_DEPLOY_ROOT=/home/lumora-webops/lumora-staging`; `production` uses `LUMORA_DEPLOY_ROOT=/opt/lumora-auth`; both use `LUMORA_DEPLOY_STATE_DIR=/var/lib/lumora-deploy`. The root helper validates these values against its allowlist.
4. The repository environments must restrict deployments to `main`; `production` must require a reviewer. These settings are already configured: `kitneybean` is the production reviewer. Keep backups on a separate disk or off-host as well.
5. Make the GHCR image package visible to the repository's `GITHUB_TOKEN` with read access. Configure the panel's GitHub token only for the fixed repository/workflow and minimum required Actions permissions.

The production Compose project is pinned to `lumora-auth`, matching the existing host and its `lumora-auth_db-data` and `lumora-auth_lumora-data` volumes. Keep this project name when updating the live Compose file; changing it creates fresh, empty volumes that make existing servers and files appear missing. Production deployment, backup, and restore use `-p lumora-auth`; staging uses `-p lumora-staging-local` to preserve its separate existing staging database and `/data` volumes. Never run `docker compose down -v` against either environment.

## Candidate and staging flow

1. Build a candidate by manually running **Build Lumora Auth candidate image** with a full commit SHA reachable from `main`, or by publishing a GitHub Release whose tag points to a commit on `main`. Both paths run `dotnet test`, publish an image addressed by digest, and write its immutable reference to the job summary. The release path only builds and publishes the image; it does not deploy it.
2. In **Admin → Deployments**, select that `ghcr.io/kitneybean/lumora-auth@sha256:…` digest and deploy to `staging`. The runner uses a separate PostgreSQL database and `/data` volume, binds staging to `127.0.0.1:8081`, and records the digest only after `/healthz` is healthy.
3. Validate the candidate from the host with `curl -fsS http://127.0.0.1:8081/healthz`, then exercise login, launcher metadata, file download/range requests, and an isolated test server. Do not put real player data in staging.

### Local isolated staging with Docker

For local UI, MCP, and upload checks, build the current working tree and use the staging profile with a separate Compose project:

```bash
cp deploy/.env.example deploy/.env.staging.local
# Set unique POSTGRES_PASSWORD and STAGING_POSTGRES_PASSWORD values,
# STAGING_ADMIN_EMAIL, STAGING_ADMIN_PASSWORD, and LUMORA_STAGING_IMAGE=lumora-auth:staging-local.
docker build -t lumora-auth:staging-local -f src/Lumora.Auth.Web/Dockerfile .
docker compose -p lumora-staging-local --env-file deploy/.env.staging.local -f deploy/docker-compose.yml --profile staging up -d db-staging web-staging
curl -fsS http://127.0.0.1:8081/healthz
```

The staging profile binds only to loopback and uses named volumes prefixed with `lumora-staging-local`. Stop it with the same Compose arguments and `down`; omit `-v` to preserve its database and files. Never use production credentials or data in this profile.

## Production promotion and rollback rehearsal

Promotion accepts only the exact digest recorded as healthy in staging. The host takes PostgreSQL and `/data` backups before replacing the web image, then checks `/healthz`; failure restores the previous image. On a non-production clone, deliberately promote an image that fails health-check and verify the previous image returns healthy and both backups remain usable. Record the run URL, digest, backup paths, and observed rollback result.

Do not use the production environment until a staging rehearsal succeeds. A GitHub environment approval is still required for every production run; no release or deployment is published automatically by this repository guide.
