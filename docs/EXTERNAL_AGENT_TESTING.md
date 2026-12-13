# External Agent Build Testing

## Access

Use the MCP endpoint `https://mc.4ntares.ru/mcp`. An administrator creates a separate key at **Admin → MCP Access** (`/admin/mcp`), names it for the agent, and copies it once into that agent's secret store. Keys expire after 90 days and can be revoked on the same page. Never paste a key into chat, source control, a URL, or logs. SSH access is not needed for build testing.

## Allowed operations

An MCP key exposes only five tools:

- `list_servers`: inspect server names, builds, test flags, connectivity, and runtime state.
- `diagnose_server`: inspect one server's safe status and revision details.
- `get_diagnostics`: read the sanitized app, database, agent, and test-run snapshot.
- `run_test_server_startup`: queue installation of the assigned build's current **draft** revision on an isolated test instance, then start it, wait for readiness, stop it, and save the result. It returns an operation ID immediately and never publishes a revision. The background check can take up to 32 minutes.
- `get_test_server_startup_status`: poll the operation ID for its current stage or final result; only safe categories are returned, never server logs.

The last tool accepts only a server with `IsTestInstance=true`, an assigned build and agent, and an online agent. Create a test copy from **Admin → Servers** first, add only approved player names to its whitelist, and explicitly accept the Minecraft EULA in the panel if required. The startup check can replace files on that isolated instance; keep no important world there.

## Do not do

Do not give an external agent SSH keys, production credentials, GitHub deployment secrets, or access to the admin account. Do not let it edit or delete server/build records, publish revisions, start a production server, deploy production, create tags/releases, or run startup checks on ordinary servers. The production server named `test` is currently an ordinary server (`IsTestInstance=false`), so the MCP tool must reject it. Use a separate isolated test copy.

MCP diagnostics omit player lists, IPs, hostnames, console/chat, raw errors, and audit details. Revoke the agent's key when its work ends.
