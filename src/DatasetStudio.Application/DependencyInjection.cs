using FluentValidation;
using Microsoft.Extensions.DependencyInjection;

namespace DatasetStudio.Application;

public static partial class DependencyInjection
{
    public static IServiceCollection AddApplication(this IServiceCollection services)
    {
        services.AddValidatorsFromAssembly(typeof(DependencyInjection).Assembly);
        AddApplicationServicesInternal(services);
        return services;
    }

    static partial void AddApplicationServicesInternal(IServiceCollection services);
}
