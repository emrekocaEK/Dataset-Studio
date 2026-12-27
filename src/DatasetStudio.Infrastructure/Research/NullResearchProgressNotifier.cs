using DatasetStudio.Application.Abstractions;
using DatasetStudio.Application.Dtos;

namespace DatasetStudio.Infrastructure.Research;

public sealed class NullResearchProgressNotifier : IResearchProgressNotifier
{
    public Task ProgressAsync(JobProgressDto progress, CancellationToken ct = default) => Task.CompletedTask;
    public Task EventAsync(JobEventDto evt, CancellationToken ct = default) => Task.CompletedTask;
    public Task StatusAsync(JobStatusDto status, CancellationToken ct = default) => Task.CompletedTask;
    public Task DashboardChangedAsync(Guid userId, CancellationToken ct = default) => Task.CompletedTask;
}
