using DatasetStudio.Application.Abstractions;
using DatasetStudio.Domain.Entities;
using DatasetStudio.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace DatasetStudio.Infrastructure.Persistence.Repositories;

public sealed class DatasetCandidateRepository : IDatasetCandidateRepository
{
    private readonly AppDbContext _db;

    public DatasetCandidateRepository(AppDbContext db) => _db = db;

    public Task<DatasetCandidate?> GetByIdAsync(Guid id, CancellationToken ct = default)
        => _db.DatasetCandidates.FirstOrDefaultAsync(c => c.Id == id, ct);

    public Task<DatasetCandidate?> GetByCanonicalKeyAsync(Guid ownerId, string canonicalKey, CancellationToken ct = default)
        => _db.DatasetCandidates.FirstOrDefaultAsync(c => c.OwnerId == ownerId && c.CanonicalKey == canonicalKey, ct);

    public async Task<IReadOnlyList<DatasetCandidate>> ListByOwnerAsync(
        Guid ownerId,
        string? topic = null,
        Guid? projectId = null,
        CancellationToken ct = default)
    {
        var q = _db.DatasetCandidates.AsNoTracking().Where(c => c.OwnerId == ownerId);
        if (!string.IsNullOrWhiteSpace(topic))
        {
            var lower = topic.Trim().ToLowerInvariant();
            q = q.Where(c => c.SearchTopic.ToLower().Contains(lower) || c.Title.ToLower().Contains(lower));
        }
        if (projectId.HasValue)
        {
            q = q.Where(c => c.ProjectId == projectId.Value);
        }

        return await q
            .OrderByDescending(c => c.RelevanceScore)
            .ThenByDescending(c => c.UpdatedAt)
            .Take(150)
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<DatasetCandidate>> UpsertRangeAsync(
        Guid ownerId,
        IReadOnlyList<DatasetCandidate> candidates,
        CancellationToken ct = default)
    {
        if (candidates.Count == 0)
            return [];

        var keys = candidates.Select(c => c.CanonicalKey).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var existingRows = await _db.DatasetCandidates
            .Where(c => c.OwnerId == ownerId && keys.Contains(c.CanonicalKey))
            .ToListAsync(ct);
        var existingMap = existingRows.ToDictionary(c => c.CanonicalKey, StringComparer.OrdinalIgnoreCase);

        var now = DateTimeOffset.UtcNow;
        var results = new List<DatasetCandidate>(candidates.Count);

        foreach (var incoming in candidates)
        {
            if (existingMap.TryGetValue(incoming.CanonicalKey, out var existing))
            {
                existing.SearchTopic = incoming.SearchTopic;
                existing.RequestedColumnsJson = incoming.RequestedColumnsJson;
                existing.Title = incoming.Title;
                existing.DatasetPageUrl = incoming.DatasetPageUrl;
                existing.PrimaryDownloadUrl = incoming.PrimaryDownloadUrl;
                if (!string.IsNullOrWhiteSpace(incoming.Description))
                    existing.Description = incoming.Description;
                existing.Relevance = incoming.Relevance;
                existing.RelevanceScore = incoming.RelevanceScore;
                existing.RelevanceReason = incoming.RelevanceReason;
                existing.Modality = incoming.Modality;
                existing.PrimaryFormat = incoming.PrimaryFormat;
                existing.TotalSizeBytes = incoming.TotalSizeBytes ?? existing.TotalSizeBytes;
                existing.EstimatedRowCount = incoming.EstimatedRowCount ?? existing.EstimatedRowCount;
                if (incoming.ColumnCount > 0)
                {
                    existing.ColumnsJson = incoming.ColumnsJson;
                    existing.ColumnCount = incoming.ColumnCount;
                }
                if (!string.IsNullOrWhiteSpace(incoming.FilesJson) && incoming.FilesJson != "[]")
                    existing.FilesJson = incoming.FilesJson;
                if (!string.IsNullOrWhiteSpace(incoming.TagsJson) && incoming.TagsJson != "[]")
                    existing.TagsJson = incoming.TagsJson;
                if (!string.IsNullOrWhiteSpace(incoming.SampleRowsJson) && incoming.SampleRowsJson != "[]")
                    existing.SampleRowsJson = incoming.SampleRowsJson;
                existing.License = incoming.License ?? existing.License;
                existing.RequiresAuth = incoming.RequiresAuth;
                if (incoming.ProjectId.HasValue)
                    existing.ProjectId = incoming.ProjectId;
                existing.UpdatedAt = now;
                // Preserve user's ReviewStatus (Rejected / Completed / Approved) across re-searches!
                if (existing.ReviewStatus == CandidateReviewStatus.Discovered)
                    existing.ReviewStatus = incoming.ReviewStatus;

                results.Add(existing);
            }
            else
            {
                incoming.OwnerId = ownerId;
                incoming.CreatedAt = now;
                incoming.UpdatedAt = now;
                _db.DatasetCandidates.Add(incoming);
                existingMap[incoming.CanonicalKey] = incoming;
                results.Add(incoming);
            }
        }

        await _db.SaveChangesAsync(ct);
        return results;
    }

    public void Update(DatasetCandidate candidate) => _db.DatasetCandidates.Update(candidate);

    public Task<int> DeleteByProjectAsync(Guid projectId, CancellationToken ct = default)
        => _db.DatasetCandidates
            .Where(c => c.ProjectId == projectId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(c => c.ProjectId, (Guid?)null)
                .SetProperty(c => c.LastJobId, (Guid?)null), ct);
}
