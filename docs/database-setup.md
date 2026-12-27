# PostgreSQL Database Setup Guide

Dataset Studio uses **PostgreSQL** with **Entity Framework Core Code First** (`Npgsql.EntityFrameworkCore.PostgreSQL`).

## Quick Start (Automatic Creation & Migration)

You do **not** need to run SQL scripts manually. When Dataset Studio starts with a valid PostgreSQL server connection string:

1. It checks connectivity (5-second timeout).
2. It runs `Database.MigrateAsync()` automatically, **creating the `DatasetStudio` database if it does not exist** and applying all migrations.
3. It seeds the `Admin` and `User` Identity roles.

If PostgreSQL is unreachable or credentials are not yet configured, Dataset Studio automatically redirects to **`/Setup/Database`**, where you can enter Host, Port, Database, Username, Password, and SSL Mode, test the connection live, and save it encrypted via ASP.NET Data Protection into `%LOCALAPPDATA%\DatasetStudio\config.json`.

## Optional Manual Database Creation

If your PostgreSQL user lacks `CREATEDB` permission, create the database once using `psql` or pgAdmin:

```sql
CREATE DATABASE "DatasetStudio"
    WITH OWNER = postgres
    ENCODING = 'UTF8';
```

## Connection String Priority

Dataset Studio resolves the connection string in this order:

1. Encrypted `{DataRoot}/config.json` saved by the `/Setup/Database` screen
2. `ConnectionStrings:DefaultConnection` (environment variable `ConnectionStrings__DefaultConnection`, `dotnet user-secrets`, or command line)

> **Tip:** Delete `{DataRoot}/config.json` if you want the app to fall back to your environment variable or `user-secrets` connection string.
>
> **Important:** Never commit real passwords or API keys into `appsettings.json`.

### Using Visual Studio User Secrets (recommended for development)

```powershell
dotnet user-secrets set "ConnectionStrings:DefaultConnection" "Host=localhost;Port=5432;Database=DatasetStudio;Username=postgres;Password=YOUR_PASSWORD" --project src/DatasetStudio.Web
```

### Using an Environment Variable

```powershell
$env:ConnectionStrings__DefaultConnection = "Host=localhost;Port=5432;Database=DatasetStudio;Username=postgres;Password=YOUR_PASSWORD"
```

## Entity Framework Core Migrations (`dotnet-ef`)

The repository includes a local tool manifest (`dotnet-tools.json`) pinned to `dotnet-ef` 10.x.

### Restore local tools

```powershell
dotnet tool restore
```

### Apply migrations manually

```powershell
$env:DATASETSTUDIO_DESIGN_CONNECTION = "Host=localhost;Port=5432;Database=DatasetStudio;Username=postgres;Password=YOUR_PASSWORD"
dotnet tool run dotnet-ef database update -p src/DatasetStudio.Infrastructure -s src/DatasetStudio.Web
```

### Add a new migration

```powershell
dotnet tool run dotnet-ef migrations add YourMigrationName -p src/DatasetStudio.Infrastructure -s src/DatasetStudio.Web -o Persistence/Migrations
```

### Inspect applied migrations

```powershell
dotnet tool run dotnet-ef migrations list -p src/DatasetStudio.Infrastructure -s src/DatasetStudio.Web
```

## Database Schema Overview

- **Identity Tables**: `Users`, `Roles`, `UserRoles`, `UserClaims`, `UserLogins`, `UserTokens`, `RoleClaims`
- **Core Project & Schema**: `Projects`, `DatasetSchemas` (versioned `jsonb` column specs)
- **Research Engine**: `ResearchJobs` (`xmin` optimistic concurrency + lease columns), `JobEvents`, `Sources` (unique `(JobId, NormalizedUrl)`), `SourceFetches` (raw fetch metadata)
- **Separated Raw vs. Processed Data**: `RawRecords` (immutable extracted rows) and `DatasetRecords` (editable/cleaned rows, duplicate flags, Train/Validation/Test split)
- **Analytics, Export & Governance**: `FilterRuns`, `QualityReports`, `DatasetVersions`, `DatasetExports`, `AuditLogs`, `ApiUsages`
- **Encrypted Settings**: `ProviderCredentials` (DPAPI-protected key ring encrypted API keys per user), `AppSettings` (global/per-user defaults with `NULLS NOT DISTINCT`)

Raw fetched files, uploaded files, gzipped version snapshots, and exports are stored on disk under `{DataRoot}/data/` while PostgreSQL stores all metadata.
