using DBPilot.Domain.Entities;
using DBPilot.Domain.ValueObjects;

namespace DBPilot.Domain.Interfaces;

/// <summary>
/// Transporte opcional del proveedor PostgreSQL para la parte asíncrona del protocolo pldbgapi.
/// El destino queda detenido mientras otra conexión controla la sesión; el puerto se publica a
/// través del NOTICE <c>PLDBGBREAK:n</c> antes de que finalice la consulta.
/// </summary>
public interface IPostgreSqlDebuggerTransport
{
    Task<QueryResult> ExecuteDebugTargetAsync(QueryText invocation,
        Func<int, ValueTask> breakpointPortAvailable,
        CancellationToken cancellationToken = default);
}
