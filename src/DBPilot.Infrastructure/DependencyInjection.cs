using DBPilot.Application.Explorer;
using DBPilot.Application.AI;
using DBPilot.Application.Sql;
using DBPilot.Domain.Entities;
using DBPilot.Domain.Interfaces;
using DBPilot.Infrastructure.Persistence;
using DBPilot.Infrastructure.Repositories;
using DBPilot.Infrastructure.Security;
using DBPilot.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using System.Runtime.Versioning;

namespace DBPilot.Infrastructure;

public static class DependencyInjection
{
    [SupportedOSPlatform("windows")]
    public static IServiceCollection AddInfrastructure(this IServiceCollection services, string sqliteConnectionString)
    {
        services.AddDbContext<DBPilotDbContext>(options => options.UseSqlite(sqliteConnectionString));

        services.AddSingleton<DataProtectionService>();
        services.AddSingleton<ISecretProtectionService>(sp => sp.GetRequiredService<DataProtectionService>());

        services.AddScoped(typeof(IRepository<>), typeof(Repository<>));

        services.AddScoped<IConnectionService, ConnectionService>();
        services.AddScoped<IProjectService, ProjectService>();
        services.AddScoped<IWorkspaceService, WorkspaceService>();
        services.AddScoped<IHistoryService, HistoryService>();
        services.AddScoped<IAutoCompleteService, AutoCompleteService>();
        services.AddScoped<IQueryExecutor, QueryExecutor>();
        services.AddScoped<IQueryPerformanceService, QueryPerformanceService>();
        services.AddScoped<IPostgreSqlEngineeringService, PostgreSqlEngineeringService>();
        services.AddScoped<IQueryDocumentStore, FileQueryDocumentStore>();
        services.AddScoped<ISettingsService, SettingsService>();

        services.AddSingleton<IConnectionSessionManager, ConnectionSessionManager>();
        services.AddSingleton<IAuditLog, Logging.SerilogAuditLog>();

        return services;
    }

    public static async Task EnsureDatabaseCreatedAsync(this IServiceProvider serviceProvider)
    {
        using var scope = serviceProvider.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<DBPilotDbContext>();
        await context.Database.EnsureCreatedAsync();
    }
}
