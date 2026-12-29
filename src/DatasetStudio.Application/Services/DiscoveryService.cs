using System.Text.Json;
using DatasetStudio.Application.Abstractions;
using DatasetStudio.Application.Common;
using DatasetStudio.Application.Dtos;
using DatasetStudio.Domain.Entities;
using DatasetStudio.Domain.Enums;
using DatasetStudio.Domain.Rules;
using DatasetStudio.Domain.ValueObjects;

namespace DatasetStudio.Application.Services;

public sealed class DiscoveryService : IDiscoveryService
{
    public const long LargeFileConfirmationThresholdBytes = 50L * 1024 * 1024; // 50 MB

    private readonly ISourceDiscoveryService _discovery;
    private readonly IDatasetPreviewService _previewService;
    private readonly IDatasetCandidateRepository _candidates;
    private readonly IProjectRepository _projects;
    private readonly ISchemaRepository _schemas;
    private readonly ISourceRepository _sources;
    private readonly IResearchJobRepository _jobs;
    private readonly SchemaService _schemaService;
    private readonly IUrlNormalizer _urlNormalizer;
    private readonly ICredentialStore _credentials;
    private readonly IUnitOfWork _uow;
    private readonly ICurrentUser _currentUser;
    private readonly IClock _clock;
    private readonly IAuditLogger _audit;
    private readonly IResearchProgressNotifier _notifier;

    public DiscoveryService(
        ISourceDiscoveryService discovery,
        IDatasetPreviewService previewService,
        IDatasetCandidateRepository candidates,
        IProjectRepository projects,
        ISchemaRepository schemas,
        ISourceRepository sources,
        IResearchJobRepository jobs,
        SchemaService schemaService,
        IUrlNormalizer urlNormalizer,
        ICredentialStore credentials,
        IUnitOfWork uow,
        ICurrentUser currentUser,
        IClock clock,
        IAuditLogger audit,
        IResearchProgressNotifier notifier)
    {
        _discovery = discovery;
        _previewService = previewService;
        _candidates = candidates;
        _projects = projects;
        _schemas = schemas;
        _sources = sources;
        _jobs = jobs;
        _schemaService = schemaService;
        _urlNormalizer = urlNormalizer;
        _credentials = credentials;
        _uow = uow;
        _currentUser = currentUser;
        _clock = clock;
        _audit = audit;
        _notifier = notifier;
    }

    public async Task<Result<DiscoveryResult>> SearchAsync(
        string topic,
        Guid? projectId = null,
        int maxResults = 15,
        CancellationToken ct = default)
    {
        var userResult = ServiceHelpers.RequireUserId(_currentUser);
        if (userResult.IsFailure)
            return Result<DiscoveryResult>.Failure(userResult.ErrorCode!, userResult.ErrorMessage!);

        if (string.IsNullOrWhiteSpace(topic))
            return Result<DiscoveryResult>.Validation(["Topic is required for discovery."]);

        IReadOnlyList<ColumnDefinition>? columns = null;
        if (projectId.HasValue)
        {
            var projResult = await ServiceHelpers.RequireOwnedProjectAsync(_projects, _currentUser, projectId.Value, ct);
            if (projResult.IsFailure)
                return Result<DiscoveryResult>.Failure(projResult.ErrorCode!, projResult.ErrorMessage!);

            var schema = projResult.Value!.CurrentSchemaId.HasValue
                ? await _schemas.GetByIdAsync(projResult.Value.CurrentSchemaId.Value, ct)
                : await _schemas.GetLatestAsync(projectId.Value, ct);
            columns = schema?.GetColumns();
        }

        var clamped = Math.Clamp(maxResults, 1, 50);
        var result = await _discovery.DiscoverAsync(
            topic.Trim(),
            columns,
            clamped,
            new SearchContext(userResult.Value, projectId),
            ct);

        if (result.Candidates is { Count: > 0 })
        {
            var entities = result.Candidates.Select(info => ToEntity(info, userResult.Value, topic.Trim(), projectId, columns?.Select(c => c.Name).ToList() ?? [])).ToList();
            await _candidates.UpsertRangeAsync(userResult.Value, entities, ct);
        }

        return Result<DiscoveryResult>.Success(result);
    }

