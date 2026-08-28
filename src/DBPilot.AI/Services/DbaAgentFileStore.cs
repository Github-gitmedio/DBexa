using System.Text.Json;
using DBPilot.Application.AI;

namespace DBPilot.AI.Services;

public sealed record DbaAgentStorageOptions(string RootDirectory);

/// <summary>
/// Persistencia deliberadamente independiente de la base SQLite local. De esta manera una
/// actualización del agente no exige migrar instalaciones existentes de DBPilot.
/// </summary>
public sealed class DbaAgentFileStore(DbaAgentStorageOptions options) : IDbaAgentStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly SemaphoreSlim _gate = new(1, 1);

    public Task AppendTurnAsync(DbaAgentStoredTurn turn, CancellationToken cancellationToken = default) =>
        AppendLineAsync(ConversationPath(turn.ConversationId), Normalize(turn), cancellationToken);

    public Task AppendAuditAsync(DbaAgentAuditEntry entry, CancellationToken cancellationToken = default) =>
        AppendLineAsync(Path.Combine(options.RootDirectory, "audit.jsonl"), entry, cancellationToken);

    public Task AppendMemoryAsync(DbaAgentMemoryItem item, CancellationToken cancellationToken = default) =>
        AppendLineAsync(Path.Combine(options.RootDirectory, "memory.jsonl"), item with
        {
            Content = Limit(item.Content, 16_000),
            Database = SingleLine(item.Database, 200),
            ObjectNames = item.ObjectNames.Select(value => SingleLine(value, 300)).Take(100).ToArray()
        }, cancellationToken);

    public async Task SavePlanAsync(DbaAgentPlan plan, CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(PlanDirectory);
        var path = PlanPath(plan.ConversationId);
        var temporary = path + ".tmp";
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(plan, JsonOptions), cancellationToken)
                .ConfigureAwait(false);
            File.Move(temporary, path, true);
        }
        finally { _gate.Release(); }
    }

    public async Task<DbaAgentPlan?> LoadPlanAsync(Guid conversationId,
        CancellationToken cancellationToken = default)
    {
        var path = PlanPath(conversationId);
        if (!File.Exists(path)) return null;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var json = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
            return JsonSerializer.Deserialize<DbaAgentPlan>(json, JsonOptions);
        }
        catch (JsonException) { return null; }
        finally { _gate.Release(); }
    }

    public async Task<IReadOnlyList<DbaAgentAuditEntry>> ListAuditAsync(Guid? conversationId = null,
        int limit = 500, CancellationToken cancellationToken = default)
    {
        var values = await ReadJsonLinesAsync<DbaAgentAuditEntry>(
            Path.Combine(options.RootDirectory, "audit.jsonl"), cancellationToken).ConfigureAwait(false);
        return values.Where(value => conversationId is null || value.ConversationId == conversationId)
            .OrderByDescending(value => value.OccurredAt).Take(Math.Clamp(limit, 1, 5000)).ToArray();
    }

    public async Task<IReadOnlyList<DbaAgentMemoryItem>> SearchMemoryAsync(string database, string query,
        int limit = 8, CancellationToken cancellationToken = default)
    {
        var items = await ReadJsonLinesAsync<DbaAgentMemoryItem>(
            Path.Combine(options.RootDirectory, "memory.jsonl"), cancellationToken).ConfigureAwait(false);
        var terms = SearchTerms(query);
        return items.Where(item => item.Database.Equals(database, StringComparison.OrdinalIgnoreCase))
            .Select(item => item with { Relevance = Score(item, terms) })
            .Where(item => item.Relevance > 0)
            .OrderByDescending(item => item.Relevance).ThenByDescending(item => item.OccurredAt)
            .Take(Math.Clamp(limit, 1, 30)).ToArray();
    }

    public async Task<IReadOnlyList<DbaAgentConversationSummary>> ListConversationsAsync(
        int limit = 50,
        CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(ConversationDirectory))
            return [];

        var files = Directory.EnumerateFiles(ConversationDirectory, "*.jsonl", SearchOption.TopDirectoryOnly)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .Take(limit <= 0 ? int.MaxValue : Math.Max(1, limit))
            .ToArray();
        var result = new List<DbaAgentConversationSummary>(files.Length);
        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var turns = await ReadTurnsAsync(file, cancellationToken).ConfigureAwait(false);
            if (turns.Count == 0) continue;
            var first = turns[0];
            var titleSource = turns.FirstOrDefault(turn => turn.Role == AiConversationRole.User)?.Content
                              ?? first.Content;
            result.Add(new DbaAgentConversationSummary(
                first.ConversationId,
                SingleLine(titleSource, 72),
                turns.Min(turn => turn.OccurredAt),
                turns.Max(turn => turn.OccurredAt),
                turns.Select(turn => turn.Database).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)),
                turns.Count));
        }
        return result.OrderByDescending(item => item.UpdatedAt).ToArray();
    }

    public Task<IReadOnlyList<DbaAgentStoredTurn>> LoadConversationAsync(
        Guid conversationId,
        CancellationToken cancellationToken = default) =>
        ReadTurnsAsReadOnlyAsync(ConversationPath(conversationId), cancellationToken);

    public async Task DeleteConversationAsync(Guid conversationId, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var path = ConversationPath(conversationId);
            if (File.Exists(path)) File.Delete(path);
            var plan = PlanPath(conversationId);
            if (File.Exists(plan)) File.Delete(plan);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task AppendLineAsync<T>(string path, T value, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var line = JsonSerializer.Serialize(value, JsonOptions) + Environment.NewLine;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await File.AppendAllTextAsync(path, line, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<IReadOnlyList<DbaAgentStoredTurn>> ReadTurnsAsReadOnlyAsync(
        string path,
        CancellationToken cancellationToken) =>
        await ReadTurnsAsync(path, cancellationToken).ConfigureAwait(false);

    private async Task<List<DbaAgentStoredTurn>> ReadTurnsAsync(string path, CancellationToken cancellationToken)
    {
        var result = new List<DbaAgentStoredTurn>();
        if (!File.Exists(path)) return result;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
                4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
            using var reader = new StreamReader(stream);
            while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    var turn = JsonSerializer.Deserialize<DbaAgentStoredTurn>(line, JsonOptions);
                    if (turn is not null) result.Add(turn);
                }
                catch (JsonException)
                {
                    // Una línea dañada no inutiliza el resto del historial.
                }
            }
        }
        finally
        {
            _gate.Release();
        }
        return result;
    }

    private async Task<List<T>> ReadJsonLinesAsync<T>(string path, CancellationToken cancellationToken)
    {
        var result = new List<T>();
        if (!File.Exists(path)) return result;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
                4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
            using var reader = new StreamReader(stream);
            while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    var value = JsonSerializer.Deserialize<T>(line, JsonOptions);
                    if (value is not null) result.Add(value);
                }
                catch (JsonException) { }
            }
        }
        finally { _gate.Release(); }
        return result;
    }

    private string ConversationDirectory => Path.Combine(options.RootDirectory, "conversations");
    private string PlanDirectory => Path.Combine(options.RootDirectory, "plans");
    private string ConversationPath(Guid id) => Path.Combine(ConversationDirectory, $"{id:N}.jsonl");
    private string PlanPath(Guid id) => Path.Combine(PlanDirectory, $"{id:N}.json");

    private static HashSet<string> SearchTerms(string value) =>
        System.Text.RegularExpressions.Regex.Matches(value.ToLowerInvariant(), "[a-záéíóúñ_][a-z0-9áéíóúñ_$]*")
            .Select(match => match.Value).Where(term => term.Length > 2).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static double Score(DbaAgentMemoryItem item, HashSet<string> terms)
    {
        if (terms.Count == 0) return 0;
        var source = SearchTerms(string.Join(' ', item.Content, string.Join(' ', item.ObjectNames)));
        var matches = terms.Count(source.Contains);
        var recency = 1d / (1d + Math.Max(0, (DateTimeOffset.UtcNow - item.OccurredAt).TotalDays) / 30d);
        return matches == 0 ? 0 : (double)matches / terms.Count + recency * 0.1;
    }

    private static DbaAgentStoredTurn Normalize(DbaAgentStoredTurn turn) => turn with
    {
        Author = SingleLine(turn.Author, 100),
        Content = Limit(turn.Content, 64_000),
        SuggestedSql = turn.SuggestedSql is null ? null : Limit(turn.SuggestedSql, 64_000),
        Database = turn.Database is null ? null : SingleLine(turn.Database, 200)
    };

    private static string SingleLine(string value, int length) =>
        Limit(value.Replace('\r', ' ').Replace('\n', ' ').Trim(), length);

    private static string Limit(string value, int length) => value.Length <= length ? value : value[..length];
}
