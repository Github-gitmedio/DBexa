using DBPilot.AI.Services;
using DBPilot.Application.AI;
using Microsoft.Extensions.DependencyInjection;

namespace DBPilot.AI;

public static class DependencyInjection
{
    public static IServiceCollection AddAi(this IServiceCollection services, string appDataDirectory)
    {
        services.AddSingleton(new AiSettingsStorageOptions(
            Path.Combine(appDataDirectory, "ai-settings.json")));
        services.AddSingleton(new DbaAgentStorageOptions(
            Path.Combine(appDataDirectory, "ai-agent")));
        services.AddSingleton<IAiAssistantSettingsService, AiAssistantSettingsService>();
        services.AddSingleton<IAiChatClientFactory, OpenAiCompatibleChatClientFactory>();
        services.AddSingleton<IDatabaseAgentTools, DatabaseAgentTools>();
        services.AddSingleton<IDbaAgentStore, DbaAgentFileStore>();
        services.AddSingleton<StructuralAgentSqlValidator>();
        services.AddSingleton<IAgentSqlValidator>(provider =>
            provider.GetRequiredService<StructuralAgentSqlValidator>());
        services.AddSingleton<DbaAgentOrchestrator>();
        services.AddSingleton<ISqlAssistantService, SqlAssistantService>();
        return services;
    }
}
