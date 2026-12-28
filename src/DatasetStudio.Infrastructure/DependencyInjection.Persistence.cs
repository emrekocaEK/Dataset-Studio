using DatasetStudio.Application.Abstractions;
using DatasetStudio.Infrastructure.Audit;
using DatasetStudio.Infrastructure.Configuration;
using DatasetStudio.Infrastructure.Persistence;
using DatasetStudio.Infrastructure.Persistence.Repositories;
using DatasetStudio.Infrastructure.Research;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DatasetStudio.Infrastructure;

public static partial class DependencyInjection
{
    static partial void AddPersistenceInternal(IServiceCollection services, IConfiguration configuration)
    {
        var paths = new AppPaths();
        services.AddSingleton<IAppPaths>(paths);
        services.AddSingleton<IClock, SystemClock>();

        var dp = services.AddDataProtection()
            .PersistKeysToFileSystem(new DirectoryInfo(paths.KeysDir))
            .SetApplicationName("DatasetStudio");
        if (OperatingSystem.IsWindows())
        {
            dp.ProtectKeysWithDpapi();
        }

        services.AddSingleton<ConnectionStringProvider>();
        services.AddSingleton<IConnectionStringProvider>(sp => sp.GetRequiredService<ConnectionStringProvider>());

        services.AddDbContext<AppDbContext>((sp, options) =>
        {
            var conn = sp.GetRequiredService<IConnectionStringProvider>().Current
                       ?? "Host=127.0.0.1;Port=1;Database=none";
            options.UseNpgsql(conn);
        });

        services.AddSingleton<DatabaseInitializer>();
        services.AddSingleton<IDatabaseState>(sp => sp.GetRequiredService<DatabaseInitializer>());
        services.AddHostedService(sp => sp.GetRequiredService<DatabaseInitializer>());

        services.AddScoped<IUnitOfWork, UnitOfWork>();
        services.AddScoped<IProjectRepository, ProjectRepository>();
        services.AddScoped<ISchemaRepository, SchemaRepository>();
        services.AddScoped<IResearchJobRepository, ResearchJobRepository>();
        services.AddScoped<IJobEventRepository, JobEventRepository>();
        services.AddScoped<ISourceRepository, SourceRepository>();
        services.AddScoped<IDatasetCandidateRepository, DatasetCandidateRepository>();
        services.AddScoped<IRawRecordRepository, RawRecordRepository>();
        services.AddScoped<IDatasetRecordRepository, DatasetRecordRepository>();
        services.AddScoped<IFilterRunRepository, FilterRunRepository>();
        services.AddScoped<IQualityReportRepository, QualityReportRepository>();
        services.AddScoped<IDatasetVersionRepository, DatasetVersionRepository>();
        services.AddScoped<IExportRepository, ExportRepository>();
        services.AddScoped<IAuditLogRepository, AuditLogRepository>();
        services.AddScoped<IApiUsageRepository, ApiUsageRepository>();

        services.AddScoped<IAuditLogger, AuditLogger>();
        services.TryAddSingleton<IResearchProgressNotifier, NullResearchProgressNotifier>();
    }
}
