# Local pack import acceptance

This tool imports one `.mrpack` through the same `BuildService.ImportArchiveAsync` path used by the admin build editor. It uses a fresh Testcontainers PostgreSQL database and temporary content storage, verifies the archive SHA-256 against the Lumora manifest, validates every stored blob, and compares server-manifest paths, sizes, and SHA-1 values. It leaves the imported build unpublished and removes its temporary database and files when it exits.

Docker Desktop and the Auth test project dependencies are required. Imports fetch the archive's declared Modrinth files from `cdn.modrinth.com`; for QA16.26 this is about 160 MB.

```powershell
dotnet run --project tools/Lumora.Auth.PackImportAcceptance/Lumora.Auth.PackImportAcceptance.csproj -- `
  ..\modpacks\story-server\dist\Frostbound-Chronicle-0.1.0-qa16.26.mrpack `
  ..\modpacks\story-server\dist\QA16.26.lumora.json
```

The tool only creates a local draft in its disposable database. It does not publish a revision, contact an agent, or start a Minecraft server.