    public async Task<Result<IReadOnlyList<DatasetCandidateDto>>> SearchCatalogAsync(
        string topic,
        IReadOnlyList<string>? requestedColumns = null,
        Guid? projectId = null,
        int maxResults = 20,
        CancellationToken ct = default)
    {
        var userResult = ServiceHelpers.RequireUserId(_currentUser);
        if (userResult.IsFailure)
            return Result<IReadOnlyList<DatasetCandidateDto>>.Failure(userResult.ErrorCode!, userResult.ErrorMessage!);

        if (string.IsNullOrWhiteSpace(topic))
            return Result<IReadOnlyList<DatasetCandidateDto>>.Validation(["Araştırma konusu zorunludur."]);

        var reqCols = new List<ColumnDefinition>();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (requestedColumns is { Count: > 0 })
        {
            foreach (var raw in requestedColumns.Where(s => !string.IsNullOrWhiteSpace(s)))
            {
                var safe = ColumnNameSanitizer.ToIdentifier(raw, used);
                reqCols.Add(new ColumnDefinition { Name = safe, DisplayName = raw.Trim() });
            }
        }
        else if (projectId.HasValue)
        {
            var projResult = await ServiceHelpers.RequireOwnedProjectAsync(_projects, _currentUser, projectId.Value, ct);
            if (projResult.IsFailure)
                return Result<IReadOnlyList<DatasetCandidateDto>>.Failure(projResult.ErrorCode!, projResult.ErrorMessage!);

            var schema = projResult.Value!.CurrentSchemaId.HasValue
                ? await _schemas.GetByIdAsync(projResult.Value.CurrentSchemaId.Value, ct)
                : await _schemas.GetLatestAsync(projectId.Value, ct);
            if (schema is not null)
                reqCols.AddRange(schema.GetColumns());
        }

        var clamped = Math.Clamp(maxResults <= 0 ? 20 : maxResults, 1, 50);
        var discovered = await _discovery.DiscoverCatalogAsync(
            topic.Trim(),
            reqCols,
            clamped,
            new SearchContext(userResult.Value, projectId),
            ct);

        var requestedNames = reqCols.Select(c => c.DisplayName).ToList();
        var entities = discovered
            .Select(info => ToEntity(info, userResult.Value, topic.Trim(), projectId, requestedNames))
            .ToList();

        var saved = await _candidates.UpsertRangeAsync(userResult.Value, entities, ct);
        await _audit.LogAsync("discovery.catalog_search", "DatasetCandidate", null, projectId,
            new { topic = topic.Trim(), count = saved.Count }, ct);

        return Result<IReadOnlyList<DatasetCandidateDto>>.Success(
            saved.OrderBy(c => c.Relevance switch
            {
                DatasetRelevance.HighMatch => 0,
                DatasetRelevance.PartialMatch => 1,
                _ => 2
            }).ThenByDescending(c => c.RelevanceScore).Select(ToDto).ToList());
    }

    public async Task<Result<IReadOnlyList<DatasetCandidateDto>>> ListCandidatesAsync(
        string? topic = null,
        Guid? projectId = null,
        CancellationToken ct = default)
    {
        var userResult = ServiceHelpers.RequireUserId(_currentUser);
        if (userResult.IsFailure)
            return Result<IReadOnlyList<DatasetCandidateDto>>.Failure(userResult.ErrorCode!, userResult.ErrorMessage!);

        var rows = await _candidates.ListByOwnerAsync(userResult.Value, topic, projectId, ct);
        return Result<IReadOnlyList<DatasetCandidateDto>>.Success(rows.Select(ToDto).ToList());
    }

