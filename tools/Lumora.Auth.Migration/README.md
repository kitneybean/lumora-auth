# Account and skin migration utility

This CLI transfers Lumora Identity accounts and Minecraft profiles between PostgreSQL instances. It preserves account IDs, password hashes, roles and role claims, user claims, external logins, Identity user tokens (including authenticator settings), profile UUIDs and names, skins, and capes. It deliberately excludes active Yggdrasil launcher/game tokens, audit history, server state, and build data; players sign in again after migration.

The export is a versioned ZIP payload encrypted with AES-256-CBC plus HMAC-SHA256 using separate PBKDF2-HMAC-SHA256 keys (600,000 iterations). The HMAC is verified before decryption, texture files are verified against both SHA-256 and Lumora's normalized texture hash, and temporary files are removed after each run. The utility rejects symbolic links/reparse points in the configured data path, temporary directory, and texture paths to prevent reads or writes escaping the selected data tree. On Unix, the migration temp directory is user-only and sensitive files are created with user-only mode from the first byte written. On Windows, keep both `LUMORA_DATA_PATH` and the archive destination under directories whose ACL is restricted to the operator. Keep the password in a password manager; the optional environment variable is `LUMORA_EXPORT_PASSWORD`, otherwise the CLI prompts without echo. Never put it in command arguments or commit it.

## Export

Set `ConnectionStrings__Lumora` to the source database and `LUMORA_DATA_PATH` to the site's data root, then run:

```powershell
dotnet run --project tools/Lumora.Auth.Migration -- export --archive D:\secure-backups\lumora-accounts.lmx
```

The command refuses to overwrite an existing archive. The encrypted archive contains account/role data and only the skin/cape files referenced by profiles.

## Validate and import

First point `ConnectionStrings__Lumora` at the target database with the same current EF migration as the archive, and `LUMORA_DATA_PATH` at that installation's data root. Validate without writing; the JSON report shows row counts and explains conflicts (this first version refuses to merge into a populated account/texture store). A `ready: true` report returns a confirmation token bound to the encrypted archive, target database connection, migration, and current target counts/roles:

```powershell
dotnet run --project tools/Lumora.Auth.Migration -- import --archive D:\secure-backups\lumora-accounts.lmx --dry-run
```

If the report is ready, pass its token to the import command. The tool requires this token; it rejects a different archive, database, migration, role set, or target row counts. The empty-target state is checked again inside a serializable transaction immediately before inserts, so concurrent account writes abort the import rather than silently merging.

```powershell
$confirmationToken = 'paste confirmationToken from the ready dry-run report'
dotnet run --project tools/Lumora.Auth.Migration -- import --archive D:\secure-backups\lumora-accounts.lmx --confirm $confirmationToken
```

Import requires no existing users, profiles, active game tokens, or texture rows; it may reuse pre-seeded roles by normalized name. Apply the app's EF migrations before either command. Back up PostgreSQL and the target data directory first, and put the target site in maintenance mode between dry-run and import so users cannot sign up during cutover. Export reads rows from one repeatable-read database snapshot. Import removes newly created texture files on pre-commit failure. If the database connection fails during commit and the outcome is ambiguous, content-addressed texture files are retained so a possibly committed database row is never left without its file.

The archive schema version is tied to the exact latest EF migration. Import rejects duplicate or unexpected ZIP entries and accepts only the manifest, account snapshot, and referenced texture files. This first version does not upgrade schemas or merge accounts into a populated database. A successful build does not replace a restore rehearsal on an isolated database copy.

## Build

```powershell
dotnet build tools/Lumora.Auth.Migration/Lumora.Auth.Migration.csproj --no-restore
```
