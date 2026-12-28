using DatasetStudio.Application.Abstractions;
using DatasetStudio.Application.Dtos;
using DatasetStudio.Domain.Enums;

namespace DatasetStudio.Web.ViewModels;

public sealed class DiscoveryIndexViewModel
{
    public IReadOnlyList<ProviderCredentialStatus> Providers { get; set; } = [];
    public IReadOnlyList<ProjectSummaryDto> Projects { get; set; } = [];
    public IReadOnlyList<DatasetCandidateDto> InitialCandidates { get; set; } = [];
    public bool HasAnySearchProvider => Providers.Any(p => p.IsConfigured);
    public string? InitialTopic { get; set; }
    public Guid? InitialProjectId { get; set; }
    public string InitialTab { get; set; } = "datasets"; // "datasets" | "web" | "files"
    public string? ErrorMessage { get; set; }
}

public sealed class DiscoverySearchRequestModel
{
    public string Topic { get; set; } = string.Empty;
    public Guid? ProjectId { get; set; }
    public int MaxResults { get; set; } = 15;
}

public sealed class DiscoveryCatalogSearchRequestModel
{
    public string Topic { get; set; } = string.Empty;
    public string? RequestedColumnsText { get; set; }
    public Guid? ProjectId { get; set; }
    public int MaxResults { get; set; } = 20;
}

public sealed class DiscoveryPreviewRequestModel
{
    public Guid CandidateId { get; set; }
    public int MaxRows { get; set; } = 100;
}

public sealed class DiscoveryReviewRequestModel
{
    public Guid CandidateId { get; set; }
    public CandidateReviewStatus Status { get; set; }
}

public sealed class DiscoveryWebCollectionRequestModel
{
    public string? Topic { get; set; }
    public string? UrlsText { get; set; }
    public string? RequestedColumnsText { get; set; }
    public Guid? ProjectId { get; set; }
    public bool CreateNewProject { get; set; }
    public string? NewProjectName { get; set; }
    public int MaxDepth { get; set; } = 1;
    public int MaxSources { get; set; } = 25;
    public bool UseAiExtraction { get; set; } = true;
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
