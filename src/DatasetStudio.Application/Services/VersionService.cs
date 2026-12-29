using System.IO.Compression;
using System.Text;
using System.Text.Json;
using DatasetStudio.Application.Abstractions;
using DatasetStudio.Application.Common;
using DatasetStudio.Application.Dtos;
using DatasetStudio.Domain.Entities;
using DatasetStudio.Domain.Enums;
using DatasetStudio.Domain.ValueObjects;

namespace DatasetStudio.Application.Services;

public sealed class VersionService : IVersionService
{
    internal sealed class SnapshotLine
    {
        public Guid Id { get; set; }
        public Guid? RawRecordId { get; set; }
        public string DataJson { get; set; } = "{}";
        public string ContentHash { get; set; } = string.Empty;
        public bool IsDuplicate { get; set; }
        public Guid? DuplicateOfId { get; set; }
        public DataSplit Split { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
    }

    private readonly IProjectRepository _projects;
    private readonly ISchemaRepository _schemas;
    private readonly IDatasetRecordRepository _records;
    private readonly IDatasetVersionRepository _versions;
    private readonly IFileStorage _storage;
    private readonly IUnitOfWork _uow;
    private readonly ICurrentUser _currentUser;
    private readonly IClock _clock;
    private readonly IAuditLogger _audit;

    public VersionService(
        IProjectRepository projects,
        ISchemaRepository schemas,
        IDatasetRecordRepository records,
        IDatasetVersionRepository versions,
        IFileStorage storage,
        IUnitOfWork uow,
        ICurrentUser currentUser,
        IClock clock,
        IAuditLogger audit)
    {
        _projects = projects;
        _schemas = schemas;
        _records = records;
        _versions = versions;
        _storage = storage;
        _uow = uow;
        _currentUser = currentUser;
        _clock = clock;
        _audit = audit;
    }

