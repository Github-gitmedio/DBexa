using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DBPilot.Presentation.Sql.Diagnostics;
using DBPilot.Presentation.Sql.Diagnostics.Rules;
using DBPilot.Presentation.Sql.Lexing;
using DBPilot.Presentation.Sql.Semantics;
using DBPilot.Application.Sql;
using DBPilot.Domain.Entities;
using ICSharpCode.AvalonEdit.Diagnostics;
using ICSharpCode.AvalonEdit.Document;

namespace DBPilot.Presentation.Sql;

/// <summary>
/// Analizador SQL (<see cref="IDiagnosticsProvider"/>) basado en un lexer + motor de reglas.
/// Lexa el documento una vez, construye un <see cref="SqlAnalysisContext"/> compartido y ejecuta
/// todas las <see cref="ISqlDiagnosticRule"/> registradas. Añadir comprobaciones nuevas = añadir
/// una regla al catálogo <see cref="Rules"/>, sin tocar este código (Open/Closed).
///
/// El análisis es sobre una captura inmutable del documento, se ejecuta en un hilo en segundo
/// plano y respeta el token de cancelación. La orquestación (debounce, cancelación, renderizado)
/// la sigue haciendo el <c>DiagnosticManager</c> del fork; aquí solo producimos diagnósticos.
/// </summary>
public sealed class SqlAnalyzer : IDiagnosticsProvider
{
    private readonly Func<SqlSchemaCatalog?>? _catalogProvider;
    private readonly Func<IReadOnlyList<DatabaseTable>>? _detailProvider;
    private readonly Func<string, string, CancellationToken, Task<DatabaseTable?>>? _relationDetailLoader;
    private readonly Func<IReadOnlyList<string>?>? _searchPathProvider;

    public SqlAnalyzer(
        Func<SqlSchemaCatalog?>? catalogProvider = null,
        Func<IReadOnlyList<DatabaseTable>>? detailProvider = null,
        Func<string, string, CancellationToken, Task<DatabaseTable?>>? relationDetailLoader = null,
        Func<IReadOnlyList<string>?>? searchPathProvider = null)
    {
        _catalogProvider = catalogProvider;
        _detailProvider = detailProvider;
        _relationDetailLoader = relationDetailLoader;
        _searchPathProvider = searchPathProvider;
    }

    /// <summary>Reglas activas. Para añadir diagnósticos nuevos, añade una regla aquí.</summary>
    private static readonly ISqlDiagnosticRule[] Rules =
    {
        new UnclosedStringRule(),
        new UnclosedBlockCommentRule(),
        new UnbalancedParensRule(),
        new KeywordTypoRule(),
        new MissingCommaRule(),
        new DoubleCommaRule(),
        new TrailingCommaRule(),
        new IncompleteOperatorRule(),
        new CaseWithoutEndRule(),
        new EmptyClauseRule(),
        new UpdateWithoutWhereRule(),
        new DeleteWithoutWhereRule()
    };

    public string Name => "SQL";

    public async Task<IReadOnlyList<Diagnostic>> AnalyzeAsync(ITextSource snapshot, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var text = snapshot.Text ?? string.Empty;

        var tokens = SqlLexer.Tokenize(text);
        var code = tokens.Where(t => t.Kind is not SqlTokenKind.Whitespace and not SqlTokenKind.Comment).ToList();
        var ctx = new SqlAnalysisContext(text, tokens, code);

        cancellationToken.ThrowIfCancellationRequested();

        var diagnostics = new List<Diagnostic>();
        AnalyzeContext(ctx, diagnostics, cancellationToken);

        // El lexer principal conserva $tag$...$tag$ como una cadena para no interpretar como
        // SQL el texto dollar-quoted ordinario. En cuerpos AS/DO sí analizamos el contenido
        // como PL/pgSQL, manteniendo offsets absolutos para pintar el código correcto.
        foreach (var embedded in ProceduralBodies(ctx))
        {
            cancellationToken.ThrowIfCancellationRequested();
            AnalyzeContext(embedded, diagnostics, cancellationToken);
        }

        await AddSemanticDiagnosticsAsync(text, ctx, diagnostics, cancellationToken);

        // Orden estable: por offset, luego por severidad (más grave primero).
        diagnostics.Sort(Compare);
        return diagnostics;
    }

    private async Task AddSemanticDiagnosticsAsync(
        string text,
        SqlAnalysisContext context,
        ICollection<Diagnostic> diagnostics,
        CancellationToken cancellationToken)
    {
        var catalog = _catalogProvider?.Invoke();
        if (catalog is null) return;

        cancellationToken.ThrowIfCancellationRequested();
        var model = await SqlDatabaseSemanticAnalyzer.AnalyzeAsync(
            text,
            catalog,
            _detailProvider?.Invoke() ?? [],
            _relationDetailLoader,
            _searchPathProvider?.Invoke(),
            cancellationToken).ConfigureAwait(false);
        foreach (var diagnostic in model.Diagnostics)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var severity = diagnostic.Severity switch
            {
                SqlSemanticDiagnosticSeverity.Error => DiagnosticSeverity.Error,
                SqlSemanticDiagnosticSeverity.Warning => DiagnosticSeverity.Warning,
                _ => DiagnosticSeverity.Info
            };
            diagnostics.Add(context.Make(
                diagnostic.Span.Start,
                diagnostic.Span.End,
                severity,
                diagnostic.Code,
                diagnostic.Message));
        }
    }

    private static void AnalyzeContext(
        SqlAnalysisContext context,
        ICollection<Diagnostic> diagnostics,
        CancellationToken cancellationToken)
    {
        foreach (var rule in Rules)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var diagnostic in rule.Analyze(context))
                diagnostics.Add(diagnostic);
        }
    }

    private static IEnumerable<SqlAnalysisContext> ProceduralBodies(SqlAnalysisContext root)
    {
        for (var index = 0; index < root.Code.Count; index++)
        {
            var token = root.Code[index];
            if (token.Kind != SqlTokenKind.String || !token.Text.StartsWith('$'))
                continue;
            if (index == 0 || !(root.Code[index - 1].IsKeyword("AS") || root.Code[index - 1].IsKeyword("DO")))
                continue;

            var secondDollar = token.Text.IndexOf('$', 1);
            if (secondDollar < 0)
                continue;
            var delimiter = token.Text[..(secondDollar + 1)];
            if (token.Text.Length <= delimiter.Length * 2 ||
                !token.Text.EndsWith(delimiter, StringComparison.Ordinal))
                continue;

            var contentStart = token.Start + delimiter.Length;
            var content = token.Text.Substring(
                delimiter.Length,
                token.Text.Length - (delimiter.Length * 2));
            var tokens = SqlLexer.Tokenize(content)
                .Select(inner => new SqlToken(
                    inner.Kind,
                    inner.Text,
                    inner.Start + contentStart,
                    inner.End + contentStart))
                .ToList();
            var code = tokens
                .Where(inner => inner.Kind is not SqlTokenKind.Whitespace and not SqlTokenKind.Comment)
                .ToList();
            yield return new SqlAnalysisContext(root.Text, tokens, code);
        }
    }

    private static int Compare(Diagnostic a, Diagnostic b)
    {
        var c = a.StartOffset.CompareTo(b.StartOffset);
        if (c != 0) return c;
        return a.Severity.CompareTo(b.Severity);
    }
}