    public async Task<Result<DatasetPreviewDto>> PreviewCandidateAsync(
        Guid candidateId,
        int maxRows = 100,
        CancellationToken ct = default)
    {
        var userResult = ServiceHelpers.RequireUserId(_currentUser);
        if (userResult.IsFailure)
            return Result<DatasetPreviewDto>.Failure(userResult.ErrorCode!, userResult.ErrorMessage!);

        var candidate = await _candidates.GetByIdAsync(candidateId, ct);
        if (candidate is null)
            return Result<DatasetPreviewDto>.Failure(ErrorCodes.NotFound, "Veri seti adayı bulunamadı.");
        if (candidate.OwnerId != userResult.Value && !_currentUser.IsAdmin)
            return Result<DatasetPreviewDto>.Failure(ErrorCodes.Forbidden, "Bu kaynağa erişim yetkiniz yok.");

        // Strictly read-only preview: NEVER inserts into DatasetRecords or RawRecords!
        var preview = await _previewService.PreviewAsync(candidate, userResult.Value, Math.Clamp(maxRows, 1, 100), ct);

        if (preview.PreviewRowCount > 0 && candidate.ReviewStatus == CandidateReviewStatus.Discovered)
        {
            candidate.ReviewStatus = CandidateReviewStatus.Previewed;
            candidate.UpdatedAt = _clock.UtcNow;
            _candidates.Update(candidate);
            await _uow.SaveChangesAsync(ct);
        }

        return Result<DatasetPreviewDto>.Success(preview);
    }

    public async Task<Result<DatasetCandidateDto>> ReviewCandidateAsync(
        Guid candidateId,
        CandidateReviewStatus status,
        CancellationToken ct = default)
    {
        var userResult = ServiceHelpers.RequireUserId(_currentUser);
        if (userResult.IsFailure)
            return Result<DatasetCandidateDto>.Failure(userResult.ErrorCode!, userResult.ErrorMessage!);

        var candidate = await _candidates.GetByIdAsync(candidateId, ct);
        if (candidate is null)
            return Result<DatasetCandidateDto>.Failure(ErrorCodes.NotFound, "Veri seti adayı bulunamadı.");
        if (candidate.OwnerId != userResult.Value && !_currentUser.IsAdmin)
            return Result<DatasetCandidateDto>.Failure(ErrorCodes.Forbidden, "Bu kaynağa erişim yetkiniz yok.");

        candidate.ReviewStatus = status;
        candidate.UpdatedAt = _clock.UtcNow;
        _candidates.Update(candidate);
        await _uow.SaveChangesAsync(ct);

        await _audit.LogAsync("discovery.candidate_reviewed", "DatasetCandidate", candidate.Id.ToString(), candidate.ProjectId,
            new { status = status.ToString(), title = candidate.Title }, ct);

        return Result<DatasetCandidateDto>.Success(ToDto(candidate));
    }

