using DatasetStudio.Application.Abstractions;
using DatasetStudio.Application.Dtos;

namespace DatasetStudio.Web.ViewModels;

public sealed class DiscoveryIndexViewModel
{
    public IReadOnlyList<ProviderCredentialStatus> Providers { get; set; } = [];
    public IReadOnlyList<ProjectSummaryDto> Projects { get; set; } = [];
    public bool HasAnySearchProvider => Providers.Any(p => p.IsConfigured);
    public string? InitialTopic { get; set; }
    public Guid? InitialProjectId { get; set; }
    public string? ErrorMessage { get; set; }
}

public sealed class DiscoverySearchRequestModel
{
    public string Topic { get; set; } = string.Empty;
    public Guid? ProjectId { get; set; }
    public int MaxResults { get; set; } = 15;
}

public sealed class DiscoveryAddToProjectRequestModel
{
    public Guid ProjectId { get; set; }
    public string? JobName { get; set; }
    public string? Topic { get; set; }
    public List<string> Urls { get; set; } = [];
}

public sealed class DiscoveryUploadFormModel
{
    public Guid? ProjectId { get; set; }
    public bool CreateNewProject { get; set; }
    public string? NewProjectName { get; set; }
    public string? NewProjectTopic { get; set; }
    public List<IFormFile> Files { get; set; } = [];
}
