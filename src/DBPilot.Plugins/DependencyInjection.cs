using Microsoft.Extensions.DependencyInjection;

namespace DBPilot.Plugins;

public static class DependencyInjection
{
    public static IServiceCollection AddPlugins(this IServiceCollection services, string appDataDirectory)
    {
        services.AddSingleton<IPluginRegistry, PluginRegistry>();
        services.AddSingleton(new PluginStateStore(appDataDirectory));
        services.AddSingleton<PluginManager>();
        return services;
    }
}
