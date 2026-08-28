using DBPilot.Application.AI;

namespace DBPilot.AI.Services;

/// <summary>
/// Planificador determinista y acotado. El modelo puede explicar el resultado, pero no decide
/// qué herramientas están autorizadas ni puede saltarse precondiciones.
/// </summary>
public sealed class DbaAgentPlanBuilder
{
    public DbaAgentPlan Build(Guid conversationId, SqlAssistantRequest request, AiAssistantSettings settings,
        bool hasSql, DbaAgentRisk risk)
    {
        var maxSteps = hasSql ? Math.Max(2, settings.AgentMaxSteps) : settings.AgentMaxSteps;
        var diagnosticBudget = Math.Max(0, maxSteps - (hasSql ? 2 : 0));
        var requested = DetectDiagnostics(request.Prompt).Distinct().Take(diagnosticBudget).ToArray();
        var steps = new List<DbaAgentPlanStep>();
        foreach (var kind in requested)
            steps.Add(Step(steps.Count + 1, DiagnosticTitle(kind), ToolName(kind),
                "Conexión PostgreSQL y base activas; herramienta de sólo lectura.",
                "PostgreSQL devuelve evidencia o un error verificable.", settings.AgentMaxRetries + 1));

        if (hasSql)
        {
            steps.Add(Step(steps.Count + 1, "Validar SQL y objetos", "sql_ast_validator",
                "SQL disponible.", "AST, catálogo y política no informan errores bloqueantes.", 1));
            steps.Add(Step(steps.Count + 1,
                risk == DbaAgentRisk.ReadOnly ? "Ejecutar y verificar de forma aislada" : "Solicitar aprobación humana",
                risk == DbaAgentRisk.ReadOnly ? "execute_read_only" : "approval_gate",
                risk == DbaAgentRisk.ReadOnly
                    ? "Validación correcta y herramienta de lectura habilitada."
                    : "Validación correcta; vista previa SQL y riesgo visibles.",
                risk == DbaAgentRisk.ReadOnly
                    ? "Resultado, duración, filas y estado registrados."
                    : "Acción pendiente; no se ejecuta hasta recibir aprobación explícita.", 1));
        }

        if (steps.Count == 0)
            steps.Add(Step(1, "Preparar respuesta con contexto seguro", "catalog_snapshot",
                "Conexión opcional.", "Contexto preparado sin exponer credenciales ni filas privadas.", 1));

        if (steps.Count > maxSteps)
            steps.RemoveRange(maxSteps, steps.Count - maxSteps);
        steps = steps.Select((step, index) => step with
        {
            DependsOn = index == 0 ? [] : [steps[index - 1].Id]
        }).ToList();
        var now = DateTimeOffset.UtcNow;
        return new DbaAgentPlan(Guid.NewGuid(), conversationId, request.Prompt.Trim(), risk,
            DbaAgentPlanStatus.Planned, steps, maxSteps,
            settings.AgentPlanTimeoutSeconds, now, now, request.Database);
    }

    public static IReadOnlyList<DbaDiagnosticKind> DetectDiagnostics(string prompt)
    {
        var value = prompt.ToLowerInvariant();
        var result = new List<DbaDiagnosticKind>();
        Add(DbaDiagnosticKind.SessionsAndLocks, "bloqueo", "locks", "sesiones", "esperas", "deadlock");
        Add(DbaDiagnosticKind.QueryPerformance, "pg_stat_statements", "consultas lentas", "rendimiento", "performance", "regresión", "regresion");
        Add(DbaDiagnosticKind.Indexes, "índice", "indice", "indexes", "sequential scan", "hypopg");
        Add(DbaDiagnosticKind.MaintenanceAndBloat, "bloat", "vacuum", "autovacuum", "tuplas muertas", "mantenimiento");
        Add(DbaDiagnosticKind.Configuration, "configuración", "configuracion", "pg_settings", "reinicio");
        Add(DbaDiagnosticKind.PermissionsAndRls, "permiso", "privilegio", "roles", "rls", "row level", "política", "policy");
        Add(DbaDiagnosticKind.Dependencies, "dependencia", "relaciones", "foreign key", "clave foránea", "clave foranea");
        Add(DbaDiagnosticKind.Partitions, "partición", "particion", "partition");
        Add(DbaDiagnosticKind.ReplicationAndWal, "replicación", "replicacion", "wal", "replication", "slot");
        Add(DbaDiagnosticKind.DataQuality, "calidad", "duplicados", "nulos", "integridad");
        Add(DbaDiagnosticKind.BackupReadiness, "backup", "respaldo", "restore", "recuperación", "recuperacion");
        Add(DbaDiagnosticKind.SchemaComparison, "comparar esquemas", "compara esquemas", "schema compare", "comparación de esquemas", "comparacion de esquemas");
        Add(DbaDiagnosticKind.DatabaseHealth, "salud", "health", "estado de la base", "diagnóstico", "diagnostico");
        return result;

        void Add(DbaDiagnosticKind kind, params string[] fragments)
        {
            if (fragments.Any(value.Contains)) result.Add(kind);
        }
    }

    public static string ToolName(DbaDiagnosticKind kind) => kind switch
    {
        DbaDiagnosticKind.SessionsAndLocks => "sessions_and_locks",
        DbaDiagnosticKind.QueryPerformance => "pg_stat_statements",
        DbaDiagnosticKind.Indexes => "index_statistics",
        DbaDiagnosticKind.Configuration => "pg_settings",
        DbaDiagnosticKind.PermissionsAndRls => "permissions_and_rls",
        DbaDiagnosticKind.Dependencies => "dependencies",
        DbaDiagnosticKind.MaintenanceAndBloat => "maintenance_and_bloat",
        DbaDiagnosticKind.Partitions => "partitions",
        DbaDiagnosticKind.ReplicationAndWal => "replication_and_wal",
        DbaDiagnosticKind.DataQuality => "data_quality",
        DbaDiagnosticKind.BackupReadiness => "backup_readiness",
        DbaDiagnosticKind.SchemaComparison => "schema_comparison",
        _ => "database_health"
    };

    private static string DiagnosticTitle(DbaDiagnosticKind kind) => kind switch
    {
        DbaDiagnosticKind.PermissionsAndRls => "Inspeccionar roles, permisos y RLS",
        DbaDiagnosticKind.Dependencies => "Inspeccionar dependencias e integridad",
        DbaDiagnosticKind.MaintenanceAndBloat => "Analizar mantenimiento y bloat",
        DbaDiagnosticKind.Partitions => "Analizar particiones",
        DbaDiagnosticKind.ReplicationAndWal => "Analizar replicación y WAL",
        DbaDiagnosticKind.DataQuality => "Analizar calidad de datos",
        DbaDiagnosticKind.BackupReadiness => "Verificar preparación de backup/restore",
        DbaDiagnosticKind.SchemaComparison => "Comparar esquemas y filas estimadas",
        DbaDiagnosticKind.SessionsAndLocks => "Inspeccionar sesiones y bloqueos",
        DbaDiagnosticKind.QueryPerformance => "Analizar consultas y regresiones",
        DbaDiagnosticKind.Indexes => "Analizar índices e HypoPG",
        DbaDiagnosticKind.Configuration => "Inspeccionar configuración",
        _ => "Inspeccionar salud de PostgreSQL"
    };

    private static DbaAgentPlanStep Step(int order, string title, string tool, string precondition,
        string completion, int maxAttempts) =>
        new(Guid.NewGuid(), order, title, tool, precondition, completion,
            MaxAttempts: Math.Clamp(maxAttempts, 1, 4));
}
