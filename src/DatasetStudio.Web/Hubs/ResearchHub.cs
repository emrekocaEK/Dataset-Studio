using System.Security.Claims;
using DatasetStudio.Application.Abstractions;
using DatasetStudio.Infrastructure.Identity;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace DatasetStudio.Web.Hubs;

[Authorize]
public sealed class ResearchHub : Hub
{
    public const string AdminsGroup = "admins";

    private readonly IResearchJobService _jobService;

    public ResearchHub(IResearchJobService jobService)
    {
        _jobService = jobService;
    }

    public static string JobGroup(Guid jobId) => $"job-{jobId}";
    public static string UserGroup(Guid userId) => $"user-{userId}";

    public async Task JoinJob(Guid jobId)
    {
        var result = await _jobService.GetAsync(jobId, Context.ConnectionAborted);
        if (result.IsFailure)
        {
            throw new HubException(result.ErrorMessage ?? "Job not found or access denied.");
        }

        await Groups.AddToGroupAsync(Context.ConnectionId, JobGroup(jobId), Context.ConnectionAborted);
    }

    public Task LeaveJob(Guid jobId) =>
        Groups.RemoveFromGroupAsync(Context.ConnectionId, JobGroup(jobId), Context.ConnectionAborted);

    public async Task JoinDashboard()
    {
        var userIdRaw = Context.User?.FindFirstValue(ClaimTypes.NameIdentifier);
        if (Guid.TryParse(userIdRaw, out var userId))
        {
            await Groups.AddToGroupAsync(Context.ConnectionId, UserGroup(userId), Context.ConnectionAborted);
        }

        if (Context.User?.IsInRole(AppRoles.Admin) ?? false)
        {
            await Groups.AddToGroupAsync(Context.ConnectionId, AdminsGroup, Context.ConnectionAborted);
        }
    }
}
