using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.IO;

namespace DBPilot.Presentation.Services;

public sealed record StoredExecutionPlan(
    Guid Id,
    DateTime CapturedAtUtc,
    Guid? ConnectionId,
    string? Database,
    string SqlFingerprint,
    string SqlPreview,
    string PlanJson,
    double TotalCost,
    double ExecutionTime,
    int OperatorCount,
    bool IsAnalyzed);

/// <summary>
/// Historial local independiente de la base de metadatos SQLite. El archivo JSON evita cambiar
/// el esquema existente (EnsureCreated no migra instalaciones previas) y se reemplaza de forma
/// atómica para sobrevivir a un cierre inesperado.
/// </summary>
public sealed class ExecutionPlanHistoryService
{
    private const int MaximumEntries = 120;
    private readonly string _filePath;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public ExecutionPlanHistoryService(string? appDataDirectory = null)
    {
        var directory = appDataDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            ProductBrand.AppDataDirectoryName);
        Directory.CreateDirectory(directory);
        _filePath = Path.Combine(directory, "execution-plan-history.json");
    }

    public async Task<IReadOnlyList<StoredExecutionPlan>> GetAsync(Guid? connectionId, string? database,
        string? sqlFingerprint = null, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var entries = await ReadUnsafeAsync(cancellationToken);
            return entries.Where(entry => connectionId is null || entry.ConnectionId == connectionId)
                .Where(entry => string.IsNullOrWhiteSpace(database) ||
                                string.Equals(entry.Database, database, StringComparison.OrdinalIgnoreCase))
                .Where(entry => string.IsNullOrWhiteSpace(sqlFingerprint) ||
                                entry.SqlFingerprint == sqlFingerprint)
                .OrderByDescending(entry => entry.CapturedAtUtc)
                .ToArray();
        }
        finally { _gate.Release(); }
    }

    public async Task RecordAsync(StoredExecutionPlan entry, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var entries = await ReadUnsafeAsync(cancellationToken);
            entries.Insert(0, entry);
            if (entries.Count > MaximumEntries)
                entries.RemoveRange(MaximumEntries, entries.Count - MaximumEntries);
            var temporary = _filePath + ".tmp";
            await File.WriteAllTextAsync(temporary,
                JsonSerializer.Serialize(entries, new JsonSerializerOptions { WriteIndented = true }), cancellationToken);
            File.Move(temporary, _filePath, overwrite: true);
        }
        finally { _gate.Release(); }
    }

    private async Task<List<StoredExecutionPlan>> ReadUnsafeAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_filePath)) return [];
        try
        {
            var json = await File.ReadAllTextAsync(_filePath, cancellationToken);
            return JsonSerializer.Deserialize<List<StoredExecutionPlan>>(json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public static string Fingerprint(string? sql)
    {
        var normalized = Regex.Replace((sql ?? string.Empty).Trim().TrimEnd(';'), @"\s+", " ",
            RegexOptions.CultureInvariant).ToLowerInvariant();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
    }
}
