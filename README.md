# Dataset Studio

**Dataset Studio** is a production-grade **C# / .NET 10 ASP.NET Core MVC** desktop-ready web application for discovering, collecting, cleaning, analyzing, versioning, and exporting structured datasets backed by **PostgreSQL** and a persistent `BackgroundService` research engine with real-time **SignalR** updates.

It opens and debugs directly in Visual Studio (`DatasetStudio.sln`, press **F5**) and publishes as a **self-contained single-file Windows x64 executable (`DatasetStudio.exe`)** that binds a free localhost port, runs offline embedded assets, and automatically launches the browser.

---

## Architecture

```text
DatasetStudio.sln
├── src/
│   ├── DatasetStudio.Domain/          # Entities, enums, value objects, state machine, domain validators (zero deps)
│   ├── DatasetStudio.Application/     # Use-case services, DTOs, interfaces, FluentValidation, pure processing engines
│   ├── DatasetStudio.Infrastructure/  # EF Core + Npgsql, Identity, repositories, SKIP LOCKED worker, connectors, parsers, AI/search, exporters, storage, DPAPI crypto
│   └── DatasetStudio.Web/             # ASP.NET Core MVC controllers, Razor views, custom design system, SignalR hub, TR/EN localization, EXE launcher
└── tests/
    └── DatasetStudio.Tests/           # Unit tests + PostgreSQL E2E tests + gated Live Gemini test
```

```mermaid
flowchart LR
    Web["DatasetStudio.Web (MVC + Razor + SignalR)"] --> App["DatasetStudio.Application (Services + Processing)"]
    Infra["DatasetStudio.Infrastructure (EF Core + Worker + AI/Connectors)"] --> App
    App --> Domain["DatasetStudio.Domain (Entities + Rules)"]
    Infra --> PG[("PostgreSQL (Persistent State & Queues)")]
    Infra --> FS["Local Data Directory (%LOCALAPPDATA%\\DatasetStudio)"]
```

- **Strict separation of concerns**: controllers call Application services only — no EF Core, `HttpClient`, or business logic in controllers.
- **No Redis, Celery, Python, or Node backend**: durable job queuing, lease ownership, crash recovery, and source locking use PostgreSQL `FOR UPDATE SKIP LOCKED` and optimistic `xmin` concurrency.
- **Why Playwright .NET is not bundled**: bundling Playwright requires shipping its Node driver and browser binaries alongside the app, which breaks a clean single-file Windows EXE experience. Instead, JS-rendered pages can be scraped via the **Firecrawl** provider (toggle *"Use Firecrawl for JS pages"* per research job).
- **100% offline front-end assets**: Inter variable font, Bootstrap 5, Bootstrap Icons, Chart.js, and SignalR JS are embedded inside the single-file executable via `ManifestEmbeddedFileProvider` — no CDN required.

---

## Core Features

- **Full ASP.NET Core Identity** (register/login/logout/profile/password change; first user receives the `Admin` role)
- **Bilingual UI (TR / EN)** switchable from the topbar via cookie-persisted JSON `IStringLocalizer`
- **Light & Dark Glass SaaS Theme** (custom CSS design system, responsive mobile offcanvas navigation, zero default Bootstrap look)
- **Project & Schema Versioning**: dynamic column designer (types: Text, Integer, Decimal, Boolean, Date, Url, Email, Category), templates (Products, Articles, Companies, Jobs), CSS selectors, JSON import/export
- **Data Discovery & File Import**: topic search via **Tavily**, **Firecrawl**, or **Gemini Google Search grounding** (fallback order), plus drag-and-drop import for **CSV, JSON, JSONL, XLSX, and PDF** (up to 100 MB)
- **Background Research Engine**: `Start`, `Pause`, `Resume`, `Stop`, `Retry Failed`, `Continue`, duration limit or unlimited mode, robots.txt support, per-domain politeness delays, transient retry backoff, crash recovery after restart, and live **SignalR** event stream (with automatic 5s polling fallback)
- **Strict Raw vs. Processed Separation**: immutable `RawRecords` and raw `.bin` fetches on disk, editable `DatasetRecords` in the Excel-like grid with side-by-side Raw vs. Processed diff drawer
- **Data Cleaning Pipeline**: ordered filters (15 ops), transforms (12 ops incl. constant/mean/median/mode imputation), exact/key/fuzzy deduplication, 200-row live preview, optional automatic version snapshot before applying
- **Train / Validation / Test Splitting**: deterministic seeded shuffle with optional stratification column
- **Quality Analysis**: weighted quality score (0–100), completeness chart, per-column stats (distinct, validity, min/max/mean/median, IQR outliers, top values), and 100-row missing-value heatmap
- **Versioning & Multi-Format Export**: gzip-JSONL snapshots with transactional restore; export to **CSV (UTF-8 BOM)**, **JSONL**, **Parquet (`Parquet.Net` v5)**, **XLSX (`ClosedXML`)**, or **Separate Split Files ZIP**
- **Audit Logging & API Usage Tracking**: every mutation logged to PostgreSQL with user, project, action, entity, timestamp, and IP; AI/search token & credit usage tracked per provider
- **Encrypted API Keys**: Gemini, Tavily, and Firecrawl keys entered in **Settings → Integrations** are encrypted via **ASP.NET Data Protection** (DPAPI-protected key ring on Windows) and stored in PostgreSQL per user

---

## Prerequisites

- **.NET 10 SDK** (`10.0.x`)
- **PostgreSQL** (`14+` recommended) running locally or remotely
- **Visual Studio 2022/2026** with .NET 10 support (optional — CLI works too)

