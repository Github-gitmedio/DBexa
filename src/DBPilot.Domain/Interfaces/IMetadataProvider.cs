using DBPilot.Domain.Entities;

namespace DBPilot.Domain.Interfaces;

/// <summary>
/// Resolves the full, detailed definition of a database object once expanded
/// in the Object Explorer (lazy loading).
/// </summary>
public interface IMetadataProvider
{
    Task<DatabaseTable> GetTableDetailAsync(string schema, string tableName, CancellationToken cancellationToken = default);

    /// <summary>
    /// Carga liviana de columnas y tipos para análisis semántico. Los proveedores
    /// que no la optimicen conservan compatibilidad usando el detalle completo.
    /// </summary>
    Task<DatabaseTable> GetRelationColumnsAsync(string schema, string relationName, CancellationToken cancellationToken = default) =>
        GetTableDetailAsync(schema, relationName, cancellationToken);

    /// <summary>Orden real de esquemas visibles para nombres no cualificados.</summary>
    Task<IReadOnlyList<string>> GetSearchPathAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<string>>(["public"]);

    Task<DatabaseView> GetViewDetailAsync(string schema, string viewName, CancellationToken cancellationToken = default);

    Task<DatabaseFunction> GetFunctionDetailAsync(string schema, string functionName, CancellationToken cancellationToken = default);

    Task<DatabaseProcedure> GetProcedureDetailAsync(string schema, string procedureName, CancellationToken cancellationToken = default);

    Task<IEnumerable<DatabaseTrigger>> GetTriggersAsync(string schema, string? tableName = null, CancellationToken cancellationToken = default);

    // The following Postgres-flavored catalog objects are optional per engine:
    // default implementations return empty so engines that don't support them
    // (or aren't implemented yet) simply show empty folders in the explorer.
    Task<IEnumerable<MaterializedViewInfo>> GetMaterializedViewsAsync(string? schema = null, CancellationToken cancellationToken = default) =>
        Task.FromResult(Enumerable.Empty<MaterializedViewInfo>());

    Task<IEnumerable<SequenceInfo>> GetSequencesAsync(string? schema = null, CancellationToken cancellationToken = default) =>
        Task.FromResult(Enumerable.Empty<SequenceInfo>());

    Task<IEnumerable<UserTypeInfo>> GetTypesAsync(string? schema = null, CancellationToken cancellationToken = default) =>
        Task.FromResult(Enumerable.Empty<UserTypeInfo>());

    Task<IEnumerable<DomainInfo>> GetDomainsAsync(string? schema = null, CancellationToken cancellationToken = default) =>
        Task.FromResult(Enumerable.Empty<DomainInfo>());

    Task<IEnumerable<ExtensionInfo>> GetExtensionsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(Enumerable.Empty<ExtensionInfo>());

    Task<IEnumerable<LanguageInfo>> GetLanguagesAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(Enumerable.Empty<LanguageInfo>());

    Task<IEnumerable<RoleInfo>> GetRolesAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(Enumerable.Empty<RoleInfo>());

    Task<IEnumerable<RoleInfo>> GetUsersAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(Enumerable.Empty<RoleInfo>());

    /// <summary>Privilegios (GRANT) concedidos sobre una tabla, por grantee.</summary>
    Task<IEnumerable<TablePrivilege>> GetTablePrivilegesAsync(string schema, string tableName, CancellationToken cancellationToken = default) =>
        Task.FromResult(Enumerable.Empty<TablePrivilege>());

    /// <summary>Dependencias de una tabla (objetos que la referencian y a los que referencia).</summary>
    Task<IEnumerable<TableDependency>> GetTableDependenciesAsync(string schema, string tableName, CancellationToken cancellationToken = default) =>
        Task.FromResult(Enumerable.Empty<TableDependency>());

    Task<IEnumerable<DatabaseIndexInfo>> GetIndexesAsync(string schema, string tableName, CancellationToken cancellationToken = default) =>
        Task.FromResult(Enumerable.Empty<DatabaseIndexInfo>());

    Task<IEnumerable<TablePartitionInfo>> GetPartitionsAsync(string schema, string tableName, CancellationToken cancellationToken = default) =>
        Task.FromResult(Enumerable.Empty<TablePartitionInfo>());

    Task<IEnumerable<RowSecurityPolicyInfo>> GetPoliciesAsync(string schema, string tableName, CancellationToken cancellationToken = default) =>
        Task.FromResult(Enumerable.Empty<RowSecurityPolicyInfo>());

    Task<DatabaseObjectDefinition?> GetObjectDefinitionAsync(
        string objectKind,
        string schema,
        string name,
        string? identityArguments = null,
        string? parentName = null,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<DatabaseObjectDefinition?>(null);

    Task<IEnumerable<DatabaseSessionInfo>> GetSessionsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(Enumerable.Empty<DatabaseSessionInfo>());

    Task<DatabaseStatisticsInfo?> GetDatabaseStatisticsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<DatabaseStatisticsInfo?>(null);

    Task<bool> CancelSessionAsync(int processId, bool terminate, CancellationToken cancellationToken = default) =>
        Task.FromResult(false);

    Task<IEnumerable<DatabaseLockInfo>> GetLocksAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(Enumerable.Empty<DatabaseLockInfo>());

    Task<IEnumerable<DatabaseSettingInfo>> GetSettingsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(Enumerable.Empty<DatabaseSettingInfo>());

    Task<IEnumerable<ServerCatalogObjectInfo>> GetServerObjectsAsync(string objectKind, CancellationToken cancellationToken = default) =>
        Task.FromResult(Enumerable.Empty<ServerCatalogObjectInfo>());

    /// <summary>
    /// Catálogo compacto utilizado por el selector profesional de backup. Incluye
    /// relaciones filtrables y objetos dependientes sin cargar sus definiciones DDL.
    /// </summary>
    Task<IEnumerable<BackupCatalogObjectInfo>> GetBackupCatalogObjectsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(Enumerable.Empty<BackupCatalogObjectInfo>());

    /// <summary>
    /// Índice compacto y de sólo lectura para la búsqueda global del Explorador.
    /// Incluye también columnas y objetos de servidor que no forman parte del selector
    /// de backup, sin materializar definiciones DDL.
    /// </summary>
    Task<IEnumerable<ExplorerCatalogObjectInfo>> GetExplorerSearchCatalogAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(Enumerable.Empty<ExplorerCatalogObjectInfo>());
}
