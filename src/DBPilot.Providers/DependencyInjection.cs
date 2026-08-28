using DBPilot.Domain.Interfaces;
using DBPilot.Providers.DataTypes;
using Microsoft.Extensions.DependencyInjection;

namespace DBPilot.Providers;

public static class DependencyInjection
{
    public static IServiceCollection AddProviders(this IServiceCollection services)
    {
        services.AddSingleton<IDatabaseProviderFactory, DatabaseProviderFactory>();
        services.AddSingleton<IDataTypeCatalogProvider, JsonDataTypeCatalogProvider>();
        return services;
    }
}
