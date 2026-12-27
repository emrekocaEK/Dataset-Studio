using DatasetStudio.Application.Abstractions;
using DatasetStudio.Infrastructure.Export;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DatasetStudio.Infrastructure;

public static partial class DependencyInjection
{
    static partial void AddExportersInternal(IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<IDatasetExporter, CsvExporter>();
        services.AddSingleton<IDatasetExporter, JsonlExporter>();
        services.AddSingleton<IDatasetExporter, XlsxExporter>();
        services.AddSingleton<IDatasetExporter, ParquetExporter>();
    }
}
