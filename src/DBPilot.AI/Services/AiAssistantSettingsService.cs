using System.Text.Json;
using DBPilot.Application.AI;

namespace DBPilot.AI.Services;

public sealed record AiSettingsStorageOptions(string FilePath);

public sealed class AiAssistantSettingsService(
    AiSettingsStorageOptions storage,
    ISecretProtectionService secretProtection) : IAiAssistantSettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly SemaphoreSlim _gate = new(1, 1);

    public AiAssistantSettings Current { get; private set; } = new();
    public event EventHandler? SettingsChanged;

    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (!File.Exists(storage.FilePath))
                return;

            await using var stream = File.OpenRead(storage.FilePath);
            var document = await JsonSerializer.DeserializeAsync<AiSettingsDocument>(stream, JsonOptions, cancellationToken);
            if (document is not null)
            {
                var settings = document.ToSettings(secretProtection);
                AiAssistantSettingsValidator.Validate(settings);
                Current = settings;
            }
        }
        catch (JsonException)
        {
            Current = new AiAssistantSettings();
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            Current = new AiAssistantSettings();
        }
        catch (Exception exception) when (exception is FormatException or ArgumentException)
        {
            Current = new AiAssistantSettings();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveAsync(AiAssistantSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        AiAssistantSettingsValidator.Validate(settings);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            var directory = Path.GetDirectoryName(storage.FilePath);
            if (!string.IsNullOrWhiteSpace(directory))
                Directory.CreateDirectory(directory);

            var document = AiSettingsDocument.FromSettings(settings, secretProtection);
            var temporaryFile = storage.FilePath + ".tmp";
            await using (var stream = new FileStream(temporaryFile, FileMode.Create, FileAccess.Write, FileShare.None,
                             4096, FileOptions.Asynchronous))
            {
                await JsonSerializer.SerializeAsync(stream, document, JsonOptions, cancellationToken);
            }

            File.Move(temporaryFile, storage.FilePath, overwrite: true);
            Current = settings.Clone();
        }
        finally
        {
            _gate.Release();
        }

        SettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    private sealed class AiSettingsDocument
    {
        public AiProviderKind Provider { get; set; }
        public string Endpoint { get; set; } = "http://localhost:11434/v1";
        public string Model { get; set; } = "qwen2.5-coder:3b";
        public string EncryptedApiKey { get; set; } = string.Empty;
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

        public static AiSettingsDocument FromSettings(
            AiAssistantSettings settings,
            ISecretProtectionService protector) => new()
        {
            Provider = settings.Provider,
            Endpoint = settings.Endpoint.Trim(),
            Model = settings.Model.Trim(),
            EncryptedApiKey = string.IsNullOrEmpty(settings.ApiKey)
                ? string.Empty
                : Convert.ToBase64String(protector.Protect(settings.ApiKey)),
            Temperature = settings.Temperature,
            MaxOutputTokens = settings.MaxOutputTokens,
            TimeoutSeconds = settings.TimeoutSeconds,
            SendActiveSql = settings.SendActiveSql,
            AnonymizeSqlLiterals = settings.AnonymizeSqlLiterals,
            UseDatabaseContext = settings.UseDatabaseContext,
            EnableDbaAgent = settings.EnableDbaAgent,
            AllowReadOnlyTools = settings.AllowReadOnlyTools,
            AllowRemoteResultSharing = settings.AllowRemoteResultSharing,
            PersistAgentHistory = settings.PersistAgentHistory,
            AgentStatementTimeoutSeconds = settings.AgentStatementTimeoutSeconds,
            AgentMaxRows = settings.AgentMaxRows
        };

        public AiAssistantSettings ToSettings(ISecretProtectionService protector) => new()
        {
            Provider = Provider,
            Endpoint = Endpoint,
            Model = Model,
            ApiKey = string.IsNullOrEmpty(EncryptedApiKey)
                ? string.Empty
                : protector.Unprotect(Convert.FromBase64String(EncryptedApiKey)),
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
            AgentMaxRows = AgentMaxRows
        };
    }
}
