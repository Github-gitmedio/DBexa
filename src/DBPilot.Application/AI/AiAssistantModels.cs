using DBPilot.Domain.Entities;

namespace DBPilot.Application.AI;

public enum AiProviderKind
{
    Local,
    OpenAiCompatible
}

public enum AiConversationRole
{
    User,
    Assistant
}

public sealed record AiConversationTurn(AiConversationRole Role, string Content);

public sealed record SqlAssistantRequest(
    string Prompt,
    string? ActiveSql,
    string? Database,
    string? ProviderName,
    IReadOnlyList<AiConversationTurn> History,
    DatabaseConnection? Connection = null,
    string? ActiveObject = null,
    Guid? ConversationId = null);

public sealed record SqlAssistantUpdate(
    string Content,
    bool IsComplete = false,
    string? SuggestedSql = null,
    string? ProviderDisplayName = null,
    DbaAgentActivity? Activity = null,
    PendingDbaAction? PendingAction = null,
    DbaAgentActionResult? ActionResult = null,
    Guid? ConversationId = null,
    DbaAgentPlan? Plan = null);

public sealed record AiConnectionTestResult(bool Succeeded, string Message);

public sealed class AiAssistantSettings
{
    public AiProviderKind Provider { get; set; } = AiProviderKind.Local;
    public string Endpoint { get; set; } = "http://localhost:11434/v1";
    public string Model { get; set; } = "qwen2.5-coder:3b";
    public string ApiKey { get; set; } = string.Empty;
    public double Temperature { get; set; } = 0.15;
    public int MaxOutputTokens { get; set; } = 768;
    public int TimeoutSeconds { get; set; } = 120;
    public bool SendActiveSql { get; set; } = true;
    public bool AnonymizeSqlLiterals { get; set; } = true;
    public bool UseDatabaseContext { get; set; } = true;
    public bool EnableDbaAgent { get; set; } = true;
    public bool AllowReadOnlyTools { get; set; } = true;
    public bool AllowRemoteResultSharing { get; set; }
    public bool PersistAgentHistory { get; set; } = true;
    public int AgentStatementTimeoutSeconds { get; set; } = 15;
    public int AgentMaxRows { get; set; } = 200;
    public int AgentMaxSteps { get; set; } = 8;
    public int AgentPlanTimeoutSeconds { get; set; } = 45;
    public int AgentMaxRetries { get; set; } = 1;
    public int AgentActionExpiryMinutes { get; set; } = 20;
    public bool EnableSemanticMemory { get; set; } = true;

    public AiAssistantSettings Clone() => new()
    {
        Provider = Provider,
        Endpoint = Endpoint,
        Model = Model,
        ApiKey = ApiKey,
        Temperature = Temperature,
        MaxOutputTokens = MaxOutputTokens,
        TimeoutSeconds = TimeoutSeconds,
        SendActiveSql = SendActiveSql,
        AnonymizeSqlLiterals = AnonymizeSqlLiterals,
        UseDatabaseContext = UseDatabaseContext,
        EnableDbaAgent = EnableDbaAgent,
        AllowReadOnlyTools = AllowReadOnlyTools,
        AllowRemoteResultSharing = AllowRemoteResultSharing,
        PersistAgentHistory = PersistAgentHistory,
        AgentStatementTimeoutSeconds = AgentStatementTimeoutSeconds,
        AgentMaxRows = AgentMaxRows,
        AgentMaxSteps = AgentMaxSteps,
        AgentPlanTimeoutSeconds = AgentPlanTimeoutSeconds,
        AgentMaxRetries = AgentMaxRetries,
        AgentActionExpiryMinutes = AgentActionExpiryMinutes,
        EnableSemanticMemory = EnableSemanticMemory
    };
}

public static class AiAssistantSettingsValidator
{
    public static void Validate(AiAssistantSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (settings.Temperature is < 0 or > 2)
            throw new ArgumentOutOfRangeException(nameof(settings), "La temperatura debe estar entre 0 y 2.");
        if (settings.MaxOutputTokens is < 128 or > 32768)
            throw new ArgumentOutOfRangeException(nameof(settings), "El máximo de tokens debe estar entre 128 y 32.768.");
        if (settings.TimeoutSeconds is < 5 or > 900)
            throw new ArgumentOutOfRangeException(nameof(settings), "El tiempo de espera debe estar entre 5 y 900 segundos.");
        if (settings.AgentStatementTimeoutSeconds is < 1 or > 120)
            throw new ArgumentOutOfRangeException(nameof(settings), "El timeout del agente debe estar entre 1 y 120 segundos.");
        if (settings.AgentMaxRows is < 1 or > 1000)
            throw new ArgumentOutOfRangeException(nameof(settings), "El máximo de filas del agente debe estar entre 1 y 1.000.");
        if (settings.AgentMaxSteps is < 2 or > 20)
            throw new ArgumentOutOfRangeException(nameof(settings), "El plan del agente debe contener entre 2 y 20 pasos.");
        if (settings.AgentPlanTimeoutSeconds is < 5 or > 300)
            throw new ArgumentOutOfRangeException(nameof(settings), "El timeout del plan debe estar entre 5 y 300 segundos.");
        if (settings.AgentMaxRetries is < 0 or > 3)
            throw new ArgumentOutOfRangeException(nameof(settings), "Los reintentos del agente deben estar entre 0 y 3.");
        if (settings.AgentActionExpiryMinutes is < 1 or > 120)
            throw new ArgumentOutOfRangeException(nameof(settings), "La aprobación debe caducar entre 1 y 120 minutos.");
        if (settings.Provider != AiProviderKind.OpenAiCompatible)
            return;
        if (string.IsNullOrWhiteSpace(settings.Model))
            throw new ArgumentException("Debe indicar un modelo.", nameof(settings));
        if (!string.IsNullOrWhiteSpace(settings.Endpoint) &&
            (!Uri.TryCreate(settings.Endpoint, UriKind.Absolute, out var endpoint) ||
             endpoint.Scheme is not ("http" or "https")))
            throw new ArgumentException("El endpoint de IA no es válido.", nameof(settings));
        if (Uri.TryCreate(settings.Endpoint, UriKind.Absolute, out var remoteEndpoint) &&
            remoteEndpoint.Scheme == "http" && !remoteEndpoint.IsLoopback)
            throw new ArgumentException(
                "Los proveedores remotos deben utilizar HTTPS. HTTP sólo se permite para servicios locales.",
                nameof(settings));
    }
}
