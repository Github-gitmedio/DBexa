namespace DBPilot.Domain.Entities;

/// <summary>Estado observable de la conexión física exclusiva de una consola SQL.</summary>
public sealed record QuerySessionSnapshot(
    bool IsAvailable,
    int? BackendPid,
    string State,
    string? WaitEventType,
    string? WaitEvent,
    double ElapsedMilliseconds,
    string Phase,
    double? ProgressPercentage,
    string Detail);

/// <summary>Métricas acumuladas reales provistas por pg_stat_statements.</summary>
public sealed record StatementPerformanceStatistics(
    string QueryId,
    long Calls,
    double TotalPlanTime,
    double TotalExecutionTime,
    double MeanExecutionTime,
    long Rows,
    long SharedBlocksHit,
    long SharedBlocksRead,
    long TempBlocksWritten,
    double BlockReadTime,
    double BlockWriteTime)
{
    public double CacheHitPercentage => SharedBlocksHit + SharedBlocksRead == 0
        ? 100
        : SharedBlocksHit * 100d / (SharedBlocksHit + SharedBlocksRead);
}

public sealed record HypotheticalIndexFinding(
    string Table,
    string Column,
    string Definition,
    double OriginalCost,
    double HypotheticalCost,
    double ImprovementPercentage);

/// <summary>
/// Resultado no invasivo del diagnóstico: si una extensión no está instalada, la consulta
/// original sigue siendo válida y el estado explica qué capacidad quedó deshabilitada.
/// </summary>
public sealed record QueryPerformanceAnalysis(
    bool PgStatStatementsAvailable,
    bool HypoPgAvailable,
    StatementPerformanceStatistics? StatementStatistics,
    IReadOnlyList<string> Recommendations,
    IReadOnlyList<HypotheticalIndexFinding> HypotheticalIndexes,
    string StatusMessage,
    IReadOnlyList<PlanOperatorStatistic>? OperatorStatistics = null,
    IReadOnlyList<AdvancedIndexRecommendation>? AdvancedIndexRecommendations = null);
