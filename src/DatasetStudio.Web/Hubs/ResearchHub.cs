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

    private readonly IResearchJobRepository _jobs;
    private readonly IProjectRepository _projects;

    public ResearchHub(IResearchJobRepository jobs, IProjectRepository projects)
    {
        _jobs = jobs;
        _projects = projects;
    }

    public static string JobGroup(Guid jobId) => $"job-{jobId}";
    public static string UserGroup(Guid userId) => $"user-{userId}";

    public async Task JoinJob(Guid jobId)
    {
        var userIdRaw = Context.User?.FindFirstValue(ClaimTypes.NameIdentifier);
        if (!Guid.TryParse(userIdRaw, out var userId) || userId == Guid.Empty)
        {
            throw new HubException("Authentication required.");
        }

        var job = await _jobs.GetByIdAsync(jobId, Context.ConnectionAborted);
        if (job is null)
        {
            throw new HubException("Job not found.");
        }

        var isAdmin = Context.User?.IsInRole(AppRoles.Admin) ?? false;
        if (!isAdmin)
        {
            var project = job.Project ?? await _projects.GetByIdAsync(job.ProjectId, Context.ConnectionAborted);
            if (project is null || project.OwnerId != userId)
            {
                throw new HubException("You do not have access to this job.");
            }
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
