using System.Collections.Concurrent;
using DBPilot.Application.Explorer;
using DBPilot.Application.Sql;
using DBPilot.Domain.Entities;
using DBPilot.Domain.Enums;
using DBPilot.Domain.Interfaces;
using DBPilot.Domain.ValueObjects;

namespace DBPilot.Infrastructure.Services;

public class QueryExecutor(IConnectionSessionManager sessions) : IQueryExecutor
{
    private sealed record ExecutionRegistration(CancellationTokenSource Cancellation, Guid? SessionId);
    private readonly ConcurrentDictionary<Guid, ExecutionRegistration> _executions = new();

    // Una sola NpgsqlConnection por sesión (conexión + base) se reutiliza para TODAS las consultas
    // (ver ConnectionSessionManager). Npgsql no admite comandos concurrentes sobre la misma
    // conexión: lanza "A command is already in progress". Sin esta serialización, dos cargas
    // simultáneas (p. ej. el detalle de la tabla + el SELECT de la pestaña Datos al hacer
    // "Abrir datos") colisionan y una falla, dejando la grilla vacía hasta un refresco manual.
    // Con un semáforo por sesión, las consultas que comparten conexión se encolan en vez de chocar.
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _sessionLocks = new();

    public async Task<QueryResult> ExecuteAsync(DatabaseConnection connection, QueryText query, string? database = null,
        CancellationToken cancellationToken = default, int? maxRows = null, long rowOffset = 0,
        IReadOnlyList<SqlQueryParameter>? parameters = null, Guid? sessionId = null)
    {
        var (provider, linkedSource, executionId) = await PrepareAsync(connection, database, sessionId, cancellationToken);

        var sessionLock = _sessionLocks.GetOrAdd(SessionLockKey(connection.Id, database, sessionId), _ => new SemaphoreSlim(1, 1));
        await sessionLock.WaitAsync(linkedSource.Token);
        try
        {
            return await provider.ExecuteQueryAsync(query, linkedSource.Token, maxRows, rowOffset, parameters);
        }
        finally
        {
            sessionLock.Release();
            Finish(executionId, linkedSource);
        }
    }

    public async Task<IReadOnlyList<QueryResult>> ExecuteScriptAsync(DatabaseConnection connection, QueryText script,
        string? database = null, CancellationToken cancellationToken = default, int? maxRowsPerResult = null,
        IReadOnlyList<SqlQueryParameter>? parameters = null, Guid? sessionId = null)
    {
        var (provider, linkedSource, executionId) = await PrepareAsync(connection, database, sessionId, cancellationToken);

        var statements = PostgresSqlScriptParser.SplitStatements(script.Value);

        // El lock se mantiene durante TODO el script (no por sentencia): así un BEGIN...COMMIT
        // transaccional se ejecuta de forma atómica respecto a otras consultas, sin que otra
        // consulta se intercale dentro de la transacción abierta en la misma conexión.
        var sessionLock = _sessionLocks.GetOrAdd(SessionLockKey(connection.Id, database, sessionId), _ => new SemaphoreSlim(1, 1));
        await sessionLock.WaitAsync(linkedSource.Token);
        try
        {
            var results = new List<QueryResult>();
            foreach (var statement in statements)
            {
                linkedSource.Token.ThrowIfCancellationRequested();
                var result = await provider.ExecuteQueryAsync(new QueryText(statement), linkedSource.Token,
                    maxRowsPerResult, parameters: parameters);
                results.Add(result);
                if (result.Status != QueryExecutionStatus.Cancelled && !linkedSource.IsCancellationRequested)
                    continue;

                // Una sentencia cancelada dentro de BEGIN deja PostgreSQL en estado "aborted".
                // ROLLBACK sin el token ya cancelado recupera la sesión para la próxima consulta.
                try
                {
                    var cleanup = await provider.ExecuteQueryAsync(new QueryText("ROLLBACK;"), CancellationToken.None);
                    result.Messages.Add(cleanup.Status == QueryExecutionStatus.Failed
                        ? "La ejecución restante se omitió; PostgreSQL no confirmó el ROLLBACK de limpieza."
                        : "La ejecución restante se omitió y la transacción se revirtió.");
                }
                catch
                {
                    result.Messages.Add("La ejecución restante se omitió; no fue posible confirmar el ROLLBACK de limpieza.");
                }
                break;
            }
            return results;
        }
        finally
        {
            sessionLock.Release();
            Finish(executionId, linkedSource);
        }
    }

    /// <summary>Resuelve el provider (conecta si es la primera vez) y prepara el token de cancelación registrado.</summary>
    private async Task<(IDatabaseProvider Provider, CancellationTokenSource LinkedSource, Guid ExecutionId)> PrepareAsync(
        DatabaseConnection connection, string? database, Guid? sessionId, CancellationToken cancellationToken)
    {
        var provider = sessionId is { } dedicated
            ? await sessions.GetOrConnectDedicatedAsync(connection, database, dedicated,
                cancellationToken: cancellationToken)
            : database is null
                ? await sessions.GetOrConnectAsync(connection, cancellationToken)
                : await sessions.GetOrConnectToDatabaseAsync(connection, database, cancellationToken);

        var executionId = Guid.NewGuid();
        var linkedSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _executions[executionId] = new ExecutionRegistration(linkedSource, sessionId);
        return (provider, linkedSource, executionId);
    }

    private void Finish(Guid executionId, CancellationTokenSource linkedSource)
    {
        _executions.TryRemove(executionId, out _);
        linkedSource.Dispose();
    }

    public Task CancelAsync(Guid executionId, CancellationToken cancellationToken = default)
    {
        if (_executions.TryGetValue(executionId, out var execution))
            execution.Cancellation.Cancel();

        return Task.CompletedTask;
    }

    public async Task CloseSessionAsync(Guid connectionId, Guid sessionId,
        CancellationToken cancellationToken = default)
    {
        foreach (var execution in _executions.Values.Where(item => item.SessionId == sessionId))
        {
            try { execution.Cancellation.Cancel(); }
            catch (ObjectDisposedException) { }
        }
        var locks = _sessionLocks.Where(pair =>
                     pair.Key.StartsWith($"{connectionId}:", StringComparison.Ordinal) &&
                     pair.Key.EndsWith($":{sessionId:N}", StringComparison.Ordinal)).ToList();
        foreach (var pair in locks)
        {
            await pair.Value.WaitAsync(cancellationToken);
            pair.Value.Release();
        }
        await sessions.CloseDedicatedAsync(connectionId, sessionId, cancellationToken);
        foreach (var pair in locks)
        {
            if (_sessionLocks.TryRemove(pair.Key, out var gate))
                gate.Dispose();
        }
    }

    private static string SessionLockKey(Guid connectionId, string? database, Guid? sessionId) =>
        $"{connectionId}:{database}:{(sessionId is { } id ? id.ToString("N") : "shared")}";
}
