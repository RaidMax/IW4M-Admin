# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## What is IW4MAdmin

IW4MAdmin is a game server administration tool for Call of Duty dedicated servers (IW4x, IW6x, Pluto T6/IW5, CoD4x, TeknoMW3, etc.). It monitors server activity, manages players (bans/kicks/warnings), tracks stats, and provides a web interface for administration.

## Build Commands

```bash
# Restore packages
dotnet restore IW4MAdmin.slnx

# Build the full solution (Debug)
dotnet build IW4MAdmin.slnx

# Build the main application
dotnet build Application/Application.csproj

# Build a specific plugin
dotnet build Plugins/Stats/Stats.csproj

# Publish the application (Prerelease config used in CI)
dotnet publish Application/Application.csproj -c Prerelease -o Publish/Prerelease

# Build all plugins (from repo root)
find Plugins -name "*.csproj" -exec dotnet publish {} -c Debug -o BUILD/Plugins \;
```

Build configurations: `Debug`, `Release`, `Prerelease`. Target framework: `net10.0`.

In Debug mode, a PreBuild PowerShell script runs and `PluginDebugReference` is included (it aggregates all plugin projects for easier debugging).

## Frontend Build

The web frontend requires additional steps beyond `dotnet build`:

1. **Tailwind CSS**: `tailwindcss -i wwwroot/css/src/app.css -o wwwroot/css/app.css --minify` (run from WebfrontCore/)
2. **SCSS**: Compiled via `Excubo.WebCompiler` (`webcompiler -r WebfrontCore/wwwroot/css/src -o WebfrontCore/wwwroot/css/`)
3. **JS bundling**: Uses `dotnet-bundle` with `WebfrontCore/bundleconfig.json`
4. **Phosphor icon fonts**: CSS paths are patched post-build (see CI workflow)

## Tests

Test projects live under `Tests/`:
- `Tests/ZombieStats.Tests` (xUnit, in `IW4MAdmin.slnx`, run in CI): `dotnet test Tests/ZombieStats.Tests/ZombieStats.Tests.csproj -c Prerelease`
- `Tests/Security.Tests` (xUnit, deliberately not in the solution): `dotnet test Tests/Security.Tests/Security.Tests.csproj -c Prerelease`
- `Tests/RegressionTests` (console harness, in the solution)
- `Tests/ApplicationTests` (NUnit sources with no project file, so they can't be built or run)

## Database & Migrations

EF Core 10.0 with three supported providers (each has its own migration context in `Data/MigrationContext/`):
- **SQLite** — default, `SqliteDatabaseContext`
- **PostgreSQL** — `PostgresqlDatabaseContext` (via Npgsql)
- **MySQL** — `MySqlDatabaseContext` (via Microting)

Migrations live in `Data/Migrations/{Sqlite,Postgresql,MySql}/`. When adding a migration, you must add it for each provider using the corresponding context class.

### Generating Migrations

The `MigrationContext` classes require `ASPNETCORE_ENVIRONMENT=Migration` to enable their parameterless constructors. Use the `Data` project as both the project and startup project (not `Application`, which has a PreBuild script that fails under `dotnet ef`).

```bash
# SQLite
ASPNETCORE_ENVIRONMENT=Migration dotnet ef migrations add <MigrationName> \
  -p Data/Data.csproj -s Data/Data.csproj \
  -c Data.MigrationContext.SqliteDatabaseContext \
  -o Migrations/Sqlite --configuration Release

# PostgreSQL
ASPNETCORE_ENVIRONMENT=Migration dotnet ef migrations add <MigrationName> \
  -p Data/Data.csproj -s Data/Data.csproj \
  -c Data.MigrationContext.PostgresqlDatabaseContext \
  -o Migrations/Postgresql --configuration Release

# MySQL (requires a live MySQL server for ServerVersion.AutoDetect —
# if unavailable, temporarily replace AutoDetect in MySqlDatabaseContext.cs
# with: new MySqlServerVersion(new Version(8, 0, 35)), then revert after)
ASPNETCORE_ENVIRONMENT=Migration dotnet ef migrations add <MigrationName> \
  -p Data/Data.csproj -s Data/Data.csproj \
  -c Data.MigrationContext.MySqlDatabaseContext \
  -o Migrations/MySql --configuration Release
```

## Architecture

### Project Dependency Graph

```
Application (entry point, console host)
├── SharedLibraryCore (interfaces, models, commands, base classes)
│   └── Data (EF Core contexts, entities, migrations)
├── WebfrontCore (Blazor Server UI, API controllers)
│   └── WebCommon (shared Blazor UI components)
├── Integrations.Cod (Call of Duty RCon protocol, game parsers)
├── Integrations.Source (Source engine integration)
└── Plugins/* (compiled plugins, loaded dynamically)
```

### Key Patterns

**ApplicationManager** (`Application/ApplicationManager.cs`): Central orchestrator. Manages game server instances, dispatches events, coordinates command execution, and manages plugin lifecycles.

**Event System**: Event-driven via `IGameServerEventSubscriptions`, `IManagementEventSubscriptions`, and `IGameEventSubscriptions`. Game servers emit events (player connects, chat messages, kills) which are processed by handlers and plugins.

**Plugin System — two generations**:
- **IPluginV2** (modern): Registers DI dependencies via `RegisterDependencies(IServiceCollection)`, subscribes to events. Used by Stats, Mute, etc.
- **IPlugin** (legacy): Older interface, still supported.
- **Script plugins**: C# scripts in `Plugins/ScriptPlugins/`, mainly the game-specific parsers (e.g., `ParserIW4x.cs`, `ParserPlutoniumT6.cs`). The Application project still references the Jint engine.

Plugin DLLs are loaded dynamically at runtime by `Application/Plugin/PluginImporter.cs`.

**Command System**: Commands extend `SharedLibraryCore.Command`. Built-in commands in `Application/Commands/` and `SharedLibraryCore/Commands/`. Commands are permission-gated by `EFClient.Permission` level.

**Web Layer**: ASP.NET Core with Blazor Server. Components in `WebfrontCore/Components/`. REST API controllers in `WebfrontCore/Controllers/API/`. Auth uses cookies with optional TOTP 2FA. Real-time updates via SignalR.

**RCon Communication**: Game servers are controlled via Remote Console (RCon) protocol. Parsers in `Application/RConParsers/` handle game-specific response formats. `Integrations.Cod` implements the CoD-specific RCon wire protocol.

### Key Entities (Data Layer)

- `EFClient` — game players
- `EFAlias` / `EFAliasLink` — player name/IP history
- `EFPenalty` — bans, kicks, warnings, mutes
- `EFServer` — game server metadata
- `EFClientKill` / `EFClientMessage` — stats tracking
- `EFMeta` / `EFChangeHistory` — metadata and audit trail

### Localization

Multi-language support (en-US, ru-RU, es-EC, pt-BR, de-DE). Translation files are downloaded at build time to `Localization/` directory.