    public async Task<Result<VersionDto>> CreateVersionAsync(Guid projectId, string? note, CancellationToken ct = default)
    {
        var projResult = await ServiceHelpers.RequireOwnedProjectAsync(_projects, _currentUser, projectId, ct);
        if (projResult.IsFailure)
            return Result<VersionDto>.Failure(projResult.ErrorCode!, projResult.ErrorMessage!);

        var project = projResult.Value!;
        var schema = project.CurrentSchemaId.HasValue
            ? await _schemas.GetByIdAsync(project.CurrentSchemaId.Value, ct)
            : await _schemas.GetLatestAsync(projectId, ct);

        var nextNumber = await _versions.GetNextVersionNumberAsync(projectId, ct);
        var count = 0;

        using var ms = new MemoryStream();
        using (var gzip = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
        using (var writer = new StreamWriter(gzip, new UTF8Encoding(false), leaveOpen: true))
        {
            const int BatchSize = 2000;
            DateTimeOffset? afterCreatedAt = null;
            Guid? afterId = null;

            while (true)
            {
                var batch = await _records.ListBatchAfterAsync(projectId, sourceId: null, split: null, afterCreatedAt, afterId, BatchSize, ct);
                if (batch.Count == 0)
                    break;

                var last = batch[^1];
                afterCreatedAt = last.CreatedAt;
                afterId = last.Id;

                foreach (var r in batch)
                {
                    var line = new SnapshotLine
                    {
                        Id = r.Id,
                        RawRecordId = r.RawRecordId,
                        DataJson = r.DataJson,
                        ContentHash = r.ContentHash,
                        IsDuplicate = r.IsDuplicate,
                        DuplicateOfId = r.DuplicateOfId,
                        Split = r.Split,
                        CreatedAt = r.CreatedAt
                    };
                    await writer.WriteLineAsync(JsonSerializer.Serialize(line, ResearchOptions.JsonOptions));
                    count++;
                }

                if (batch.Count < BatchSize)
                    break;
            }
            await writer.FlushAsync(ct);
        }

        ms.Position = 0;
        var relativeName = $"{projectId:N}/v{nextNumber}.jsonl.gz";
        var path = await _storage.SaveAsync(StorageCategories.Versions, relativeName, ms, ct);

        var version = new DatasetVersion
        {
            ProjectId = projectId,
            Number = nextNumber,
            Note = string.IsNullOrWhiteSpace(note) ? null : note.Trim(),
            RecordCount = count,
            SchemaSnapshotJson = schema?.ColumnsJson ?? "[]",
            SnapshotPath = path,
            CreatedById = _currentUser.UserId!.Value,
            CreatedAt = _clock.UtcNow
        };

        await _versions.AddAsync(version, ct);
        await _uow.SaveChangesAsync(ct);

        await _audit.LogAsync("version.created", "DatasetVersion", version.Id.ToString(), projectId, new
        {
            number = version.Number,
            recordCount = count,
            note = version.Note
        }, ct);

        return Result<VersionDto>.Success(ToDto(version));
    }

    public async Task<Result<IReadOnlyList<VersionDto>>> ListVersionsAsync(Guid projectId, CancellationToken ct = default)
    {
        var projResult = await ServiceHelpers.RequireOwnedProjectAsync(_projects, _currentUser, projectId, ct);
        if (projResult.IsFailure)
            return Result<IReadOnlyList<VersionDto>>.Failure(projResult.ErrorCode!, projResult.ErrorMessage!);

        var list = await _versions.ListByProjectAsync(projectId, ct);
        return Result<IReadOnlyList<VersionDto>>.Success(list.Select(ToDto).ToList());
    }

    public async Task<Result> RestoreVersionAsync(Guid versionId, CancellationToken ct = default)
    {
        var version = await _versions.GetByIdAsync(versionId, ct);
        if (version is null)
            return Result.Failure(ErrorCodes.NotFound, "Dataset version not found.");

        var projResult = await ServiceHelpers.RequireOwnedProjectAsync(_projects, _currentUser, version.ProjectId, ct);
        if (projResult.IsFailure)
            return Result.Failure(projResult.ErrorCode!, projResult.ErrorMessage!);

        if (!_storage.Exists(version.SnapshotPath))
            return Result.Failure(ErrorCodes.NotFound, "Snapshot file is missing on disk.");

        var lines = await ReadSnapshotAsync(_storage.OpenRead(version.SnapshotPath), ct);
        var now = _clock.UtcNow;
        var userId = _currentUser.UserId!.Value;

        var restored = lines.Select(l => new DatasetRecord
        {
            Id = l.Id == Guid.Empty ? Guid.NewGuid() : l.Id,
            ProjectId = version.ProjectId,
            RawRecordId = l.RawRecordId,
            DataJson = l.DataJson,
            ContentHash = l.ContentHash,
            IsDuplicate = l.IsDuplicate,
            DuplicateOfId = l.DuplicateOfId,
            Split = l.Split,
            CreatedAt = l.CreatedAt == default ? now : l.CreatedAt.ToUniversalTime(),
            UpdatedAt = now,
            UpdatedById = userId
        }).ToList();

        await _records.ReplaceAllForProjectAsync(version.ProjectId, restored, ct);

        projResult.Value!.UpdatedAt = now;
        _projects.Update(projResult.Value!);
        await _uow.SaveChangesAsync(ct);

        await _audit.LogAsync("version.restored", "DatasetVersion", version.Id.ToString(), version.ProjectId, new
        {
            number = version.Number,
            recordCount = restored.Count
        }, ct);

        return Result.Success();
    }

    public async Task<Result<(Stream Stream, string FileName, string ContentType)>> OpenVersionAsync(Guid versionId, CancellationToken ct = default)
    {
        var version = await _versions.GetByIdAsync(versionId, ct);
        if (version is null)
            return Result<(Stream, string, string)>.Failure(ErrorCodes.NotFound, "Dataset version not found.");

        var projResult = await ServiceHelpers.RequireOwnedProjectAsync(_projects, _currentUser, version.ProjectId, ct);
        if (projResult.IsFailure)
            return Result<(Stream, string, string)>.Failure(projResult.ErrorCode!, projResult.ErrorMessage!);

        if (!_storage.Exists(version.SnapshotPath))
            return Result<(Stream, string, string)>.Failure(ErrorCodes.NotFound, "Snapshot file is missing on disk.");

        var baseName = ServiceHelpers.SanitizeFileName(projResult.Value!.Name);
        return Result<(Stream, string, string)>.Success((
            _storage.OpenRead(version.SnapshotPath),
            $"{baseName}-v{version.Number}.jsonl.gz",
            "application/gzip"));
    }

    internal static async Task<List<SnapshotLine>> ReadSnapshotAsync(Stream gzStream, CancellationToken ct)
    {
        var result = new List<SnapshotLine>();
        await using (gzStream)
        using (var gzip = new GZipStream(gzStream, CompressionMode.Decompress))
        using (var reader = new StreamReader(gzip, Encoding.UTF8))
        {
            while (await reader.ReadLineAsync(ct) is { } line)
            {
                if (string.IsNullOrWhiteSpace(line))
                    continue;
                var parsed = JsonSerializer.Deserialize<SnapshotLine>(line, ResearchOptions.JsonOptions);
                if (parsed is not null)
                    result.Add(parsed);
            }
        }
        return result;
    }

    private static VersionDto ToDto(DatasetVersion v) => new(
        v.Id,
        v.ProjectId,
        v.Number,
        v.Note,
        v.RecordCount,
        v.CreatedAt);
}
