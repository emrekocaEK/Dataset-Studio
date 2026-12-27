using DatasetStudio.Infrastructure.Research;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DatasetStudio.Infrastructure;

public static partial class DependencyInjection
{
    static partial void AddResearchEngineInternal(IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<ResearchOptionsConfig>(configuration.GetSection(ResearchOptionsConfig.SectionName));
        services.AddSingleton<ResearchJobRunner>();
        services.AddHostedService<ResearchWorker>();
    }
}
