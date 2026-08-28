using DBPilot.Domain.Entities;

namespace DBPilot.Application.AI;

public enum DbaAgentStage
{
    Planning,
    Inspecting,
    Validating,
    WaitingForApproval,
    Acting,
    Verifying,
    Completed,
    Failed,
    Cancelled
}

public enum DbaAgentRisk
{
    ReadOnly,
    DataChange,
    SchemaChange,
    Administrative,
    Destructive,
    Prohibited
}

public enum DbaAgentExecutionMode
{
    PreviewRollback,
    ApplyCommit
}

public enum DbaAgentActionStatus
{
    PendingApproval,
    Rejected,
    PreviewedAndRolledBack,
    Applied,
    Failed,
    Cancelled
}

public enum DbaDiagnosticKind
{
    DatabaseHealth,
    SessionsAndLocks,
    QueryPerformance,
    Indexes,
    Configuration,
    PermissionsAndRls,
    Dependencies,
    MaintenanceAndBloat,
    Partitions,
    ReplicationAndWal,
    DataQuality,
    BackupReadiness,
    SchemaComparison
}

public enum DbaAgentPlanStatus
{
    Planned,
    Running,
    WaitingForApproval,
    Completed,
    Failed,
    Cancelled
}

public enum DbaAgentStepStatus
{
    Pending,
    Running,
    Completed,
    Failed,
    Skipped,
    WaitingForApproval
}

public sealed record DbaAgentPlanStep(
    Guid Id,
    int Order,
    string Title,
    string Tool,
    string Precondition,
    string CompletionCriteria,
    DbaAgentStepStatus Status = DbaAgentStepStatus.Pending,
    int Attempts = 0,
    int MaxAttempts = 1,
    string? Evidence = null,
    string? Error = null,
    DateTimeOffset? StartedAt = null,
    DateTimeOffset? CompletedAt = null,
    IReadOnlyList<Guid>? DependsOn = null);

public sealed record DbaAgentPlan(
    Guid Id,
    Guid ConversationId,
    string Goal,
    DbaAgentRisk Risk,
    DbaAgentPlanStatus Status,
    IReadOnlyList<DbaAgentPlanStep> Steps,
    int MaxSteps,
    int TimeoutSeconds,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string? Database = null,
    string? Summary = null);

public sealed record DbaAgentMemoryItem(
    Guid Id,
    DateTimeOffset OccurredAt,
    string Database,
    string Kind,
    string Content,
    IReadOnlyList<string> ObjectNames,
    double Relevance = 0);

public sealed record DbaAgentActivity(
    DbaAgentStage Stage,
    string Title,
    string Detail,
    DateTimeOffset OccurredAt,
    string? ToolName = null,
    bool IsError = false);

public sealed record AgentSqlValidation(
    bool IsValid,
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> Warnings,
    string ValidationMode,
    int? PostgreSqlVersion = null);

public sealed record PendingDbaAction(
    Guid Id,
    string Title,
    string Sql,
    DbaAgentRisk Risk,
    bool CanExecute,
    bool IsTransactional,
    string Summary,
    AgentSqlValidation Validation,
    DateTimeOffset CreatedAt);

public sealed record DbaAgentActionResult(
    Guid ActionId,
    DbaAgentActionStatus Status,
    string Summary,
    QueryResult? Result,
    DateTimeOffset CompletedAt,
    bool ChangesPersisted,
    string? Verification = null);

public sealed record DbaAgentConversationSummary(
    Guid Id,
    string Title,
    DateTimeOffset StartedAt,
    DateTimeOffset UpdatedAt,
    string? Database,
    int TurnCount);

public sealed record DbaAgentStoredTurn(
    Guid ConversationId,
    DateTimeOffset OccurredAt,
    AiConversationRole Role,
    string Author,
    string Content,
    string? SuggestedSql = null,
    Guid? ActionId = null,
    string? Database = null);

public sealed record DbaAgentAuditEntry(
    Guid Id,
    Guid ConversationId,
    DateTimeOffset OccurredAt,
    string EventType,
    string Tool,
    DbaAgentStage Stage,
    DbaAgentRisk Risk,
    string Detail,
    Guid? ConnectionId,
    string? Database,
    Guid? ActionId,
    bool Succeeded,
    long DurationMilliseconds);

public interface IAgentSqlValidator
{
    Task<AgentSqlValidation> ValidateAsync(
        SqlAssistantRequest request,
        string sql,
        CancellationToken cancellationToken = default);
}

public interface IDbaAgentStore
{
    Task AppendTurnAsync(DbaAgentStoredTurn turn, CancellationToken cancellationToken = default);
    Task AppendAuditAsync(DbaAgentAuditEntry entry, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<DbaAgentConversationSummary>> ListConversationsAsync(
        int limit = 50,
        CancellationToken cancellationToken = default);
    Task<IReadOnlyList<DbaAgentStoredTurn>> LoadConversationAsync(
        Guid conversationId,
        CancellationToken cancellationToken = default);
    Task DeleteConversationAsync(Guid conversationId, CancellationToken cancellationToken = default);

    Task SavePlanAsync(DbaAgentPlan plan, CancellationToken cancellationToken = default) => Task.CompletedTask;
    Task<DbaAgentPlan?> LoadPlanAsync(Guid conversationId, CancellationToken cancellationToken = default) =>
        Task.FromResult<DbaAgentPlan?>(null);
    Task<IReadOnlyList<DbaAgentAuditEntry>> ListAuditAsync(Guid? conversationId = null, int limit = 500,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<DbaAgentAuditEntry>>([]);
    Task AppendMemoryAsync(DbaAgentMemoryItem item, CancellationToken cancellationToken = default) => Task.CompletedTask;
    Task<IReadOnlyList<DbaAgentMemoryItem>> SearchMemoryAsync(string database, string query, int limit = 8,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<DbaAgentMemoryItem>>([]);
}
