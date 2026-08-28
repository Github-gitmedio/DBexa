using System.Runtime.CompilerServices;

namespace DBPilot.Application.AI;

public interface ISqlAssistantService
{
    IAsyncEnumerable<SqlAssistantUpdate> StreamResponseAsync(
        SqlAssistantRequest request,
        CancellationToken cancellationToken = default);

    Task<AiConnectionTestResult> TestConnectionAsync(
        AiAssistantSettings settings,
        CancellationToken cancellationToken = default);

    Task<DbaAgentActionResult> ExecuteActionAsync(
        Guid actionId,
        DbaAgentExecutionMode mode,
        CancellationToken cancellationToken = default);

    Task RejectActionAsync(Guid actionId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<DbaAgentConversationSummary>> ListConversationsAsync(
        int limit = 50,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<DbaAgentStoredTurn>> LoadConversationAsync(
        Guid conversationId,
        CancellationToken cancellationToken = default);

    Task DeleteConversationAsync(Guid conversationId, CancellationToken cancellationToken = default);

    Task<DbaAgentPlan?> LoadPlanAsync(Guid conversationId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<DbaAgentAuditEntry>> ListAuditAsync(Guid? conversationId = null, int limit = 500,
        CancellationToken cancellationToken = default);
}

public interface IAiAssistantSettingsService
{
    AiAssistantSettings Current { get; }
    event EventHandler? SettingsChanged;
    Task LoadAsync(CancellationToken cancellationToken = default);
    Task SaveAsync(AiAssistantSettings settings, CancellationToken cancellationToken = default);
}

public interface ISecretProtectionService
{
    byte[] Protect(string plainText);
    string Unprotect(byte[] cipherText);
}
