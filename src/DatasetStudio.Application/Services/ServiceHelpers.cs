using DatasetStudio.Application.Abstractions;
using DatasetStudio.Application.Common;
using DatasetStudio.Application.Dtos;
using DatasetStudio.Domain.Entities;
using DatasetStudio.Domain.Enums;

namespace DatasetStudio.Application.Services;

public static class ServiceHelpers
{
    public static Result<Guid> RequireUserId(ICurrentUser currentUser)
    {
        if (currentUser.UserId is { } id && id != Guid.Empty)
            return Result<Guid>.Success(id);
        return Result<Guid>.Failure(ErrorCodes.Forbidden, "Authentication required.");
    }

    public static async Task<Result<Project>> RequireOwnedProjectAsync(
        IProjectRepository projects,
        ICurrentUser currentUser,
        Guid projectId,
        CancellationToken ct)
    {
        var userResult = RequireUserId(currentUser);
        if (userResult.IsFailure)
            return Result<Project>.Failure(userResult.ErrorCode!, userResult.ErrorMessage!);

        var project = await projects.GetByIdAsync(projectId, ct);
        if (project is null)
            return Result<Project>.Failure(ErrorCodes.NotFound, "Project not found.");

        if (project.OwnerId != userResult.Value && !currentUser.IsAdmin)
            return Result<Project>.Failure(ErrorCodes.Forbidden, "You do not have access to this project.");

        return Result<Project>.Success(project);
    }

    public static double ComputeProgressPercent(ResearchJob job)
    {
        if (job.Status == ResearchJobStatus.Completed)
            return 100.0;

        var options = job.GetOptions();
        if (options.DurationMinutes is > 0 && job.ElapsedSeconds > 0)
        {
            var timePct = Math.Min(99.0, job.ElapsedSeconds / (options.DurationMinutes.Value * 60.0) * 100.0);
            if (job.DiscoveredCount > 0)
            {
                var sourcePct = Math.Min(99.0, (double)job.ProcessedCount / job.DiscoveredCount * 100.0);
                return Math.Round(Math.Max(timePct, sourcePct), 1);
            }
            return Math.Round(timePct, 1);
        }

        if (job.DiscoveredCount <= 0)
            return job.Status == ResearchJobStatus.Queued ? 0.0 : 5.0;

        return Math.Round(Math.Min(99.0, (double)job.ProcessedCount / job.DiscoveredCount * 100.0), 1);
    }

    public static ResearchJobSummaryDto ToSummaryDto(ResearchJob job, string projectName)
    {
        var options = job.GetOptions();
        return new ResearchJobSummaryDto(
            job.Id,
            job.ProjectId,
            projectName,
            job.Name,
            job.Topic,
            job.Kind,
            job.Status,
            job.RequestedAction,
            job.CreatedAt,
            job.StartedAt,
            job.CompletedAt,
            job.ElapsedSeconds,
            options.DurationMinutes,
            job.DiscoveredCount,
            job.ProcessedCount,
            job.SucceededCount,
            job.FailedCount,
            job.RecordCount,
            job.StopReason,
            job.LastError,
            ComputeProgressPercent(job));
    }

    public static JobProgressDto ToProgressDto(ResearchJob job, DateTimeOffset now)
    {
        var options = job.GetOptions();
        return new JobProgressDto(
            job.Id,
            job.ProjectId,
            job.Status,
            job.RequestedAction,
            job.ElapsedSeconds,
            options.DurationMinutes,
            job.DiscoveredCount,
            job.ProcessedCount,
            job.SucceededCount,
            job.FailedCount,
            job.RecordCount,
            ComputeProgressPercent(job),
            now);
    }

    public static AuditLogDto ToAuditDto(AuditLog log) => new(
        log.Id,
        log.UserId,
        log.UserName,
        log.ProjectId,
        log.Action,
        log.EntityType,
        log.EntityId,
        log.DetailsJson,
        log.IpAddress,
        log.Timestamp,
        log.IsSystem);

    public static string SanitizeFileName(string name)
    {
        var fileName = Path.GetFileName(name);
        if (string.IsNullOrWhiteSpace(fileName))
            return "file";
        var invalid = Path.GetInvalidFileNameChars();
        var chars = fileName.Select(c => invalid.Contains(c) ? '_' : c).ToArray();
        var result = new string(chars).Trim();
        return string.IsNullOrWhiteSpace(result) ? "file" : result;
    }

    public static string CsvEscape(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;
        if (value.Contains(',') || value.Contains('"') || value.Contains('\n') || value.Contains('\r'))
            return $"\"{value.Replace("\"", "\"\"")}\"";
        return value;
    }
}
