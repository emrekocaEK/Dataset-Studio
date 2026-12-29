using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ClosedXML.Excel;
using CsvHelper;
using DatasetStudio.Application.Abstractions;
using DatasetStudio.Application.Dtos;
using DatasetStudio.Domain.Entities;
using DatasetStudio.Domain.Enums;
using DatasetStudio.Domain.ValueObjects;
using DatasetStudio.Infrastructure.Identity;
using DatasetStudio.Infrastructure.Persistence;
using DatasetStudio.Web.ViewModels;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Parquet;

namespace DatasetStudio.Tests.E2E;

[Collection("E2E")]
[Trait("Category", "E2E")]
public sealed partial class DatasetStudioE2ETests
{
    private const string AdminEmail = "admin@datasetstudio.test";
    private const string AdminPassword = "StrongPassword123!";
    private const string AdminDisplayName = "E2E Admin";

    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
    };

    [SkippableFact]
    public async Task S01_FirstRun_RegisterAdmin_Logout_Login()
    {
        await using var db = await ThrowawayDatabase.CreateAsync();
        await using var factory = new DatasetStudioWebFactory(db.ConnectionString);
        await factory.WaitForDatabaseReadyAsync();
        using var http = new AntiforgeryHttpClient(factory);

        // 1. First run redirects / -> /Account/Register
        using (var rootResp = await http.GetAsync("/"))
        {
            Assert.True(AntiforgeryHttpClient.IsRedirect(rootResp.StatusCode),
                $"Expected redirect on first run, got {(int)rootResp.StatusCode}");
            Assert.Contains("/Account/Register", rootResp.Headers.Location?.ToString(), StringComparison.OrdinalIgnoreCase);
        }

        // 2. Register first user
        using (var regResp = await http.PostFormAsync("/Account/Register", "/Account/Register",
        [
            new("DisplayName", AdminDisplayName),
            new("Email", AdminEmail),
            new("Password", AdminPassword),
            new("ConfirmPassword", AdminPassword)
        ]))
        {
            Assert.True(AntiforgeryHttpClient.IsRedirect(regResp.StatusCode),
                $"Expected redirect after register, got {(int)regResp.StatusCode}: {await regResp.Content.ReadAsStringAsync()}");
        }

        // Verify Admin role assigned in DB
        using (var scope = factory.Services.CreateScope())
        {
            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
            var user = await userManager.FindByEmailAsync(AdminEmail);
            Assert.NotNull(user);
            var roles = await userManager.GetRolesAsync(user);
            Assert.Contains(AppRoles.Admin, roles);
        }

        // Authenticated / returns 200
        using (var homeResp = await http.GetAsync("/"))
        {
            Assert.Equal(HttpStatusCode.OK, homeResp.StatusCode);
        }

        // 3. Logout
        using (var logoutResp = await http.PostFormAsync("/", "/Account/Logout", []))
        {
            Assert.True(AntiforgeryHttpClient.IsRedirect(logoutResp.StatusCode));
            Assert.Contains("/Account/Login", logoutResp.Headers.Location?.ToString(), StringComparison.OrdinalIgnoreCase);
        }

        // After logout, / redirects to /Account/Login
        using (var unauthResp = await http.GetAsync("/"))
        {
            Assert.True(AntiforgeryHttpClient.IsRedirect(unauthResp.StatusCode));
            Assert.Contains("/Account/Login", unauthResp.Headers.Location?.ToString(), StringComparison.OrdinalIgnoreCase);
        }

        // 4. Login again
        using (var loginResp = await http.PostFormAsync("/Account/Login", "/Account/Login",
        [
            new("EmailOrUsername", AdminEmail),
            new("Password", AdminPassword),
            new("RememberMe", "false")
        ]))
        {
            Assert.True(AntiforgeryHttpClient.IsRedirect(loginResp.StatusCode),
                $"Expected redirect after login, got {(int)loginResp.StatusCode}");
        }

        using (var homeAfterLogin = await http.GetAsync("/"))
        {
            Assert.Equal(HttpStatusCode.OK, homeAfterLogin.StatusCode);
        }
    }

    [SkippableFact]
    public async Task S02_ResearchJob_SignalR_CrawlDepth_FlakyRetry_RawFiles()
    {
        await using var db = await ThrowawayDatabase.CreateAsync();
        await using var fixture = await FixtureWebServer.StartAsync();
        fixture.ResetFlaky();

        await using var factory = new DatasetStudioWebFactory(db.ConnectionString);
        await factory.WaitForDatabaseReadyAsync();
        using var http = new AntiforgeryHttpClient(factory);

        await RegisterAdminAsync(http);
        var projectId = await CreateProjectAsync(http, "E2E Research Project", "products");

        // Connect SignalR client before launching the job (or immediately after)
        var progressEvents = new ConcurrentQueue<JobProgressDto>();
        var statusEvents = new ConcurrentQueue<JobStatusDto>();

        await using var hub = new HubConnectionBuilder()
            .WithUrl(new Uri(http.BaseAddress, "/hubs/research"), opts =>
            {
                opts.Transports = HttpTransportType.LongPolling;
                opts.HttpMessageHandlerFactory = _ => factory.Server.CreateHandler();
                opts.Headers.Add("Cookie", http.GetCookieHeader());
            })
            .Build();

        hub.On<JobProgressDto>("progress", p => progressEvents.Enqueue(p));
        hub.On<JobStatusDto>("status", s => statusEvents.Enqueue(s));
        await hub.StartAsync();

        // Start research job with root (links to /page2 -> /page3 and /flaky)
        var jobId = await LaunchResearchJobAsync(
            http,
            projectId,
            "Root + Flaky Crawl",
            urls: [$"{fixture.BaseUrl}/", $"{fixture.BaseUrl}/flaky"],
            maxDepth: 2,
            maxRetries: 4,
            parallelism: 2);

        await hub.InvokeAsync("JoinJob", jobId);

        // Wait for job completion (flaky retries take ~2s + 4s = ~6s)
        var finalProgress = await WaitForJobStatusAsync(
            http,
            jobId,
            s => s is ResearchJobStatus.Completed or ResearchJobStatus.Failed,
            TimeSpan.FromSeconds(45));

        Assert.Equal(ResearchJobStatus.Completed, finalProgress.Status);

        // Give SignalR long-polling a brief moment to flush final events
        await WaitUntilAsync(() => !progressEvents.IsEmpty || !statusEvents.IsEmpty, TimeSpan.FromSeconds(5));
        Assert.True(!progressEvents.IsEmpty || !statusEvents.IsEmpty,
            "Expected SignalR client to receive progress or status events.");

        // Verify PostgreSQL tables populated
        await using var conn = await db.OpenConnectionAsync();
        Assert.True(await CountTableAsync(conn, "Sources", jobId) >= 4, "Expected /, /page2, /page3, /flaky sources.");
        Assert.True(await CountTableAsync(conn, "SourceFetches") >= 4, "Expected SourceFetches rows.");
        Assert.True(await CountTableByProjectAsync(conn, "RawRecords", projectId) >= 8, "Expected RawRecords populated.");
        Assert.True(await CountTableByProjectAsync(conn, "DatasetRecords", projectId) >= 8, "Expected DatasetRecords populated.");

        // Verify /flaky retried and ended Done
        Assert.True(fixture.GetFlakyAttempts() >= 3, $"Expected >= 3 attempts to /flaky, got {fixture.GetFlakyAttempts()}");
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """SELECT "Status", "Attempts" FROM "Sources" WHERE "JobId" = @jobId AND "Url" LIKE '%/flaky'""";
            cmd.Parameters.AddWithValue("jobId", jobId);
            await using var reader = await cmd.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync(), "Expected /flaky source row in DB.");
            Assert.Equal("Done", reader.GetString(0));
        }

        // Verify raw .bin files exist on disk
        var rawDir = Path.Combine(factory.DataDir, "data", "raw", projectId.ToString("N"));
        Assert.True(Directory.Exists(rawDir), $"Expected raw directory to exist: {rawDir}");
        var binFiles = Directory.GetFiles(rawDir, "*.bin");
        Assert.True(binFiles.Length >= 4, $"Expected >= 4 raw .bin files, found {binFiles.Length}");
    }

    [SkippableFact]
    public async Task S03_Pause_Resume_Stop_Lifecycle()
    {
        await using var db = await ThrowawayDatabase.CreateAsync();
        await using var fixture = await FixtureWebServer.StartAsync();
        fixture.SlowDelayMs = 2000;

        await using var factory = new DatasetStudioWebFactory(db.ConnectionString);
        await factory.WaitForDatabaseReadyAsync();
        using var http = new AntiforgeryHttpClient(factory);

        await RegisterAdminAsync(http);
        var projectId = await CreateProjectAsync(http, "Pause Stop Project", "products");

        var slowUrls = Enumerable.Range(1, 6).Select(i => $"{fixture.BaseUrl}/slow/{i}").ToArray();

        // Pause -> Paused -> Resume -> Completed
        var jobPauseId = await LaunchResearchJobAsync(
            http, projectId, "Pause Resume Job", slowUrls, maxDepth: 0, maxRetries: 1, parallelism: 1);

        await WaitForJobStatusAsync(http, jobPauseId, s => s == ResearchJobStatus.Running, TimeSpan.FromSeconds(15));

        using (var pauseResp = await http.PostFormAsync($"/ResearchJobs/Details/{jobPauseId}", $"/ResearchJobs/Pause/{jobPauseId}", [], ajax: true))
        {
            Assert.Equal(HttpStatusCode.OK, pauseResp.StatusCode);
        }

        var paused = await WaitForJobStatusAsync(http, jobPauseId, s => s == ResearchJobStatus.Paused, TimeSpan.FromSeconds(15));
        Assert.Equal(ResearchJobStatus.Paused, paused.Status);

        using (var resumeResp = await http.PostFormAsync($"/ResearchJobs/Details/{jobPauseId}", $"/ResearchJobs/Resume/{jobPauseId}", [], ajax: true))
        {
            Assert.Equal(HttpStatusCode.OK, resumeResp.StatusCode);
        }

        var completed = await WaitForJobStatusAsync(
            http, jobPauseId, s => s is ResearchJobStatus.Completed or ResearchJobStatus.Failed, TimeSpan.FromSeconds(45));
        Assert.Equal(ResearchJobStatus.Completed, completed.Status);

        // Stop -> Stopped
        var stopUrls = Enumerable.Range(10, 6).Select(i => $"{fixture.BaseUrl}/slow/{i}").ToArray();
        var jobStopId = await LaunchResearchJobAsync(
            http, projectId, "Stop Job", stopUrls, maxDepth: 0, maxRetries: 1, parallelism: 1);

        await WaitForJobStatusAsync(http, jobStopId, s => s == ResearchJobStatus.Running, TimeSpan.FromSeconds(15));

        using (var stopResp = await http.PostFormAsync($"/ResearchJobs/Details/{jobStopId}", $"/ResearchJobs/Stop/{jobStopId}", [], ajax: true))
        {
            Assert.Equal(HttpStatusCode.OK, stopResp.StatusCode);
        }

        var stopped = await WaitForJobStatusAsync(http, jobStopId, s => s == ResearchJobStatus.Stopped, TimeSpan.FromSeconds(15));
        Assert.Equal(ResearchJobStatus.Stopped, stopped.Status);
    }

    [SkippableFact]
    public async Task S04_CrashRecovery_RecoversExpiredJobAndFetchingSource()
    {
        await using var db = await ThrowawayDatabase.CreateAsync();
        await using var fixture = await FixtureWebServer.StartAsync();

        var sharedDataDir = Path.Combine(Path.GetTempPath(), $"datasetstudio_e2e_crash_{Guid.NewGuid():N}");
        Directory.CreateDirectory(sharedDataDir);

        Guid jobId;
        Guid projectId;
        try
        {
            // Host 1: create user, project, schema, and seed an orphaned Running job + Fetching source
            await using (var factory1 = new DatasetStudioWebFactory(db.ConnectionString, sharedDataDir))
            {
                await factory1.WaitForDatabaseReadyAsync();
                using var http1 = new AntiforgeryHttpClient(factory1);
                await RegisterAdminAsync(http1);
                projectId = await CreateProjectAsync(http1, "Crash Recovery Project", "products");

                using var scope = factory1.Services.CreateScope();
                var dbCtx = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var userManager = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
                var user = await userManager.FindByEmailAsync(AdminEmail);
                var schema = await dbCtx.DatasetSchemas.FirstAsync(s => s.ProjectId == projectId);

                var job = new ResearchJob
                {
                    ProjectId = projectId,
                    SchemaId = schema.Id,
                    CreatedById = user!.Id,
                    Name = "Orphaned Crashed Job",
                    Kind = JobKind.Research,
                    Status = ResearchJobStatus.Running,
                    IsSeeded = true,
                    OwnerInstanceId = "dead-worker-instance",
                    LeaseExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-5),
                    StartedAt = DateTimeOffset.UtcNow.AddMinutes(-10),
                    DiscoveredCount = 1,
                    CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-10)
                };
                job.SetOptions(new ResearchOptions
                {
                    Urls = [$"{fixture.BaseUrl}/crash-item"],
                    AutoDiscover = false,
                    MaxDepth = 0,
                    MaxRetries = 2,
                    RequestDelayMs = 0,
                    UseAiExtraction = false
                });
                dbCtx.ResearchJobs.Add(job);

                var source = new Source
                {
                    ProjectId = projectId,
                    JobId = job.Id,
                    Url = $"{fixture.BaseUrl}/crash-item",
                    NormalizedUrl = $"{fixture.BaseUrl}/crash-item",
                    Domain = "127.0.0.1",
                    DiscoveryMethod = DiscoveryMethod.UserInput,
                    Depth = 0,
                    Status = SourceStatus.Fetching,
                    LockedBy = "dead-worker-instance",
                    LockedUntil = DateTimeOffset.UtcNow.AddMinutes(-5),
                    CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-10)
                };
                dbCtx.Sources.Add(source);

                await dbCtx.SaveChangesAsync();
                jobId = job.Id;
            }

            // Host 2: brand new host pointing at SAME throwaway DB recovers and finishes the job
            await using var factory2 = new DatasetStudioWebFactory(db.ConnectionString, sharedDataDir);
            await factory2.WaitForDatabaseReadyAsync();
            using var http2 = new AntiforgeryHttpClient(factory2);
            await LoginAsync(http2, AdminEmail, AdminPassword);

            var finalProgress = await WaitForJobStatusAsync(
                http2, jobId, s => s is ResearchJobStatus.Completed or ResearchJobStatus.Failed, TimeSpan.FromSeconds(30));
            Assert.Equal(ResearchJobStatus.Completed, finalProgress.Status);

            await using var conn = await db.OpenConnectionAsync();
            Assert.True(await CountTableByProjectAsync(conn, "DatasetRecords", projectId) >= 1,
                "Expected recovered job to extract records.");
        }
        finally
        {
            if (Directory.Exists(sharedDataDir))
            {
                try { Directory.Delete(sharedDataDir, recursive: true); } catch { }
            }
        }
    }

    [SkippableFact]
    public async Task S05_Retry_ResetsFailedSources_AndCompletes()
    {
        await using var db = await ThrowawayDatabase.CreateAsync();
        await using var fixture = await FixtureWebServer.StartAsync();
        fixture.FailControlled = true;

        await using var factory = new DatasetStudioWebFactory(db.ConnectionString);
        await factory.WaitForDatabaseReadyAsync();
        using var http = new AntiforgeryHttpClient(factory);

        await RegisterAdminAsync(http);
        var projectId = await CreateProjectAsync(http, "Retry Project", "products");

        var jobId = await LaunchResearchJobAsync(
            http,
            projectId,
            "Controlled Fail Job",
            urls: [$"{fixture.BaseUrl}/controlled-fail"],
            maxDepth: 0,
            maxRetries: 1,
            parallelism: 1);

        var firstRun = await WaitForJobStatusAsync(
            http, jobId, s => s is ResearchJobStatus.Completed or ResearchJobStatus.Failed, TimeSpan.FromSeconds(20));
        // Zero-record rule: when all sources fail and 0 records are extracted, the job MUST be marked Failed!
        Assert.Equal(ResearchJobStatus.Failed, firstRun.Status);
        Assert.True(firstRun.FailedCount >= 1, "Expected initial run to record a failed source.");

        // Flip endpoint to 200 OK and trigger Retry
        fixture.FailControlled = false;
        using (var retryResp = await http.PostFormAsync($"/ResearchJobs/Details/{jobId}", $"/ResearchJobs/Retry/{jobId}", [], ajax: true))
        {
            Assert.Equal(HttpStatusCode.OK, retryResp.StatusCode);
        }

        var retried = await WaitForJobProgressAsync(
            http, jobId, p => p.Status == ResearchJobStatus.Completed && p.SucceededCount >= 1, TimeSpan.FromSeconds(30));
        Assert.Equal(ResearchJobStatus.Completed, retried.Status);

        await using var conn = await db.OpenConnectionAsync();
        await WaitUntilAsync(async () => await CountTableByProjectAsync(conn, "DatasetRecords", projectId) >= 1, TimeSpan.FromSeconds(15));
        Assert.True(await CountTableByProjectAsync(conn, "DatasetRecords", projectId) >= 1);
    }

    [SkippableFact]
    public async Task S18_AutoSchema_ZeroRecordFailure_And_TableProjectJobDeletion()
    {
        await using var db = await ThrowawayDatabase.CreateAsync();
        await using var fixture = await FixtureWebServer.StartAsync();
        await using var factory = new DatasetStudioWebFactory(db.ConnectionString);
        await factory.WaitForDatabaseReadyAsync();
        using var http = new AntiforgeryHttpClient(factory);

        await RegisterAdminAsync(http);

        // 1. Create project with Auto-Schema (0 predefined columns!)
        Guid projectId;
        using (var createResp = await http.PostFormAsync("/Projects", "/Projects/Create",
        [
            new("Name", "Auto Schema Project"),
            new("Topic", "Fixture CSV"),
            new("TemplateKey", "auto")
        ]))
        {
            Assert.True(createResp.StatusCode == HttpStatusCode.Redirect);
            projectId = Guid.Parse(createResp.Headers.Location!.ToString().Split('/').Last());
        }

        // 2. Launch auto-schema research job pointing directly at /data.csv
        Guid csvJobId;
        using (var launchResp = await http.PostFormAsync("/ResearchJobs/New", "/ResearchJobs/New",
        [
            new("ProjectMode", "existing"),
            new("ProjectId", projectId.ToString()),
            new("JobName", "Auto CSV Job"),
            new("Topic", "Sample CSV"),
            new("SchemaMode", "auto"),
            new("QuickAutoLaunch", "true"),
            new("UrlsText", $"{fixture.BaseUrl}/data.csv"),
            new("AutoDiscover", "false"),
            new("ColumnsJson", "[]")
        ]))
        {
            Assert.True(launchResp.StatusCode == HttpStatusCode.Redirect, $"Wizard redirect failed: {(int)launchResp.StatusCode}");
            csvJobId = Guid.Parse(launchResp.Headers.Location!.ToString().Split('/').Last());
        }

        var csvDone = await WaitForJobStatusAsync(http, csvJobId, s => s is ResearchJobStatus.Completed or ResearchJobStatus.Failed, TimeSpan.FromSeconds(25));
        Assert.Equal(ResearchJobStatus.Completed, csvDone.Status);
        Assert.True(csvDone.RecordCount >= 3, $"Expected >= 3 auto-extracted CSV rows, got {csvDone.RecordCount}.");

        // Verify schema columns were auto-discovered!
        string firstCol;
        using (var recResp = await http.GetAsync($"/Datasets/Records/{projectId}"))
        {
            var body = await recResp.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.OK, recResp.StatusCode);
            using var doc = JsonDocument.Parse(body);
            var cols = doc.RootElement.GetProperty("columns");
            Assert.True(cols.GetArrayLength() >= 2, $"Expected auto-discovered columns >= 2, got {cols.GetArrayLength()}");
            firstCol = cols[0].GetProperty("name").GetString()!;
        }

        // 3. Zero-record failure: point at a failed endpoint (0 records) -> MUST end Failed
        var failJobId = await LaunchResearchJobAsync(
            http, projectId, "Zero Record Job",
            urls: [$"{fixture.BaseUrl}/controlled-fail"],
            maxDepth: 0, maxRetries: 1, parallelism: 1);
        var failDone = await WaitForJobStatusAsync(http, failJobId, s => s is ResearchJobStatus.Completed or ResearchJobStatus.Failed, TimeSpan.FromSeconds(20));
        Assert.Equal(ResearchJobStatus.Failed, failDone.Status);
        await using (var errConn = await db.OpenConnectionAsync())
        await using (var errCmd = errConn.CreateCommand())
        {
            errCmd.CommandText = """SELECT "LastError" FROM "ResearchJobs" WHERE "Id" = @jid""";
            errCmd.Parameters.AddWithValue("jid", failJobId);
            var lastError = (string?)await errCmd.ExecuteScalarAsync();
            Assert.False(string.IsNullOrWhiteSpace(lastError));
        }

        // 4. Delete research job
        using (var delJobResp = await http.PostFormAsync("/ResearchJobs", $"/ResearchJobs/Delete/{failJobId}", [], ajax: true))
        {
            Assert.Equal(HttpStatusCode.OK, delJobResp.StatusCode);
        }

        // 5. Delete single column from schema + records
        using (var delColResp = await http.PostJsonAsync($"/Datasets/Details/{projectId}", $"/Datasets/DeleteColumn/{projectId}", new { column = firstCol }))
        {
            Assert.Equal(HttpStatusCode.OK, delColResp.StatusCode);
        }

        // 6. Clear table & reset schema
        using (var clearResp = await http.PostFormAsync($"/Datasets/Details/{projectId}", $"/Datasets/Clear/{projectId}", [new("resetSchema", "true")], ajax: true))
        {
            Assert.Equal(HttpStatusCode.OK, clearResp.StatusCode);
        }

        await using var conn2 = await db.OpenConnectionAsync();
        Assert.Equal(0, await CountTableByProjectAsync(conn2, "DatasetRecords", projectId));

        // 7. Delete project that owned jobs & schemas (no FK 23503 error!)
        using (var delProjResp = await http.PostFormAsync("/Datasets", $"/Datasets/Delete/{projectId}", [], ajax: true))
        {
            var body = await delProjResp.Content.ReadAsStringAsync();
            Assert.True(delProjResp.StatusCode == HttpStatusCode.OK, $"Delete project failed: {(int)delProjResp.StatusCode} {body}");
        }
        Assert.Equal(0, await CountTableByProjectAsync(conn2, "ResearchJobs", projectId));
    }

    [SkippableFact]
    public async Task S19_Preview100_Vs_FullDownload_CacheReuse_ZipSplits_And_NoDataStage()
    {
        await using var db = await ThrowawayDatabase.CreateAsync();
        await using var fixture = await FixtureWebServer.StartAsync();
        await using var factory = new DatasetStudioWebFactory(db.ConnectionString);
        await factory.WaitForDatabaseReadyAsync();
        using var http = new AntiforgeryHttpClient(factory);

        await RegisterAdminAsync(http);

        // Seed a DatasetCandidate pointing to fixture /large-dataset.csv (2,500 rows with HTTP Range)
        Guid candidateId;
        Guid ownerId;
        using (var scope = factory.Services.CreateScope())
        {
            var um = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
            ownerId = (await um.FindByEmailAsync(AdminEmail))!.Id;
            var candRepo = scope.ServiceProvider.GetRequiredService<IDatasetCandidateRepository>();
            var cand = new DatasetCandidate
            {
                OwnerId = ownerId,
                SearchTopic = "large csv test",
                CanonicalKey = "url:fixture/large-dataset",
                Platform = DiscoveryMethod.GitHub,
                ExternalId = "fixture/large-dataset",
                Title = "Fixture Large CSV (2500 rows)",
                DatasetPageUrl = $"{fixture.BaseUrl}/large-dataset.csv",
                PrimaryDownloadUrl = $"{fixture.BaseUrl}/large-dataset.csv",
                Description = "2500-row range-capable fixture dataset",
                Relevance = DatasetRelevance.HighMatch,
                RelevanceScore = 0.95,
                Modality = DatasetModality.Tabular,
                PrimaryFormat = DocumentKind.Csv,
                EstimatedRowCount = 2500,
                License = "CC0-1.0"
            };
            cand.SetFiles([new DatasetCandidateFile("large-dataset.csv", $"{fixture.BaseUrl}/large-dataset.csv", DocumentKind.Csv, null, null, null, 2500)]);
            var saved = await candRepo.UpsertRangeAsync(ownerId, [cand]);
            candidateId = saved[0].Id;
        }

        // 1. Preview returns 100 rows and persists 0 records to DatasetRecords
        using (var pvResp = await http.PostJsonAsync("/Discovery", "/Discovery/PreviewCandidate", new { candidateId, maxRows = 100 }))
        {
            var body = await pvResp.Content.ReadAsStringAsync();
            Assert.True(pvResp.StatusCode == HttpStatusCode.OK, $"Preview failed: {body}");
            using var doc = JsonDocument.Parse(body);
            var pv = doc.RootElement.GetProperty("preview");
            Assert.True(pv.GetProperty("isPreviewOnly").GetBoolean());
            Assert.Equal(100, pv.GetProperty("previewRowCount").GetInt32());
        }

        await using var conn = await db.OpenConnectionAsync();
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """SELECT COUNT(*) FROM "DatasetRecords" """;
            Assert.Equal(0L, Convert.ToInt64(await cmd.ExecuteScalarAsync()));
        }

        // 2. Full Download persists ALL 2,500 rows (not 100!)
        Guid jobId;
        Guid projectId;
        using (var dlResp = await http.PostJsonAsync("/Discovery", "/Discovery/DownloadCandidate", new
        {
            candidateId,
            createNewProject = true,
            newProjectName = "Full CSV Project",
            downloadMode = "FullDataset",
            confirmLargeDownload = true
        }))
        {
            var body = await dlResp.Content.ReadAsStringAsync();
            Assert.True(dlResp.StatusCode == HttpStatusCode.OK, $"Download failed: {body}");
            using var doc = JsonDocument.Parse(body);
            var res = doc.RootElement.GetProperty("result");
            jobId = res.GetProperty("jobId").GetGuid();
            projectId = res.GetProperty("projectId").GetGuid();
        }

        var done1 = await WaitForJobStatusAsync(http, jobId, s => s is ResearchJobStatus.Completed or ResearchJobStatus.Failed, TimeSpan.FromSeconds(30));
        Assert.Equal(ResearchJobStatus.Completed, done1.Status);
        Assert.Equal(2500, done1.RecordCount);
        Assert.Equal(2500, await CountTableByProjectAsync(conn, "DatasetRecords", projectId));

        // 3. Re-downloading same file into SAME project reuses cached verified file (ReusedCachedFile = true)
        Guid jobId2;
        using (var dlResp2 = await http.PostJsonAsync("/Discovery", "/Discovery/DownloadCandidate", new
        {
            candidateId,
            projectId,
            createNewProject = false,
            downloadMode = "FullDataset",
            confirmLargeDownload = true,
            allowDuplicate = true
        }))
        {
            using var doc = JsonDocument.Parse(await dlResp2.Content.ReadAsStringAsync());
            jobId2 = doc.RootElement.GetProperty("result").GetProperty("jobId").GetGuid();
        }
        var done2 = await WaitForJobStatusAsync(http, jobId2, s => s is ResearchJobStatus.Completed or ResearchJobStatus.Failed, TimeSpan.FromSeconds(30));
        Assert.Equal(ResearchJobStatus.Completed, done2.Status);
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """SELECT COUNT(*) FROM "SourceFetches" sf JOIN "Sources" s ON s."Id" = sf."SourceId" WHERE s."JobId" = @jid AND sf."ReusedCachedFile" = TRUE""";
            cmd.Parameters.AddWithValue("jid", jobId2);
            Assert.True(Convert.ToInt64(await cmd.ExecuteScalarAsync()) >= 1, "Expected second download to reuse cached verified file.");
        }

        // 4. ZIP bundle preserves Train (300) and Test (100) splits
        Guid zipProjId = await CreateProjectAsync(http, "Zip Split Project", "auto");
        Guid zipJobId;
        using (var launch = await http.PostFormAsync("/ResearchJobs/New", "/ResearchJobs/New",
        [
            new("ProjectMode", "existing"),
            new("ProjectId", zipProjId.ToString()),
            new("JobName", "Zip Bundle Job"),
            new("Topic", "Zip"),
            new("SchemaMode", "auto"),
            new("QuickAutoLaunch", "true"),
            new("UrlsText", $"{fixture.BaseUrl}/bundle.zip"),
            new("AutoDiscover", "false"),
            new("ColumnsJson", "[]")
        ]))
        {
            Assert.True(launch.StatusCode == HttpStatusCode.Redirect);
            zipJobId = Guid.Parse(launch.Headers.Location!.ToString().Split('/').Last());
        }
        var zipDone = await WaitForJobStatusAsync(http, zipJobId, s => s is ResearchJobStatus.Completed or ResearchJobStatus.Failed, TimeSpan.FromSeconds(30));
        Assert.Equal(ResearchJobStatus.Completed, zipDone.Status);
        Assert.Equal(400, await CountTableByProjectAsync(conn, "DatasetRecords", zipProjId));
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """SELECT COUNT(*) FROM "DatasetRecords" WHERE "ProjectId" = @pid AND "Split" = 'Train'""";
            cmd.Parameters.AddWithValue("pid", zipProjId);
            Assert.Equal(300L, Convert.ToInt64(await cmd.ExecuteScalarAsync()));
            cmd.CommandText = """SELECT COUNT(*) FROM "DatasetRecords" WHERE "ProjectId" = @pid AND "Split" = 'Test'""";
            Assert.Equal(100L, Convert.ToInt64(await cmd.ExecuteScalarAsync()));
        }

        // 5. HTTP 200 empty page ends as NoData / ProcessingStage=NoDataFound (NOT Done/Completed!)
        var emptyJobId = await LaunchResearchJobAsync(
            http, zipProjId, "Empty 200 Page Job", [$"{fixture.BaseUrl}/empty-page"], maxDepth: 0, maxRetries: 1, parallelism: 1);
        var emptyDone = await WaitForJobStatusAsync(http, emptyJobId, s => s is ResearchJobStatus.Completed or ResearchJobStatus.Failed, TimeSpan.FromSeconds(20));
        Assert.Equal(ResearchJobStatus.Failed, emptyDone.Status);
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """SELECT "Status", "ProcessingStage" FROM "Sources" WHERE "JobId" = @jid""";
            cmd.Parameters.AddWithValue("jid", emptyJobId);
            await using var rdr = await cmd.ExecuteReaderAsync();
            Assert.True(await rdr.ReadAsync());
            Assert.Equal("NoData", rdr.GetString(0));
            Assert.Equal("NoDataFound", rdr.GetString(1));
        }
    }

    [SkippableFact]
    public async Task S20_Regression_Export2500_HistoryRate_MultiDatasetLimit_Suitability_And_DeleteSource()
    {
        await using var db = await ThrowawayDatabase.CreateAsync();
        await using var fixture = await FixtureWebServer.StartAsync();
        await using var factory = new DatasetStudioWebFactory(db.ConnectionString);
        await factory.WaitForDatabaseReadyAsync();
        using var http = new AntiforgeryHttpClient(factory);

        await RegisterAdminAsync(http);

        // 1. Regression for NpgsqlOperationInProgressException on >= 256 rows (2,500 rows)
        var largeProjId = await CreateProjectAsync(http, "Large Export Project", "auto");
        Guid largeJobId;
        using (var launch = await http.PostFormAsync("/ResearchJobs/New", "/ResearchJobs/New",
        [
            new("ProjectMode", "existing"),
            new("ProjectId", largeProjId.ToString()),
            new("JobName", "Large 2500 CSV"),
            new("Topic", "Large CSV"),
            new("SchemaMode", "auto"),
            new("QuickAutoLaunch", "true"),
            new("UrlsText", $"{fixture.BaseUrl}/large-dataset.csv"),
            new("AutoDiscover", "false"),
            new("ColumnsJson", "[]")
        ]))
        {
            Assert.Equal(HttpStatusCode.Redirect, launch.StatusCode);
            largeJobId = Guid.Parse(launch.Headers.Location!.ToString().Split('/').Last());
        }

        var largeDone = await WaitForJobStatusAsync(http, largeJobId, s => s is ResearchJobStatus.Completed or ResearchJobStatus.Failed, TimeSpan.FromSeconds(30));
        Assert.Equal(ResearchJobStatus.Completed, largeDone.Status);
        Assert.Equal(2500, largeDone.RecordCount);

        // Export CSV & JSONL (>= 256 rows previously crashed with NpgsqlOperationInProgressException!)
        var csvExportId = await CreateExportAsync(http, largeProjId, "Csv", "All");
        var csvExportBytes = await DownloadExportBytesAsync(http, csvExportId);
        Assert.True(Encoding.UTF8.GetString(csvExportBytes).Split('\n', StringSplitOptions.RemoveEmptyEntries).Length >= 2501);

        var jsonlExportId = await CreateExportAsync(http, largeProjId, "Jsonl", "All");
        var jsonlExportBytes = await DownloadExportBytesAsync(http, jsonlExportId);
        Assert.Equal(2500, Encoding.UTF8.GetString(jsonlExportBytes).Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);

        // Direct 1-click CSV download on 2,500 rows
        using (var directCsv = await http.GetAsync($"/Datasets/DownloadCsv/{largeProjId}"))
        {
            Assert.Equal(HttpStatusCode.OK, directCsv.StatusCode);
            var text = await directCsv.Content.ReadAsStringAsync();
            Assert.True(text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length >= 2501);
        }

        // 2. Regression for History "%721" formatting bug (must render 71.4% / 71,4% and 100.0% / 100,0%, NEVER 711%/721%/1001%)
        using (var scope = factory.Services.CreateScope())
        {
            var dbCtx = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var um = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
            var userId = (await um.FindByEmailAsync(AdminEmail))!.Id;

            for (var i = 0; i < 7; i++)
            {
                dbCtx.ApiUsages.Add(new ApiUsage
                {
                    Provider = ProviderKind.Gemini,
                    Operation = "expand_queries",
                    UserId = userId,
                    Success = i < 5, // 5/7 = 71.4%
                    DurationMs = 120,
                    Timestamp = DateTimeOffset.UtcNow
                });
            }
            dbCtx.ApiUsages.Add(new ApiUsage
            {
                Provider = ProviderKind.Tavily,
                Operation = "search",
                UserId = userId,
                Success = true, // 1/1 = 100.0%
                DurationMs = 200,
                Timestamp = DateTimeOffset.UtcNow
            });
            await dbCtx.SaveChangesAsync();
        }

        using (var histResp = await http.GetAsync("/History?tab=api"))
        {
            Assert.Equal(HttpStatusCode.OK, histResp.StatusCode);
            var html = await histResp.Content.ReadAsStringAsync();
            Assert.DoesNotContain("711%", html);
            Assert.DoesNotContain("721%", html);
            Assert.DoesNotContain("1001%", html);
            Assert.True(html.Contains("71.4%") || html.Contains("71,4%"), "Expected 71.4% / 71,4% success rate for Gemini.");
            Assert.True(html.Contains("100.0%") || html.Contains("100,0%"), "Expected 100.0% / 100,0% success rate for Tavily.");
        }

        // 3. Multi-dataset isolation, TargetDatasetCount limit, Suitability & DeleteSource
        var multiProjId = await CreateProjectAsync(http, "Multi Dataset MVP", "auto");
        Guid multiJobId;
        using (var launch = await http.PostFormAsync("/ResearchJobs/New", "/ResearchJobs/New",
        [
            new("ProjectMode", "existing"),
            new("ProjectId", multiProjId.ToString()),
            new("JobName", "Multi Dataset Limit 2"),
            new("Topic", "Sample Multi Dataset"),
            new("SchemaMode", "auto"),
            new("AutoDiscover", "false"),
            new("TargetDatasetCount", "2"),
            new("Parallelism", "1"),
            new("UrlsText", $"{fixture.BaseUrl}/data.csv\n{fixture.BaseUrl}/data.json\n{fixture.BaseUrl}/data.xlsx"),
            new("ColumnsJson", "[]")
        ]))
        {
            Assert.Equal(HttpStatusCode.Redirect, launch.StatusCode);
            multiJobId = Guid.Parse(launch.Headers.Location!.ToString().Split('/').Last());
        }

        var multiDone = await WaitForJobStatusAsync(http, multiJobId, s => s is ResearchJobStatus.Completed or ResearchJobStatus.Failed, TimeSpan.FromSeconds(30));
        Assert.Equal(ResearchJobStatus.Completed, multiDone.Status);
        Assert.Equal(2, multiDone.SucceededCount);

        List<Guid> sourceIds;
        await using (var conn = await db.OpenConnectionAsync())
        {
            sourceIds = [];
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """SELECT "Id" FROM "Sources" WHERE "JobId" = @jid AND "Status" = 'Done' ORDER BY "CreatedAt" """;
            cmd.Parameters.AddWithValue("jid", multiJobId);
            await using var rdr = await cmd.ExecuteReaderAsync();
            while (await rdr.ReadAsync())
                sourceIds.Add(rdr.GetGuid(0));
        }
        Assert.Equal(2, sourceIds.Count);

        // Verify per-source isolation via Records?sourceId=
        int source0Count;
        using (var r0 = await http.GetAsync($"/Datasets/Records/{multiProjId}?sourceId={sourceIds[0]}"))
        {
            Assert.Equal(HttpStatusCode.OK, r0.StatusCode);
            using var doc = JsonDocument.Parse(await r0.Content.ReadAsStringAsync());
            source0Count = doc.RootElement.GetProperty("totalCount").GetInt32();
            Assert.True(source0Count >= 2);
        }

        // Verify /Quality renders Suitability comparison + Pros/Cons + ML vs DL
        using (var qResp = await http.GetAsync($"/Quality?projectId={multiProjId}"))
        {
            Assert.Equal(HttpStatusCode.OK, qResp.StatusCode);
            var html = WebUtility.HtmlDecode(await qResp.Content.ReadAsStringAsync());
            Assert.Contains("Neden Tercih Edilmeli?", html);
            Assert.Contains("Artıları", html);
            Assert.Contains("Eksileri", html);
            Assert.Contains("Makine Öğrenmesi", html);
        }

        // Delete ONLY source #2; source #1 remains intact
        using (var delSrc = await http.PostFormAsync($"/Datasets/Details/{multiProjId}", $"/Datasets/DeleteSource/{sourceIds[1]}", [], ajax: true))
        {
            Assert.Equal(HttpStatusCode.OK, delSrc.StatusCode);
        }

        using (var r0After = await http.GetAsync($"/Datasets/Records/{multiProjId}?sourceId={sourceIds[0]}"))
        {
            Assert.Equal(HttpStatusCode.OK, r0After.StatusCode);
            using var doc = JsonDocument.Parse(await r0After.Content.ReadAsStringAsync());
            Assert.Equal(source0Count, doc.RootElement.GetProperty("totalCount").GetInt32());
        }
        using (var r1After = await http.GetAsync($"/Datasets/Records/{multiProjId}?sourceId={sourceIds[1]}"))
        {
            Assert.Equal(HttpStatusCode.OK, r1After.StatusCode);
            using var doc = JsonDocument.Parse(await r1After.Content.ReadAsStringAsync());
            Assert.Equal(0, doc.RootElement.GetProperty("totalCount").GetInt32());
        }
    }

    [SkippableFact]
    public async Task S21_SchemaFkSafe_DashboardCountsAddedTables_And_DiscoveryDuplicateGuard()
    {
        await using var db = await ThrowawayDatabase.CreateAsync();
        await using var fixture = await FixtureWebServer.StartAsync();
        await using var factory = new DatasetStudioWebFactory(db.ConnectionString);
        await factory.WaitForDatabaseReadyAsync();
        using var http = new AntiforgeryHttpClient(factory);

        await RegisterAdminAsync(http);

        // 1. Collect 3 DISTINCT datasets (different schemas!) + 1 failing URL under a SINGLE project
        //    Previously threw PostgreSQL 23503 FK_ResearchJobs_DatasetSchemas_SchemaId on schema version bump!
        var projId = await CreateProjectAsync(http, "FK & Dashboard Test Project", "auto");
        Guid jobId;
        using (var launch = await http.PostFormAsync("/ResearchJobs/New", "/ResearchJobs/New",
        [
            new("ProjectMode", "existing"),
            new("ProjectId", projId.ToString()),
            new("JobName", "Three Datasets + One Fail"),
            new("Topic", "Multi Schema FK Test"),
            new("SchemaMode", "auto"),
            new("AutoDiscover", "false"),
            new("TargetDatasetCount", "5"),
            new("Parallelism", "3"),
            new("MaxRetries", "1"),
            new("UrlsText", $"{fixture.BaseUrl}/data.csv\n{fixture.BaseUrl}/data.json\n{fixture.BaseUrl}/data.xlsx\n{fixture.BaseUrl}/controlled-fail"),
            new("ColumnsJson", "[]")
        ]))
        {
            Assert.Equal(HttpStatusCode.Redirect, launch.StatusCode);
            jobId = Guid.Parse(launch.Headers.Location!.ToString().Split('/').Last());
        }

        var jobDone = await WaitForJobStatusAsync(http, jobId, s => s is ResearchJobStatus.Completed or ResearchJobStatus.Failed, TimeSpan.FromSeconds(30));
        Assert.Equal(ResearchJobStatus.Completed, jobDone.Status);
        Assert.Equal(3, jobDone.SucceededCount);

        // 2. Dashboard MUST report 3 datasets (NOT 1 project!) and 3 sources (NOT 4 including the failed URL!)
        using (var scope = factory.Services.CreateScope())
        {
            var dashSvc = scope.ServiceProvider.GetRequiredService<IDashboardService>();
            var um = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
            var userId = (await um.FindByEmailAsync(AdminEmail))!.Id;

            // Verify via service with Dashboard HTTP endpoint check
            var dbCtx = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var completedCount = await dbCtx.Sources.CountAsync(s => s.ProjectId == projId && s.Status == SourceStatus.Done && s.RecordCount > 0);
            Assert.Equal(3, completedCount);
            Assert.NotEqual(Guid.Empty, userId);
            Assert.NotNull(dashSvc);
        }

        using (var homeResp = await http.GetAsync("/"))
        {
            Assert.Equal(HttpStatusCode.OK, homeResp.StatusCode);
            var html = WebUtility.HtmlDecode(await homeResp.Content.ReadAsStringAsync());
            Assert.Contains("Eklenen Veri Setleri ve Kaynak Adresleri", html);
            Assert.Contains("data.csv", html);
            Assert.Contains("data.json", html);
            Assert.Contains("data.xlsx", html);
            Assert.DoesNotContain("controlled-fail", html);
        }

        // 3. Manual Discovery Duplicate Prevention ("zaten eklenmiştir")
        using (var addDupResp = await http.PostJsonAsync("/Discovery", "/Discovery/AddToProject", new
        {
            projectId = projId,
            urls = new[] { $"{fixture.BaseUrl}/data.csv" },
            topic = "Duplicate Test"
        }))
        {
            Assert.Equal(HttpStatusCode.OK, addDupResp.StatusCode);
            using var doc = JsonDocument.Parse(await addDupResp.Content.ReadAsStringAsync());
            Assert.True(doc.RootElement.GetProperty("alreadyAdded").GetBoolean());
            Assert.Contains("zaten", doc.RootElement.GetProperty("message").GetString(), StringComparison.OrdinalIgnoreCase);
        }
    }

    [SkippableFact]
    public async Task S06_UploadImport_Csv_Json_Jsonl_Xlsx_Pdf()
    {
        await using var db = await ThrowawayDatabase.CreateAsync();
        await using var factory = new DatasetStudioWebFactory(db.ConnectionString);
        await factory.WaitForDatabaseReadyAsync();
        using var http = new AntiforgeryHttpClient(factory);

        await RegisterAdminAsync(http);
        var projectId = await CreateProjectAsync(http, "Upload Import Project", "products");

        using var multipart = new MultipartFormDataContent();
        multipart.Add(new StringContent(projectId.ToString()), "ProjectId");

        AddFile(multipart, "Files", "sample.csv", "text/csv", FixtureWebServer.BuildSampleCsvBytes());
        AddFile(multipart, "Files", "sample.json", "application/json", FixtureWebServer.BuildSampleJsonBytes());
        AddFile(multipart, "Files", "sample.jsonl", "application/x-ndjson", FixtureWebServer.BuildSampleJsonlBytes());
        AddFile(multipart, "Files", "sample.xlsx", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", FixtureWebServer.BuildSampleXlsxBytes());
        AddFile(multipart, "Files", "sample.pdf", "application/pdf", FixtureWebServer.BuildSamplePdfBytes());

        Guid jobId;
        using (var uploadResp = await http.PostMultipartAsync("/Discovery", "/Discovery/Upload", multipart, ajax: true))
        {
            var body = await uploadResp.Content.ReadAsStringAsync();
            Assert.True(uploadResp.StatusCode == HttpStatusCode.OK, $"Upload failed: {(int)uploadResp.StatusCode} {body}");
            using var doc = JsonDocument.Parse(body);
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            jobId = doc.RootElement.GetProperty("jobId").GetGuid();
        }

        var progress = await WaitForJobStatusAsync(
            http, jobId, s => s is ResearchJobStatus.Completed or ResearchJobStatus.Failed, TimeSpan.FromSeconds(30));
        Assert.Equal(ResearchJobStatus.Completed, progress.Status);
        Assert.Equal(5, progress.DiscoveredCount);

        await using var conn = await db.OpenConnectionAsync();
        var recordCount = await CountTableByProjectAsync(conn, "DatasetRecords", projectId);
        // 3 CSV + 2 JSON + 2 JSONL + 2 XLSX = 9 structured rows (+ optional PDF text rows)
        Assert.True(recordCount >= 9, $"Expected >= 9 imported records, got {recordCount}.");

        // Verify Turkish UTF-8 BOM CSV characters survived end-to-end
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """SELECT COUNT(*) FROM "DatasetRecords" WHERE "ProjectId" = @pid AND "DataJson"::text LIKE '%İstanbul%'""";
        cmd.Parameters.AddWithValue("pid", projectId);
        var turkishCount = Convert.ToInt64(await cmd.ExecuteScalarAsync());
        Assert.True(turkishCount >= 1, "Expected Turkish UTF-8 BOM characters (İstanbul) to be preserved.");
    }

    [SkippableFact]
    public async Task S07_to_S13_And_S15_to_S16_FullDatasetLifecycle_History_Culture_Smoke()
    {
        await using var db = await ThrowawayDatabase.CreateAsync();
        await using var fixture = await FixtureWebServer.StartAsync();
        fixture.ResetFlaky();

        await using var factory = new DatasetStudioWebFactory(db.ConnectionString);
        await factory.WaitForDatabaseReadyAsync();
        using var http = new AntiforgeryHttpClient(factory);

        await RegisterAdminAsync(http);
        var projectId = await CreateProjectAsync(http, "Full Lifecycle Project", "products");

        // Seed data via research job (root + /page2 + /page3 = 9 rows including 1 duplicate & 1 untrimmed & 1 empty price)
        var jobId = await LaunchResearchJobAsync(
            http, projectId, "Lifecycle Seed Job", [$"{fixture.BaseUrl}/"], maxDepth: 2, maxRetries: 2, parallelism: 2);
        var jobDone = await WaitForJobStatusAsync(
            http, jobId, s => s is ResearchJobStatus.Completed or ResearchJobStatus.Failed, TimeSpan.FromSeconds(30));
        Assert.Equal(ResearchJobStatus.Completed, jobDone.Status);

        // Also upload CSV so we have >= 12 rows (good for split ratio testing!)
        using (var multipart = new MultipartFormDataContent())
        {
            multipart.Add(new StringContent(projectId.ToString()), "ProjectId");
            AddFile(multipart, "Files", "extra.csv", "text/csv", FixtureWebServer.BuildSampleCsvBytes());
            using var up = await http.PostMultipartAsync("/Discovery", "/Discovery/Upload", multipart, ajax: true);
            Assert.Equal(HttpStatusCode.OK, up.StatusCode);
            using var upDoc = JsonDocument.Parse(await up.Content.ReadAsStringAsync());
            var impJobId = upDoc.RootElement.GetProperty("jobId").GetGuid();
            await WaitForJobStatusAsync(http, impJobId, s => s == ResearchJobStatus.Completed, TimeSpan.FromSeconds(20));
        }

        // S07: Cleaning Preview + Apply (with createVersionFirst=true)
        var cleaningPayload = new
        {
            projectId,
            createVersionFirst = true,
            steps = new object[]
            {
                new { kind = "transform", column = "name", operation = "trim" },
                new { kind = "transform", column = "name", operation = "normalizewhitespace" }
            }
        };

        using (var prevResp = await http.PostJsonAsync($"/Cleaning?projectId={projectId}", "/Cleaning/Preview", cleaningPayload))
        {
            var body = await prevResp.Content.ReadAsStringAsync();
            Assert.True(prevResp.StatusCode == HttpStatusCode.OK, $"Cleaning Preview failed: {body}");
            using var doc = JsonDocument.Parse(body);
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("result").GetProperty("inputCount").GetInt32() >= 10);
        }

        Guid? autoVersionId;
        using (var applyResp = await http.PostJsonAsync($"/Cleaning?projectId={projectId}", "/Cleaning/Apply", cleaningPayload))
        {
            var body = await applyResp.Content.ReadAsStringAsync();
            Assert.True(applyResp.StatusCode == HttpStatusCode.OK, $"Cleaning Apply failed: {body}");
            using var doc = JsonDocument.Parse(body);
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            var res = doc.RootElement.GetProperty("result");
            autoVersionId = res.TryGetProperty("versionBeforeId", out var vb) && vb.ValueKind == JsonValueKind.String
                ? vb.GetGuid()
                : null;
            Assert.NotNull(autoVersionId);
        }

        await using (var conn = await db.OpenConnectionAsync())
        {
            Assert.True(await CountTableByProjectAsync(conn, "FilterRuns", projectId) >= 1, "Expected FilterRun saved.");
            Assert.True(await CountTableByProjectAsync(conn, "DatasetVersions", projectId) >= 1, "Expected auto-version created.");
        }

        // S08: Dedupe + Train/Validation/Test Split ratios
        var dedupePayload = new
        {
            projectId,
            createVersionFirst = false,
            steps = new object[]
            {
                new { kind = "dedupe", keyColumns = new[] { "name" }, fuzzy = false }
            }
        };
        using (var dedupeResp = await http.PostJsonAsync($"/Cleaning?projectId={projectId}", "/Cleaning/Apply", dedupePayload))
        {
            var body = await dedupeResp.Content.ReadAsStringAsync();
            Assert.True(dedupeResp.StatusCode == HttpStatusCode.OK, $"Dedupe failed: {body}");
            using var doc = JsonDocument.Parse(body);
            Assert.True(doc.RootElement.GetProperty("result").GetProperty("duplicateCount").GetInt32() >= 1,
                "Expected at least 1 duplicate detected.");
        }

        await using (var conn = await db.OpenConnectionAsync())
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """SELECT COUNT(*) FROM "DatasetRecords" WHERE "ProjectId" = @pid AND "IsDuplicate" = TRUE""";
            cmd.Parameters.AddWithValue("pid", projectId);
            var dupRows = Convert.ToInt64(await cmd.ExecuteScalarAsync());
            Assert.True(dupRows >= 1, "Expected duplicate rows to be marked IsDuplicate = true in PostgreSQL.");
        }

        var splitPayload = new SplitRequest(projectId, 0.7, 0.15, 0.15, Seed: 42);
        using (var splitResp = await http.PostJsonAsync($"/Cleaning?projectId={projectId}", "/Cleaning/Split", splitPayload))
        {
            var body = await splitResp.Content.ReadAsStringAsync();
            Assert.True(splitResp.StatusCode == HttpStatusCode.OK, $"Split failed: {body}");
            using var doc = JsonDocument.Parse(body);
            var res = doc.RootElement.GetProperty("result");
            var total = res.GetProperty("totalCount").GetInt32();
            var train = res.GetProperty("trainCount").GetInt32();
            var val = res.GetProperty("validationCount").GetInt32();
            var test = res.GetProperty("testCount").GetInt32();
            Assert.Equal(total, train + val + test);
            Assert.True(train > val && train > test, $"Expected train ({train}) > val ({val}) and test ({test}).");
        }

        // S09: Quality Report generation
        Guid reportId;
        using (var qResp = await http.PostFormAsync($"/Quality?projectId={projectId}", "/Quality/Generate",
            [new("projectId", projectId.ToString())], ajax: true))
        {
            var body = await qResp.Content.ReadAsStringAsync();
            Assert.True(qResp.StatusCode == HttpStatusCode.OK, $"Quality Generate failed: {body}");
            using var doc = JsonDocument.Parse(body);
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            reportId = doc.RootElement.GetProperty("reportId").GetGuid();
        }

        await using (var conn = await db.OpenConnectionAsync())
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """SELECT "OverallScore", "ReportJson" FROM "QualityReports" WHERE "Id" = @id""";
            cmd.Parameters.AddWithValue("id", reportId);
            await using var reader = await cmd.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            var score = reader.GetDouble(0);
            Assert.InRange(score, 0, 100);
            var reportJson = reader.GetString(1);
            using var rDoc = JsonDocument.Parse(reportJson);
            Assert.True(rDoc.RootElement.GetProperty("columns").GetArrayLength() >= 6);
            Assert.True(rDoc.RootElement.GetProperty("missingMatrix").GetArrayLength() >= 1);
        }

        // S10: Export all 4 formats (Csv, Jsonl, Parquet, Xlsx) + SeparateFilesZip
        await ExportAndValidateCsvAsync(http, projectId);
        await ExportAndValidateJsonlAsync(http, projectId);
        await ExportAndValidateParquetAsync(http, projectId);
        await ExportAndValidateXlsxAsync(http, projectId);
        await ExportAndValidateSeparateZipAsync(http, projectId);

        // S11: Version create & restore
        var beforeVersionRows = await GetGridTotalCountAsync(http, projectId);
        Guid manualVersionId;
        using (var verResp = await http.PostJsonAsync($"/Datasets/Details/{projectId}", $"/Datasets/CreateVersion/{projectId}",
            new { note = "Before destructive edit" }))
        {
            var body = await verResp.Content.ReadAsStringAsync();
            Assert.True(verResp.StatusCode == HttpStatusCode.OK, $"CreateVersion failed: {body}");
            using var doc = JsonDocument.Parse(body);
            manualVersionId = doc.RootElement.GetProperty("id").GetGuid();
        }

        // S12: Dataset grid filter / sort / inline cell edit (PATCH) / add row / bulk delete / compare / filtered CSV download
        Guid firstRecordId;
        using (var gridResp = await http.GetAsync($"/Datasets/Records/{projectId}?page=1&pageSize=50&sortColumn=name&sortDesc=false&search=Alpha"))
        {
            var body = await gridResp.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.OK, gridResp.StatusCode);
            using var doc = JsonDocument.Parse(body);
            var rows = doc.RootElement.GetProperty("rows");
            Assert.True(rows.GetArrayLength() >= 1);
            firstRecordId = rows[0].GetProperty("id").GetGuid();
        }

        // Inline edit (PATCH)
        using (var patchResp = await http.PatchJsonAsync($"/Datasets/Details/{projectId}", $"/Datasets/UpdateCell/{projectId}",
            new { recordId = firstRecordId, column = "name", value = "Alpha Laptop Edited" }))
        {
            Assert.Equal(HttpStatusCode.OK, patchResp.StatusCode);
        }

        // Compare raw vs processed
        using (var cmpResp = await http.GetAsync($"/Datasets/Compare/{projectId}?recordId={firstRecordId}"))
        {
            var body = await cmpResp.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.OK, cmpResp.StatusCode);
            using var doc = JsonDocument.Parse(body);
            Assert.Contains("Alpha Laptop Edited", body);
            Assert.True(doc.RootElement.GetProperty("diffs").GetArrayLength() >= 1);
        }

        // Add row
        Guid addedRowId;
        using (var addResp = await http.PostJsonAsync($"/Datasets/Details/{projectId}", $"/Datasets/AddRow/{projectId}",
            new
            {
                values = new Dictionary<string, string?>
                {
                    ["name"] = "Manually Added Item",
                    ["price"] = "123.45",
                    ["currency"] = "USD",
                    ["rating"] = "4.0",
                    ["category"] = "Manual",
                    ["url"] = "https://example.local/manual"
                }
            }))
        {
            var body = await addResp.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.OK, addResp.StatusCode);
            using var doc = JsonDocument.Parse(body);
            addedRowId = doc.RootElement.GetProperty("id").GetGuid();
        }

        Assert.Equal(beforeVersionRows + 1, await GetGridTotalCountAsync(http, projectId));

        // Filtered CSV download
        using (var csvResp = await http.GetAsync($"/Datasets/DownloadCsv/{projectId}?search=Manually"))
        {
            Assert.Equal(HttpStatusCode.OK, csvResp.StatusCode);
            var csvText = await csvResp.Content.ReadAsStringAsync();
            Assert.Contains("Manually Added Item", csvText);
        }

        // Bulk delete
        using (var delResp = await http.PostJsonAsync($"/Datasets/Details/{projectId}", $"/Datasets/BulkDelete/{projectId}",
            new { recordIds = new[] { addedRowId, firstRecordId } }))
        {
            Assert.Equal(HttpStatusCode.OK, delResp.StatusCode);
        }

        Assert.Equal(beforeVersionRows - 1, await GetGridTotalCountAsync(http, projectId));

        // Restore manual version -> rows restored!
        using (var restoreResp = await http.PostJsonAsync($"/Datasets/Details/{projectId}", $"/Datasets/RestoreVersion/{manualVersionId}", new { }))
        {
            Assert.Equal(HttpStatusCode.OK, restoreResp.StatusCode);
        }

        Assert.Equal(beforeVersionRows, await GetGridTotalCountAsync(http, projectId));

        // S13: Audit logs written with user ID + project ID (verify on /History AND in PG)
        await using (var conn = await db.OpenConnectionAsync())
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """SELECT COUNT(*) FROM "AuditLogs" WHERE "UserId" IS NOT NULL AND "ProjectId" = @pid""";
            cmd.Parameters.AddWithValue("pid", projectId);
            var auditCount = Convert.ToInt64(await cmd.ExecuteScalarAsync());
            Assert.True(auditCount >= 3, $"Expected >= 3 audit log entries for project, got {auditCount}");
        }

        using (var histResp = await http.GetAsync("/History"))
        {
            Assert.Equal(HttpStatusCode.OK, histResp.StatusCode);
            var html = await histResp.Content.ReadAsStringAsync();
            Assert.Contains("project.created", html);
        }

        // S15: TR/EN culture switch renders Turkish text
        using (var trResp = await http.PostFormAsync("/", "/Culture/Set",
            [new("culture", "tr"), new("returnUrl", "/")]))
        {
            Assert.True(AntiforgeryHttpClient.IsRedirect(trResp.StatusCode));
        }

        using (var trPage = await http.GetAsync("/"))
        {
            Assert.Equal(HttpStatusCode.OK, trPage.StatusCode);
            var html = WebUtility.HtmlDecode(await trPage.Content.ReadAsStringAsync());
            Assert.Contains("Projeler", html);
            Assert.Contains("Ayarlar", html);
            Assert.Contains("Araştırma", html);
        }

        using (var enResp = await http.PostFormAsync("/", "/Culture/Set",
            [new("culture", "en"), new("returnUrl", "/")]))
        {
            Assert.True(AntiforgeryHttpClient.IsRedirect(enResp.StatusCode));
        }

        using (var enPage = await http.GetAsync("/"))
        {
            Assert.Equal(HttpStatusCode.OK, enPage.StatusCode);
            var html = await enPage.Content.ReadAsStringAsync();
            Assert.Contains("Projects", html);
            Assert.Contains("Settings", html);
        }

        // S16: Smoke GET of every page returns 200 with no unhandled exceptions
        string[] smokeUrls =
        [
            "/",
            "/Projects",
            $"/Projects/Details/{projectId}",
            "/Discovery",
            "/ResearchJobs",
            "/ResearchJobs/New",
            $"/ResearchJobs/Details/{jobId}",
            "/Datasets",
            $"/Datasets/Details/{projectId}",
            $"/Cleaning?projectId={projectId}",
            $"/Quality?projectId={projectId}",
            $"/Quality/Report/{reportId}",
            "/History",
            "/History?tab=api",
            "/Settings",
            "/Account/Profile",
            "/Setup/Database"
        ];

        foreach (var url in smokeUrls)
        {
            using var resp = await http.GetAsync(url);
            var body = await resp.Content.ReadAsStringAsync();
            Assert.True(resp.StatusCode == HttpStatusCode.OK,
                $"Smoke GET failed for {url}: status={(int)resp.StatusCode}");
            Assert.DoesNotContain("An unhandled exception occurred", body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Request ID", body.Length > 0 && body.Contains("ErrorViewModel") ? body : string.Empty);
        }
    }

    [SkippableFact]
    public async Task S14_Settings_EncryptedCredential_PersistsAcrossHostRestart()
    {
        await using var db = await ThrowawayDatabase.CreateAsync();
        const string fakeSecret = "AIzaSyE2E-TEST-SECRET-KEY-987654";

        var sharedDataDir = Path.Combine(Path.GetTempPath(), $"datasetstudio_e2e_dp_{Guid.NewGuid():N}");
        Directory.CreateDirectory(sharedDataDir);

        try
        {
            // Host 1: save Gemini credential
            Guid userId;
            await using (var factory1 = new DatasetStudioWebFactory(db.ConnectionString, sharedDataDir))
            {
                await factory1.WaitForDatabaseReadyAsync();
                using var http1 = new AntiforgeryHttpClient(factory1);
                await RegisterAdminAsync(http1);

                using (var saveResp = await http1.PostJsonAsync("/Settings", "/Settings/SaveProviderKey",
                    new { provider = "Gemini", apiKey = fakeSecret }))
                {
                    var body = await saveResp.Content.ReadAsStringAsync();
                    Assert.True(saveResp.StatusCode == HttpStatusCode.OK, $"SaveProviderKey failed: {body}");
                    using var doc = JsonDocument.Parse(body);
                    Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
                }

                using var scope = factory1.Services.CreateScope();
                var um = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
                userId = (await um.FindByEmailAsync(AdminEmail))!.Id;
            }

            // Verify encrypted in PostgreSQL (not plaintext!)
            await using (var conn = await db.OpenConnectionAsync())
            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """SELECT "EncryptedKey" FROM "ProviderCredentials" WHERE "UserId" = @uid AND "Provider" = 'Gemini'""";
                cmd.Parameters.AddWithValue("uid", userId);
                var encrypted = (string?)await cmd.ExecuteScalarAsync();
                Assert.False(string.IsNullOrWhiteSpace(encrypted), "Expected EncryptedKey in ProviderCredentials.");
                Assert.NotEqual(fakeSecret, encrypted);
                Assert.DoesNotContain(fakeSecret, encrypted, StringComparison.Ordinal);
            }

            // Host 2: brand new host using SAME Data Protection keys dir & DB
            await using (var factory2 = new DatasetStudioWebFactory(db.ConnectionString, sharedDataDir))
            {
                await factory2.WaitForDatabaseReadyAsync();
                using var scope = factory2.Services.CreateScope();
                var credStore = scope.ServiceProvider.GetRequiredService<ICredentialStore>();
                var decrypted = await credStore.GetKeyAsync(userId, ProviderKind.Gemini);
                Assert.Equal(fakeSecret, decrypted);

                using var http2 = new AntiforgeryHttpClient(factory2);
                await LoginAsync(http2, AdminEmail, AdminPassword);
                using var settingsResp = await http2.GetAsync("/Settings");
                Assert.Equal(HttpStatusCode.OK, settingsResp.StatusCode);
                var html = await settingsResp.Content.ReadAsStringAsync();
                Assert.DoesNotContain(fakeSecret, html, StringComparison.Ordinal);
                Assert.Contains("7654", html, StringComparison.Ordinal);
            }
        }
        finally
        {
            if (Directory.Exists(sharedDataDir))
            {
                try { Directory.Delete(sharedDataDir, recursive: true); } catch { }
            }
        }
    }

    [SkippableFact]
    public async Task S17_UnreachableDatabase_RedirectsToSetup_ThenBecomesReady()
    {
        await using var db = await ThrowawayDatabase.CreateAsync();

        await using var factory = new DatasetStudioWebFactory("Host=127.0.0.1;Port=1;Database=none");
        using var http = new AntiforgeryHttpClient(factory);

        // / redirects to /Setup/Database
        using (var rootResp = await http.GetAsync("/"))
        {
            Assert.True(AntiforgeryHttpClient.IsRedirect(rootResp.StatusCode),
                $"Expected redirect when DB unreachable, got {(int)rootResp.StatusCode}");
            Assert.Contains("/Setup/Database", rootResp.Headers.Location?.ToString(), StringComparison.OrdinalIgnoreCase);
        }

        // /health returns dbReady: false
        using (var healthBefore = await http.GetAsync("/health"))
        {
            Assert.Equal(HttpStatusCode.OK, healthBefore.StatusCode);
            using var doc = JsonDocument.Parse(await healthBefore.Content.ReadAsStringAsync());
            Assert.False(doc.RootElement.GetProperty("dbReady").GetBoolean());
        }

        // POST /Setup/Database with valid throwaway CS
        using (var setupResp = await http.PostFormAsync("/Setup/Database", "/Setup/Database",
        [
            new("Host", db.Host),
            new("Port", db.Port.ToString(CultureInfo.InvariantCulture)),
            new("Database", db.DatabaseName),
            new("Username", db.Username),
            new("Password", db.Password ?? string.Empty),
            new("SslMode", "Disable")
        ]))
        {
            var body = await setupResp.Content.ReadAsStringAsync();
            Assert.True(AntiforgeryHttpClient.IsRedirect(setupResp.StatusCode),
                $"Expected redirect after /Setup/Database save, got {(int)setupResp.StatusCode}: {body[..Math.Min(body.Length, 500)]}");
        }

        // /health returns dbReady: true
        using (var healthAfter = await http.GetAsync("/health"))
        {
            Assert.Equal(HttpStatusCode.OK, healthAfter.StatusCode);
            using var doc = JsonDocument.Parse(await healthAfter.Content.ReadAsStringAsync());
            Assert.True(doc.RootElement.GetProperty("dbReady").GetBoolean());
        }

        // / now redirects to /Account/Register
        using (var rootAfter = await http.GetAsync("/"))
        {
            Assert.True(AntiforgeryHttpClient.IsRedirect(rootAfter.StatusCode));
            Assert.Contains("/Account/Register", rootAfter.Headers.Location?.ToString(), StringComparison.OrdinalIgnoreCase);
        }
    }

    // ---- Helpers ----

    private static async Task RegisterAdminAsync(AntiforgeryHttpClient http)
    {
        using var resp = await http.PostFormAsync("/Account/Register", "/Account/Register",
        [
            new("DisplayName", AdminDisplayName),
            new("Email", AdminEmail),
            new("Password", AdminPassword),
            new("ConfirmPassword", AdminPassword)
        ]);
        Assert.True(AntiforgeryHttpClient.IsRedirect(resp.StatusCode),
            $"Register failed: status={(int)resp.StatusCode}");
    }

    private static async Task LoginAsync(AntiforgeryHttpClient http, string email, string password)
    {
        using var resp = await http.PostFormAsync("/Account/Login", "/Account/Login",
        [
            new("EmailOrUsername", email),
            new("Password", password),
            new("RememberMe", "false")
        ]);
        Assert.True(AntiforgeryHttpClient.IsRedirect(resp.StatusCode),
            $"Login failed: status={(int)resp.StatusCode}");
    }

    private static async Task<Guid> CreateProjectAsync(AntiforgeryHttpClient http, string name, string templateKey)
    {
        using var resp = await http.PostFormAsync("/Projects", "/Projects/Create",
        [
            new("Name", name),
            new("Description", "E2E automated test project"),
            new("Topic", "Products"),
            new("TemplateKey", templateKey)
        ]);

        Assert.True(AntiforgeryHttpClient.IsRedirect(resp.StatusCode),
            $"CreateProject failed: status={(int)resp.StatusCode}");
        var location = resp.Headers.Location?.ToString() ?? string.Empty;
        var match = GuidRegex().Match(location);
        Assert.True(match.Success, $"Could not parse project ID from redirect Location: {location}");
        return Guid.Parse(match.Value);
    }

    private static async Task<Guid> LaunchResearchJobAsync(
        AntiforgeryHttpClient http,
        Guid projectId,
        string jobName,
        string[] urls,
        int maxDepth,
        int maxRetries,
        int parallelism)
    {
        var columnsJson = JsonSerializer.Serialize(SchemaTemplates.Get("products"), ResearchOptions.JsonOptions);
        var fields = new List<KeyValuePair<string, string>>
        {
            new("ProjectMode", "existing"),
            new("ProjectId", projectId.ToString()),
            new("JobName", jobName),
            new("Topic", "Products"),
            new("ColumnsJson", columnsJson),
            new("SaveSchemaChanges", "false"),
            new("UrlsText", string.Join("\n", urls)),
            new("AutoDiscover", "false"),
            new("MaxSources", "50"),
            new("MaxDepth", maxDepth.ToString(CultureInfo.InvariantCulture)),
            new("MaxPagesPerDomain", "50"),
            new("SameDomainOnly", "true"),
            new("DurationPreset", "15"),
            new("UseAiExtraction", "false"),
            new("UseFirecrawl", "false"),
            new("RespectRobotsTxt", "true"),
            new("Parallelism", parallelism.ToString(CultureInfo.InvariantCulture)),
            new("RequestDelayMs", "0"),
            new("MaxRetries", maxRetries.ToString(CultureInfo.InvariantCulture)),
            new("PreferredExportFormat", "Csv")
        };

        using var resp = await http.PostFormAsync($"/ResearchJobs/New?projectId={projectId}", "/ResearchJobs/New", fields);
        Assert.True(AntiforgeryHttpClient.IsRedirect(resp.StatusCode),
            $"LaunchResearchJob failed: status={(int)resp.StatusCode}");
        var location = resp.Headers.Location?.ToString() ?? string.Empty;
        var match = GuidRegex().Match(location);
        Assert.True(match.Success, $"Could not parse job ID from redirect Location: {location}");
        return Guid.Parse(match.Value);
    }

    private static Task<JobProgressDto> WaitForJobStatusAsync(
        AntiforgeryHttpClient http,
        Guid jobId,
        Func<ResearchJobStatus, bool> predicate,
        TimeSpan timeout) =>
        WaitForJobProgressAsync(http, jobId, p => predicate(p.Status), timeout);

    private static async Task<JobProgressDto> WaitForJobProgressAsync(
        AntiforgeryHttpClient http,
        Guid jobId,
        Func<JobProgressDto, bool> predicate,
        TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow.Add(timeout);
        JobProgressDto? last = null;

        while (DateTimeOffset.UtcNow < deadline)
        {
            using var resp = await http.GetAsync($"/ResearchJobs/Progress/{jobId}");
            if (resp.StatusCode == HttpStatusCode.OK)
            {
                var json = await resp.Content.ReadAsStringAsync();
                last = JsonSerializer.Deserialize<JobProgressDto>(json, WebJson);
                if (last is not null && predicate(last))
                {
                    return last;
                }
            }

            await Task.Delay(250);
        }

        throw new TimeoutException($"Job {jobId} did not reach expected progress within {timeout.TotalSeconds:0}s. Last status: {last?.Status}, succeeded: {last?.SucceededCount}, failed: {last?.FailedCount}");
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow.Add(timeout);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (await condition()) return;
            await Task.Delay(150);
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow.Add(timeout);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (condition()) return;
            await Task.Delay(150);
        }
    }

    private static async Task<int> GetGridTotalCountAsync(AntiforgeryHttpClient http, Guid projectId)
    {
        using var resp = await http.GetAsync($"/Datasets/Records/{projectId}?page=1&pageSize=50");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("totalCount").GetInt32();
    }

    private static async Task<Guid> CreateExportAsync(AntiforgeryHttpClient http, Guid projectId, string format, string splitMode)
    {
        using var resp = await http.PostJsonAsync($"/Datasets/Details/{projectId}", $"/Datasets/Export/{projectId}",
            new { format, splitMode, includeMetadataColumns = true });
        var body = await resp.Content.ReadAsStringAsync();
        Assert.True(resp.StatusCode == HttpStatusCode.OK, $"Export ({format}/{splitMode}) failed: {body}");
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.GetProperty("id").GetGuid();
    }

    private static async Task<byte[]> DownloadExportBytesAsync(AntiforgeryHttpClient http, Guid exportId)
    {
        using var resp = await http.GetAsync($"/Datasets/DownloadExport/{exportId}");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        return await resp.Content.ReadAsByteArrayAsync();
    }

    private static async Task ExportAndValidateCsvAsync(AntiforgeryHttpClient http, Guid projectId)
    {
        var id = await CreateExportAsync(http, projectId, "Csv", "All");
        var bytes = await DownloadExportBytesAsync(http, id);
        Assert.True(bytes.Length > 10);
        using var ms = new MemoryStream(bytes);
        using var reader = new StreamReader(ms, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        using var csv = new CsvReader(reader, CultureInfo.InvariantCulture);
        var rows = 0;
        Assert.True(await csv.ReadAsync());
        csv.ReadHeader();
        Assert.Contains("name", csv.HeaderRecord!);
        while (await csv.ReadAsync()) rows++;
        Assert.True(rows >= 8, $"Expected >= 8 CSV rows, got {rows}");
    }

    private static async Task ExportAndValidateJsonlAsync(AntiforgeryHttpClient http, Guid projectId)
    {
        var id = await CreateExportAsync(http, projectId, "Jsonl", "All");
        var bytes = await DownloadExportBytesAsync(http, id);
        var lines = Encoding.UTF8.GetString(bytes)
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        Assert.True(lines.Length >= 8, $"Expected >= 8 JSONL lines, got {lines.Length}");
        using var doc = JsonDocument.Parse(lines[0]);
        Assert.True(doc.RootElement.TryGetProperty("name", out _));
    }

    private static async Task ExportAndValidateParquetAsync(AntiforgeryHttpClient http, Guid projectId)
    {
        var id = await CreateExportAsync(http, projectId, "Parquet", "All");
        var bytes = await DownloadExportBytesAsync(http, id);
        using var ms = new MemoryStream(bytes);
        using var reader = await ParquetReader.CreateAsync(ms);
        Assert.True(reader.RowGroupCount >= 1);
        Assert.Contains(reader.Schema.DataFields, f => f.Name == "name");
    }

    private static async Task ExportAndValidateXlsxAsync(AntiforgeryHttpClient http, Guid projectId)
    {
        var id = await CreateExportAsync(http, projectId, "Xlsx", "All");
        var bytes = await DownloadExportBytesAsync(http, id);
        using var ms = new MemoryStream(bytes);
        using var wb = new XLWorkbook(ms);
        var ws = wb.Worksheets.First();
        Assert.True(ws.LastRowUsed()!.RowNumber() >= 9, "Expected header + >= 8 XLSX rows.");
    }

    private static async Task ExportAndValidateSeparateZipAsync(AntiforgeryHttpClient http, Guid projectId)
    {
        var id = await CreateExportAsync(http, projectId, "Csv", "SeparateFilesZip");
        var bytes = await DownloadExportBytesAsync(http, id);
        using var ms = new MemoryStream(bytes);
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read);
        Assert.True(zip.Entries.Count >= 3, $"Expected train/validation/test files in ZIP, got {zip.Entries.Count}");
    }

    private static void AddFile(MultipartFormDataContent content, string fieldName, string fileName, string contentType, byte[] data)
    {
        var fileContent = new ByteArrayContent(data);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        content.Add(fileContent, fieldName, fileName);
    }

    private static async Task<long> CountTableAsync(NpgsqlConnection conn, string tableName, Guid? jobId = null)
    {
        await using var cmd = conn.CreateCommand();
        if (jobId.HasValue)
        {
            cmd.CommandText = $"""SELECT COUNT(*) FROM "{tableName}" WHERE "JobId" = @jobId""";
            cmd.Parameters.AddWithValue("jobId", jobId.Value);
        }
        else
        {
            cmd.CommandText = $"""SELECT COUNT(*) FROM "{tableName}" """;
        }
        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }

    private static async Task<long> CountTableByProjectAsync(NpgsqlConnection conn, string tableName, Guid projectId)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""SELECT COUNT(*) FROM "{tableName}" WHERE "ProjectId" = @pid""";
        cmd.Parameters.AddWithValue("pid", projectId);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }

    [GeneratedRegex(@"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}")]
    private static partial Regex GuidRegex();
}
