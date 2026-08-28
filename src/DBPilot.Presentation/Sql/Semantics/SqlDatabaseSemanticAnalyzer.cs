using DBPilot.Application.Sql;
using DBPilot.Domain.Entities;

namespace DBPilot.Presentation.Sql.Semantics;

/// <summary>
/// Orquesta el binder AST con metadatos reales del servidor. Primero resuelve las
/// relaciones con el catálogo liviano y después carga únicamente las columnas de
/// las tablas/vistas usadas por el documento. La misma ruta se reutiliza para los
/// diagnósticos en segundo plano y para la validación inmediatamente previa a ejecutar.
/// </summary>
public static class SqlDatabaseSemanticAnalyzer
{
    public static async Task<SqlSemanticModel> AnalyzeAsync(
        string sql,
        SqlSchemaCatalog catalog,
        IReadOnlyList<DatabaseTable>? cachedDetails = null,
        Func<string, string, CancellationToken, Task<DatabaseTable?>>? relationDetailLoader = null,
        IReadOnlyList<string>? searchPath = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var details = MergeDetails(cachedDetails ?? []);
        var model = Bind(sql, catalog, details.Values, searchPath);

        if (relationDetailLoader is null)
            return model;

        var required = model.Scopes.Values
            .SelectMany(scope => scope.Relations)
            .Where(relation => !relation.HasCompleteColumnMetadata
                && relation.Schema is not null
                && relation.ObjectName is not null
                && (relation.Table is not null || relation.View is not null))
            .Select(relation => (Schema: relation.Schema!, Name: relation.ObjectName!))
            .Distinct()
            .ToList();

        foreach (var relation in required)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var loaded = await relationDetailLoader(
                relation.Schema,
                relation.Name,
                cancellationToken).ConfigureAwait(false);
            if (loaded is not null)
                details[Key(loaded)] = loaded;
        }

        return required.Count == 0
            ? model
            : Bind(sql, catalog, details.Values, searchPath);
    }

    private static SqlSemanticModel Bind(
        string sql,
        SqlSchemaCatalog catalog,
        IEnumerable<DatabaseTable> details,
        IReadOnlyList<string>? searchPath)
        => SqlSemanticModel.Bind(sql, catalog, new SqlSemanticOptions
        {
            DetailedTables = details.ToList(),
            SearchPath = searchPath,
            ReportMissingObjects = true,
            ReportMissingFunctions = true
        });

    private static Dictionary<string, DatabaseTable> MergeDetails(IEnumerable<DatabaseTable> details)
    {
        var result = new Dictionary<string, DatabaseTable>(StringComparer.OrdinalIgnoreCase);
        foreach (var detail in details)
            result[Key(detail)] = detail;
        return result;
    }

    private static string Key(DatabaseTable table) => $"{table.Schema.Value}.{table.Name.Value}";
}
