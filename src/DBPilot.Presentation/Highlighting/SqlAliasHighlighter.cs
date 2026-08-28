using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Media;
using DBPilot.Presentation.Helpers;
using DBPilot.Presentation.Sql.Lexing;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Rendering;

namespace DBPilot.Presentation.Highlighting;

/// <summary>
/// Resaltado semántico de alias de tabla/subconsulta en el editor SQL.
/// Colorea con un color distintivo los identificadores que coinciden con los
/// alias definidos en la sentencia actual (FROM/JOIN/UPDATE/CTE), incluidos los
/// alias de subconsulta  "FROM (SELECT …) T".  El conjunto de alias se cachea por
/// versión del documento y se recalcula solo cuando el texto cambia.
/// </summary>
internal sealed class SqlAliasHighlighter : DocumentColorizingTransformer
{
    // Magenta vivo: distinto de keywords (azul), tipos (verde azulado), funciones
    // (amarillo), columnas (azul claro) y strings (naranja) del tema del editor.
    private static readonly Color AliasColor = Color.FromRgb(0xC5, 0x86, 0xC0);

    private readonly TextDocument _document;
    private readonly SolidColorBrush _aliasBrush;

    private object? _cachedVersion;
    private IReadOnlyList<SqlCompletionProvider.StatementAliases> _statements =
        Array.Empty<SqlCompletionProvider.StatementAliases>();

    public SqlAliasHighlighter(TextDocument document)
    {
        _document = document;
        _aliasBrush = new SolidColorBrush(AliasColor);
        _aliasBrush.Freeze();
    }

    protected override void ColorizeLine(DocumentLine line)
    {
        EnsureCache();

        var names = NamesAt(line.Offset);
        if (names is null || names.Count == 0) return;

        var lineStart = line.Offset;
        var lineText = _document.GetText(line);
        foreach (var token in SqlLexer.Tokenize(lineText))
        {
            if (token.Kind is not SqlTokenKind.Identifier and not SqlTokenKind.QuotedIdentifier)
                continue;
            var identifier = token.Kind == SqlTokenKind.QuotedIdentifier
                ? token.Text.Trim('"').Replace("\"\"", "\"", StringComparison.Ordinal)
                : token.Text;
            if (names.Contains(identifier))
                ChangeLinePart(lineStart + token.Start, lineStart + token.End, ApplyAliasColor);
        }
    }

    private void ApplyAliasColor(VisualLineElement element)
        => element.TextRunProperties.SetForegroundBrush(_aliasBrush);

    private IReadOnlyCollection<string>? NamesAt(int offset)
    {
        foreach (var s in _statements)
            if (offset >= s.Start && offset < s.End) return s.Names;
        return null;
    }

    private void EnsureCache()
    {
        if (ReferenceEquals(_document.Version, _cachedVersion)) return;
        _cachedVersion = _document.Version;
        _statements = SqlCompletionProvider.GetStatementAliases(_document.Text);
    }
}
