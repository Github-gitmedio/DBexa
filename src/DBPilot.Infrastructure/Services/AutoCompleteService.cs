using DBPilot.Application.Explorer;
using DBPilot.Domain.Entities;
using DBPilot.Domain.Interfaces;
using DBPilot.Infrastructure.Repositories;

namespace DBPilot.Infrastructure.Services;

public class AutoCompleteService(IRepository<DatabaseConnection> connections, IConnectionSessionManager sessions)
    : IAutoCompleteService
{
    private static readonly string[] SqlKeywords =
    [
        "SELECT", "FROM", "WHERE", "INSERT", "INTO", "VALUES", "UPDATE", "SET", "DELETE",
        "CREATE", "ALTER", "DROP", "TABLE", "VIEW", "FUNCTION", "PROCEDURE", "TRIGGER",
        "JOIN", "INNER", "LEFT", "RIGHT", "OUTER", "ON", "GROUP BY", "ORDER BY", "HAVING",
        "AND", "OR", "NOT", "NULL", "AS", "DISTINCT", "LIMIT", "OFFSET", "UNION", "BEGIN",
        "COMMIT", "ROLLBACK", "TRANSACTION"
    ];

    public async Task<IEnumerable<string>> GetSuggestionsAsync(string partialText, int caretPosition, Guid connectionId, CancellationToken cancellationToken = default)
    {
        var word = ExtractWordBeforeCaret(partialText, caretPosition);
        var suggestions = new List<string>(SqlKeywords.Where(k => k.StartsWith(word, StringComparison.OrdinalIgnoreCase)));

        var connection = await connections.GetByIdAsync(connectionId, cancellationToken);
        if (connection is null) return suggestions;

        var provider = await sessions.GetOrConnectAsync(connection, cancellationToken);

        var schemas = await provider.GetSchemasAsync(cancellationToken);
        suggestions.AddRange(schemas.Where(s => s.StartsWith(word, StringComparison.OrdinalIgnoreCase)));

        var tables = await provider.GetTablesAsync(cancellationToken: cancellationToken);
        suggestions.AddRange(tables.Select(t => t.Name).Where(n => n.StartsWith(word, StringComparison.OrdinalIgnoreCase)));

        var views = await provider.GetViewsAsync(cancellationToken: cancellationToken);
        suggestions.AddRange(views.Select(v => v.Name).Where(n => n.StartsWith(word, StringComparison.OrdinalIgnoreCase)));

        var functions = await provider.GetFunctionsAsync(cancellationToken: cancellationToken);
        suggestions.AddRange(functions.Select(f => f.Name).Where(n => n.StartsWith(word, StringComparison.OrdinalIgnoreCase)));

        if (provider is IMetadataProvider metadataProvider)
        {
            foreach (var table in tables.Where(t => t.Name.StartsWith(word, StringComparison.OrdinalIgnoreCase) || word.Length == 0))
            {
                var detail = await metadataProvider.GetTableDetailAsync(table.Schema, table.Name, cancellationToken);
                suggestions.AddRange(detail.Columns.Select(c => c.Name).Where(n => n.StartsWith(word, StringComparison.OrdinalIgnoreCase)));
            }
        }

        return suggestions.Distinct(StringComparer.OrdinalIgnoreCase);
    }

    public Task<IEnumerable<string>> GetKeywordsAsync() => Task.FromResult<IEnumerable<string>>(SqlKeywords);

    private static string ExtractWordBeforeCaret(string text, int caretPosition)
    {
        if (string.IsNullOrEmpty(text) || caretPosition <= 0 || caretPosition > text.Length)
            return string.Empty;

        var start = caretPosition;
        while (start > 0 && (char.IsLetterOrDigit(text[start - 1]) || text[start - 1] == '_'))
            start--;

        return text[start..caretPosition];
    }
}
