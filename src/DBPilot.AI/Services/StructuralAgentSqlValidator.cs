using DBPilot.Application.AI;
using DBPilot.Application.Explorer;
using DBPilot.Application.Sql;
using DBPilot.Domain.Enums;
using DBPilot.Domain.Interfaces;
using DBPilot.Domain.ValueObjects;

namespace DBPilot.AI.Services;

public sealed class StructuralAgentSqlValidator(
    ISqlValidator structuralValidator,
    IConnectionSessionManager sessions) : IAgentSqlValidator
{
    public async Task<AgentSqlValidation> ValidateAsync(
        SqlAssistantRequest request,
        string sql,
        CancellationToken cancellationToken = default)
    {
        var errors = structuralValidator.Validate(sql).ToList();
        var warnings = new List<string>();
        var policy = DbaAgentSqlPolicy.Classify(sql);
        if (!policy.CanExecute) errors.Add(policy.Summary);
        if (policy.Risk is DbaAgentRisk.DataChange or DbaAgentRisk.SchemaChange or
            DbaAgentRisk.Administrative or DbaAgentRisk.Destructive)
            warnings.Add(policy.Summary);
        if (policy.Statements.Count > 1)
            warnings.Add($"El lote contiene {policy.Statements.Count} sentencias; se aplicarán dentro de una única transacción.");

        int? version = null;
        var canValidateWithServer = policy.Statements.Count == 1 &&
                                    (policy.IsReadOnly || policy.Risk == DbaAgentRisk.DataChange);
        if (errors.Count == 0 && canValidateWithServer && request.Connection is not null &&
            !string.IsNullOrWhiteSpace(request.Database))
        {
            var sessionId = Guid.NewGuid();
            try
            {
                var provider = await sessions.GetOrConnectDedicatedAsync(
                    request.Connection, request.Database, sessionId, "engineering", cancellationToken);
                await provider.BeginTransactionAsync(cancellationToken);
                try
                {
                    await provider.ExecuteQueryAsync(new QueryText("SET TRANSACTION READ ONLY;"), cancellationToken, maxRows: 1);
                    await provider.ExecuteQueryAsync(new QueryText("SET LOCAL statement_timeout = '5s';"), cancellationToken, maxRows: 1);
                    var candidate = sql.Trim().TrimEnd(';');
                    var validationSql = policy.Tokens.FirstOrDefault() == "SHOW"
                        ? candidate
                        : candidate.StartsWith("EXPLAIN", StringComparison.OrdinalIgnoreCase)
                            ? candidate
                            : $"EXPLAIN (FORMAT JSON) {candidate}";
                    var result = await provider.ExecuteQueryAsync(new QueryText(validationSql), cancellationToken, maxRows: 1);
                    if (result.Status == QueryExecutionStatus.Failed)
                        errors.Add(result.ErrorMessage ?? "PostgreSQL rechazó la sentencia durante la validación.");
                    else if (result.Status == QueryExecutionStatus.Cancelled)
                        throw new OperationCanceledException(cancellationToken);
                }
                finally
                {
                    await provider.RollbackTransactionAsync(CancellationToken.None);
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception exception)
            {
                warnings.Add($"No fue posible completar la validación en PostgreSQL: {Limit(exception.Message, 300)}");
            }
            finally
            {
                await sessions.CloseDedicatedAsync(request.Connection.Id, sessionId, CancellationToken.None);
            }
        }

        return new AgentSqlValidation(errors.Count == 0, errors, warnings,
            version is null ? "Validación estructural + política DBA" : "AST + PostgreSQL", version);
    }

    private static string Limit(string value, int length) => value.Length <= length ? value : value[..length];
}