---

## Configuration

Copy `.env.example` concepts to environment variables or **Visual Studio User Secrets**:

```powershell
dotnet user-secrets set "ConnectionStrings:DefaultConnection" "Host=localhost;Port=5432;Database=DatasetStudio;Username=postgres;Password=YOUR_PASSWORD" --project src/DatasetStudio.Web
```

Persistent user data directory (`DATASETSTUDIO_DATA_DIR`, default `%LOCALAPPDATA%\DatasetStudio`):
```text
%LOCALAPPDATA%\DatasetStudio\
├── config.json      # Encrypted PostgreSQL connection string (when saved via /Setup/Database)
├── instance.json    # Running local server URL for single-instance EXE handoff
├── keys\            # DPAPI-protected ASP.NET Data Protection key ring
├── logs\            # Rolling Serilog log files
└── data\
    ├── raw\         # Immutable raw fetched bytes
    ├── uploads\     # Uploaded CSV/JSON/JSONL/XLSX/PDF files
    ├── exports\     # Generated CSV/JSONL/Parquet/XLSX/ZIP exports
    └── versions\    # Gzipped JSONL dataset snapshots
```

Connection string priority: 1) encrypted `{DataRoot}/config.json` saved from `/Setup/Database`, 2) `ConnectionStrings:DefaultConnection` (env / `user-secrets` / CLI). Delete `config.json` to fall back to env/`user-secrets`.

See [docs/database-setup.md](docs/database-setup.md) for detailed PostgreSQL and migration instructions.

---

## Running the App

### Visual Studio (F5)
1. Open `DatasetStudio.sln`.
2. Ensure `DatasetStudio.Web` is set as Startup Project.
3. Configure `ConnectionStrings:DefaultConnection` in User Secrets (or enter it in the `/Setup/Database` screen on first launch).
4. Press **F5**.

### Command Line
```powershell
dotnet run --project src/DatasetStudio.Web --launch-profile DatasetStudio
```

### Publishing the Single-File Windows EXE
```powershell
dotnet publish src/DatasetStudio.Web -p:PublishProfile=win-x64-singlefile
```
Output: `publish\win-x64\DatasetStudio.exe`

When launched:
1. Checks single-instance mutex (if already running, opens the existing browser URL and exits).
2. Starts Kestrel on `127.0.0.1:5280` (automatically picks another free port if `5280` is occupied).
3. Automatically opens the default browser (pass `--no-browser` to disable).
4. Writes all state, logs, keys, and files under `%LOCALAPPDATA%\DatasetStudio` — never next to the EXE.

---

## Running Tests

### Unit tests (no database required)
```powershell
dotnet test tests/DatasetStudio.Tests --filter "Category!=E2E&Category!=Live"
```

### End-to-End tests (uses real PostgreSQL throwaway databases)
```powershell
$env:DATASETSTUDIO_TEST_CONNECTION = "Host=localhost;Port=5432;Username=postgres;Password=YOUR_PASSWORD;Database=postgres"
dotnet test tests/DatasetStudio.Tests --filter "Category=E2E"
```
Each test run creates a temporary `datasetstudio_e2e_<id>` database and drops it automatically on disposal.

### Gated Live Gemini test
```powershell
$env:DATASETSTUDIO_E2E_GEMINI_KEY = "YOUR_GEMINI_API_KEY"
dotnet test tests/DatasetStudio.Tests --filter "Category=Live"
```

---

## Troubleshooting

- **PostgreSQL connection error on launch**: The app redirects to `/Setup/Database` instead of crashing. Verify PostgreSQL is running, credentials are correct, and test the connection directly from the setup page.
- **No search results in Data Discovery**: Configure a **Tavily**, **Firecrawl**, or **Gemini** API key in **Settings → Integrations**. URL-list research and file uploads work without any API keys.
- **Port 5280 already in use**: The EXE automatically selects an available ephemeral port on `127.0.0.1`.
- **NuGet restore fails with `NU1100` (`PackageSourceMapping`)**: Ensure the repository root `NuGet.Config` is present.

---

## Türkçe Özet

**Dataset Studio**, Python veya Node backend kullanmadan tamamen **C#, .NET 10, ASP.NET Core MVC, Razor Views, Entity Framework Core, PostgreSQL, SignalR ve BackgroundService** ile geliştirilmiş, Visual Studio'da açılıp **F5** ile çalıştırılabilen ve **Windows x64 tek dosya EXE** olarak yayımlanabilen gerçek bir veri seti araştırma ve yönetim platformudur.

- **İlk Kurulum**: Uygulama açıldığında PostgreSQL bağlantısı hazırsa veritabanını ve tabloları otomatik oluşturur; değilse `/Setup/Database` ekranına yönlendirir. İlk kayıt olan kullanıcı otomatik olarak **Admin** rolü alır.
- **API Anahtarları**: Gemini, Tavily ve Firecrawl anahtarlarını `Ayarlar → Entegrasyonlar` ekranından girin. Anahtarlar **ASP.NET Data Protection (DPAPI)** ile şifrelenerek PostgreSQL'de saklanır.
- **Yayınlanmış EXE**: `dotnet publish src/DatasetStudio.Web -p:PublishProfile=win-x64-singlefile` komutu ile `publish\win-x64\DatasetStudio.exe` üretilir. EXE açıldığında boş bir localhost portu seçer, Kestrel'i başlatır ve tarayıcıyı otomatik açar.
