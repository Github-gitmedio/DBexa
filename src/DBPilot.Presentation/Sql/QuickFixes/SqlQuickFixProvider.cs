using System.Text;
using DBPilot.Presentation.Sql.Diagnostics;
using DBPilot.Presentation.Sql.Lexing;
using DBPilot.Presentation.Sql.Semantics;
using ICSharpCode.AvalonEdit.Diagnostics;

namespace DBPilot.Presentation.Sql.QuickFixes;

public enum SqlCodeActionKind
{
    QuickFix,
    Refactor,
    Generate
}

/// <summary>Corrección ejecutable compuesta por ediciones atómicas sobre el documento.</summary>
public sealed record SqlCodeAction(
    string Id,
    string Title,
    string Description,
    IReadOnlyList<SqlTextEdit> Edits,
    SqlCodeActionKind Kind = SqlCodeActionKind.QuickFix);

public sealed record SqlQuickFixContext(
    string Text,
    int CaretOffset,
    SqlSemanticModel? SemanticModel,
    IReadOnlyList<Diagnostic> Diagnostics);

/// <summary>
/// Produce correcciones rápidas PostgreSQL basadas en tokens y símbolos enlazados.
/// Nunca modifica el documento: devuelve rangos exactos para que la UI los aplique
/// como una única unidad de undo/redo.
/// </summary>
public static class SqlQuickFixProvider
{
    private static readonly HashSet<string> ReservedIdentifierWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "all", "analyse", "analyze", "and", "any", "array", "as", "asc", "asymmetric",
        "authorization", "binary", "both", "case", "cast", "check", "collate", "column",
        "constraint", "create", "current_catalog", "current_date", "current_role", "current_time",
        "current_timestamp", "current_user", "default", "deferrable", "desc", "distinct", "do",
        "else", "end", "except", "false", "fetch", "for", "foreign", "from", "grant", "group",
        "having", "in", "initially", "intersect", "into", "lateral", "leading", "limit", "localtime",
        "localtimestamp", "new", "not", "null", "off", "offset", "old", "on", "only", "or", "order",
        "placing", "primary", "references", "returning", "select", "session_user", "some", "symmetric",
        "table", "then", "to", "trailing", "true", "union", "unique", "user", "using", "variadic",
        "when", "where", "window", "with"
    };

    public static IReadOnlyList<SqlCodeAction> GetActions(SqlQuickFixContext context)
    {
        if (string.IsNullOrEmpty(context.Text)) return [];
        var caret = Math.Clamp(context.CaretOffset, 0, context.Text.Length);
        var actions = new List<SqlCodeAction>();

        AddDiagnosticFixes(context with { CaretOffset = caret }, actions);
        AddExpandWildcard(context with { CaretOffset = caret }, actions);
        AddAlias(context with { CaretOffset = caret }, actions);
        AddQualification(context with { CaretOffset = caret }, actions);
        AddIdentifierQuotes(context with { CaretOffset = caret }, actions);
        AddOrToIn(context with { CaretOffset = caret }, actions);
        AddExtractCte(context with { CaretOffset = caret }, actions);
        AddCreateObject(context with { CaretOffset = caret }, actions);

        return actions
            .Where(action => action.Edits.Count > 0 && HasValidNonOverlappingEdits(action, context.Text.Length))
            .GroupBy(action => action.Id, StringComparer.Ordinal)
            .Select(group => group.First())
            .ToList();
    }

    private static void AddDiagnosticFixes(SqlQuickFixContext context, ICollection<SqlCodeAction> actions)
    {
        foreach (var diagnostic in RelevantDiagnostics(context))
        {
            var span = new SqlSourceSpan(diagnostic.StartOffset, diagnostic.EndOffset);
            switch (diagnostic.Code)
            {
                case SqlDiagnosticCodes.UnclosedString:
                {
                    var closing = ClosingDelimiter(context.Text, span);
                    if (closing.Length > 0)
                        Add(actions, $"close-string:{span.Start}", "Cerrar cadena o identificador",
                            $"Insertar {closing} al final del literal.",
                            [new SqlTextEdit(new SqlSourceSpan(span.End, span.End), closing)]);
                    break;
                }
                case SqlDiagnosticCodes.UnclosedBlockComment:
                    Add(actions, $"close-comment:{span.Start}", "Cerrar comentario de bloque",
                        "Insertar */ al final del comentario.",
                        [new SqlTextEdit(new SqlSourceSpan(span.End, span.End), "*/")]);
                    break;
                case SqlDiagnosticCodes.KeywordTypo:
                {
                    var suggestion = SuggestedKeyword(diagnostic.Message);
                    if (suggestion is not null)
                        Add(actions, $"keyword:{span.Start}:{suggestion}", $"Reemplazar por {suggestion}",
                            "Aplicar la palabra reservada sugerida.", [new SqlTextEdit(span, suggestion)]);
                    break;
                }
                case SqlDiagnosticCodes.MissingComma:
                    Add(actions, $"comma-insert:{span.Start}", "Insertar coma",
                        "Separar correctamente los elementos de la lista.",
                        [new SqlTextEdit(span, span.Length == 0 ? ", " : ", ")]);
                    break;
                case SqlDiagnosticCodes.DoubleComma:
                case SqlDiagnosticCodes.TrailingComma:
                    Add(actions, $"comma-remove:{span.Start}", "Eliminar coma sobrante",
                        "Quitar la coma que invalida la lista.", [new SqlTextEdit(span, string.Empty)]);
                    break;
                case SqlDiagnosticCodes.UnbalancedParen:
                    if (span.Start < context.Text.Length && context.Text[span.Start] == ')')
                        Add(actions, $"paren-remove:{span.Start}", "Eliminar ')' sobrante",
                            "Quitar el paréntesis sin apertura correspondiente.",
                            [new SqlTextEdit(span, string.Empty)]);
                    else
                        AddClosingAtStatementEnd(context, actions, span, ")", "Cerrar paréntesis");
                    break;
                case SqlDiagnosticCodes.UnclosedFunctionCall:
                    AddClosingAtStatementEnd(context, actions, span, ")", "Cerrar llamada a función");
                    break;
                case SqlDiagnosticCodes.CaseWithoutEnd:
                    AddClosingAtStatementEnd(context, actions, span, " END", "Cerrar expresión CASE");
                    break;
                case SqlDiagnosticCodes.IncompleteOperator:
                    Add(actions, $"operator-null:{span.End}", "Completar temporalmente con NULL",
                        "Añadir un operando neutral para recuperar una sentencia sintácticamente válida.",
                        [new SqlTextEdit(new SqlSourceSpan(span.End, span.End), " NULL")]);
                    break;
                case SqlDiagnosticCodes.UpdateWithoutWhere:
                case SqlDiagnosticCodes.DeleteWithoutWhere:
                {
                    var end = StatementInsertionEnd(context.Text, span.Start);
                    Add(actions, $"safe-where:{end}", "Agregar WHERE seguro",
                        "Insertar WHERE false para impedir cambios accidentales hasta definir la condición real.",
                        [new SqlTextEdit(new SqlSourceSpan(end, end), " WHERE false /* TODO: defina la condición */")]);
                    break;
                }
            }
        }
    }

    private static void AddExpandWildcard(SqlQuickFixContext context, ICollection<SqlCodeAction> actions)
    {
        var model = context.SemanticModel;
        if (model is null) return;
        var query = model.Syntax.FindInnermostQuery(context.CaretOffset);
        if (query is null || !model.Scopes.TryGetValue(query, out var scope)) return;

        var candidates = query.SelectItems.Where(item => item.IsWildcard).ToList();
        var item = candidates.FirstOrDefault(candidate => candidate.Span.Contains(context.CaretOffset));
        if (item is null && candidates.Count == 1) item = candidates[0];
        if (item is null) return;

        var relations = item.WildcardQualifier is null
            ? scope.Relations
            : scope.Relations.Where(relation => IdentifiersMatch(item.WildcardQualifier.Value, relation.Name)).ToList();
        if (relations.Count == 0 || relations.Any(relation => !relation.HasCompleteColumnMetadata)) return;

        var qualify = item.WildcardQualifier is not null || relations.Count > 1;
        var columns = new List<string>();
        foreach (var relation in relations)
        {
            var owner = SourceIdentifier(context.Text, relation.Name);
            columns.AddRange(relation.Columns.Select(column =>
                qualify ? $"{owner}.{FormatIdentifier(column.Name)}" : FormatIdentifier(column.Name)));
        }
        if (columns.Count == 0) return;

        Add(actions, $"expand-star:{item.Span.Start}", $"Expandir * ({columns.Count} columnas)",
            "Sustituir el comodín por las columnas reales conservando el orden del catálogo.",
            [new SqlTextEdit(item.Span, string.Join(", ", columns))], SqlCodeActionKind.Refactor);
    }

    private static void AddAlias(SqlQuickFixContext context, ICollection<SqlCodeAction> actions)
    {
        var model = context.SemanticModel;
        if (model is null) return;
        var scope = model.FindScope(context.CaretOffset);
        if (scope is null) return;
        var candidates = scope.Relations.Where(relation => relation.Syntax.Kind == SqlRelationKind.Named
                                                           && relation.Syntax.Alias is null
                                                           && relation.Syntax.NameParts.Count > 0).ToList();
        var relation = candidates.FirstOrDefault(candidate => candidate.Syntax.Span.Contains(context.CaretOffset));
        if (relation is null && candidates.Count == 1) relation = candidates[0];
        if (relation is null) return;

        var requestedAlias = scope.ColumnBindings
            .Where(binding => binding.Status == SqlResolutionStatus.Unresolved
                              && binding.Syntax.Qualifier is not null
                              && binding.Syntax.Span.Contains(context.CaretOffset))
            .Select(binding => binding.Syntax.Qualifier!.Value.Value)
            .FirstOrDefault();
        var alias = string.IsNullOrWhiteSpace(requestedAlias)
            ? UniqueAlias(relation.ObjectName ?? relation.Name.Value, scope)
            : requestedAlias;
        var edits = new List<SqlTextEdit>
        {
            new(new SqlSourceSpan(relation.Syntax.NameParts[^1].Span.End, relation.Syntax.NameParts[^1].Span.End),
                $" AS {FormatIdentifier(alias)}")
        };

        foreach (var binding in scope.ColumnBindings.Where(binding =>
                     ReferenceEquals(binding.Relation, relation) && binding.Syntax.Qualifier is not null))
        {
            var qualifierPrefix = new SqlSourceSpan(binding.Syntax.Span.Start, binding.Syntax.Name.Span.Start);
            edits.Add(new SqlTextEdit(qualifierPrefix, FormatIdentifier(alias) + "."));
        }

        Add(actions, $"alias:{relation.Syntax.Span.Start}:{alias}", $"Agregar alias «{alias}»",
            "Crear el alias y actualizar las referencias cualificadas enlazadas a esta relación.",
            edits, SqlCodeActionKind.Refactor);
    }

    private static void AddQualification(SqlQuickFixContext context, ICollection<SqlCodeAction> actions)
    {
        var model = context.SemanticModel;
        if (model is null) return;
        foreach (var scope in model.Scopes.Values)
        {
            var binding = scope.ColumnBindings.FirstOrDefault(candidate =>
                candidate.Syntax.Span.Contains(context.CaretOffset));
            if (binding is null) continue;
            var columnText = SourceIdentifier(context.Text, binding.Syntax.Name);
            if (binding.Status == SqlResolutionStatus.Ambiguous)
            {
                foreach (var relation in binding.Candidates)
                {
                    var owner = SourceIdentifier(context.Text, relation.Name);
                    Add(actions, $"qualify:{binding.Syntax.Span.Start}:{relation.Name.LookupName}",
                        $"Calificar con «{owner}»",
                        $"Resolver la ambigüedad usando la columna de {relation.DisplayName}.",
                        [new SqlTextEdit(binding.Syntax.Name.Span, $"{owner}.{columnText}")],
                        SqlCodeActionKind.QuickFix);
                }
                return;
            }
            if (binding.Status != SqlResolutionStatus.Resolved || binding.Relation is null) return;
            if (binding.Syntax.Qualifier is null)
            {
                var owner = SourceIdentifier(context.Text, binding.Relation!.Name);
                Add(actions, $"qualify:{binding.Syntax.Span.Start}", $"Calificar con «{owner}»",
                    "Hacer explícita la relación que proporciona la columna.",
                    [new SqlTextEdit(binding.Syntax.Name.Span, $"{owner}.{columnText}")], SqlCodeActionKind.Refactor);
            }
            else
            {
                var matching = scope.Relations.Count(relation => relation.HasCompleteColumnMetadata
                    && relation.Columns.Any(column => IdentifierMatches(binding.Syntax.Name, column.Name)));
                if (matching == 1)
                    Add(actions, $"unqualify:{binding.Syntax.Span.Start}", "Quitar calificador",
                        "Usar el nombre corto porque la columna continúa siendo inequívoca en este ámbito.",
                        [new SqlTextEdit(binding.Syntax.Span, columnText)], SqlCodeActionKind.Refactor);
            }
            return;
        }
    }

    private static void AddIdentifierQuotes(SqlQuickFixContext context, ICollection<SqlCodeAction> actions)
    {
        var token = SqlLexer.Tokenize(context.Text).FirstOrDefault(candidate =>
            candidate.Start <= context.CaretOffset && context.CaretOffset <= candidate.End
            && candidate.Kind is SqlTokenKind.Identifier or SqlTokenKind.QuotedIdentifier);
        if (token.Length == 0) return;

        var span = new SqlSourceSpan(token.Start, token.End);
        if (token.Kind == SqlTokenKind.Identifier)
        {
            Add(actions, $"quote:{token.Start}", $"Poner comillas a «{token.Text}»",
                "Convertirlo en un identificador delimitado de PostgreSQL.",
                [new SqlTextEdit(span, QuoteIdentifier(token.Text))], SqlCodeActionKind.Refactor);
            return;
        }

        var identifier = SqlIdentifier.FromToken(token).Value;
        if (CanSafelyUnquote(identifier))
            Add(actions, $"unquote:{token.Start}", $"Quitar comillas de «{identifier}»",
                "Usar la forma ordinaria sin cambiar la identidad PostgreSQL del nombre.",
                [new SqlTextEdit(span, identifier)], SqlCodeActionKind.Refactor);
    }

    private static void AddOrToIn(SqlQuickFixContext context, ICollection<SqlCodeAction> actions)
    {
        var tokens = SqlLexer.Tokenize(context.Text)
            .Where(token => token.Kind is not SqlTokenKind.Whitespace and not SqlTokenKind.Comment and not SqlTokenKind.EndOfInput)
            .ToList();
        var depths = TokenDepths(tokens);
        var candidates = new List<(SqlSourceSpan Span, string Replacement, int Count)>();

        for (var start = 0; start < tokens.Count; start++)
        {
            if (!TryReadEquality(tokens, start, out var operandEnd, out var valueIndex)) continue;
            var depth = depths[start];
            var operand = context.Text[tokens[start].Start..tokens[operandEnd].End];
            var values = new List<string> { context.Text[tokens[valueIndex].Start..tokens[valueIndex].End] };
            var cursor = valueIndex + 1;
            var end = tokens[valueIndex].End;
            while (cursor < tokens.Count && depths[cursor] == depth && tokens[cursor].IsKeyword("OR"))
            {
                if (!TryReadEquality(tokens, cursor + 1, out var nextOperandEnd, out var nextValue)
                    || depths[cursor + 1] != depth)
                    break;
                var nextOperand = context.Text[tokens[cursor + 1].Start..tokens[nextOperandEnd].End];
                if (!EquivalentOperand(operand, nextOperand)) break;
                values.Add(context.Text[tokens[nextValue].Start..tokens[nextValue].End]);
                end = tokens[nextValue].End;
                cursor = nextValue + 1;
            }
            if (values.Count < 2) continue;
            if (HasAdjacentAnd(tokens, depths, start, cursor, depth)) continue;
            candidates.Add((new SqlSourceSpan(tokens[start].Start, end),
                $"{operand} IN ({string.Join(", ", values)})", values.Count));
            start = Math.Max(start, cursor - 1);
        }

        var selected = candidates.FirstOrDefault(candidate => candidate.Span.Contains(context.CaretOffset));
        if (selected.Span.Length == 0 && candidates.Count == 1) selected = candidates[0];
        if (selected.Span.Length == 0) return;
        Add(actions, $"or-to-in:{selected.Span.Start}", $"Convertir {selected.Count} condiciones OR en IN",
            "Reducir comparaciones repetidas sobre el mismo identificador sin cambiar su precedencia.",
            [new SqlTextEdit(selected.Span, selected.Replacement)], SqlCodeActionKind.Refactor);
    }

    private static void AddExtractCte(SqlQuickFixContext context, ICollection<SqlCodeAction> actions)
    {
        var model = context.SemanticModel;
        if (model is null) return;
        var derived = model.Scopes.Values.SelectMany(scope => scope.Relations)
            .Where(relation => relation.Syntax.Kind == SqlRelationKind.Derived && relation.DerivedScope is not null)
            .FirstOrDefault(relation => relation.Syntax.Span.Contains(context.CaretOffset));
        if (derived?.DerivedScope is null) return;
        var query = derived.DerivedScope.Syntax;
        if (Ancestors(query).Any(ancestor => ancestor.IsCteBody)) return;

        var open = PreviousNonWhitespace(context.Text, query.Span.Start - 1);
        var close = NextNonWhitespace(context.Text, query.Span.End);
        if (open < 0 || close >= context.Text.Length || context.Text[open] != '(' || context.Text[close] != ')') return;

        var root = query;
        while (root.Parent is not null) root = root.Parent;
        var cteName = UniqueCteName(derived.Syntax.Alias?.Value ?? "consulta", root);
        var subquery = context.Text[query.Span.Start..query.Span.End];
        var definition = $"{FormatIdentifier(cteName)} AS ({Environment.NewLine}{Indent(subquery, "    ")}{Environment.NewLine})";
        var edits = new List<SqlTextEdit>
        {
            new(new SqlSourceSpan(open, close + 1), FormatIdentifier(cteName))
        };
        if (root.Ctes.Count == 0)
            edits.Add(new SqlTextEdit(new SqlSourceSpan(root.Span.Start, root.Span.Start),
                $"WITH {definition}{Environment.NewLine}"));
        else
            edits.Add(new SqlTextEdit(new SqlSourceSpan(root.Ctes[^1].Span.End, root.Ctes[^1].Span.End),
                $",{Environment.NewLine}{definition}"));

        Add(actions, $"extract-cte:{query.Span.Start}", $"Extraer subconsulta como CTE «{cteName}»",
            "Mover la subconsulta derivada al WITH de la sentencia y conservar su alias exterior.",
            edits, SqlCodeActionKind.Refactor);
    }

    private static void AddCreateObject(SqlQuickFixContext context, ICollection<SqlCodeAction> actions)
    {
        var model = context.SemanticModel;
        if (model is null) return;
        foreach (var diagnostic in RelevantDiagnostics(context))
        {
            if (diagnostic.Code == SqlDiagnosticCodes.MissingRelation)
            {
                var relation = model.ResolveRelationAtOffset(diagnostic.StartOffset);
                if (relation is null || relation.Syntax.NameParts.Count == 0) continue;
                var name = string.Join('.', relation.Syntax.NameParts.Select(part => SourceIdentifier(context.Text, part)));
                var insertion = StatementStart(model.Syntax, diagnostic.StartOffset);
                var ddl = $"CREATE TABLE IF NOT EXISTS {name} ({Environment.NewLine}" +
                          $"    id bigint GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY{Environment.NewLine}" +
                          $"{Environment.NewLine});{Environment.NewLine}{Environment.NewLine}";
                Add(actions, $"create-table:{relation.Syntax.Span.Start}", $"Generar CREATE TABLE para {name}",
                    "Insertar una definición mínima y ejecutable antes de la consulta; puede completar sus columnas antes de ejecutarla.",
                    [new SqlTextEdit(new SqlSourceSpan(insertion, insertion), ddl)], SqlCodeActionKind.Generate);
            }
            else if (diagnostic.Code == SqlDiagnosticCodes.MissingColumn)
            {
                var binding = model.Scopes.Values.SelectMany(scope => scope.ColumnBindings)
                    .FirstOrDefault(candidate => candidate.Syntax.Name.Span.Contains(diagnostic.StartOffset));
                if (binding?.Relation?.Schema is null || binding.Relation.ObjectName is null) continue;
                var table = $"{FormatIdentifier(binding.Relation.Schema)}.{FormatIdentifier(binding.Relation.ObjectName)}";
                var column = FormatIdentifier(binding.Syntax.Name.Value);
                var insertion = StatementStart(model.Syntax, diagnostic.StartOffset);
                var ddl = $"ALTER TABLE {table} ADD COLUMN {column} text;{Environment.NewLine}{Environment.NewLine}";
                Add(actions, $"create-column:{binding.Syntax.Name.Span.Start}", $"Generar columna {column}",
                    "Insertar un ALTER TABLE revisable antes de la consulta.",
                    [new SqlTextEdit(new SqlSourceSpan(insertion, insertion), ddl)], SqlCodeActionKind.Generate);
            }
            else if (diagnostic.Code == SqlDiagnosticCodes.MissingFunctionOverload)
            {
                var binding = model.Scopes.Values.SelectMany(scope => scope.FunctionBindings)
                    .FirstOrDefault(candidate => candidate.Syntax.NameParts[^1].Span.Contains(diagnostic.StartOffset));
                if (binding is null) continue;
                var name = string.Join('.', binding.Syntax.NameParts.Select(part => SourceIdentifier(context.Text, part)));
                var parameters = string.Join(", ", binding.Syntax.Arguments.Select((argument, index) =>
                    $"p{index + 1} {NormalizeGeneratedType(argument.TypeName)}"));
                var insertion = StatementStart(model.Syntax, diagnostic.StartOffset);
                var ddl = $"CREATE OR REPLACE FUNCTION {name}({parameters}) RETURNS text{Environment.NewLine}" +
                          $"LANGUAGE sql AS $function${Environment.NewLine}" +
                          $"    SELECT NULL::text;{Environment.NewLine}" +
                          $"$function$;{Environment.NewLine}{Environment.NewLine}";
                Add(actions, $"create-function:{binding.Syntax.Span.Start}", $"Generar función {name}",
                    "Insertar una sobrecarga mínima y ejecutable para revisión.",
                    [new SqlTextEdit(new SqlSourceSpan(insertion, insertion), ddl)], SqlCodeActionKind.Generate);
            }
        }
    }

    private static IEnumerable<Diagnostic> RelevantDiagnostics(SqlQuickFixContext context)
    {
        var direct = context.Diagnostics.Where(diagnostic =>
            context.CaretOffset >= diagnostic.StartOffset - 1
            && context.CaretOffset <= diagnostic.EndOffset + 1).ToList();
        if (direct.Count > 0) return direct.OrderBy(diagnostic => diagnostic.Severity);

        var statement = StatementSpan(context.Text, context.CaretOffset);
        var within = context.Diagnostics.Where(diagnostic =>
            diagnostic.StartOffset >= statement.Start && diagnostic.StartOffset <= statement.End).ToList();
        return within.Count == 1 ? within : [];
    }

    private static void AddClosingAtStatementEnd(SqlQuickFixContext context, ICollection<SqlCodeAction> actions,
        SqlSourceSpan source, string closing, string title)
    {
        var end = StatementInsertionEnd(context.Text, source.Start);
        Add(actions, $"closing:{source.Start}:{closing}", title, $"Insertar {closing.Trim()} antes del fin de la sentencia.",
            [new SqlTextEdit(new SqlSourceSpan(end, end), closing)]);
    }

    private static string ClosingDelimiter(string text, SqlSourceSpan span)
    {
        if (span.Start < 0 || span.Start >= text.Length) return string.Empty;
        var value = text[span.Start..Math.Min(span.End, text.Length)];
        if (value.StartsWith('$'))
        {
            var end = value.IndexOf('$', 1);
            return end > 0 ? value[..(end + 1)] : "$";
        }
        if (value.StartsWith("U&\"", StringComparison.OrdinalIgnoreCase)) return "\"";
        if (value.StartsWith('"')) return "\"";
        return "'";
    }

    private static string? SuggestedKeyword(string message)
    {
        var start = message.IndexOf('\'');
        if (start < 0) return null;
        var end = message.IndexOf('\'', start + 1);
        return end > start + 1 ? message[(start + 1)..end] : null;
    }

    private static int StatementInsertionEnd(string text, int offset)
    {
        var span = StatementSpan(text, offset);
        var end = span.End;
        while (end > span.Start && char.IsWhiteSpace(text[end - 1])) end--;
        if (end > span.Start && text[end - 1] == ';') end--;
        return end;
    }

    private static SqlSourceSpan StatementSpan(string text, int offset)
    {
        var start = Math.Clamp(offset, 0, text.Length);
        while (start > 0 && text[start - 1] != ';') start--;
        var end = Math.Clamp(offset, 0, text.Length);
        while (end < text.Length && text[end] != ';') end++;
        if (end < text.Length) end++;
        return new SqlSourceSpan(start, end);
    }

    private static int StatementStart(SqlSyntaxTree syntax, int offset)
        => syntax.Statements.FirstOrDefault(statement => statement.Span.Contains(offset))?.Span.Start ?? 0;

    private static bool TryReadEquality(IReadOnlyList<SqlToken> tokens, int start,
        out int operandEnd, out int valueIndex)
    {
        operandEnd = start;
        valueIndex = -1;
        if (start < 0 || start >= tokens.Count || !IsIdentifier(tokens[start])) return false;
        var cursor = start + 1;
        while (cursor + 1 < tokens.Count && tokens[cursor].IsPunctuation(".") && IsIdentifier(tokens[cursor + 1]))
        {
            operandEnd = cursor + 1;
            cursor += 2;
        }
        if (cursor >= tokens.Count || !tokens[cursor].IsOperator("=")) return false;
        cursor++;
        if (cursor >= tokens.Count || !IsSimpleValue(tokens[cursor])) return false;
        valueIndex = cursor;
        return true;
    }

    private static bool IsIdentifier(SqlToken token)
        => token.Kind is SqlTokenKind.Identifier or SqlTokenKind.QuotedIdentifier or SqlTokenKind.Keyword;

    private static bool IsSimpleValue(SqlToken token)
        => token.Kind is SqlTokenKind.Number or SqlTokenKind.String
           || token.IsKeyword("TRUE") || token.IsKeyword("FALSE") || token.IsKeyword("NULL");

    private static IReadOnlyList<int> TokenDepths(IReadOnlyList<SqlToken> tokens)
    {
        var result = new int[tokens.Count];
        var depth = 0;
        for (var index = 0; index < tokens.Count; index++)
        {
            if (tokens[index].IsPunctuation(")")) depth = Math.Max(0, depth - 1);
            result[index] = depth;
            if (tokens[index].IsPunctuation("(")) depth++;
        }
        return result;
    }

    private static bool HasAdjacentAnd(IReadOnlyList<SqlToken> tokens, IReadOnlyList<int> depths,
        int start, int end, int depth)
        => start > 0 && depths[start - 1] == depth && tokens[start - 1].IsKeyword("AND")
           || end < tokens.Count && depths[end] == depth && tokens[end].IsKeyword("AND");

    private static bool EquivalentOperand(string left, string right)
    {
        var normalizedLeft = RemoveWhitespace(left);
        var normalizedRight = RemoveWhitespace(right);
        var comparison = normalizedLeft.Contains('"') || normalizedRight.Contains('"')
            ? StringComparison.Ordinal
            : StringComparison.OrdinalIgnoreCase;
        return string.Equals(normalizedLeft, normalizedRight, comparison);
    }

    private static string RemoveWhitespace(string value)
        => new(value.Where(character => !char.IsWhiteSpace(character)).ToArray());

    private static string UniqueAlias(string objectName, SqlQueryScope scope)
    {
        var pieces = objectName.Split('_', StringSplitOptions.RemoveEmptyEntries);
        var basis = pieces.Length > 1
            ? string.Concat(pieces.Select(piece => char.ToLowerInvariant(piece[0])))
            : objectName.Length > 0 ? char.ToLowerInvariant(objectName[0]).ToString() : "t";
        if (basis.Length == 0 || ReservedIdentifierWords.Contains(basis)) basis = "t";
        var used = scope.Relations.Select(relation => relation.Name.LookupName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var alias = basis;
        var suffix = 2;
        while (used.Contains(alias)) alias = basis + suffix++;
        return alias;
    }

    private static string UniqueCteName(string basis, SqlQuerySyntax root)
    {
        var normalized = new string(basis.ToLowerInvariant()
            .Select(character => char.IsLetterOrDigit(character) || character == '_' ? character : '_').ToArray());
        if (string.IsNullOrWhiteSpace(normalized)) normalized = "consulta";
        var prefix = normalized.EndsWith("_cte", StringComparison.Ordinal) ? normalized : normalized + "_cte";
        var used = root.Ctes.Select(cte => cte.Name.LookupName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var candidate = prefix;
        var suffix = 2;
        while (used.Contains(candidate)) candidate = prefix + suffix++;
        return candidate;
    }

    private static IEnumerable<SqlQuerySyntax> Ancestors(SqlQuerySyntax query)
    {
        for (var current = query.Parent; current is not null; current = current.Parent)
            yield return current;
    }

    private static int PreviousNonWhitespace(string text, int offset)
    {
        while (offset >= 0 && char.IsWhiteSpace(text[offset])) offset--;
        return offset;
    }

    private static int NextNonWhitespace(string text, int offset)
    {
        while (offset < text.Length && char.IsWhiteSpace(text[offset])) offset++;
        return offset;
    }

    private static string Indent(string text, string indentation)
        => string.Join(Environment.NewLine, text.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n').Split('\n').Select(line => indentation + line));

    private static string NormalizeGeneratedType(string? type)
    {
        var normalized = PostgresTypeSystem.Normalize(type);
        return normalized.Length == 0 || normalized is "unknown" or "null" ? "text" : normalized;
    }

    private static string SourceIdentifier(string text, SqlIdentifier identifier)
        => identifier.Span.Start >= 0 && identifier.Span.End <= text.Length && identifier.Span.Length > 0
            ? text[identifier.Span.Start..identifier.Span.End]
            : FormatIdentifier(identifier.Value);

    private static bool IdentifiersMatch(SqlIdentifier left, SqlIdentifier right)
        => left.IsQuoted || right.IsQuoted
            ? left.IsQuoted == right.IsQuoted && string.Equals(left.Value, right.Value, StringComparison.Ordinal)
            : string.Equals(left.Value, right.Value, StringComparison.OrdinalIgnoreCase);

    private static bool IdentifierMatches(SqlIdentifier identifier, string catalogName)
        => identifier.IsQuoted
            ? string.Equals(identifier.Value, catalogName, StringComparison.Ordinal)
            : string.Equals(identifier.Value, catalogName, StringComparison.OrdinalIgnoreCase);

    private static string FormatIdentifier(string identifier)
        => CanSafelyUnquote(identifier) ? identifier : QuoteIdentifier(identifier);

    private static bool CanSafelyUnquote(string identifier)
        => !string.IsNullOrWhiteSpace(identifier)
           && (identifier[0] == '_' || identifier[0] is >= 'a' and <= 'z')
           && identifier.Skip(1).All(character => character == '_' || character == '$'
               || character is >= 'a' and <= 'z' || char.IsDigit(character))
           && !ReservedIdentifierWords.Contains(identifier);

    private static string QuoteIdentifier(string identifier)
        => $"\"{identifier.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";

    private static void Add(ICollection<SqlCodeAction> actions, string id, string title, string description,
        IReadOnlyList<SqlTextEdit> edits, SqlCodeActionKind kind = SqlCodeActionKind.QuickFix)
        => actions.Add(new SqlCodeAction(id, title, description, edits, kind));

    private static bool HasValidNonOverlappingEdits(SqlCodeAction action, int textLength)
    {
        var ordered = action.Edits.OrderBy(edit => edit.Span.Start).ToList();
        for (var index = 0; index < ordered.Count; index++)
        {
            var span = ordered[index].Span;
            if (span.Start < 0 || span.End < span.Start || span.End > textLength) return false;
            if (index > 0 && ordered[index - 1].Span.End > span.Start) return false;
        }
        return true;
    }
}
