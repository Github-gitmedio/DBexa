using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DBPilot.Application.AI;
using DBPilot.Domain.Entities;
using DBPilot.Domain.Enums;

namespace DBPilot.AI.Services;

public sealed record DbaAgentPreparation(
    Guid ConversationId,
    string? OperationalContext,
    IReadOnlyList<DbaAgentActivity> Activities,
    PendingDbaAction? PendingAction = null,
    DbaAgentActionResult? AutomaticResult = null,
    DbaAgentPlan? Plan = null);

public sealed class DbaAgentOrchestrator(
    IDatabaseAgentTools tools,
    IAgentSqlValidator validator,
    IDbaAgentStore store,
    IAiAssistantSettingsService settingsService)
{
    private sealed record PreparedAction(SqlAssistantRequest Request, PendingDbaAction Action, Guid ConversationId,
        DateTimeOffset ExpiresAt);
    private readonly ConcurrentDictionary<Guid, PreparedAction> _pending = new();

    public async Task<DbaAgentPreparation> PrepareAsync(
        SqlAssistantRequest request,
        CancellationToken cancellationToken)
    {
        var settings = settingsService.Current;
        var conversationId = request.ConversationId ?? Guid.NewGuid();
        var activities = new List<DbaAgentActivity>
        {
            Activity(DbaAgentStage.Planning, "Planificando", "Clasificando la intención y el riesgo de la solicitud.")
        };
        if (settings.PersistAgentHistory)
            await store.AppendTurnAsync(new DbaAgentStoredTurn(conversationId, DateTimeOffset.UtcNow,
                AiConversationRole.User, "Tú", request.Prompt, Database: request.Database), cancellationToken);

        if (!settings.EnableDbaAgent || request.Connection is null || string.IsNullOrWhiteSpace(request.Database))
            return new DbaAgentPreparation(conversationId, null, activities);

        var operational = new StringBuilder();
        if (settings.EnableSemanticMemory)
        {
            var memories = await store.SearchMemoryAsync(request.Database, request.Prompt, 5, cancellationToken);
            if (memories.Count > 0)
            {
                operational.AppendLine("Memoria relevante verificada previamente (puede estar obsoleta; revalidar antes de actuar):")
                    .AppendLine(JsonSerializer.Serialize(memories.Select(item => new
                    {
                        item.OccurredAt, item.Kind, item.ObjectNames,
                        content = Limit(item.Content, 1200), item.Relevance
                    })));
            }
        }
        var explicitExecution = IsExplicitExecutionRequest(request.Prompt);
        var sql = explicitExecution ? ExtractSql(request) : null;
        if (string.IsNullOrWhiteSpace(sql) && IsExplainRequest(request.Prompt)) sql = request.ActiveSql;
        var policy = string.IsNullOrWhiteSpace(sql)
            ? new DbaSqlPolicyDecision(DbaAgentRisk.ReadOnly, true, true, true,
                "Sin ejecución SQL.", [], [])
            : DbaAgentSqlPolicy.Classify(sql);
        var plan = new DbaAgentPlanBuilder().Build(conversationId, request, settings,
            !string.IsNullOrWhiteSpace(sql), policy.Risk);
        plan = plan with { Status = DbaAgentPlanStatus.Running, UpdatedAt = DateTimeOffset.UtcNow };
        await store.SavePlanAsync(plan, cancellationToken);

        using var planTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(settings.AgentPlanTimeoutSeconds));
        using var planCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, planTimeout.Token);
        foreach (var kind in DbaAgentPlanBuilder.DetectDiagnostics(request.Prompt)
                     .Take(Math.Max(0, settings.AgentMaxSteps - (string.IsNullOrWhiteSpace(sql) ? 0 : 2))))
        {
            var step = plan.Steps.First(item => item.Tool == DbaAgentPlanBuilder.ToolName(kind));
            var watch = Stopwatch.StartNew();
            activities.Add(Activity(DbaAgentStage.Inspecting, "Inspeccionando PostgreSQL",
                DiagnosticDescription(kind), ToolName(kind)));
            plan = UpdateStep(plan, step.Id, current => current with
            {
                Status = DbaAgentStepStatus.Running, StartedAt = DateTimeOffset.UtcNow
            });
            await store.SavePlanAsync(plan, cancellationToken);
            string? context = null;
            Exception? lastError = null;
            var attemptsUsed = 0;
            for (var attempt = 1; attempt <= step.MaxAttempts; attempt++)
            {
                attemptsUsed = attempt;
                try
                {
                    if (kind == DbaDiagnosticKind.SchemaComparison &&
                        TryExtractSchemaComparison(request.Prompt, out var sourceSchema, out var targetSchema))
                        context = await tools.CompareSchemasAsync(request, sourceSchema, targetSchema,
                            planCancellation.Token);
                    else
                        context = await tools.BuildOperationalContextAsync(request, kind, planCancellation.Token);
                    if (kind == DbaDiagnosticKind.QueryPerformance && !string.IsNullOrWhiteSpace(request.ActiveSql))
                    {
                        var advanced = await tools.AnalyzePerformanceAsync(request, request.ActiveSql,
                            planCancellation.Token);
                        if (!string.IsNullOrWhiteSpace(advanced))
                            context = JsonSerializer.Serialize(new { operational = context, advanced });
                    }
                    if (!string.IsNullOrWhiteSpace(context) &&
                        !context.Contains("\"error\"", StringComparison.OrdinalIgnoreCase)) break;
                }
                catch (OperationCanceledException) when (planTimeout.IsCancellationRequested)
                {
                    lastError = new TimeoutException("El plan excedió su presupuesto de tiempo.");
                    break;
                }
                catch (Exception exception) when (attempt < step.MaxAttempts)
                {
                    lastError = exception;
                }
            }
            var diagnosticSucceeded = !string.IsNullOrWhiteSpace(context) &&
                                      !context.Contains("\"error\"", StringComparison.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(context))
            {
                operational.AppendLine($"Diagnóstico operativo {kind} (JSON de sólo lectura):")
                    .AppendLine(context);
            }
            plan = UpdateStep(plan, step.Id, current => current with
            {
                Status = diagnosticSucceeded ? DbaAgentStepStatus.Completed : DbaAgentStepStatus.Failed,
                Attempts = Math.Max(1, attemptsUsed),
                Evidence = diagnosticSucceeded ? Limit(context!, 2000) : null,
                Error = diagnosticSucceeded ? null : lastError?.Message ?? "La herramienta no devolvió evidencia válida.",
                CompletedAt = DateTimeOffset.UtcNow
            });
            await store.SavePlanAsync(plan, cancellationToken);
            await AuditAsync(conversationId, request, "tool", ToolName(kind), DbaAgentStage.Inspecting,
                DbaAgentRisk.ReadOnly, $"Diagnóstico {kind}", diagnosticSucceeded,
                watch.ElapsedMilliseconds, null, cancellationToken);
        }

        if (string.IsNullOrWhiteSpace(sql))
        {
            var failed = plan.Steps.Any(step => step.Status == DbaAgentStepStatus.Failed);
            plan = plan with { Status = failed ? DbaAgentPlanStatus.Failed : DbaAgentPlanStatus.Completed,
                UpdatedAt = DateTimeOffset.UtcNow,
                Summary = failed ? "La inspección terminó con herramientas sin evidencia; revise los pasos."
                    : "Inspección de sólo lectura completada." };
            await store.SavePlanAsync(plan, cancellationToken);
            await RememberAsync(request, plan, operational.ToString(), cancellationToken);
            return new DbaAgentPreparation(conversationId, EmptyToNull(operational), activities, Plan: plan);
        }

        var validationStep = plan.Steps.FirstOrDefault(item => item.Tool == "sql_ast_validator");
        if (validationStep is not null)
            plan = UpdateStep(plan, validationStep.Id, current => current with
                { Status = DbaAgentStepStatus.Running, StartedAt = DateTimeOffset.UtcNow });
        activities.Add(Activity(DbaAgentStage.Validating, "Validando SQL",
            "Aplicando AST, catálogo, política de riesgo y validación segura en PostgreSQL."));
        var validation = await validator.ValidateAsync(request, sql, cancellationToken);
        if (!validation.IsValid)
        {
            operational.AppendLine("La sentencia no se ejecutó porque la validación detectó errores:")
                .AppendLine(string.Join(Environment.NewLine, validation.Errors.Select(error => "- " + error)));
            activities.Add(Activity(DbaAgentStage.Failed, "Validación rechazada",
                string.Join(" · ", validation.Errors.Take(3)), isError: true));
            await AuditAsync(conversationId, request, "validation", "sql_validator", DbaAgentStage.Failed,
                policy.Risk, SqlFingerprint(sql, validation.Errors), false, 0, null, cancellationToken);
            if (validationStep is not null)
                plan = UpdateStep(plan, validationStep.Id, current => current with
                {
                    Status = DbaAgentStepStatus.Failed, Attempts = 1,
                    Error = string.Join(" · ", validation.Errors.Take(3)), CompletedAt = DateTimeOffset.UtcNow
                });
            plan = plan with { Status = DbaAgentPlanStatus.Failed, UpdatedAt = DateTimeOffset.UtcNow,
                Summary = "SQL rechazado por validación semántica." };
            await store.SavePlanAsync(plan, cancellationToken);
            return new DbaAgentPreparation(conversationId, operational.ToString(), activities, Plan: plan);
        }
        if (validationStep is not null)
            plan = UpdateStep(plan, validationStep.Id, current => current with
            {
                Status = DbaAgentStepStatus.Completed, Attempts = 1,
                Evidence = $"{validation.ValidationMode}; PostgreSQL {validation.PostgreSqlVersion?.ToString() ?? "detectado"}; {validation.Warnings.Count} advertencia(s).",
                CompletedAt = DateTimeOffset.UtcNow
            });

        if (IsExplainRequest(request.Prompt) && !explicitExecution)
        {
            var watch = Stopwatch.StartNew();
            activities.Add(Activity(DbaAgentStage.Acting, "Estimando el plan",
                "Ejecutando EXPLAIN sin ANALYZE; la consulta no se ejecutará.", "explain_estimated"));
            var result = await tools.ExplainAsync(request, sql, analyze: false,
                settings.AgentStatementTimeoutSeconds, cancellationToken);
            operational.AppendLine("Resultado de EXPLAIN estimado:")
                .AppendLine(ResultContext(result, includeRows: true));
            activities.Add(Activity(result.Status == QueryExecutionStatus.Completed
                    ? DbaAgentStage.Verifying : DbaAgentStage.Failed,
                "Plan verificado", result.Status == QueryExecutionStatus.Completed
                    ? "PostgreSQL generó correctamente el plan estimado."
                    : result.ErrorMessage ?? "PostgreSQL rechazó EXPLAIN.",
                "explain_estimated", result.Status != QueryExecutionStatus.Completed));
            await AuditAsync(conversationId, request, "tool", "explain_estimated",
                result.Status == QueryExecutionStatus.Completed ? DbaAgentStage.Verifying : DbaAgentStage.Failed,
                DbaAgentRisk.ReadOnly, SqlFingerprint(sql, result.Messages),
                result.Status == QueryExecutionStatus.Completed, watch.ElapsedMilliseconds, null, cancellationToken);
            plan = CompleteExecutionStep(plan, result.Status == QueryExecutionStatus.Completed,
                result.ErrorMessage ?? "Plan estimado obtenido.");
            await store.SavePlanAsync(plan, cancellationToken);
            await RememberAsync(request, plan, operational.ToString(), cancellationToken);
            return new DbaAgentPreparation(conversationId, operational.ToString(), activities, Plan: plan);
        }

        if (explicitExecution && policy.IsReadOnly && settings.AllowReadOnlyTools)
        {
            var watch = Stopwatch.StartNew();
            activities.Add(Activity(DbaAgentStage.Acting, "Ejecutando en modo seguro",
                "Transacción READ ONLY, límite de filas y timeout activos.", "execute_read_only"));
            var result = await tools.ExecuteReadOnlyAsync(request, sql, settings.AgentMaxRows,
                settings.AgentStatementTimeoutSeconds, cancellationToken);
            var includeRows = settings.Provider == AiProviderKind.Local || settings.AllowRemoteResultSharing;
            operational.AppendLine(includeRows
                    ? "Resultado de la consulta segura:"
                    : "Resumen de la consulta segura (las filas no se enviarán al proveedor remoto):")
                .AppendLine(ResultContext(result, includeRows));
            var actionResult = new DbaAgentActionResult(Guid.NewGuid(),
                result.Status == QueryExecutionStatus.Completed ? DbaAgentActionStatus.Applied : DbaAgentActionStatus.Failed,
                result.Status == QueryExecutionStatus.Completed
                    ? $"Consulta de sólo lectura completada en {result.Duration.TotalMilliseconds:N0} ms."
                    : result.ErrorMessage ?? "La consulta no se completó.",
                result, DateTimeOffset.UtcNow, false, "Transacción READ ONLY finalizada con ROLLBACK");
            activities.Add(Activity(DbaAgentStage.Verifying, "Verificando resultado",
                actionResult.Summary, "execute_read_only", result.Status != QueryExecutionStatus.Completed));
            await AuditAsync(conversationId, request, "tool", "execute_read_only", DbaAgentStage.Verifying,
                DbaAgentRisk.ReadOnly, SqlFingerprint(sql,
                    result.Messages.Append($"filas={result.Rows.Count}; afectadas={result.RowsAffected}; truncado={result.IsTruncated}")),
                result.Status == QueryExecutionStatus.Completed, watch.ElapsedMilliseconds,
                actionResult.ActionId, cancellationToken);
            plan = CompleteExecutionStep(plan, result.Status == QueryExecutionStatus.Completed, actionResult.Summary);
            await store.SavePlanAsync(plan, cancellationToken);
            await RememberAsync(request, plan, operational.ToString(), cancellationToken);
            return new DbaAgentPreparation(conversationId, operational.ToString(), activities,
                AutomaticResult: actionResult, Plan: plan);
        }

        if (explicitExecution && policy.Risk != DbaAgentRisk.ReadOnly)
        {
            var action = new PendingDbaAction(Guid.NewGuid(), ActionTitle(policy), sql, policy.Risk,
                policy.CanExecute && validation.IsValid, policy.IsTransactional, policy.Summary,
                validation, DateTimeOffset.UtcNow);
            _pending[action.Id] = new PreparedAction(request, action, conversationId,
                DateTimeOffset.UtcNow.AddMinutes(settings.AgentActionExpiryMinutes));
            operational.AppendLine("Estado de la acción solicitada:")
                .AppendLine(JsonSerializer.Serialize(new
                {
                    actionId = action.Id,
                    status = "waiting_for_human_approval",
                    risk = action.Risk.ToString(),
                    transactional = action.IsTransactional,
                    instruction = "No afirmar que se ejecutó. El usuario debe elegir Probar o Aprobar en DBPilot."
                }));
            activities.Add(Activity(DbaAgentStage.WaitingForApproval, "Esperando aprobación",
                "Revise el SQL. Puede probarlo con ROLLBACK o aprobar su aplicación con COMMIT.",
                "approval_gate"));
            await AuditAsync(conversationId, request, "approval_requested", "approval_gate",
                DbaAgentStage.WaitingForApproval, policy.Risk, SqlFingerprint(sql, validation.Warnings),
                true, 0, action.Id, cancellationToken);
            plan = CompleteApprovalStep(plan);
            await store.SavePlanAsync(plan, cancellationToken);
            return new DbaAgentPreparation(conversationId, operational.ToString(), activities, action, Plan: plan);
        }

        await store.SavePlanAsync(plan, cancellationToken);
        return new DbaAgentPreparation(conversationId, EmptyToNull(operational), activities, Plan: plan);
    }

    public async Task<AgentSqlValidation> ValidateSuggestedSqlAsync(
        SqlAssistantRequest request,
        string sql,
        CancellationToken cancellationToken) =>
        await validator.ValidateAsync(request, sql, cancellationToken);

    public async Task PersistAssistantTurnAsync(Guid conversationId, string author, string content,
        string? suggestedSql, Guid? actionId, CancellationToken cancellationToken)
    {
        if (!settingsService.Current.PersistAgentHistory) return;
        await store.AppendTurnAsync(new DbaAgentStoredTurn(conversationId, DateTimeOffset.UtcNow,
            AiConversationRole.Assistant, author, content, suggestedSql, actionId), cancellationToken);
    }

    public async Task<DbaAgentActionResult> ExecuteActionAsync(
        Guid actionId,
        DbaAgentExecutionMode mode,
        CancellationToken cancellationToken)
    {
        if (!_pending.TryGetValue(actionId, out var prepared))
            return new DbaAgentActionResult(actionId, DbaAgentActionStatus.Failed,
                "La aprobación caducó. Solicite nuevamente la acción al agente.", null,
                DateTimeOffset.UtcNow, false);

        if (DateTimeOffset.UtcNow >= prepared.ExpiresAt)
        {
            _pending.TryRemove(actionId, out _);
            return new DbaAgentActionResult(actionId, DbaAgentActionStatus.Failed,
                "La aprobación caducó por seguridad. Solicite nuevamente la acción al agente.", null,
                DateTimeOffset.UtcNow, false, "No se ejecutó SQL");
        }

        var currentPolicy = DbaAgentSqlPolicy.Classify(prepared.Action.Sql);
        var currentValidation = await validator.ValidateAsync(prepared.Request, prepared.Action.Sql, cancellationToken);
        if (!currentPolicy.CanExecute || !currentValidation.IsValid || currentPolicy.Risk != prepared.Action.Risk)
        {
            _pending.TryRemove(actionId, out _);
            return new DbaAgentActionResult(actionId, DbaAgentActionStatus.Failed,
                "La acción cambió o dejó de superar la validación; no se ejecutó. Genérela nuevamente.", null,
                DateTimeOffset.UtcNow, false, "Revalidación inmediata rechazada");
        }

        var watch = Stopwatch.StartNew();
        var result = await tools.ExecuteTransactionalAsync(prepared.Request, prepared.Action, mode,
            settingsService.Current.AgentStatementTimeoutSeconds, cancellationToken);
        var stage = result.Status is DbaAgentActionStatus.Applied or DbaAgentActionStatus.PreviewedAndRolledBack
            ? DbaAgentStage.Verifying : result.Status == DbaAgentActionStatus.Cancelled
                ? DbaAgentStage.Cancelled : DbaAgentStage.Failed;
        await AuditAsync(prepared.ConversationId, prepared.Request,
            mode == DbaAgentExecutionMode.ApplyCommit ? "action_committed" : "action_previewed",
            "transaction_executor", stage, prepared.Action.Risk,
            SqlFingerprint(prepared.Action.Sql, [result.Summary]),
            stage == DbaAgentStage.Verifying, watch.ElapsedMilliseconds, actionId, cancellationToken);
        await PersistAssistantTurnAsync(prepared.ConversationId, "DBPilot",
            result.Summary + (result.Verification is null ? string.Empty : $" {result.Verification}."),
            null, actionId, cancellationToken);
        var storedPlan = await store.LoadPlanAsync(prepared.ConversationId, cancellationToken);
        if (storedPlan is not null)
        {
            var approval = storedPlan.Steps.LastOrDefault(step => step.Tool == "approval_gate");
            if (approval is not null)
                storedPlan = UpdateStep(storedPlan, approval.Id, step => step with
                {
                    Status = result.Status == DbaAgentActionStatus.PreviewedAndRolledBack
                        ? DbaAgentStepStatus.WaitingForApproval
                        : stage == DbaAgentStage.Verifying ? DbaAgentStepStatus.Completed : DbaAgentStepStatus.Failed,
                    Attempts = step.Attempts + 1,
                    Evidence = Limit($"{result.Summary} {result.Verification}", 2000),
                    Error = stage == DbaAgentStage.Failed ? result.Summary : null,
                    CompletedAt = result.Status == DbaAgentActionStatus.PreviewedAndRolledBack
                        ? null : DateTimeOffset.UtcNow
                });
            storedPlan = storedPlan with
            {
                Status = result.Status == DbaAgentActionStatus.PreviewedAndRolledBack
                    ? DbaAgentPlanStatus.WaitingForApproval
                    : stage == DbaAgentStage.Verifying ? DbaAgentPlanStatus.Completed : DbaAgentPlanStatus.Failed,
                Summary = result.Summary, UpdatedAt = DateTimeOffset.UtcNow
            };
            await store.SavePlanAsync(storedPlan, cancellationToken);
        }
        if (result.Status is DbaAgentActionStatus.Applied or DbaAgentActionStatus.Failed or DbaAgentActionStatus.Cancelled)
            _pending.TryRemove(actionId, out _);
        if (result.ChangesPersisted && prepared.Request.Connection is not null)
            tools.InvalidateCache(prepared.Request.Connection.Id, prepared.Request.Database,
                DbaAgentSqlPolicy.Tokenize(prepared.Action.Sql));
        return result;
    }

    public async Task RejectActionAsync(Guid actionId, CancellationToken cancellationToken)
    {
        if (!_pending.TryRemove(actionId, out var prepared)) return;
        await AuditAsync(prepared.ConversationId, prepared.Request, "action_rejected", "approval_gate",
            DbaAgentStage.Cancelled, prepared.Action.Risk, SqlFingerprint(prepared.Action.Sql, []),
            true, 0, actionId, cancellationToken);
        var plan = await store.LoadPlanAsync(prepared.ConversationId, cancellationToken);
        if (plan is not null)
        {
            var step = plan.Steps.LastOrDefault(item => item.Tool == "approval_gate");
            if (step is not null)
                plan = UpdateStep(plan, step.Id, item => item with
                {
                    Status = DbaAgentStepStatus.Skipped, Evidence = "El usuario rechazó la acción.",
                    CompletedAt = DateTimeOffset.UtcNow
                });
            await store.SavePlanAsync(plan with { Status = DbaAgentPlanStatus.Cancelled,
                Summary = "Acción rechazada; no se ejecutó SQL.", UpdatedAt = DateTimeOffset.UtcNow }, cancellationToken);
        }
    }

    public Task<IReadOnlyList<DbaAgentConversationSummary>> ListConversationsAsync(int limit,
        CancellationToken cancellationToken) => store.ListConversationsAsync(limit, cancellationToken);

    public Task<IReadOnlyList<DbaAgentStoredTurn>> LoadConversationAsync(Guid id,
        CancellationToken cancellationToken) => store.LoadConversationAsync(id, cancellationToken);

    public Task DeleteConversationAsync(Guid id, CancellationToken cancellationToken) =>
        store.DeleteConversationAsync(id, cancellationToken);

    public Task<DbaAgentPlan?> LoadPlanAsync(Guid id, CancellationToken cancellationToken) =>
        store.LoadPlanAsync(id, cancellationToken);

    public Task<IReadOnlyList<DbaAgentAuditEntry>> ListAuditAsync(Guid? conversationId, int limit,
        CancellationToken cancellationToken) => store.ListAuditAsync(conversationId, limit, cancellationToken);

    private async Task AuditAsync(Guid conversationId, SqlAssistantRequest request, string eventType,
        string tool, DbaAgentStage stage, DbaAgentRisk risk, string detail, bool succeeded,
        long duration, Guid? actionId, CancellationToken cancellationToken)
    {
        await store.AppendAuditAsync(new DbaAgentAuditEntry(Guid.NewGuid(), conversationId,
            DateTimeOffset.UtcNow, eventType, tool, stage, risk, detail,
            request.Connection?.Id, request.Database, actionId, succeeded, duration), cancellationToken);
    }

    private static DbaAgentActivity Activity(DbaAgentStage stage, string title, string detail,
        string? tool = null, bool isError = false) =>
        new(stage, title, detail, DateTimeOffset.UtcNow, tool, isError);

    private static DbaDiagnosticKind? DetectDiagnostic(string prompt)
    {
        var value = prompt.ToLowerInvariant();
        if (ContainsAny(value, "bloqueo", "locks", "sesiones", "esperas", "deadlock"))
            return DbaDiagnosticKind.SessionsAndLocks;
        if (ContainsAny(value, "pg_stat_statements", "consultas lentas", "rendimiento", "performance"))
            return DbaDiagnosticKind.QueryPerformance;
        if (ContainsAny(value, "índice", "indice", "indexes", "sequential scan", "bloat"))
            return DbaDiagnosticKind.Indexes;
        if (ContainsAny(value, "configuración", "configuracion", "pg_settings", "reinicio"))
            return DbaDiagnosticKind.Configuration;
        if (ContainsAny(value, "salud", "health", "estado de la base", "diagnóstico", "diagnostico"))
            return DbaDiagnosticKind.DatabaseHealth;
        return null;
    }

    private static bool IsExplicitExecutionRequest(string prompt)
    {
        var value = prompt.ToLowerInvariant();
        return ContainsAny(value, "ejecuta", "ejecutar", "aplica", "aplicar", "corre esta", "realiza esta") &&
               !ContainsAny(value, "no ejecutar", "sin ejecutar", "no apliques", "solo explica", "sólo explica");
    }

    private static bool IsExplainRequest(string prompt)
    {
        var value = prompt.ToLowerInvariant();
        return ContainsAny(value, "explain", "plan de ejecución", "plan de ejecucion", "estima el plan", "estimar plan");
    }

    private static string? ExtractSql(SqlAssistantRequest request)
    {
        var match = Regex.Match(request.Prompt, "```(?:sql|postgresql)?\\s*([\\s\\S]*?)```",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (match.Success) return match.Groups[1].Value.Trim();
        return string.IsNullOrWhiteSpace(request.ActiveSql) ? null : request.ActiveSql.Trim();
    }

    private static string ActionTitle(DbaSqlPolicyDecision policy) => policy.Risk switch
    {
        DbaAgentRisk.DataChange => "Aplicar modificación de datos",
        DbaAgentRisk.SchemaChange => "Aplicar cambio de esquema",
        DbaAgentRisk.Administrative => "Aplicar operación administrativa",
        DbaAgentRisk.Destructive => "Aplicar operación destructiva",
        _ => "Ejecutar acción PostgreSQL"
    };

    private static string DiagnosticDescription(DbaDiagnosticKind kind) => kind switch
    {
        DbaDiagnosticKind.SessionsAndLocks => "Consultando sesiones, esperas y bloqueos actuales.",
        DbaDiagnosticKind.QueryPerformance => "Consultando pg_stat_statements y estadísticas de ejecución.",
        DbaDiagnosticKind.Indexes => "Consultando uso real de tablas e índices.",
        DbaDiagnosticKind.Configuration => "Consultando parámetros modificados o pendientes de reinicio.",
        DbaDiagnosticKind.PermissionsAndRls => "Consultando roles, privilegios y políticas RLS.",
        DbaDiagnosticKind.Dependencies => "Consultando dependencias entre objetos.",
        DbaDiagnosticKind.MaintenanceAndBloat => "Consultando autovacuum, tuplas muertas y bloat estimado.",
        DbaDiagnosticKind.Partitions => "Consultando jerarquías y límites de particiones.",
        DbaDiagnosticKind.ReplicationAndWal => "Consultando WAL, slots y estado de replicación.",
        DbaDiagnosticKind.DataQuality => "Consultando señales de integridad y calidad.",
        DbaDiagnosticKind.BackupReadiness => "Verificando preparación para backup y recuperación.",
        DbaDiagnosticKind.SchemaComparison => "Comparando estructuras entre los esquemas indicados.",
        _ => "Consultando salud, transacciones, cache y archivos temporales."
    };

    private static string ToolName(DbaDiagnosticKind kind) => DbaAgentPlanBuilder.ToolName(kind);

    private static string ResultContext(QueryResult result, bool includeRows)
    {
        var payload = new
        {
            status = result.Status.ToString(),
            columns = result.ColumnNames,
            rows = includeRows
                ? result.Rows.Take(50).Select(row => row.Select(ValueForContext).ToArray()).ToArray()
                : [],
            rowCount = result.Rows.Count,
            result.RowsAffected,
            durationMs = result.Duration.TotalMilliseconds,
            result.IsTruncated,
            result.ErrorMessage,
            messages = result.Messages.Take(20)
        };
        return JsonSerializer.Serialize(payload);
    }

    private static object? ValueForContext(object? value)
    {
        if (value is null or DBNull) return null;
        if (value is byte[] bytes) return $"[bytea {bytes.Length} bytes]";
        var text = Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
        return text.Length <= 1000 ? text : text[..1000];
    }

    private static string SqlFingerprint(string sql, IEnumerable<string> details)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sql)))[..16];
        var preview = SqlAssistantSafety.PrepareSql(sql, anonymizeLiterals: true)
            .Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (preview.Length > 500) preview = preview[..500];
        return $"sha256={hash}; sql={preview}; detalle={string.Join(" | ", details.Take(5))}";
    }

    private static bool ContainsAny(string value, params string[] fragments) => fragments.Any(value.Contains);
    private static string? EmptyToNull(StringBuilder builder) => builder.Length == 0 ? null : builder.ToString();
    private static string Limit(string value, int length) => value.Length <= length ? value : value[..length];

    private static DbaAgentPlan UpdateStep(DbaAgentPlan plan, Guid stepId,
        Func<DbaAgentPlanStep, DbaAgentPlanStep> update) => plan with
    {
        Steps = plan.Steps.Select(step => step.Id == stepId ? update(step) : step).ToArray(),
        UpdatedAt = DateTimeOffset.UtcNow
    };

    private static DbaAgentPlan CompleteExecutionStep(DbaAgentPlan plan, bool succeeded, string evidence)
    {
        var step = plan.Steps.LastOrDefault(item => item.Tool is "execute_read_only" or "approval_gate");
        if (step is not null)
            plan = UpdateStep(plan, step.Id, current => current with
            {
                Status = succeeded ? DbaAgentStepStatus.Completed : DbaAgentStepStatus.Failed,
                Attempts = 1, Evidence = Limit(evidence, 2000), CompletedAt = DateTimeOffset.UtcNow
            });
        return plan with
        {
            Status = succeeded ? DbaAgentPlanStatus.Completed : DbaAgentPlanStatus.Failed,
            Summary = evidence, UpdatedAt = DateTimeOffset.UtcNow
        };
    }

    private static DbaAgentPlan CompleteApprovalStep(DbaAgentPlan plan)
    {
        var step = plan.Steps.LastOrDefault(item => item.Tool == "approval_gate");
        if (step is not null)
            plan = UpdateStep(plan, step.Id, current => current with
            {
                Status = DbaAgentStepStatus.WaitingForApproval, Attempts = 1,
                Evidence = "SQL, riesgo, validación y modo transaccional preparados para revisión humana."
            });
        return plan with { Status = DbaAgentPlanStatus.WaitingForApproval,
            Summary = "Esperando aprobación humana explícita.", UpdatedAt = DateTimeOffset.UtcNow };
    }

    private async Task RememberAsync(SqlAssistantRequest request, DbaAgentPlan plan, string content,
        CancellationToken cancellationToken)
    {
        if (!settingsService.Current.EnableSemanticMemory || string.IsNullOrWhiteSpace(request.Database) ||
            string.IsNullOrWhiteSpace(content)) return;
        var objects = DbaAgentSqlPolicy.Tokenize(string.Join('\n', request.ActiveObject, request.ActiveSql))
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(40).ToArray();
        await store.AppendMemoryAsync(new DbaAgentMemoryItem(Guid.NewGuid(), DateTimeOffset.UtcNow,
            request.Database, "verified_agent_result", Limit(content, 16_000), objects), cancellationToken);
    }

    private static bool TryExtractSchemaComparison(string prompt, out string source, out string target)
    {
        var match = Regex.Match(prompt,
            "(?:esquemas?|schemas?)\\s+[\\\"]?(?<source>[A-Za-z_][A-Za-z0-9_$]*)[\\\"]?\\s+(?:y|con|vs\\.?|contra)\\s+[\\\"]?(?<target>[A-Za-z_][A-Za-z0-9_$]*)[\\\"]?",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        source = match.Success ? match.Groups["source"].Value : string.Empty;
        target = match.Success ? match.Groups["target"].Value : string.Empty;
        return match.Success;
    }
}
