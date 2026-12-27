using DatasetStudio.Application.Dtos;

namespace DatasetStudio.Web.ViewModels;

public sealed class DashboardViewModel
{
    public DashboardDto? Data { get; init; }
    public string? ErrorMessage { get; init; }
    public bool HasProjects => Data is not null && (Data.TotalDatasets > 0 || Data.RecentProjects.Count > 0);
}
