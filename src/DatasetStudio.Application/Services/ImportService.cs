using System.Security.Cryptography;
using DatasetStudio.Application.Abstractions;
using DatasetStudio.Application.Common;
using DatasetStudio.Application.Dtos;
using DatasetStudio.Domain.Entities;
using DatasetStudio.Domain.Enums;
using DatasetStudio.Domain.ValueObjects;

namespace DatasetStudio.Application.Services;

public sealed class ImportService : IImportService
{
    private readonly IProjectRepository _projects;
    private readonly IResearchJobRepository _jobs;
    private readonly ISourceRepository _sources;
    private readonly IJobEventRepository _events;
    private readonly SchemaService _schemaService;
    private readonly IFileStorage _storage;
    private readonly IDocumentTypeDetector _detector;
    private readonly IUnitOfWork _uow;
    private readonly ICurrentUser _currentUser;
    private readonly IClock _clock;
    private readonly IAuditLogger _audit;
    private readonly IResearchProgressNotifier _notifier;

    public ImportService(
        IProjectRepository projects,
        IResearchJobRepository jobs,
        ISourceRepository sources,
        IJobEventRepository events,
        SchemaService schemaService,
        IFileStorage storage,
        IDocumentTypeDetector detector,
        IUnitOfWork uow,
        ICurrentUser currentUser,
        IClock clock,
        IAuditLogger audit,
        IResearchProgressNotifier notifier)
    {
        _projects = projects;
        _jobs = jobs;
        _sources = sources;
        _events = events;
        _schemaService = schemaService;
        _storage = storage;
        _detector = detector;
        _uow = uow;
        _currentUser = currentUser;
        _clock = clock;
        _audit = audit;
        _notifier = notifier;
    }

    public async Task<Result<ResearchJobSummaryDto>> CreateImportJobAsync(
        Guid projectId,
        IReadOnlyList<UploadedFileItem> files,
        CancellationToken ct = default)
    {
        var projResult = await ServiceHelpers.RequireOwnedProjectAsync(_projects, _currentUser, projectId, ct);
        if (projResult.IsFailure)
            return Result<ResearchJobSummaryDto>.Failure(projResult.ErrorCode!, projResult.ErrorMessage!);

        if (files is null || files.Count == 0)
            return Result<ResearchJobSummaryDto>.Validation(["Please upload at least one file."]);

        var project = projResult.Value!;
        var userId = _currentUser.UserId!.Value;
        var schema = await _schemaService.EnsureSchemaExistsAsync(project, ct);

        var now = _clock.UtcNow;
        var job = new ResearchJob
        {
            ProjectId = project.Id,
            SchemaId = schema.Id,
            Name = $"Import ({files.Count} file{(files.Count == 1 ? "" : "s")})",
            Topic = project.Topic,
            Kind = JobKind.Import,
            Status = ResearchJobStatus.Paused, // Held until all upload sources & fetches are persisted
            RequestedAction = RequestedAction.None,
            CreatedById = userId,
            IsSeeded = true,
            DiscoveredCount = files.Count,
            CreatedAt = now
        };
        job.SetOptions(new ResearchOptions
        {
            AutoDiscover = false,
            MaxDepth = 0,
            Parallelism = Math.Min(4, files.Count),
            RequestDelayMs = 0,
            UseAiExtraction = false,
            AllowedFormats =
            [
                DocumentKind.Html, DocumentKind.Csv, DocumentKind.Json,
                DocumentKind.Jsonl, DocumentKind.Xlsx, DocumentKind.Pdf, DocumentKind.Text
            ]
        });

        await _jobs.AddAsync(job, ct);
        await _uow.SaveChangesAsync(ct);

        var index = 0;
        foreach (var file in files)
        {
            index++;
            var safeName = ServiceHelpers.SanitizeFileName(file.FileName);
            using var ms = new MemoryStream();
            await file.Content.CopyToAsync(ms, ct);
            var bytes = ms.ToArray();
            var sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));

            var relativeName = $"{project.Id:N}/{job.Id:N}-{index}-{safeName}";
            ms.Position = 0;
            var storagePath = await _storage.SaveAsync(StorageCategories.Uploads, relativeName, ms, ct);

            var kind = _detector.Detect(safeName, file.ContentType, bytes.AsSpan(0, Math.Min(bytes.Length, 4096)));

            var source = new Source
            {
                ProjectId = project.Id,
                JobId = job.Id,
                Url = $"upload://{safeName}",
                NormalizedUrl = $"upload://{job.Id:N}/{index}/{safeName.ToLowerInvariant()}",
                Domain = "upload",
                DiscoveryMethod = DiscoveryMethod.Upload,
                Depth = 0,
                Status = SourceStatus.Pending,
                ContentType = file.ContentType,
                DocumentKind = kind,
                Title = safeName,
                CreatedAt = now
            };

            await _sources.AddIfNewAsync(source, ct);

            var fetch = new SourceFetch
            {
                SourceId = source.Id,
                FetchedAt = now,
                HttpStatus = 200,
                ContentType = file.ContentType,
                ByteSize = bytes.LongLength,
                Sha256 = sha256,
                StoragePath = storagePath,
                DurationMs = 0,
                FetchMethod = FetchMethod.Upload,
                CreatedAt = now
            };
            await _sources.AddFetchAsync(fetch, ct);
        }

        await _events.AddAsync(new JobEvent
        {
            JobId = job.Id,
            Timestamp = now,
            Level = EventLevel.Info,
            Message = $"Queued {files.Count} uploaded file(s) for import."
        }, ct);

        project.UpdatedAt = now;
        _projects.Update(project);
        await _uow.SaveChangesAsync(ct);

        job.Status = ResearchJobStatus.Queued;
        _jobs.Update(job);
        await _uow.SaveChangesAsync(ct);

        await _audit.LogAsync("import.created", "ResearchJob", job.Id.ToString(), project.Id, new
        {
            fileCount = files.Count,
            files = files.Select(f => ServiceHelpers.SanitizeFileName(f.FileName)).ToList()
        }, ct);

        await _notifier.StatusAsync(new JobStatusDto(job.Id, job.ProjectId, job.Status, null, null, now), ct);
        await _notifier.DashboardChangedAsync(project.OwnerId, ct);

        return Result<ResearchJobSummaryDto>.Success(ServiceHelpers.ToSummaryDto(job, project.Name));
    }
}
