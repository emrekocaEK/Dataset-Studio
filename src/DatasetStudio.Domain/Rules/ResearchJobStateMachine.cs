using DatasetStudio.Domain.Enums;

namespace DatasetStudio.Domain.Rules;

public static class ResearchJobStateMachine
{
    private static readonly IReadOnlyDictionary<ResearchJobStatus, HashSet<ResearchJobStatus>> AllowedTransitions =
        new Dictionary<ResearchJobStatus, HashSet<ResearchJobStatus>>
        {
            [ResearchJobStatus.Queued] = [ResearchJobStatus.Running, ResearchJobStatus.Paused, ResearchJobStatus.Stopped],
            [ResearchJobStatus.Running] = [ResearchJobStatus.Paused, ResearchJobStatus.Stopped, ResearchJobStatus.Completed, ResearchJobStatus.Failed, ResearchJobStatus.Queued],
            [ResearchJobStatus.Paused] = [ResearchJobStatus.Queued, ResearchJobStatus.Stopped],
            [ResearchJobStatus.Stopped] = [ResearchJobStatus.Queued],
            [ResearchJobStatus.Completed] = [ResearchJobStatus.Queued],
            [ResearchJobStatus.Failed] = [ResearchJobStatus.Queued]
        };

    public static bool CanTransition(ResearchJobStatus from, ResearchJobStatus to)
        => AllowedTransitions.TryGetValue(from, out var targets) && targets.Contains(to);

    public static void EnsureCanTransition(ResearchJobStatus from, ResearchJobStatus to)
    {
        if (!CanTransition(from, to))
            throw new InvalidOperationException($"Invalid research job transition from {from} to {to}.");
    }

    public static bool IsTerminal(ResearchJobStatus status)
        => status is ResearchJobStatus.Completed or ResearchJobStatus.Stopped or ResearchJobStatus.Failed;

    public static bool IsActive(ResearchJobStatus status)
        => status is ResearchJobStatus.Queued or ResearchJobStatus.Running;
}
