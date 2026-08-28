using DBPilot.Application.Connections;
using DBPilot.Application.Diagrams;
using DBPilot.Application.Events;
using DBPilot.Application.Explorer;
using DBPilot.Application.Messaging;
using DBPilot.Application.Projects;
using DBPilot.Application.Scripting;
using DBPilot.Application.Sql;
using DBPilot.Application.Workspaces;
using DBPilot.Domain.Entities;
using DBPilot.Shared.Messaging;
using Microsoft.Extensions.DependencyInjection;

namespace DBPilot.Application;

public static class DependencyInjection
{
    public static IServiceCollection AddApplication(this IServiceCollection services)
    {
        services.AddSingleton<ICommandBus, InMemoryCommandBus>();
        services.AddSingleton<IEventBus, InMemoryEventBus>();

        services.AddSingleton<ISqlFormatter, DefaultSqlFormatter>();
        services.AddSingleton<ISqlValidator, DefaultSqlValidator>();
        services.AddSingleton<ITableScriptGenerator, PostgresTableScriptGenerator>();

        // Connections
        services.AddScoped<ICommandHandler<CreateConnectionCommand, DatabaseConnection>, CreateConnectionCommandHandler>();
        services.AddScoped<ICommandHandler<UpdateConnectionCommand, DatabaseConnection>, UpdateConnectionCommandHandler>();
        services.AddScoped<ICommandHandler<DeleteConnectionCommand>, DeleteConnectionCommandHandler>();
        services.AddScoped<ICommandHandler<TestConnectionCommand, bool>, TestConnectionCommandHandler>();
        services.AddScoped<ICommandHandler<ImportConnectionsCommand, IEnumerable<DatabaseConnection>>, ImportConnectionsCommandHandler>();
        services.AddScoped<ICommandHandler<ExportConnectionsCommand, string>, ExportConnectionsCommandHandler>();

        // Sql
        services.AddScoped<ICommandHandler<ExecuteQueryCommand, QueryResult>, ExecuteQueryCommandHandler>();
        services.AddScoped<ICommandHandler<ExecuteScriptCommand, IReadOnlyList<QueryResult>>, ExecuteScriptCommandHandler>();
        services.AddScoped<ICommandHandler<CancelExecutionCommand>, CancelExecutionCommandHandler>();
        services.AddScoped<ICommandHandler<CloseQuerySessionCommand>, CloseQuerySessionCommandHandler>();
        services.AddScoped<ICommandHandler<SaveQueryCommand>, SaveQueryCommandHandler>();
        services.AddScoped<ICommandHandler<LoadQueryCommand, QueryDocument>, LoadQueryCommandHandler>();
        services.AddScoped<ICommandHandler<FormatQueryCommand, string>, FormatQueryCommandHandler>();
        services.AddScoped<ICommandHandler<ValidateSqlCommand, IReadOnlyList<string>>, ValidateSqlCommandHandler>();

        // Explorer
        services.AddScoped<ICommandHandler<LoadServersCommand, IEnumerable<DatabaseServer>>, LoadServersCommandHandler>();
        services.AddScoped<ICommandHandler<LoadDatabasesCommand, IEnumerable<string>>, LoadDatabasesCommandHandler>();
        services.AddScoped<ICommandHandler<LoadSchemasCommand, IEnumerable<string>>, LoadSchemasCommandHandler>();
        services.AddScoped<ICommandHandler<LoadTablesCommand, IEnumerable<TableInfo>>, LoadTablesCommandHandler>();
        services.AddScoped<ICommandHandler<LoadViewsCommand, IEnumerable<ViewInfo>>, LoadViewsCommandHandler>();
        services.AddScoped<ICommandHandler<LoadFunctionsCommand, IEnumerable<FunctionInfo>>, LoadFunctionsCommandHandler>();
        services.AddScoped<ICommandHandler<LoadProceduresCommand, IEnumerable<ProcedureInfo>>, LoadProceduresCommandHandler>();
        services.AddScoped<ICommandHandler<LoadTriggersCommand, IEnumerable<DatabaseTrigger>>, LoadTriggersCommandHandler>();
        services.AddScoped<ICommandHandler<LoadTablePrivilegesCommand, IEnumerable<TablePrivilege>>, LoadTablePrivilegesCommandHandler>();
        services.AddScoped<ICommandHandler<LoadTableDependenciesCommand, IEnumerable<TableDependency>>, LoadTableDependenciesCommandHandler>();
        services.AddScoped<ICommandHandler<LoadMaterializedViewsCommand, IEnumerable<MaterializedViewInfo>>, LoadMaterializedViewsCommandHandler>();
        services.AddScoped<ICommandHandler<LoadSequencesCommand, IEnumerable<SequenceInfo>>, LoadSequencesCommandHandler>();
        services.AddScoped<ICommandHandler<LoadTypesCommand, IEnumerable<UserTypeInfo>>, LoadTypesCommandHandler>();
        services.AddScoped<ICommandHandler<LoadDomainsCommand, IEnumerable<DomainInfo>>, LoadDomainsCommandHandler>();
        services.AddScoped<ICommandHandler<LoadExtensionsCommand, IEnumerable<ExtensionInfo>>, LoadExtensionsCommandHandler>();
        services.AddScoped<ICommandHandler<LoadLanguagesCommand, IEnumerable<LanguageInfo>>, LoadLanguagesCommandHandler>();
        services.AddScoped<ICommandHandler<LoadRolesCommand, IEnumerable<RoleInfo>>, LoadRolesCommandHandler>();
        services.AddScoped<ICommandHandler<LoadUsersCommand, IEnumerable<RoleInfo>>, LoadUsersCommandHandler>();
        services.AddScoped<ICommandHandler<LoadIndexesCommand, IEnumerable<DatabaseIndexInfo>>, LoadIndexesCommandHandler>();
        services.AddScoped<ICommandHandler<LoadPartitionsCommand, IEnumerable<TablePartitionInfo>>, LoadPartitionsCommandHandler>();
        services.AddScoped<ICommandHandler<LoadPoliciesCommand, IEnumerable<RowSecurityPolicyInfo>>, LoadPoliciesCommandHandler>();
        services.AddScoped<ICommandHandler<LoadObjectDefinitionCommand, DatabaseObjectDefinition?>, LoadObjectDefinitionCommandHandler>();
        services.AddScoped<ICommandHandler<LoadSessionsCommand, IEnumerable<DatabaseSessionInfo>>, LoadSessionsCommandHandler>();
        services.AddScoped<ICommandHandler<LoadDatabaseStatisticsCommand, DatabaseStatisticsInfo?>, LoadDatabaseStatisticsCommandHandler>();
        services.AddScoped<ICommandHandler<ControlSessionCommand, bool>, ControlSessionCommandHandler>();
        services.AddScoped<ICommandHandler<LoadLocksCommand, IEnumerable<DatabaseLockInfo>>, LoadLocksCommandHandler>();
        services.AddScoped<ICommandHandler<LoadSettingsCommand, IEnumerable<DatabaseSettingInfo>>, LoadSettingsCommandHandler>();
        services.AddScoped<ICommandHandler<LoadServerObjectsCommand, IEnumerable<ServerCatalogObjectInfo>>, LoadServerObjectsCommandHandler>();
        services.AddScoped<ICommandHandler<LoadBackupCatalogObjectsCommand, IEnumerable<BackupCatalogObjectInfo>>, LoadBackupCatalogObjectsCommandHandler>();
        services.AddScoped<ICommandHandler<LoadExplorerSearchCatalogCommand, IEnumerable<ExplorerCatalogObjectInfo>>, LoadExplorerSearchCatalogCommandHandler>();
        services.AddScoped<ICommandHandler<BackupDatabaseCommand, DatabaseToolResult>, BackupDatabaseCommandHandler>();
        services.AddScoped<ICommandHandler<RestoreDatabaseCommand, DatabaseToolResult>, RestoreDatabaseCommandHandler>();
        services.AddScoped<ICommandHandler<LoadTableDetailCommand, DatabaseTable>, LoadTableDetailCommandHandler>();
        services.AddScoped<ICommandHandler<LoadRelationColumnsCommand, DatabaseTable>, LoadRelationColumnsCommandHandler>();
        services.AddScoped<ICommandHandler<LoadSearchPathCommand, IReadOnlyList<string>>, LoadSearchPathCommandHandler>();
        services.AddScoped<ICommandHandler<LoadCompleteTableDefinitionCommand, string>, LoadCompleteTableDefinitionCommandHandler>();
        services.AddScoped<ICommandHandler<LoadDataTypeCatalogCommand, IReadOnlyList<DataTypeDefinition>>, LoadDataTypeCatalogCommandHandler>();

        // Diagrams
        services.AddScoped<ICommandHandler<GenerateERDiagramCommand, ERDiagramResult>, GenerateERDiagramCommandHandler>();
        services.AddScoped<ICommandHandler<GenerateDependencyGraphCommand, DependencyGraphResult>, GenerateDependencyGraphCommandHandler>();

        // Workspaces
        services.AddScoped<ICommandHandler<OpenWorkspaceCommand, Workspace>, OpenWorkspaceCommandHandler>();
        services.AddScoped<ICommandHandler<SaveWorkspaceCommand>, SaveWorkspaceCommandHandler>();
        services.AddScoped<ICommandHandler<RestoreWorkspaceCommand, Workspace>, RestoreWorkspaceCommandHandler>();

        // Projects
        services.AddScoped<ICommandHandler<CreateProjectCommand, Project>, CreateProjectCommandHandler>();
        services.AddScoped<ICommandHandler<OpenProjectCommand, Project>, OpenProjectCommandHandler>();
        services.AddScoped<ICommandHandler<SaveProjectCommand>, SaveProjectCommandHandler>();
        services.AddScoped<ICommandHandler<CloseProjectCommand>, CloseProjectCommandHandler>();
        services.AddScoped<ICommandHandler<RecentProjectsCommand, IEnumerable<string>>, RecentProjectsCommandHandler>();

        return services;
    }
}
