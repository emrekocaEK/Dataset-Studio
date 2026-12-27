using DatasetStudio.Application.Abstractions;
using DatasetStudio.Application.Dtos;
using DatasetStudio.Domain.Enums;

namespace DatasetStudio.Web.ViewModels;

public sealed class SettingsIndexViewModel
{
    public IReadOnlyList<ProviderCredentialStatus> Providers { get; set; } = [];
    public ResearchDefaultsDto Defaults { get; set; } = new(200, 1, 3, 500, true, true, true, "gemini-3.5-flash-lite");
    public string Theme { get; set; } = "light";
    public bool IsAdmin { get; set; }
    public ConnectionSummaryViewModel Connection { get; set; } = new();
    public string DataRoot { get; set; } = string.Empty;
    public IReadOnlyList<ApiUsageSummaryDto> ApiUsage30d { get; set; } = [];
    public string? ErrorMessage { get; set; }
}

public sealed class ConnectionSummaryViewModel
{
    public string? Host { get; set; }
    public int? Port { get; set; }
    public string? Database { get; set; }
    public string? Username { get; set; }
    public string? SslMode { get; set; }
    public string Source { get; set; } = "None";
    public bool IsReady { get; set; }
    public string? LastError { get; set; }
}

public sealed class SaveProviderKeyRequest
{
    public ProviderKind Provider { get; set; }
    public string ApiKey { get; set; } = string.Empty;
}

public sealed class RemoveProviderKeyRequest
{
    public ProviderKind Provider { get; set; }
}

public sealed class TestProviderRequest
{
    public ProviderKind Provider { get; set; }
    public string? CandidateKey { get; set; }
}

public sealed class SaveThemeRequest
{
    public string Theme { get; set; } = "light";
}
