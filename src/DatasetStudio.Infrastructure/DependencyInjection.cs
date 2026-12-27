using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DatasetStudio.Infrastructure;

public static partial class DependencyInjection
{
    public static IServiceCollection AddInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        AddPersistenceInternal(services, configuration);
        AddConnectorsInternal(services, configuration);
        AddAiAndSearchInternal(services, configuration);
        AddExportersInternal(services, configuration);
        AddResearchEngineInternal(services, configuration);
        return services;
    }

    static partial void AddPersistenceInternal(IServiceCollection services, IConfiguration configuration);
    static partial void AddConnectorsInternal(IServiceCollection services, IConfiguration configuration);
    static partial void AddAiAndSearchInternal(IServiceCollection services, IConfiguration configuration);
    static partial void AddExportersInternal(IServiceCollection services, IConfiguration configuration);
    static partial void AddResearchEngineInternal(IServiceCollection services, IConfiguration configuration);
}
