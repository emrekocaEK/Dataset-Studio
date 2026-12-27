using DatasetStudio.Application.Dtos;
using DatasetStudio.Domain.Enums;

namespace DatasetStudio.Web.ViewModels;

public sealed class ResearchJobsIndexViewModel
{
    public IReadOnlyList<ResearchJobSummaryDto> Jobs { get; init; } = [];
    public IReadOnlyList<ProjectSummaryDto> Projects { get; init; } = [];
    public ResearchJobStatus? SelectedStatus { get; init; }
    public Guid? SelectedProjectId { get; init; }
    public string? ErrorMessage { get; init; }

    public int TotalCount { get; init; }
    public int RunningCount { get; init; }
    public int QueuedCount { get; init; }
    public int PausedCount { get; init; }
    public int CompletedCount { get; init; }
    public int StoppedCount { get; init; }
    public int FailedCount { get; init; }

    public bool HasFilters => SelectedStatus.HasValue || SelectedProjectId.HasValue;

    public static string FormatElapsed(long seconds)
    {
        if (seconds < 0) seconds = 0;
        var ts = TimeSpan.FromSeconds(seconds);
        return ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours:00}:{ts.Minutes:00}:{ts.Seconds:00}"
            : $"{ts.Minutes:00}:{ts.Seconds:00}";
    }
}

public sealed class ResearchJobDetailsViewModel
{
    public ResearchJobSummaryDto? Job { get; init; }
    public IReadOnlyList<JobEventDto> InitialEvents { get; init; } = [];
    public IReadOnlyList<SourceItemDto> InitialSources { get; init; } = [];
    public string? ErrorMessage { get; init; }

    public bool CanPause => Job is not null &&
                            Job.Status is ResearchJobStatus.Queued or ResearchJobStatus.Running;

    public bool CanResume => Job is not null &&
                             Job.Status is ResearchJobStatus.Paused or ResearchJobStatus.Stopped or ResearchJobStatus.Failed;

    public bool CanStop => Job is not null &&
                           Job.Status is ResearchJobStatus.Queued or ResearchJobStatus.Running or ResearchJobStatus.Paused;

    public bool CanRetry => Job is not null &&
                            Job.FailedCount > 0 &&
                            Job.Status is not (ResearchJobStatus.Queued or ResearchJobStatus.Running);

    public bool CanContinue => Job is not null &&
                               Job.Status is ResearchJobStatus.Completed or ResearchJobStatus.Stopped or ResearchJobStatus.Failed or ResearchJobStatus.Paused;

    public bool IsTimeBasedProgress => Job is not null && Job.DurationMinutes is > 0;

    public double InitialRingPercent
    {
        get
        {
            if (Job is null) return 0;
            if (Job.Status == ResearchJobStatus.Completed) return 100;
            if (Job.DurationMinutes is > 0)
            {
                var pct = Job.ElapsedSeconds / (Job.DurationMinutes.Value * 60.0) * 100.0;
                return Math.Clamp(Math.Round(pct, 1), 0, 100);
            }
            if (Job.DiscoveredCount > 0)
            {
                var pct = (double)Job.ProcessedCount / Job.DiscoveredCount * 100.0;
                return Math.Clamp(Math.Round(pct, 1), 0, 100);
            }
            return Math.Clamp(Job.ProgressPercent, 0, 100);
        }
    }

    public static string FormatElapsed(long seconds) => ResearchJobsIndexViewModel.FormatElapsed(seconds);
}
