using System.IO;
using System.Text.Json;

namespace DBPilot.Presentation.Services;

/// <summary>
/// Persiste el estado liviano del espacio de scripts sin tocar la base local ni el modelo EF.
/// Los recientes sobreviven a cierres normales; recovery.json solo sobrevive a un cierre
/// inesperado y se elimina al completar un cierre confirmado por el usuario.
/// </summary>
public sealed class SqlScriptWorkspaceService
{
    private const int MaximumRecentFiles = 12;
    private readonly string _recentPath;
    private readonly string _recoveryPath;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly JsonSerializerOptions _jsonOptions = new() { WriteIndented = true };

    public SqlScriptWorkspaceService(string appDataDirectory)
    {
        Directory.CreateDirectory(appDataDirectory);
        _recentPath = Path.Combine(appDataDirectory, "recent-scripts.json");
        _recoveryPath = Path.Combine(appDataDirectory, "script-recovery.json");
    }

    public async Task<IReadOnlyList<string>> GetRecentFilesAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await ReadJsonAsync<List<string>>(_recentPath, cancellationToken) ?? [];
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task AddRecentFileAsync(string filePath, CancellationToken cancellationToken = default)
    {
        var fullPath = Path.GetFullPath(filePath);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var recent = await ReadJsonAsync<List<string>>(_recentPath, cancellationToken) ?? [];
            recent.RemoveAll(path => string.Equals(path, fullPath, StringComparison.OrdinalIgnoreCase));
            recent.Insert(0, fullPath);
            if (recent.Count > MaximumRecentFiles)
                recent.RemoveRange(MaximumRecentFiles, recent.Count - MaximumRecentFiles);
            await WriteJsonAsync(_recentPath, recent, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task RemoveRecentFileAsync(string filePath, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var recent = await ReadJsonAsync<List<string>>(_recentPath, cancellationToken) ?? [];
            recent.RemoveAll(path => string.Equals(path, filePath, StringComparison.OrdinalIgnoreCase));
            await WriteJsonAsync(_recentPath, recent, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveRecoveryAsync(
        IReadOnlyCollection<SqlScriptRecoveryEntry> entries,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (entries.Count == 0)
            {
                DeleteRecoveryFile();
                return;
            }

            await WriteJsonAsync(_recoveryPath, entries, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<SqlScriptRecoveryEntry>> GetRecoveryAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await ReadJsonAsync<List<SqlScriptRecoveryEntry>>(_recoveryPath, cancellationToken) ?? [];
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task ClearRecoveryAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            DeleteRecoveryFile();
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<T?> ReadJsonAsync<T>(string path, CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
            return default;

        try
        {
            await using var stream = File.OpenRead(path);
            return await JsonSerializer.DeserializeAsync<T>(stream, _jsonOptions, cancellationToken);
        }
        catch (JsonException)
        {
            return default;
        }
        catch (IOException)
        {
            return default;
        }
    }

    private async Task WriteJsonAsync<T>(string path, T value, CancellationToken cancellationToken)
    {
        var temporaryPath = path + ".tmp";
        await using (var stream = new FileStream(temporaryPath, FileMode.Create, FileAccess.Write, FileShare.None))
            await JsonSerializer.SerializeAsync(stream, value, _jsonOptions, cancellationToken);
        File.Move(temporaryPath, path, overwrite: true);
    }

    private void DeleteRecoveryFile()
    {
        if (File.Exists(_recoveryPath))
            File.Delete(_recoveryPath);
    }
}

public sealed record SqlScriptRecoveryEntry(
    string Title,
    string SqlText,
    string? FilePath,
    DateTime SavedAtUtc);
