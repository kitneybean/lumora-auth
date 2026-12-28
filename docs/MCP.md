# Lumora MCP

The web app exposes a Streamable HTTP MCP endpoint at `/mcp`. For remote clients, create a key at **Админка → MCP-доступ** while signed in as an administrator with the configured MFA requirement. The raw `lmc_...` key is shown once; only its SHA-256 hash is stored. Keys expire after 90 days, show their last use, and can be revoked immediately in the panel. Keep the key in the MCP client's secret store, send it over HTTPS as `Authorization: Bearer <key>`, and never put it in a URL or log.

Administrator browser sessions may also access the endpoint using the normal MFA policy. Launcher and game-agent credentials cannot access it.

## Connect Codex Desktop

1. In **Админка → MCP-доступ**, create a key such as `codex-home`. Copy the `lmc_...` value immediately; it is displayed only once.
2. In Codex Desktop, open **Settings → MCP servers → Add server**, select **Streamable HTTP**, and enter the public site URL followed by `/mcp` (for example, `https://auth.example.com/mcp`).
3. Select Bearer authentication, paste the key into the secret field, save, and restart Codex.
4. Confirm the server appears and call `list_servers` or `get_diagnostics`. `run_test_server_startup` is limited to isolated test instances; production servers are rejected.

Do not paste the key into a chat, repository, project instruction, or URL. If it is exposed, revoke it in the panel and create another. This setup is for Codex Desktop/CLI on the same host; connecting from a remote executor requires the server to be reachable from that executor and its approved network environment.

## Available tools

- `list_servers`: server/build/revision overview, test-instance flag, agent connectivity, and live state. It omits network addresses and ports.
- `diagnose_server(serverId)`: selected server's agent connectivity/revocation/freshness, installed revision, live status and test-instance status. It omits agent names/hostnames, network addresses, player names/whitelists and raw errors.
- `read_test_server_file(serverId, path)`: reads only `server.properties`, `eula.txt`, `logs/latest.log`, or one standard timestamped Minecraft server crash report from an isolated test server. Arbitrary crash report filenames are rejected so user-controlled names are not echoed into responses or audit details. It returns only an allowlist of non-secret server properties; logs/crash reports are capped at 1 MiB before sanitization and scrub player activity (including failed login verification, disconnect diagnostics, and crash-report player-name fields), configured whitelist names, hostnames, IPs, emails, UUIDs, and secret-like values, with a truncation marker when output exceeds 12 KiB. Missing, malformed, or oversized whitelist data, or a missing agent hostname, causes log/crash output to be omitted. Each request is audited; production servers and other paths are rejected.
- `get_diagnostics`: sanitized app/database/agent/server health snapshot, recent test outcomes, and safe failure categories.
- `run_test_server_startup(serverId)`: queues a check for an isolated test server and returns an `operationId` immediately. It installs the current draft if needed, starts Minecraft until ready, stops it, and stores the result. The background check is bounded to 32 minutes; a PostgreSQL advisory lock prevents concurrent panel replicas from checking the same test server.
- `get_test_server_startup_status(operationId)`: returns queued/running/completed state, current stage, and safe failure category without console logs. Completed test history also appears in `get_diagnostics`.

Bearer keys are limited to the MCP route and the tools listed above: they cannot publish or roll back builds, change configuration, execute shell commands, read arbitrary files, issue Minecraft console commands, access accounts/skins, or use other admin APIs. The narrow test-file reader only reaches isolated test instances and returns sanitized diagnostics; it cannot read whitelist/ops/player data or production-server files. Test servers retain their configured player whitelist. Startup check commands and test-file reads are attributed to the key name/ID in the audit log; key creation and revocation are also audited. Startup failures return a fixed error category, never the raw agent or exception message.

## Deployment

Apply the `McpAccessKeys` EF migration when deploying this feature, then deploy the normal web application update. Keep `/mcp` behind HTTPS. Use `dotnet build Lumora.Auth.slnx --no-restore` to compile the application. Verify a new key, a revoked key, an expired key, the asynchronous test status flow, and a non-MCP endpoint against an isolated deployment before external use. Active status is held in memory for up to 200 recent jobs; persistent completed outcomes remain in diagnostics after a restart.
