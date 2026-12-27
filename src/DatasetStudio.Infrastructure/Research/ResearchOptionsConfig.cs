namespace DatasetStudio.Infrastructure.Research;

public sealed class ResearchOptionsConfig
{
    public const string SectionName = "Research";

    public int MaxConcurrentJobs { get; set; } = 2;
    public int LeaseSeconds { get; set; } = 30;
    public int PollIntervalMs { get; set; } = 2000;
    public bool ResumeInterruptedJobs { get; set; } = true;
    public int? RequestDelayMs { get; set; }
    public int SourceLockSeconds { get; set; } = 120;
    public int FetchTimeoutSeconds { get; set; } = 30;
}
