using DatasetStudio.Application.Abstractions;
using DatasetStudio.Application.Services;
using Microsoft.Extensions.DependencyInjection;

namespace DatasetStudio.Application;

public static partial class DependencyInjection
{
    static partial void AddApplicationServicesInternal(IServiceCollection services)
    {
        services.AddScoped<SchemaService>();
        services.AddScoped<IProjectService, ProjectService>();
        services.AddScoped<IResearchJobService, ResearchJobService>();
        services.AddScoped<IImportService, ImportService>();
        services.AddScoped<IDiscoveryService, DiscoveryService>();
        services.AddScoped<IDatasetService, DatasetService>();
        services.AddScoped<ICleaningService, CleaningService>();
        services.AddScoped<ISplitService, SplitService>();
        services.AddScoped<IQualityService, QualityService>();
        services.AddScoped<IExportService, ExportService>();
        services.AddScoped<IVersionService, VersionService>();
        services.AddScoped<IDashboardService, DashboardService>();
        services.AddScoped<IHistoryService, HistoryService>();
        services.AddScoped<ISettingsService, SettingsService>();
    }
}
