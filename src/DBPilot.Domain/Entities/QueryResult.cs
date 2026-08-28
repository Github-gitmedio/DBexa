using DBPilot.Domain.Enums;

namespace DBPilot.Domain.Entities;

/// <summary>
/// A single result set produced by a query execution. Batches that produce multiple
/// result sets are represented as a collection of <see cref="QueryResult"/>.
/// </summary>
public class QueryResult
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string? Title { get; set; }
    public List<string> ColumnNames { get; set; } = [];
    /// <summary>Nombre PostgreSQL del tipo de cada columna, cuando el proveedor puede obtenerlo.</summary>
    public List<string?> ColumnDataTypes { get; set; } = [];
    /// <summary>Nulabilidad declarada por el lector o por el metadato de la tabla.</summary>
    public List<bool?> ColumnNullable { get; set; } = [];
    public List<IReadOnlyList<object?>> Rows { get; set; } = [];
    public long RowsAffected { get; set; }
    public TimeSpan Duration { get; set; }
    public QueryExecutionStatus Status { get; set; } = QueryExecutionStatus.Pending;
    public List<string> Messages { get; set; } = [];
    public string? ErrorMessage { get; set; }
    public string? ExecutionPlanJson { get; set; }
    /// <summary>Indica que la lectura se detuvo al alcanzar el límite configurado por el cliente.</summary>
    public bool IsTruncated { get; set; }
    public long ResultOffset { get; set; }
    public int? ResultPageSize { get; set; }
    public bool HasMoreRows { get; set; }
    public long? TotalRowsEstimate { get; set; }
    /// <summary>Indica si TotalRowsEstimate proviene de estadísticas y no de un conteo exacto.</summary>
    public bool IsTotalRowsEstimated { get; set; }

    /// <summary>Marca únicamente la ejecución solicitada por el usuario; paginación y recargas internas no se registran.</summary>
    public bool IncludeInHistory { get; set; }

    /// <summary>SQL original sin sustituir valores de parámetros; se usa en historial y reejecución segura.</summary>
    public string? SourceSql { get; set; }

    /// <summary>Contexto de la consola que produjo el resultado o plan.</summary>
    public Guid? ConnectionId { get; set; }
    public Guid? EditorSessionId { get; set; }
    public string? DatabaseName { get; set; }

    /// <summary>
    /// Agrupa las sentencias que estuvieron activas simultáneamente en una consola. La
    /// presentación conserva todos sus resultados sin mezclar lotes independientes.
    /// </summary>
    public Guid? ExecutionBatchId { get; set; }
    public int ExecutionOrdinal { get; set; }
    public DateTimeOffset? ExecutionStartedAt { get; set; }

    public QueryPerformanceAnalysis? PerformanceAnalysis { get; set; }

    /// <summary>Conjuntos tabulares producidos por un batch SQL, en el orden del servidor.</summary>
    public List<QueryResult> ResultSets { get; set; } = [];
}
