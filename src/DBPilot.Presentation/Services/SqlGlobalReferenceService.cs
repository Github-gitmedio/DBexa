using System.IO;
using DBPilot.Domain.Entities;
using DBPilot.Presentation.Sql.Lexing;

namespace DBPilot.Presentation.Services;

public sealed record SqlWorkspaceDocument(Guid Id, string Title, string? FilePath, string Text);

public sealed record SqlGlobalReference(
    string Source,
    string SourceKind,
    int Start,
    int Length,
    int Line,
    int Column,
    string Preview,
    bool CanEdit);

public sealed record SqlRenamePreview(
    string OldName,
    string NewName,
    IReadOnlyList<SqlGlobalReference> References,
    IReadOnlyDictionary<Guid, string> UpdatedDocuments,
    IReadOnlyDictionary<string, string> UpdatedFiles);

/// <summary>Registro de las consolas abiertas para búsqueda y refactorización global.</summary>
public sealed class SqlOpenDocumentRegistry
{
    private readonly object _sync = new();
    private readonly Dictionary<Guid, (Func<SqlWorkspaceDocument> Read, Action<string> Write)> _documents = [];

    public void Register(Guid id, Func<SqlWorkspaceDocument> read, Action<string> write)
    {
        lock (_sync) _documents[id] = (read, write);
    }
    public void Unregister(Guid id) { lock (_sync) _documents.Remove(id); }
    public IReadOnlyList<SqlWorkspaceDocument> Snapshot()
    {
        lock (_sync) return _documents.Values.Select(item => item.Read()).ToArray();
    }
    public void Apply(IReadOnlyDictionary<Guid, string> updates)
    {
        lock (_sync)
            foreach (var update in updates)
                if (_documents.TryGetValue(update.Key, out var document)) document.Write(update.Value);
    }
}

/// <summary>
/// Índice global de scripts. Busca y renombra tokens identificadores, nunca texto dentro de
/// comentarios o literales. Los cambios se entregan como vista previa y no se escriben hasta
/// que el consumidor confirme explícitamente.
/// </summary>
public sealed class SqlGlobalReferenceService
{
    public IReadOnlyList<SqlGlobalReference> Find(
        string identifier,
        IEnumerable<SqlWorkspaceDocument> documents,
        IEnumerable<string>? additionalFiles = null)
    {
        if (string.IsNullOrWhiteSpace(identifier)) return [];
        var result = new List<SqlGlobalReference>();
        foreach (var document in documents)
            FindInText(document.Title, "Editor", document.Text, identifier, true, result);
        foreach (var path in (additionalFiles ?? []).Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try { FindInText(path, "Archivo", File.ReadAllText(path), identifier, true, result); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return result.OrderBy(item => item.Source, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.Start).ToArray();
    }

    public SqlRenamePreview PreviewRename(string oldName, string newName,
        IEnumerable<SqlWorkspaceDocument> documents, IEnumerable<string>? additionalFiles = null)
    {
        ValidateIdentifier(newName);
        var documentUpdates = new Dictionary<Guid, string>();
        var fileUpdates = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var references = new List<SqlGlobalReference>();
        foreach (var document in documents)
        {
            var edits = FindTokenSpans(document.Text, oldName);
            if (edits.Count == 0) continue;
            documentUpdates[document.Id] = Apply(document.Text, edits, newName);
            FindInText(document.Title, "Editor", document.Text, oldName, true, references);
        }
        foreach (var path in (additionalFiles ?? []).Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var text = File.ReadAllText(path);
                var edits = FindTokenSpans(text, oldName);
                if (edits.Count == 0) continue;
                fileUpdates[path] = Apply(text, edits, newName);
                FindInText(path, "Archivo", text, oldName, true, references);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return new SqlRenamePreview(oldName, newName, references, documentUpdates, fileUpdates);
    }

    public static void ApplyFiles(SqlRenamePreview preview)
    {
        foreach (var update in preview.UpdatedFiles)
        {
            var temporary = update.Key + ".dbpilot.tmp";
            File.WriteAllText(temporary, update.Value);
            File.Move(temporary, update.Key, overwrite: true);
        }
    }

    private static List<(int Start, int Length)> FindTokenSpans(string text, string identifier)
        => SqlLexer.Tokenize(text)
            .Where(token => token.Kind is SqlTokenKind.Identifier or SqlTokenKind.QuotedIdentifier or SqlTokenKind.Keyword)
            .Where(token => string.Equals(TokenValue(token), identifier, StringComparison.OrdinalIgnoreCase))
            .Select(token => (token.Start, token.Length)).ToList();

    private static void FindInText(string source, string kind, string text, string identifier,
        bool canEdit, ICollection<SqlGlobalReference> destination)
    {
        foreach (var span in FindTokenSpans(text, identifier))
        {
            var (line, column) = Locate(text, span.Start);
            var lineStart = text.LastIndexOf('\n', Math.Max(0, span.Start - 1));
            lineStart = lineStart < 0 ? 0 : lineStart + 1;
            var lineEnd = text.IndexOf('\n', span.Start);
            if (lineEnd < 0) lineEnd = text.Length;
            destination.Add(new SqlGlobalReference(source, kind, span.Start, span.Length,
                line, column, text[lineStart..lineEnd].Trim(), canEdit));
        }
    }

    private static string Apply(string text, IReadOnlyList<(int Start, int Length)> edits, string replacement)
    {
        foreach (var edit in edits.OrderByDescending(item => item.Start))
            text = text.Remove(edit.Start, edit.Length).Insert(edit.Start, replacement);
        return text;
    }

    private static string TokenValue(SqlToken token)
    {
        if (token.Kind != SqlTokenKind.QuotedIdentifier) return token.Text;
        return token.Text.Length >= 2
            ? token.Text[1..^1].Replace("\"\"", "\"", StringComparison.Ordinal)
            : token.Text;
    }

    private static (int Line, int Column) Locate(string text, int offset)
    {
        var line = 1;
        var column = 1;
        for (var index = 0; index < Math.Min(offset, text.Length); index++)
        {
            if (text[index] == '\n') { line++; column = 1; }
            else if (text[index] != '\r') column++;
        }
        return (line, column);
    }

    private static void ValidateIdentifier(string identifier)
    {
        if (string.IsNullOrWhiteSpace(identifier) || !(char.IsLetter(identifier[0]) || identifier[0] == '_') ||
            identifier.Skip(1).Any(value => !(char.IsLetterOrDigit(value) || value is '_' or '$')))
            throw new ArgumentException("El nuevo nombre no es un identificador PostgreSQL válido.", nameof(identifier));
    }
}