    public async Task<Result<StartCandidateDownloadResult>> StartCandidateDownloadAsync(
        StartCandidateDownloadRequest request,
        CancellationToken ct = default)
    {
        var userResult = ServiceHelpers.RequireUserId(_currentUser);
        if (userResult.IsFailure)
            return Result<StartCandidateDownloadResult>.Failure(userResult.ErrorCode!, userResult.ErrorMessage!);

        var candidate = await _candidates.GetByIdAsync(request.CandidateId, ct);
        if (candidate is null)
            return Result<StartCandidateDownloadResult>.Failure(ErrorCodes.NotFound, "Veri seti adayı bulunamadı.");
        if (candidate.OwnerId != userResult.Value && !_currentUser.IsAdmin)
            return Result<StartCandidateDownloadResult>.Failure(ErrorCodes.Forbidden, "Bu kaynağa erişim yetkiniz yok.");

        if (request.DownloadMode == DatasetDownloadMode.PreviewOnly)
            return Result<StartCandidateDownloadResult>.Validation(["Önizleme modu tam veri seti olarak indirilemez."]);

        // Check Kaggle credentials if platform requires auth
        if (candidate.Platform == DiscoveryMethod.Kaggle && candidate.RequiresAuth)
        {
            var kaggleKey = await _credentials.GetKeyAsync(userResult.Value, ProviderKind.Kaggle, ct);
            if (string.IsNullOrWhiteSpace(kaggleKey))
            {
                return Result<StartCandidateDownloadResult>.Success(new StartCandidateDownloadResult(
                    Started: false,
                    RequiresLargeFileConfirmation: false,
                    RequiresProviderAuth: true,
                    MissingProvider: ProviderKind.Kaggle,
                    TotalBytes: candidate.TotalSizeBytes ?? 0,
                    FileCount: candidate.GetFiles().Count,
                    JobId: null,
                    ProjectId: null,
                    RedirectUrl: "/Settings",
                    Message: "Bu Kaggle veri setini indirmek için Ayarlar sayfasından Kaggle API anahtarınızı ekleyin."));
            }
        }

        var allFiles = candidate.GetFiles();
        List<DatasetCandidateFile> chosenFiles;
        if (request.DownloadMode == DatasetDownloadMode.SelectedFiles && request.SelectedFileUrls is { Count: > 0 })
        {
            var selectedSet = new HashSet<string>(request.SelectedFileUrls, StringComparer.OrdinalIgnoreCase);
            chosenFiles = allFiles.Where(f => selectedSet.Contains(f.DownloadUrl)).ToList();
        }
        else
        {
            chosenFiles = allFiles.ToList();
        }

        if (chosenFiles.Count == 0 && !string.IsNullOrWhiteSpace(candidate.PrimaryDownloadUrl))
        {
            chosenFiles.Add(new DatasetCandidateFile(
                Path.GetFileName(candidate.PrimaryDownloadUrl),
                candidate.PrimaryDownloadUrl,
                candidate.PrimaryFormat,
                null,
                candidate.TotalSizeBytes));
        }

        if (chosenFiles.Count == 0)
            return Result<StartCandidateDownloadResult>.Validation(["Bu veri setinde indirilebilir veri dosyası bulunamadı."]);

        var totalBytes = chosenFiles.Sum(f => f.SizeBytes ?? 0);
        if (totalBytes <= 0 && request.DownloadMode == DatasetDownloadMode.FullDataset)
            totalBytes = candidate.TotalSizeBytes ?? 0;

        if (totalBytes > LargeFileConfirmationThresholdBytes && !request.ConfirmLargeDownload)
        {
            return Result<StartCandidateDownloadResult>.Success(new StartCandidateDownloadResult(
                Started: false,
                RequiresLargeFileConfirmation: true,
                RequiresProviderAuth: false,
                MissingProvider: null,
                TotalBytes: totalBytes,
                FileCount: chosenFiles.Count,
                JobId: null,
                ProjectId: null,
                RedirectUrl: null,
                Message: $"Toplam indirme boyutu {totalBytes / 1024.0 / 1024.0:0.0} MB ({chosenFiles.Count} dosya). İndirmeyi onaylıyor musunuz?"));
        }

        // Duplicate prevention: if adding to an existing project, check whether this dataset/URL is already added!
        if (!request.CreateNewProject && request.ProjectId.HasValue && request.ProjectId.Value != Guid.Empty && !request.AllowDuplicate)
        {
            var ownedCheck = await ServiceHelpers.RequireOwnedProjectAsync(_projects, _currentUser, request.ProjectId.Value, ct);
            if (ownedCheck.IsFailure)
                return Result<StartCandidateDownloadResult>.Failure(ownedCheck.ErrorCode!, ownedCheck.ErrorMessage!);

            var normalizedUrls = chosenFiles
                .Select(f => _urlNormalizer.TryNormalize(f.DownloadUrl, out var n, out _) ? n : f.DownloadUrl.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var existing = await _sources.FindExistingInProjectAsync(ownedCheck.Value!.Id, candidate.Id, normalizedUrls, ct);
            if (existing is not null)
            {
                return Result<StartCandidateDownloadResult>.Success(new StartCandidateDownloadResult(
                    Started: false,
                    RequiresLargeFileConfirmation: false,
                    RequiresProviderAuth: false,
                    MissingProvider: null,
                    TotalBytes: totalBytes,
                    FileCount: chosenFiles.Count,
                    JobId: existing.JobId,
                    ProjectId: ownedCheck.Value.Id,
                    RedirectUrl: $"/Datasets/Details/{ownedCheck.Value.Id}?sourceId={existing.Id}",
                    Message: $"\"{candidate.Title}\" veri seti \"{ownedCheck.Value.Name}\" projesine zaten eklenmiştir.",
                    AlreadyAdded: true));
            }
        }

        // Resolve or create target project + persist DatasetSchema atomically BEFORE creating ResearchJob
        Project project = null!;
        DatasetSchema schema = null!;
        ResearchJob job = null!;
        Result<StartCandidateDownloadResult>? earlyError = null;

        await _uow.ExecuteInTransactionAsync(async innerCt =>
        {
            if (request.CreateNewProject || !request.ProjectId.HasValue || request.ProjectId.Value == Guid.Empty)
            {
                var now = _clock.UtcNow;
                var projName = !string.IsNullOrWhiteSpace(request.NewProjectName)
                    ? request.NewProjectName.Trim()
                    : candidate.Title.Length > 180 ? candidate.Title[..180] : candidate.Title;

                project = new Project
                {
                    Name = projName,
                    Description = $"{candidate.Platform} açık veri seti ({candidate.ExternalId})",
                    Topic = candidate.SearchTopic,
                    OwnerId = userResult.Value,
                    CreatedAt = now,
                    UpdatedAt = now
                };
                await _projects.AddAsync(project, innerCt);
                await _uow.SaveChangesAsync(innerCt);

                schema = new DatasetSchema
                {
                    ProjectId = project.Id,
                    Version = 1,
                    CreatedAt = now
                };
                schema.SetColumns(request.TargetColumns is { Count: > 0 } ? request.TargetColumns : []);
                await _schemas.AddAsync(schema, innerCt);
                await _uow.SaveChangesAsync(innerCt);

                project.CurrentSchemaId = schema.Id;
                _projects.Update(project);
                await _uow.SaveChangesAsync(innerCt);
            }
            else
            {
                var owned = await ServiceHelpers.RequireOwnedProjectAsync(_projects, _currentUser, request.ProjectId.Value, innerCt);
                if (owned.IsFailure)
                {
                    earlyError = Result<StartCandidateDownloadResult>.Failure(owned.ErrorCode!, owned.ErrorMessage!);
                    return;
                }
                project = owned.Value!;
                schema = await _schemaService.EnsureSchemaExistsAsync(project, innerCt);
            }

            // Verify SchemaId exists in DatasetSchemas before inserting ResearchJob (prevents FK 23503)
            Guid? verifiedSchemaId = schema.Id != Guid.Empty && await _schemas.ExistsAsync(schema.Id, project.Id, innerCt)
                ? schema.Id
                : null;

            var splitMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in chosenFiles)
            {
                if (!string.IsNullOrWhiteSpace(f.Split))
                    splitMap[f.DownloadUrl] = f.Split;
            }

            var options = new ResearchOptions
            {
                Urls = chosenFiles.Select(f => f.DownloadUrl).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                AutoDiscover = false,
                AutoSchema = schema.GetColumns().Count == 0,
                TargetDatasetCount = 0,
                CollectionMode = CollectionMode.ReadyDatasets,
                DownloadMode = request.DownloadMode,
                DatasetCandidateId = candidate.Id,
                SelectedFileUrls = request.DownloadMode == DatasetDownloadMode.SelectedFiles
                    ? chosenFiles.Select(f => f.DownloadUrl).ToList()
                    : [],
                FileSplitMap = splitMap,
                ConfirmLargeDownload = request.ConfirmLargeDownload,
                MaxSources = Math.Max(chosenFiles.Count, 10),
                MaxDepth = 0, // NEVER crawl HTML links for ready dataset downloads!
                UseAiExtraction = false,
                RespectRobotsTxt = false,
                Parallelism = Math.Clamp(chosenFiles.Count, 1, 3),
                RequestDelayMs = 150
            };

            job = new ResearchJob
            {
                ProjectId = project.Id,
                SchemaId = verifiedSchemaId,
                Name = request.DownloadMode == DatasetDownloadMode.SelectedFiles
                    ? $"{candidate.Title} ({chosenFiles.Count} dosya)"
                    : $"{candidate.Title} (Tam İndirme)",
                Topic = candidate.SearchTopic,
                Kind = JobKind.DatasetDownload,
                Status = ResearchJobStatus.Queued,
                CreatedById = userResult.Value,
                CreatedAt = _clock.UtcNow
            };
            job.SetOptions(options);
            await _jobs.AddAsync(job, innerCt);

            candidate.ProjectId = project.Id;
            candidate.LastJobId = job.Id;
            candidate.ReviewStatus = CandidateReviewStatus.Downloading;
            candidate.ProcessingStage = SourceProcessingStage.Discovered;
            candidate.UpdatedAt = _clock.UtcNow;
            _candidates.Update(candidate);
            await _uow.SaveChangesAsync(innerCt);
        }, ct);

        if (earlyError is not null)
            return earlyError;

        await _audit.LogAsync("discovery.dataset_download_started", "ResearchJob", job.Id.ToString(), project.Id,
            new { candidateId = candidate.Id, mode = request.DownloadMode.ToString(), files = chosenFiles.Count, totalBytes }, ct);
        await _notifier.DashboardChangedAsync(project.OwnerId, ct);

        return Result<StartCandidateDownloadResult>.Success(new StartCandidateDownloadResult(
            Started: true,
            RequiresLargeFileConfirmation: false,
            RequiresProviderAuth: false,
            MissingProvider: null,
            TotalBytes: totalBytes,
            FileCount: chosenFiles.Count,
            JobId: job.Id,
            ProjectId: project.Id,
            RedirectUrl: $"/ResearchJobs/Details/{job.Id}",
            Message: $"{candidate.Title} indirme görevi kuyruğa alındı ({chosenFiles.Count} dosya)."));
    }

