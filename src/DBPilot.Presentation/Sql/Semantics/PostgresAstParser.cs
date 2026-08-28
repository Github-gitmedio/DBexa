using DBPilot.Presentation.Sql.Lexing;

namespace DBPilot.Presentation.Sql.Semantics;

/// <summary>
/// Parser estructural PostgreSQL tolerante a SQL incompleto. No usa expresiones
/// regulares: trabaja sobre tokens, paréntesis balanceados y ámbitos recursivos.
/// Su finalidad es producir un AST estable mientras el usuario está escribiendo.
/// </summary>
public sealed class PostgresAstParser
{
    private static readonly HashSet<string> RelationTerminators = new(StringComparer.OrdinalIgnoreCase)
    {
        "WHERE", "GROUP", "ORDER", "HAVING", "LIMIT", "OFFSET", "FETCH", "UNION",
        "INTERSECT", "EXCEPT", "RETURNING", "WINDOW", "FOR"
    };

    private static readonly HashSet<string> JoinWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "JOIN", "INNER", "LEFT", "RIGHT", "FULL", "OUTER", "CROSS", "NATURAL", "LATERAL"
    };

    private static readonly HashSet<string> AliasStopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "ON", "USING", "WHERE", "GROUP", "ORDER", "HAVING", "LIMIT", "OFFSET", "FETCH",
        "UNION", "INTERSECT", "EXCEPT", "JOIN", "INNER", "LEFT", "RIGHT", "FULL", "OUTER",
        "CROSS", "NATURAL", "WINDOW", "RETURNING", "SET", "VALUES", "FOR"
    };

    private static readonly HashSet<string> CallableKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "CAST", "COALESCE", "EXTRACT", "GREATEST", "LEAST", "NULLIF", "OVERLAY",
        "POSITION", "ROW", "SUBSTRING", "TRIM", "TREAT", "COUNT", "AVG", "SUM",
        "MIN", "MAX", "LOWER", "UPPER", "CONCAT", "NOW", "DATE_PART", "TO_CHAR",
        "ARRAY_AGG", "JSON_AGG", "JSONB_AGG", "ROW_NUMBER", "RANK", "UNNEST"
    };

    private readonly string _text;
    private readonly IReadOnlyList<SqlToken> _allTokens;
    private readonly List<SqlToken> _tokens;
    private readonly Dictionary<int, int> _matchingParens = [];
    private readonly Dictionary<int, int> _matchingBrackets = [];
    private readonly HashSet<(int Start, int End)> _parsedQueries = [];

    private PostgresAstParser(string text)
    {
        _text = text;
        _allTokens = SqlLexer.Tokenize(text);
        _tokens = _allTokens
            .Where(token => token.Kind is not SqlTokenKind.Whitespace
                and not SqlTokenKind.Comment
                and not SqlTokenKind.EndOfInput)
            .ToList();
        BuildDelimiterMaps();
    }

    public static SqlSyntaxTree Parse(string? text)
    {
        var parser = new PostgresAstParser(text ?? string.Empty);
        return parser.ParseDocument();
    }

    private SqlSyntaxTree ParseDocument()
    {
        var statements = new List<SqlStatementSyntax>();
        var start = 0;
        var depth = 0;
        for (var i = 0; i <= _tokens.Count; i++)
        {
            if (i < _tokens.Count)
            {
                if (_tokens[i].IsPunctuation("(")) depth++;
                else if (_tokens[i].IsPunctuation(")")) depth = Math.Max(0, depth - 1);
            }

            var boundary = i == _tokens.Count || (depth == 0 && _tokens[i].IsPunctuation(";"));
            if (!boundary) continue;

            if (start < i)
            {
                // No basta con encontrar las palabras SELECT/INSERT/UPDATE en cualquier
                // posición: también aparecen como privilegios o eventos en GRANT,
                // CREATE TRIGGER, CREATE POLICY y CREATE RULE. Sólo las sentencias que
                // realmente contienen un cuerpo consultable deben entrar al binder.
                var query = IsQueryBearingStatement(start, i)
                    ? ParseQuery(start, i, null)
                    : null;
                statements.Add(new SqlStatementSyntax
                {
                    Span = SpanFor(start, i),
                    Query = query
                });
            }
            start = i + 1;
        }

        return new SqlSyntaxTree(_text, _allTokens, statements);
    }

    private SqlQuerySyntax? ParseQuery(int start, int end, SqlQuerySyntax? parent)
    {
        if (start >= end || !ContainsQueryKeyword(start, end))
            return null;

        var key = (start, end);
        if (!_parsedQueries.Add(key))
            return parent?.Children.FirstOrDefault(child => child.Span == SpanFor(start, end));

        var query = new SqlQuerySyntax { Span = SpanFor(start, end), Parent = parent };
        parent?.Children.Add(query);

        var bodyStart = ParseCtes(query, start, end);
        if (ParseSetOperationBranches(query, bodyStart, end))
            return query;
        ParseSelectList(query, bodyStart, end);
        ParseRelations(query, bodyStart, end);
        ParseNestedQueries(query, bodyStart, end);
        ParseExpressions(query, bodyStart, end);
        return query;
    }

    private int ParseCtes(SqlQuerySyntax query, int start, int end)
    {
        if (!IsKeyword(start, "WITH")) return start;
        var i = start + 1;
        if (IsKeyword(i, "RECURSIVE"))
        {
            query.IsRecursiveWith = true;
            i++;
        }

        while (i < end)
        {
            if (!IsIdentifier(i)) break;
            var name = Identifier(i++);
            var columns = new List<SqlIdentifier>();
            if (IsPunctuation(i, "(") && _matchingParens.TryGetValue(i, out var columnClose))
            {
                for (var c = i + 1; c < columnClose; c++)
                    if (IsIdentifier(c)) columns.Add(Identifier(c));
                i = columnClose + 1;
            }

            if (!IsKeyword(i, "AS")) break;
            i++;
            if (IsKeyword(i, "NOT") && IsKeyword(i + 1, "MATERIALIZED")) i += 2;
            else if (IsKeyword(i, "MATERIALIZED")) i++;
            if (!IsPunctuation(i, "(") || !_matchingParens.TryGetValue(i, out var close) || close >= end)
                break;

            var child = ParseQuery(i + 1, close, query);
            if (child is not null)
            {
                child.IsCteBody = true;
                child.CanReferenceParentRelations = false;
                query.Ctes.Add(new SqlCteSyntax
                {
                    Name = name,
                    Query = child,
                    DeclaredColumns = columns,
                    Span = new SqlSourceSpan(name.Span.Start, _tokens[close].End)
                });
            }

            i = close + 1;
            if (!IsPunctuation(i, ",")) break;
            i++;
        }

        return i;
    }

    private void ParseSelectList(SqlQuerySyntax query, int start, int end)
    {
        var select = FindTopLevelKeyword(start, end, "SELECT");
        if (select < 0) return;
        var from = FindTopLevelKeyword(select + 1, end, "FROM");
        var listEnd = from < 0 ? FindSelectListEnd(select + 1, end) : from;
        var into = FindTopLevelKeyword(select + 1, listEnd, "INTO");
        if (into >= 0) listEnd = into;
        var itemStart = select + 1;
        var depth = 0;
        for (var i = itemStart; i <= listEnd; i++)
        {
            if (i < listEnd)
            {
                if (IsPunctuation(i, "(")) depth++;
                else if (IsPunctuation(i, ")")) depth--;
            }
            if (i != listEnd && !(depth == 0 && IsPunctuation(i, ","))) continue;
            if (itemStart < i)
                query.SelectItems.Add(ParseSelectItem(itemStart, i));
            itemStart = i + 1;
        }
    }

    private SqlSelectItemSyntax ParseSelectItem(int start, int end)
    {
        SqlIdentifier? alias = null;
        var asIndex = FindLastTopLevelKeyword(start, end, "AS");
        if (asIndex >= 0 && IsIdentifier(asIndex + 1))
            alias = Identifier(asIndex + 1);
        else if (end - start > 1 && IsIdentifier(end - 1) && !IsPunctuation(end - 2, ".")
                 && !IsOperator(end - 2, "::") && !IsKeyword(end - 1))
            alias = Identifier(end - 1);

        SqlIdentifier? natural = null;
        if (alias is null)
        {
            var last = end - 1;
            if (last >= start && IsIdentifier(last)) natural = Identifier(last);
        }

        // Un '*' es comodín únicamente cuando constituye todo el elemento SELECT
        // o la forma relation.*. En una expresión como precio * cantidad es un
        // operador aritmético y nunca debe ofrecerse "Expandir *".
        var wildcardIndex = end - start == 1 && (IsPunctuation(start, "*") || IsOperator(start, "*"))
            ? start
            : end - start == 3 && IsIdentifier(start) && IsPunctuation(start + 1, ".")
              && (IsPunctuation(start + 2, "*") || IsOperator(start + 2, "*"))
                ? start + 2
                : -1;
        SqlIdentifier? wildcardQualifier = null;
        if (wildcardIndex >= start + 2 && IsPunctuation(wildcardIndex - 1, ".") && IsIdentifier(wildcardIndex - 2))
            wildcardQualifier = Identifier(wildcardIndex - 2);

        var expressionEnd = asIndex >= 0
            ? asIndex
            : alias is not null ? end - 1 : end;
        var expression = start < expressionEnd ? ParseExpression(start, expressionEnd) : null;

        return new SqlSelectItemSyntax
        {
            Span = SpanFor(start, end),
            Alias = alias,
            NaturalName = natural,
            IsWildcard = wildcardIndex >= 0,
            WildcardQualifier = wildcardQualifier,
            Expression = expression,
            ExpressionHint = expression is null
                ? new SqlExpressionHint(SqlExpressionHintKind.Unknown, null, SpanFor(start, expressionEnd))
                : CreateHint(expression)
        };
    }

    private void ParseRelations(SqlQuerySyntax query, int start, int end)
    {
        var depth = 0;
        for (var i = start; i < end; i++)
        {
            if (IsPunctuation(i, "(")) { depth++; continue; }
            if (IsPunctuation(i, ")")) { depth--; continue; }
            if (depth != 0) continue;

            if (IsKeyword(i, "UPDATE"))
            {
                i = ParseRelationAt(query, i + 1, end) - 1;
                continue;
            }
            if (IsKeyword(i, "INSERT") && IsKeyword(i + 1, "INTO"))
            {
                i = ParseRelationAt(query, i + 2, end) - 1;
                continue;
            }
            if (IsKeyword(i, "FROM") || IsKeyword(i, "JOIN"))
            {
                var next = ParseRelationAt(query, i + 1, end);
                if (IsKeyword(i, "FROM"))
                {
                    while (IsPunctuation(next, ","))
                        next = ParseRelationAt(query, next + 1, end);
                }
                i = next - 1;
            }
        }
    }

    private int ParseRelationAt(SqlQuerySyntax query, int index, int end)
    {
        var i = index;
        if (IsKeyword(i, "ONLY")) i++;
        var lateral = IsKeyword(i, "LATERAL");
        if (lateral) i++;
        if (i >= end) return Math.Max(index + 1, i);

        if (IsPunctuation(i, "(") && _matchingParens.TryGetValue(i, out var close) && close < end)
        {
            var child = ParseQuery(i + 1, close, query);
            var after = close + 1;
            if (IsKeyword(after, "AS")) after++;
            SqlIdentifier? derivedAlias = CanBeAlias(after) ? Identifier(after++) : null;
            if (child is not null)
            {
                child.CanReferenceParentRelations = lateral;
                query.Relations.Add(new SqlRelationSyntax
                {
                    Kind = SqlRelationKind.Derived,
                    Alias = derivedAlias,
                    DerivedQuery = child,
                    Span = new SqlSourceSpan(_tokens[i].Start, derivedAlias?.Span.End ?? _tokens[close].End)
                });
            }
            return after;
        }

        if (!IsIdentifier(i)) return i + 1;
        var relationStart = i;
        var parts = new List<SqlIdentifier> { Identifier(i++) };
        while (IsPunctuation(i, ".") && IsIdentifier(i + 1))
        {
            i++;
            parts.Add(Identifier(i++));
        }

        var kind = SqlRelationKind.Named;
        if (IsPunctuation(i, "(") && _matchingParens.TryGetValue(i, out var functionClose))
        {
            kind = SqlRelationKind.Function;
            i = functionClose + 1;
        }

        if (IsKeyword(i, "AS")) i++;
        SqlIdentifier? alias = null;
        if (CanBeAlias(i))
            alias = Identifier(i++);

        query.Relations.Add(new SqlRelationSyntax
        {
            Kind = kind,
            NameParts = parts,
            Alias = alias,
            Span = new SqlSourceSpan(_tokens[relationStart].Start, alias?.Span.End ?? _tokens[Math.Max(relationStart, i - 1)].End)
        });
        return i;
    }

    private void ParseNestedQueries(SqlQuerySyntax query, int start, int end)
    {
        for (var i = start; i < end; i++)
        {
            if (!IsPunctuation(i, "(") || !_matchingParens.TryGetValue(i, out var close) || close >= end)
                continue;
            if (ContainsQueryKeyword(i + 1, close))
                ParseQuery(i + 1, close, query);
            i = close;
        }
    }

    private void ParseExpressions(SqlQuerySyntax query, int start, int end)
    {
        var childSpans = query.Children.Select(child => child.Span).ToList();
        var declarationSpans = query.Relations.Select(relation => relation.Span)
            .Concat(query.Ctes.Select(cte => cte.Name.Span))
            .ToList();
        // En CREATE VIEW/TABLE ... AS, el nombre calificado anterior a AS declara el
        // objeto de destino; no es una expresión schema.column. Sin este límite,
        // "inventario.kardex" terminaba enlazándose como alias "inventario" y producía
        // el falso SQL_S002 aunque la vista existiera en el catálogo.
        if (FindCreateDefinitionHeaderSpan(start, end) is { } definitionHeader)
            declarationSpans.Add(definitionHeader);
        if (FindSelectIntoDeclarationSpan(start, end) is { } selectInto)
            declarationSpans.Add(selectInto);
        var selectAliases = query.SelectItems.Where(item => item.Alias is not null)
            .Select(item => item.Alias!.Value.Span).ToList();

        for (var i = start; i < end; i++)
        {
            var token = _tokens[i];
            if (childSpans.Any(span => token.Start >= span.Start && token.End <= span.End)) continue;
            if (!IsIdentifier(i)) continue;

            var chainStart = i;
            var parts = new List<SqlIdentifier> { Identifier(i) };
            while (IsPunctuation(i + 1, ".") && IsIdentifier(i + 2))
            {
                i += 2;
                parts.Add(Identifier(i));
            }

            if (IsPunctuation(i + 1, "(") && IsCallableName(chainStart))
            {
                var close = _matchingParens.GetValueOrDefault(i + 1, i + 1);
                query.FunctionCalls.Add(new SqlFunctionCallSyntax
                {
                    NameParts = parts,
                    Arguments = ParseArguments(i + 2, Math.Min(close, end)),
                    Span = new SqlSourceSpan(_tokens[chainStart].Start, _tokens[Math.Min(close, _tokens.Count - 1)].End)
                });
                continue;
            }

            var span = new SqlSourceSpan(_tokens[chainStart].Start, _tokens[i].End);
            if (declarationSpans.Any(declaration => span.Start >= declaration.Start && span.End <= declaration.End)
                || selectAliases.Any(declaration => span == declaration)
                || IsKeyword(chainStart)
                || (chainStart > 0 && IsOperator(chainStart - 1, "::")))
                continue;

            query.ColumnReferences.Add(new SqlColumnReferenceSyntax
            {
                Qualifier = parts.Count > 1 ? parts[^2] : null,
                Name = parts[^1],
                Span = span,
                Context = GetReferenceContext(start, chainStart)
            });
        }
    }

    private SqlReferenceContext GetReferenceContext(int queryStart, int referenceIndex)
    {
        var context = SqlReferenceContext.Unknown;
        var depth = 0;
        for (var i = queryStart; i <= referenceIndex && i < _tokens.Count; i++)
        {
            if (IsPunctuation(i, "("))
            {
                depth++;
                continue;
            }
            if (IsPunctuation(i, ")"))
            {
                depth = Math.Max(0, depth - 1);
                continue;
            }
            if (depth != 0) continue;

            if (IsKeyword(i, "SELECT")) context = SqlReferenceContext.Select;
            else if (IsKeyword(i, "FROM") || IsKeyword(i, "JOIN") || IsKeyword(i, "ON")
                     || IsKeyword(i, "USING")) context = SqlReferenceContext.From;
            else if (IsKeyword(i, "WHERE")) context = SqlReferenceContext.Where;
            else if (IsKeyword(i, "GROUP") && IsKeyword(i + 1, "BY")) context = SqlReferenceContext.GroupBy;
            else if (IsKeyword(i, "HAVING")) context = SqlReferenceContext.Having;
            else if (IsKeyword(i, "WINDOW")) context = SqlReferenceContext.Window;
            else if (IsKeyword(i, "ORDER") && IsKeyword(i + 1, "BY")) context = SqlReferenceContext.OrderBy;
            else if (IsKeyword(i, "LIMIT") || IsKeyword(i, "OFFSET") || IsKeyword(i, "FETCH"))
                context = SqlReferenceContext.Limit;
            else if (IsKeyword(i, "RETURNING")) context = SqlReferenceContext.Returning;
        }

        return context;
    }

    private SqlSourceSpan? FindCreateDefinitionHeaderSpan(int start, int end)
    {
        if (!IsKeyword(start, "CREATE")) return null;

        var cursor = start + 1;
        if (IsKeyword(cursor, "OR") && IsKeyword(cursor + 1, "REPLACE")) cursor += 2;
        if (IsKeyword(cursor, "GLOBAL") || IsKeyword(cursor, "LOCAL")) cursor++;
        if (IsKeyword(cursor, "TEMP") || IsKeyword(cursor, "TEMPORARY")) cursor++;
        if (IsKeyword(cursor, "RECURSIVE")) cursor++;
        if (IsKeyword(cursor, "MATERIALIZED")) cursor++;
        if (!IsKeyword(cursor, "VIEW") && !IsKeyword(cursor, "TABLE")) return null;

        var asIndex = FindTopLevelKeyword(cursor + 1, end, "AS");
        if (asIndex < 0 || !ContainsQueryKeyword(asIndex + 1, end)) return null;
        return new SqlSourceSpan(_tokens[start].Start, _tokens[asIndex].End);
    }

    private SqlSourceSpan? FindSelectIntoDeclarationSpan(int start, int end)
    {
        var select = FindTopLevelKeyword(start, end, "SELECT");
        if (select < 0) return null;
        var from = FindTopLevelKeyword(select + 1, end, "FROM");
        var into = FindTopLevelKeyword(select + 1, from < 0 ? end : from, "INTO");
        if (into < 0) return null;

        var cursor = into + 1;
        if (IsKeyword(cursor, "TEMP") || IsKeyword(cursor, "TEMPORARY") || IsKeyword(cursor, "UNLOGGED"))
            cursor++;
        if (IsKeyword(cursor, "TABLE")) cursor++;
        if (!IsIdentifier(cursor)) return null;
        var targetEnd = cursor + 1;
        while (IsPunctuation(targetEnd, ".") && IsIdentifier(targetEnd + 1))
            targetEnd += 2;
        return new SqlSourceSpan(_tokens[into].Start, _tokens[targetEnd - 1].End);
    }

    private IReadOnlyList<SqlExpressionHint> ParseArguments(int start, int end)
    {
        return SplitTopLevel(start, end)
            .Select(range => InferHint(range.Start, range.End))
            .ToList();
    }

    private SqlExpressionHint InferHint(int start, int end)
    {
        if (start >= end)
            return new SqlExpressionHint(SqlExpressionHintKind.Unknown, null, SpanFor(start, end));
        return CreateHint(ParseExpression(start, end));
    }

    private SqlExpressionSyntax ParseExpression(int start, int end)
    {
        if (start >= end) return new SqlUnknownExpressionSyntax(SpanFor(start, end));
        var span = SpanFor(start, end);

        if (IsPunctuation(start, "(") && _matchingParens.GetValueOrDefault(start, -1) == end - 1)
            return new SqlParenthesizedExpressionSyntax(ParseExpression(start + 1, end - 1), span);

        if (IsKeyword(start, "CASE") && FindMatchingCaseEnd(start, end) == end - 1)
            return ParseCaseExpression(start, end);

        var binary = FindTopLevelWordOperator(start, end, "OR");
        if (binary >= 0)
            return Binary(start, binary, end);
        binary = FindTopLevelWordOperator(start, end, "AND");
        if (binary >= 0)
            return Binary(start, binary, end);

        var quantified = ParseQuantifiedComparison(start, end);
        if (quantified is not null) return quantified;

        binary = FindTopLevelOperator(start, end, "=", "<>", "!=", "<", ">", "<=", ">=", "~~", "!~~", "~", "!~");
        if (binary >= 0)
            return Binary(start, binary, end);
        binary = FindTopLevelOperator(start, end, "||");
        if (binary >= 0)
            return Binary(start, binary, end);
        binary = FindTopLevelOperator(start, end, "+", "-");
        if (binary >= 0)
            return Binary(start, binary, end);
        binary = FindTopLevelOperator(start, end, "*", "/", "%", "^", "&", "|");
        if (binary >= 0)
            return Binary(start, binary, end);

        var cast = FindTopLevelOperator(start, end, "::");
        if (cast > start && cast + 1 < end)
            return new SqlCastExpressionSyntax(
                ParseExpression(start, cast),
                TextFor(cast + 1, end),
                span);

        if (IsKeyword(start, "NOT") || IsOperator(start, "+") || IsOperator(start, "-") || IsOperator(start, "~"))
            return new SqlUnaryExpressionSyntax(_tokens[start].Text.ToUpperInvariant(),
                ParseExpression(start + 1, end), span);

        if (_tokens[start].Text.Equals("ARRAY", StringComparison.OrdinalIgnoreCase)
            && IsPunctuation(start + 1, "[")
            && _matchingBrackets.GetValueOrDefault(start + 1, -1) == end - 1)
        {
            var elements = SplitTopLevel(start + 2, end - 1)
                .Select(range => ParseExpression(range.Start, range.End))
                .ToList();
            return new SqlArrayExpressionSyntax(elements, span);
        }

        var function = ParseFunctionExpression(start, end);
        if (function is not null) return function;

        var first = _tokens[start];
        if (end - start == 1 && first.Kind == SqlTokenKind.String)
            return new SqlLiteralExpressionSyntax(SqlExpressionHintKind.Text, "text", span);
        if (end - start == 1 && first.Kind == SqlTokenKind.Number)
        {
            var numeric = first.Text.Contains('.') || first.Text.Contains('e', StringComparison.OrdinalIgnoreCase);
            return new SqlLiteralExpressionSyntax(
                numeric ? SqlExpressionHintKind.Numeric : SqlExpressionHintKind.Integer,
                numeric ? "numeric" : "integer", span);
        }
        if (end - start == 1 && first.IsKeyword("NULL"))
            return new SqlLiteralExpressionSyntax(SqlExpressionHintKind.Null, null, span);
        if (end - start == 1 && (first.IsKeyword("TRUE") || first.IsKeyword("FALSE")))
            return new SqlLiteralExpressionSyntax(SqlExpressionHintKind.Boolean, "boolean", span);

        var column = ParseColumnExpression(start, end);
        return column is not null ? column : (SqlExpressionSyntax)new SqlUnknownExpressionSyntax(span);
    }

    private SqlExpressionSyntax Binary(int start, int operatorIndex, int end)
        => new SqlBinaryExpressionSyntax(
            ParseExpression(start, operatorIndex),
            _tokens[operatorIndex].Text.ToUpperInvariant(),
            ParseExpression(operatorIndex + 1, end),
            SpanFor(start, end));

    private SqlExpressionSyntax? ParseQuantifiedComparison(int start, int end)
    {
        var parenDepth = 0;
        var bracketDepth = 0;
        var caseDepth = 0;
        for (var i = start; i < end; i++)
        {
            if (IsKeyword(i, "CASE")) { caseDepth++; continue; }
            if (IsKeyword(i, "END") && caseDepth > 0) { caseDepth--; continue; }
            if (caseDepth > 0) continue;
            if (IsPunctuation(i, "(")) { parenDepth++; continue; }
            if (IsPunctuation(i, ")")) { parenDepth--; continue; }
            if (IsPunctuation(i, "[")) { bracketDepth++; continue; }
            if (IsPunctuation(i, "]")) { bracketDepth--; continue; }
            if (parenDepth != 0 || bracketDepth != 0 || i <= start || i + 1 >= end) continue;

            var quantifier = _tokens[i].Text.ToUpperInvariant() switch
            {
                "ANY" => SqlQuantifierKind.Any,
                "SOME" => SqlQuantifierKind.Some,
                "ALL" => SqlQuantifierKind.All,
                _ => (SqlQuantifierKind?)null
            };
            if (quantifier is null || _tokens[i - 1].Kind != SqlTokenKind.Operator
                || !IsPunctuation(i + 1, "(")
                || _matchingParens.GetValueOrDefault(i + 1, -1) != end - 1)
                continue;

            return new SqlQuantifiedComparisonExpressionSyntax(
                ParseExpression(start, i - 1),
                _tokens[i - 1].Text,
                quantifier.Value,
                ParseExpression(i + 2, end - 1),
                SpanFor(start, end));
        }
        return null;
    }

    private SqlCaseExpressionSyntax ParseCaseExpression(int start, int end)
    {
        var caseEnd = end - 1;
        var firstWhen = FindCaseLevelKeyword(start + 1, caseEnd, "WHEN");
        var input = firstWhen > start + 1 ? ParseExpression(start + 1, firstWhen) : null;
        var whens = new List<SqlCaseWhenSyntax>();
        SqlExpressionSyntax? elseExpression = null;
        var cursor = firstWhen;
        while (cursor >= 0 && cursor < caseEnd && IsKeyword(cursor, "WHEN"))
        {
            var then = FindCaseLevelKeyword(cursor + 1, caseEnd, "THEN");
            if (then < 0) break;
            var boundary = FindNextCaseBoundary(then + 1, caseEnd);
            var condition = ParseExpression(cursor + 1, then);
            var result = ParseExpression(then + 1, boundary);
            whens.Add(new SqlCaseWhenSyntax(condition, result,
                new SqlSourceSpan(_tokens[cursor].Start, result.Span.End)));
            cursor = boundary;
        }
        if (cursor >= 0 && cursor < caseEnd && IsKeyword(cursor, "ELSE"))
            elseExpression = ParseExpression(cursor + 1, caseEnd);

        return new SqlCaseExpressionSyntax(input, whens, elseExpression, SpanFor(start, end));
    }

    private int FindMatchingCaseEnd(int start, int end)
    {
        var depth = 0;
        for (var i = start; i < end; i++)
        {
            if (IsKeyword(i, "CASE")) depth++;
            else if (IsKeyword(i, "END") && --depth == 0) return i;
        }
        return -1;
    }

    private int FindCaseLevelKeyword(int start, int end, string keyword)
    {
        var nestedCases = 0;
        for (var i = start; i < end; i++)
        {
            if (IsKeyword(i, "CASE")) { nestedCases++; continue; }
            if (IsKeyword(i, "END") && nestedCases > 0) { nestedCases--; continue; }
            if (nestedCases == 0 && IsKeyword(i, keyword)) return i;
        }
        return -1;
    }

    private int FindNextCaseBoundary(int start, int caseEnd)
    {
        var nestedCases = 0;
        for (var i = start; i < caseEnd; i++)
        {
            if (IsKeyword(i, "CASE")) { nestedCases++; continue; }
            if (IsKeyword(i, "END") && nestedCases > 0) { nestedCases--; continue; }
            if (nestedCases == 0 && (IsKeyword(i, "WHEN") || IsKeyword(i, "ELSE"))) return i;
        }
        return caseEnd;
    }

    private SqlFunctionExpressionSyntax? ParseFunctionExpression(int start, int end)
    {
        if (!IsIdentifier(start)) return null;
        var cursor = start;
        var parts = new List<SqlIdentifier> { Identifier(cursor++) };
        while (IsPunctuation(cursor, ".") && IsIdentifier(cursor + 1))
        {
            cursor++;
            parts.Add(Identifier(cursor++));
        }
        if (!IsPunctuation(cursor, "(") || _matchingParens.GetValueOrDefault(cursor, -1) != end - 1)
            return null;
        return new SqlFunctionExpressionSyntax(parts,
            SplitTopLevel(cursor + 1, end - 1)
                .Select(range => ParseExpression(range.Start, range.End)).ToList(),
            SpanFor(start, end));
    }

    private SqlColumnExpressionSyntax? ParseColumnExpression(int start, int end)
    {
        if (!IsIdentifier(start) || IsKeyword(start)) return null;
        var cursor = start;
        var parts = new List<SqlIdentifier> { Identifier(cursor++) };
        while (cursor < end && IsPunctuation(cursor, ".") && IsIdentifier(cursor + 1))
        {
            cursor++;
            parts.Add(Identifier(cursor++));
        }
        if (cursor != end) return null;
        var reference = new SqlColumnReferenceSyntax
        {
            Qualifier = parts.Count > 1 ? parts[^2] : null,
            Name = parts[^1],
            Span = SpanFor(start, end)
        };
        return new SqlColumnExpressionSyntax(reference, reference.Span);
    }

    private SqlExpressionHint CreateHint(SqlExpressionSyntax expression)
    {
        var (kind, type) = expression switch
        {
            SqlLiteralExpressionSyntax literal => (literal.LiteralKind, literal.TypeName),
            SqlColumnExpressionSyntax => (SqlExpressionHintKind.Column, (string?)null),
            SqlFunctionExpressionSyntax => (SqlExpressionHintKind.Function, (string?)null),
            SqlArrayExpressionSyntax array => (SqlExpressionHintKind.Array, InferSyntacticArrayType(array)),
            SqlCaseExpressionSyntax @case => (SqlExpressionHintKind.Case, InferSyntacticCaseType(@case)),
            SqlUnaryExpressionSyntax unary => (SqlExpressionHintKind.Unary, CreateHint(unary.Operand).TypeName),
            SqlBinaryExpressionSyntax binary when IsBooleanOperator(binary.Operator) =>
                (SqlExpressionHintKind.Binary, "boolean"),
            SqlBinaryExpressionSyntax => (SqlExpressionHintKind.Binary, (string?)null),
            SqlCastExpressionSyntax cast => (SqlExpressionHintKind.Cast, cast.TypeName),
            SqlQuantifiedComparisonExpressionSyntax => (SqlExpressionHintKind.QuantifiedComparison, "boolean"),
            SqlParenthesizedExpressionSyntax parenthesized =>
                (CreateHint(parenthesized.Expression).Kind, CreateHint(parenthesized.Expression).TypeName),
            _ => (SqlExpressionHintKind.Unknown, (string?)null)
        };
        return new SqlExpressionHint(kind, type, expression.Span, expression);
    }

    private string? InferSyntacticArrayType(SqlArrayExpressionSyntax array)
    {
        var element = PostgresTypeSystem.CommonType(array.Elements.Select(item => CreateHint(item).TypeName));
        return element is null ? null : $"{element}[]";
    }

    private string? InferSyntacticCaseType(SqlCaseExpressionSyntax @case)
        => PostgresTypeSystem.CommonType(@case.Whens.Select(item => CreateHint(item.Result).TypeName)
            .Append(@case.ElseExpression is null ? null : CreateHint(@case.ElseExpression).TypeName));

    private static bool IsBooleanOperator(string value)
        => value is "OR" or "AND" or "=" or "<>" or "!=" or "<" or ">" or "<=" or ">="
            or "~~" or "!~~" or "~" or "!~";

    private int FindTopLevelWordOperator(int start, int end, string word)
        => FindTopLevelToken(start, end, token => token.IsKeyword(word));

    private int FindTopLevelOperator(int start, int end, params string[] operators)
    {
        var values = operators.ToHashSet(StringComparer.Ordinal);
        return FindTopLevelToken(start, end,
            token => token.Kind == SqlTokenKind.Operator && values.Contains(token.Text));
    }

    private int FindTopLevelToken(int start, int end, Func<SqlToken, bool> predicate)
    {
        var result = -1;
        var parenDepth = 0;
        var bracketDepth = 0;
        var caseDepth = 0;
        for (var i = start; i < end; i++)
        {
            if (IsKeyword(i, "CASE")) { caseDepth++; continue; }
            if (IsKeyword(i, "END") && caseDepth > 0) { caseDepth--; continue; }
            if (caseDepth > 0) continue;
            if (IsPunctuation(i, "(")) { parenDepth++; continue; }
            if (IsPunctuation(i, ")")) { parenDepth--; continue; }
            if (IsPunctuation(i, "[")) { bracketDepth++; continue; }
            if (IsPunctuation(i, "]")) { bracketDepth--; continue; }
            if (parenDepth != 0 || bracketDepth != 0 || !predicate(_tokens[i])) continue;
            if (i == start || !CanEndExpression(i - 1)) continue;
            result = i;
        }
        return result;
    }

    private bool CanEndExpression(int index)
        => index >= 0 && index < _tokens.Count
           && (_tokens[index].Kind is SqlTokenKind.Identifier or SqlTokenKind.QuotedIdentifier
               or SqlTokenKind.Keyword or SqlTokenKind.String or SqlTokenKind.Number
               || IsPunctuation(index, ")") || IsPunctuation(index, "]"));

    private IReadOnlyList<(int Start, int End)> SplitTopLevel(int start, int end)
    {
        if (start >= end) return [];
        var result = new List<(int Start, int End)>();
        var itemStart = start;
        var parenDepth = 0;
        var bracketDepth = 0;
        var caseDepth = 0;
        for (var i = start; i <= end; i++)
        {
            if (i < end)
            {
                if (IsKeyword(i, "CASE")) caseDepth++;
                else if (IsKeyword(i, "END") && caseDepth > 0) caseDepth--;
                else if (caseDepth == 0 && IsPunctuation(i, "(")) parenDepth++;
                else if (caseDepth == 0 && IsPunctuation(i, ")")) parenDepth--;
                else if (caseDepth == 0 && IsPunctuation(i, "[")) bracketDepth++;
                else if (caseDepth == 0 && IsPunctuation(i, "]")) bracketDepth--;
            }
            if (i != end && !(caseDepth == 0 && parenDepth == 0 && bracketDepth == 0
                              && IsPunctuation(i, ","))) continue;
            if (itemStart < i) result.Add((itemStart, i));
            itemStart = i + 1;
        }
        return result;
    }

    private string TextFor(int start, int end)
    {
        var span = SpanFor(start, end);
        return span.Length == 0 ? string.Empty : _text[span.Start..span.End].Trim();
    }

    private void BuildDelimiterMaps()
    {
        var parentheses = new Stack<int>();
        var brackets = new Stack<int>();
        for (var i = 0; i < _tokens.Count; i++)
        {
            if (IsPunctuation(i, "(")) parentheses.Push(i);
            else if (IsPunctuation(i, ")") && parentheses.TryPop(out var open))
            {
                _matchingParens[open] = i;
                _matchingParens[i] = open;
            }
            else if (IsPunctuation(i, "[")) brackets.Push(i);
            else if (IsPunctuation(i, "]") && brackets.TryPop(out var bracketOpen))
            {
                _matchingBrackets[bracketOpen] = i;
                _matchingBrackets[i] = bracketOpen;
            }
        }
    }

    private bool ParseSetOperationBranches(SqlQuerySyntax query, int start, int end)
    {
        var boundaries = new List<(int Operator, int NextStart)>();
        var depth = 0;
        for (var i = start; i < end; i++)
        {
            if (IsPunctuation(i, "(")) { depth++; continue; }
            if (IsPunctuation(i, ")")) { depth--; continue; }
            if (depth != 0 || !(IsKeyword(i, "UNION") || IsKeyword(i, "INTERSECT") || IsKeyword(i, "EXCEPT")))
                continue;
            var next = i + 1;
            if (IsKeyword(next, "ALL") || IsKeyword(next, "DISTINCT")) next++;
            boundaries.Add((i, next));
        }
        if (boundaries.Count == 0) return false;

        query.IsSetOperationContainer = true;
        var branchStart = start;
        foreach (var boundary in boundaries)
        {
            ParseQuery(branchStart, boundary.Operator, query);
            branchStart = boundary.NextStart;
        }
        ParseQuery(branchStart, end, query);
        return true;
    }

    private bool ContainsQueryKeyword(int start, int end)
        => Enumerable.Range(start, Math.Max(0, end - start)).Any(i =>
            IsKeyword(i, "SELECT") || IsKeyword(i, "WITH") || IsKeyword(i, "UPDATE")
            || IsKeyword(i, "INSERT") || IsKeyword(i, "DELETE") || IsKeyword(i, "VALUES")
            || IsKeyword(i, "FROM"));

    private bool IsQueryBearingStatement(int start, int end)
    {
        if (start >= end) return false;
        if (IsKeyword(start, "SELECT") || IsKeyword(start, "WITH") || IsKeyword(start, "UPDATE")
            || IsKeyword(start, "INSERT") || IsKeyword(start, "DELETE") || IsKeyword(start, "VALUES")
            || IsKeyword(start, "FROM"))
            return true;

        // CREATE VIEW/MATERIALIZED VIEW/TABLE AS son las únicas variantes CREATE cuyo
        // encabezado y consulta se enlazan como una sola sentencia en este AST.
        if (IsKeyword(start, "CREATE"))
            return FindCreateDefinitionHeaderSpan(start, end) is not null;

        // Envoltorios PostgreSQL que contienen una consulta real después de su propio
        // encabezado. Los encabezados no introducen referencias schema.column.
        if (IsKeyword(start, "EXPLAIN") || IsKeyword(start, "PREPARE") || IsKeyword(start, "DECLARE"))
            return ContainsQueryKeyword(start + 1, end);

        // COPY (SELECT ...) TO ... conserva el subárbol SELECT; COPY tabla FROM ... no.
        if (IsKeyword(start, "COPY"))
        {
            for (var index = start + 1; index < end; index++)
                if (IsPunctuation(index, "(") && _matchingParens.TryGetValue(index, out var close)
                    && close < end && ContainsQueryKeyword(index + 1, close))
                    return true;
        }

        return false;
    }

    private int FindTopLevelKeyword(int start, int end, string keyword)
    {
        var depth = 0;
        for (var i = start; i < end; i++)
        {
            if (IsPunctuation(i, "(")) depth++;
            else if (IsPunctuation(i, ")")) depth--;
            else if (depth == 0 && IsKeyword(i, keyword)) return i;
        }
        return -1;
    }

    private int FindLastTopLevelKeyword(int start, int end, string keyword)
    {
        var result = -1;
        var depth = 0;
        for (var i = start; i < end; i++)
        {
            if (IsPunctuation(i, "(")) depth++;
            else if (IsPunctuation(i, ")")) depth--;
            else if (depth == 0 && IsKeyword(i, keyword)) result = i;
        }
        return result;
    }

    private int FindSelectListEnd(int start, int end)
    {
        foreach (var word in RelationTerminators)
        {
            var found = FindTopLevelKeyword(start, end, word);
            if (found >= 0) end = Math.Min(end, found);
        }
        return end;
    }

    private SqlSourceSpan SpanFor(int start, int end)
        => start < end
            ? new SqlSourceSpan(_tokens[start].Start, _tokens[end - 1].End)
            : new SqlSourceSpan(start < _tokens.Count ? _tokens[start].Start : _text.Length,
                start < _tokens.Count ? _tokens[start].Start : _text.Length);

    private bool IsIdentifier(int index)
        => index >= 0 && index < _tokens.Count
           && _tokens[index].Kind is SqlTokenKind.Identifier or SqlTokenKind.QuotedIdentifier or SqlTokenKind.Keyword;
    private bool CanBeAlias(int index)
        => IsIdentifier(index)
           && !AliasStopWords.Contains(_tokens[index].Text)
           && !RelationTerminators.Contains(_tokens[index].Text)
           && !JoinWords.Contains(_tokens[index].Text)
           && !_tokens[index].IsKeyword("AS");
    private bool IsCallableName(int index)
        => index >= 0 && index < _tokens.Count
           && (_tokens[index].Kind is SqlTokenKind.Identifier or SqlTokenKind.QuotedIdentifier
               || (_tokens[index].Kind == SqlTokenKind.Keyword
                   && (CallableKeywords.Contains(_tokens[index].Text) || IsPunctuation(index + 1, "."))));
    private bool IsKeyword(int index) => index >= 0 && index < _tokens.Count && _tokens[index].Kind == SqlTokenKind.Keyword;
    private bool IsKeyword(int index, string value) => index >= 0 && index < _tokens.Count && _tokens[index].IsKeyword(value);
    private bool IsPunctuation(int index, string value) => index >= 0 && index < _tokens.Count && _tokens[index].IsPunctuation(value);
    private bool IsOperator(int index, string value) => index >= 0 && index < _tokens.Count && _tokens[index].IsOperator(value);
    private SqlIdentifier Identifier(int index) => SqlIdentifier.FromToken(_tokens[index]);
}
