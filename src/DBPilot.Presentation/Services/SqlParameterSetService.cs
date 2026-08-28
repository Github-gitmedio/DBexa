using System.IO;
using System.Text.Json;
using DBPilot.Domain.ValueObjects;

namespace DBPilot.Presentation.Services;

public sealed record SavedSqlParameterValue(string? Value, SqlQueryParameterType Type);

public sealed record SavedSqlParameterSet(
    string Scope,
    string Signature,
    string Name,
    Dictionary<string, SavedSqlParameterValue> Values,
    DateTime ModifiedUtc);

/// <summary>Persiste conjuntos reutilizables sin almacenar SQL ni credenciales.</summary>
public sealed class SqlParameterSetService
{
    private readonly string? _path;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly JsonSerializerOptions _jsonOptions = new() { WriteIndented = true };
    private List<SavedSqlParameterSet>? _sets;

    public SqlParameterSetService(string? appDataDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(appDataDirectory)) return;
        Directory.CreateDirectory(appDataDirectory);
        _path = Path.Combine(appDataDirectory, "sql-parameter-sets.json");
    }

    public async Task<IReadOnlyList<SavedSqlParameterSet>> GetAsync(
        string scope,
        string signature,
        CancellationToken cancellationToken = default)
    {
        await EnsureLoadedAsync(cancellationToken);
        return _sets!
            .Where(set => set.Scope == scope && set.Signature == signature)
            .OrderByDescending(set => set.ModifiedUtc)
            .ToList();
    }

    public async Task SaveAsync(SavedSqlParameterSet value, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value.Name);
        await EnsureLoadedAsync(cancellationToken);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            _sets!.RemoveAll(set => set.Scope == value.Scope && set.Signature == value.Signature
                                    && string.Equals(set.Name, value.Name, StringComparison.OrdinalIgnoreCase));
            _sets.Add(value with { Name = value.Name.Trim(), ModifiedUtc = DateTime.UtcNow });
            await WriteAsync(cancellationToken);
        }
        finally { _gate.Release(); }
    }

    public async Task DeleteAsync(
        string scope,
        string signature,
        string name,
        CancellationToken cancellationToken = default)
    {
        await EnsureLoadedAsync(cancellationToken);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            _sets!.RemoveAll(set => set.Scope == scope && set.Signature == signature
                                    && string.Equals(set.Name, name, StringComparison.OrdinalIgnoreCase));
            await WriteAsync(cancellationToken);
        }
        finally { _gate.Release(); }
    }

    private async Task EnsureLoadedAsync(CancellationToken cancellationToken)
    {
        if (_sets is not null) return;
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_sets is not null) return;
            if (_path is null || !File.Exists(_path))
            {
                _sets = [];
                return;
            }
            try
            {
                await using var stream = File.OpenRead(_path);
                _sets = await JsonSerializer.DeserializeAsync<List<SavedSqlParameterSet>>(
                    stream, _jsonOptions, cancellationToken) ?? [];
            }
            catch (JsonException) { _sets = []; }
            catch (IOException) { _sets = []; }
        }
        finally { _gate.Release(); }
    }

    private async Task WriteAsync(CancellationToken cancellationToken)
    {
        if (_path is null) return;
        var temporary = _path + ".tmp";
        await using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            await JsonSerializer.SerializeAsync(stream, _sets, _jsonOptions, cancellationToken);
        File.Move(temporary, _path, overwrite: true);
    }
}