    public async Task<Result<IReadOnlyList<ProviderCredentialStatus>>> GetSearchProviderStatusAsync(CancellationToken ct = default)
    {
        var userResult = ServiceHelpers.RequireUserId(_currentUser);
        if (userResult.IsFailure)
            return Result<IReadOnlyList<ProviderCredentialStatus>>.Failure(userResult.ErrorCode!, userResult.ErrorMessage!);

        var all = await _credentials.GetStatusAsync(userResult.Value, ct);
        return Result<IReadOnlyList<ProviderCredentialStatus>>.Success(all);
    }

    private static DatasetCandidate ToEntity(
        DatasetCandidateInfo info,
        Guid ownerId,
        string topic,
        Guid? projectId,
        IReadOnlyList<string> requestedCols)
    {
        var entity = new DatasetCandidate
        {
            OwnerId = ownerId,
            ProjectId = projectId,
            SearchTopic = topic.Length > 500 ? topic[..500] : topic,
            CanonicalKey = info.CanonicalKey.Length > 512 ? info.CanonicalKey[..512] : info.CanonicalKey,
            Platform = info.Platform,
            ExternalId = info.ExternalId.Length > 512 ? info.ExternalId[..512] : info.ExternalId,
            Title = info.Title.Length > 500 ? info.Title[..500] : info.Title,
            DatasetPageUrl = info.DatasetPageUrl.Length > 2048 ? info.DatasetPageUrl[..2048] : info.DatasetPageUrl,
            PrimaryDownloadUrl = info.PrimaryDownloadUrl is { Length: > 2048 } ? info.PrimaryDownloadUrl[..2048] : info.PrimaryDownloadUrl,
            Description = info.Description is { Length: > 8000 } ? info.Description[..8000] : info.Description,
            Relevance = info.Relevance,
            RelevanceScore = info.RelevanceScore,
            RelevanceReason = info.RelevanceReason is { Length: > 1000 } ? info.RelevanceReason[..1000] : info.RelevanceReason,
            Modality = info.Modality,
            PrimaryFormat = info.PrimaryFormat,
            TotalSizeBytes = info.TotalSizeBytes,
            EstimatedRowCount = info.EstimatedRowCount,
            License = info.License is { Length: > 128 } ? info.License[..128] : info.License,
            RequiresAuth = info.RequiresAuth
        };
        entity.SetColumns(info.Columns);
        entity.SetFiles(info.Files);
        entity.SetTags(info.Tags);
        entity.SetRequestedColumns(requestedCols);
        entity.SetSampleRows(info.SampleRows);
        return entity;
    }

    public static DatasetCandidateDto ToDto(DatasetCandidate c) => new(
        c.Id,
        c.CanonicalKey,
        c.Platform,
        c.ExternalId,
        c.Title,
        c.DatasetPageUrl,
        c.PrimaryDownloadUrl,
        c.Description,
        c.Relevance,
        c.RelevanceScore,
        c.RelevanceReason,
        c.Modality,
        c.PrimaryFormat,
        c.TotalSizeBytes,
        c.EstimatedRowCount,
        c.ColumnCount,
        c.GetColumns(),
        c.GetFiles(),
        c.GetTags(),
        c.GetSampleRows(),
        c.License,
        c.RequiresAuth,
        c.ReviewStatus,
        c.ProcessingStage,
        c.ImportedRecordCount,
        c.VerifiedRowCount,
        c.ProjectId,
        c.LastJobId,
        c.LastError);
}
