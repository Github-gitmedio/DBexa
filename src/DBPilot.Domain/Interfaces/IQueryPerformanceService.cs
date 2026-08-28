using DBPilot.Domain.Entities;

namespace DBPilot.Domain.Interfaces;

public interface IQueryPerformanceService
{
    Task<QuerySessionSnapshot> GetLiveSnapshotAsync(DatabaseConnection connection, Guid sessionId,
        string? database = null, CancellationToken cancellationToken = default);

    Task<QueryPerformanceAnalysis> AnalyzeAsync(DatabaseConnection connection, Guid sessionId,
        string sql, string? executionPlanJson = null, string? database = null,
        CancellationToken cancellationToken = default);
}
