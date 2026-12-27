using DatasetStudio.Application.Abstractions;
using DatasetStudio.Application.Dtos;
using DatasetStudio.Web.Hubs;
using Microsoft.AspNetCore.SignalR;

namespace DatasetStudio.Web.Services;

public sealed class SignalRResearchNotifier : IResearchProgressNotifier
{
    private readonly IHubContext<ResearchHub> _hubContext;

    public SignalRResearchNotifier(IHubContext<ResearchHub> hubContext)
    {
        _hubContext = hubContext;
    }

    public Task ProgressAsync(JobProgressDto progress, CancellationToken ct = default) =>
        _hubContext.Clients.Group(ResearchHub.JobGroup(progress.JobId))
            .SendAsync("progress", progress, ct);

    public Task EventAsync(JobEventDto evt, CancellationToken ct = default) =>
        _hubContext.Clients.Group(ResearchHub.JobGroup(evt.JobId))
            .SendAsync("event", evt, ct);

    public Task StatusAsync(JobStatusDto status, CancellationToken ct = default) =>
        _hubContext.Clients.Group(ResearchHub.JobGroup(status.JobId))
            .SendAsync("status", status, ct);

    public Task DashboardChangedAsync(Guid userId, CancellationToken ct = default) =>
        _hubContext.Clients.Groups(ResearchHub.UserGroup(userId), ResearchHub.AdminsGroup)
            .SendAsync("dashboardChanged", new { userId, timestamp = DateTimeOffset.UtcNow }, ct);
}
