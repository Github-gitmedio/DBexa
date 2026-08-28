using DBPilot.Application.Sql;
using DBPilot.Domain.Entities;
using DBPilot.Presentation.Sql.Lexing;

namespace DBPilot.Presentation.Sql.Semantics;

public enum SqlResolutionStatus
{
    Resolved,
    Ambiguous,
    Unresolved,
    Deferred
}

public enum SqlSemanticDiagnosticSeverity
{
    Information,
    Warning,
    Error
}

public sealed record SqlSemanticDiagnostic(
    string Code,
    string Message,
    SqlSourceSpan Span,
    SqlSemanticDiagnosticSeverity Severity);

public sealed record SqlTextEdit(SqlSourceSpan Span, string NewText);

public sealed class SqlSemanticOptions
{
    public IReadOnlyList<string>? SearchPath { get; init; }
    public IReadOnlyList<DatabaseTable> DetailedTables { get; init; } = [];
    public bool ReportMissingObjects { get; init; } = true;
    public bool ReportMissingFunctions { get; init; } = true;
}

public sealed class SqlRelationSymbol
{
    public required SqlRelationSyntax Syntax { get; init; }
    public required SqlIdentifier Name { get; init; }
    public string? Schema { get; init; }
    public string? ObjectName { get; init; }
    public string DisplayName { get; init; } = string.Empty;
    public TableInfo? Table { get; init; }
    public ViewInfo? View { get; init; }
    public SqlCteSymbol? Cte { get; init; }
    public SqlQueryScope? DerivedScope { get; init; }
    public IReadOnlyList<SqlOutputColumnSymbol> Columns { get; internal set; } = [];
    public bool HasCompleteColumnMetadata { get; internal set; }
}

public sealed class SqlCteSymbol
{
    public required SqlCteSyntax Syntax { get; init; }
    public required SqlIdentifier Name { get; init; }
    public required SqlQueryScope Scope { get; init; }
    public IReadOnlyList<SqlOutputColumnSymbol> Columns { get; internal set; } = [];
    public bool HasCompleteColumnMetadata { get; internal set; }
}

public sealed record SqlOutputColumnSymbol(string Name, string? TypeName, SqlSourceSpan DeclarationSpan);

public sealed class SqlColumnBinding
{
    public required SqlColumnReferenceSyntax Syntax { get; init; }
    public required SqlResolutionStatus Status { get; init; }
    public SqlRelationSymbol? Relation { get; init; }
    public SqlOutputColumnSymbol? Column { get; init; }
    public IReadOnlyList<SqlRelationSymbol> Candidates { get; init; } = [];
}

public sealed class SqlFunctionBinding
{
    public required SqlFunctionCallSyntax Syntax { get; init; }
    public required SqlResolutionStatus Status { get; init; }
    public IReadOnlyList<FunctionInfo> Candidates { get; init; } = [];
    public FunctionInfo? Selected { get; init; }
    public string? InferredType => Selected?.ReturnType;
}

public sealed class SqlQueryScope
{
    public required SqlQuerySyntax Syntax { get; init; }
    public SqlQueryScope? Parent { get; init; }
    public List<SqlRelationSymbol> Relations { get; } = [];
    public List<SqlCteSymbol> Ctes { get; } = [];
    public List<SqlColumnBinding> ColumnBindings { get; } = [];
    public List<SqlFunctionBinding> FunctionBindings { get; } = [];
    public IReadOnlyList<SqlOutputColumnSymbol> OutputColumns { get; internal set; } = [];
    public bool OutputColumnsComplete { get; internal set; } = true;
}

public sealed record SqlCompletionScopeSnapshot(
    IReadOnlyDictionary<string, string> Aliases,
    IReadOnlyDictionary<string, IReadOnlyList<string>> DerivedColumns,
    int Depth,
    bool InsideCte,
    SqlQueryScope Scope);

/// <summary>
/// Binder semántico PostgreSQL. Enlaza el AST con el catálogo, respeta ámbitos
/// anidados/correlacionados, sombreado, search_path, nombres delimitados y
/// sobrecargas. También conserva identidad de símbolos para búsqueda de usos y
/// refactorizaciones estructurales.
/// </summary>
public sealed class SqlSemanticModel
{
    private static readonly HashSet<string> KnownBuiltins = new(StringComparer.OrdinalIgnoreCase)
    {
        "abs", "array_agg", "avg", "coalesce", "concat", "count", "current_date",
        "current_timestamp", "date_part", "extract", "generate_series", "greatest",
        "json_agg", "jsonb_agg", "jsonb_build_object", "jsonb_set", "least", "lower",
        "max", "min", "now", "nullif", "rank", "row_number", "sum", "to_char",
        "to_date", "upper", "unnest"
    };

    private readonly SqlSchemaCatalog _catalog;
    private readonly SqlSemanticOptions _options;
    private readonly Dictionary<SqlQuerySyntax, SqlQueryScope> _scopes = [];
    private readonly Dictionary<string, DatabaseTable> _details;
    private readonly List<SqlSemanticDiagnostic> _diagnostics = [];

    private SqlSemanticModel(SqlSyntaxTree syntax, SqlSchemaCatalog catalog, SqlSemanticOptions options)
    {
        Syntax = syntax;
        _catalog = catalog;
        _options = options;
        SearchPath = ExtractSearchPath(syntax,
            options.SearchPath is { Count: > 0 } ? options.SearchPath : ["$user", "public"]);
        _details = options.DetailedTables.ToDictionary(
            table => $"{table.Schema.Value}.{table.Name.Value}",
            StringComparer.OrdinalIgnoreCase);

        foreach (var statement in syntax.Statements)
            if (statement.Query is not null)
                BindScope(statement.Query, null);

        _diagnostics.AddRange(PostgresSemanticValidator.Validate(this));
    }

    public SqlSyntaxTree Syntax { get; }
    public IReadOnlyList<string> SearchPath { get; }
    public IReadOnlyDictionary<SqlQuerySyntax, SqlQueryScope> Scopes => _scopes;
    public IReadOnlyList<SqlSemanticDiagnostic> Diagnostics => _diagnostics;

    public static SqlSemanticModel Bind(
        string? sql,
        SqlSchemaCatalog catalog,
        SqlSemanticOptions? options = null)
        => new(PostgresAstParser.Parse(sql), catalog, options ?? new SqlSemanticOptions());

    public SqlQueryScope? FindScope(int offset)
    {
        var query = Syntax.FindInnermostQuery(offset);
        return query is not null && _scopes.TryGetValue(query, out var scope) ? scope : null;
    }

    public SqlRelationSymbol? ResolveVisibleRelation(int offset, string name, bool quoted = false)
    {
        var scope = FindScope(offset);
        if (scope is null) return null;
        var identifier = new SqlIdentifier(name, quoted, new SqlSourceSpan(offset, offset));
        return VisibleRelations(scope).FirstOrDefault(relation => IdentifiersMatch(identifier, relation.Name));
    }

    public SqlRelationSymbol? ResolveRelationAtOffset(int offset)
    {
        var direct = _scopes.Values.SelectMany(scope => scope.Relations)
            .FirstOrDefault(relation => relation.Name.Span.Contains(offset)
                || relation.Syntax.NameParts.Any(part => part.Span.Contains(offset)));
        if (direct is not null) return direct;
        return _scopes.Values.SelectMany(scope => scope.ColumnBindings)
            .FirstOrDefault(binding => binding.Syntax.Span.Contains(offset))?.Relation;
    }

    public SqlCompletionScopeSnapshot? GetCompletionScope(int offset)
    {
        var scope = FindScope(offset);
        if (scope is null) return null;

        var aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var derived = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        var shadowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var current = scope; current is not null; current = current.Parent)
        {
            foreach (var relation in current.Relations)
            {
                var alias = relation.Name.Value;
                if (!shadowed.Add(alias)) continue;
                aliases[alias] = relation.DisplayName;
                if (relation.Cte is not null || relation.DerivedScope is not null)
                    derived[alias] = relation.Columns.Select(column => column.Name).ToList();
            }
            // El cuerpo de un CTE no es una subconsulta correlacionada con el SELECT
            // que lo consume: no puede ver sus relaciones FROM/JOIN.
            if (!current.Syntax.CanReferenceParentRelations) break;
        }

        var depth = 0;
        for (var current = scope.Parent; current is not null; current = current.Parent) depth++;
        return new SqlCompletionScopeSnapshot(
            aliases,
            derived,
            depth,
            scope.Syntax.IsCteBody,
            scope);
    }

    /// <summary>Encuentra usos enlazados al mismo alias/relación, excluyendo texto y comentarios.</summary>
    public IReadOnlyList<SqlSourceSpan> FindUsages(int offset)
    {
        var outline = SqlDocumentOutlineBuilder.Build(Syntax.Text).SelectMany(FlattenSymbols).ToList();
        var declaredRoutine = outline.FirstOrDefault(symbol => symbol.Kind == SqlDocumentSymbolKind.Routine
                                                               && symbol.Span.Contains(offset));
        if (declaredRoutine is not null)
        {
            var routineName = declaredRoutine.Name.Split('.').Last();
            return _scopes.Values.SelectMany(scope => scope.FunctionBindings)
                .Where(item => item.Syntax.NameParts.Last().Matches(routineName))
                .Select(item => item.Syntax.NameParts.Last().Span)
                .Append(declaredRoutine.Span)
                .Distinct().OrderBy(span => span.Start).ToList();
        }

        // La identidad de una CTE no es la identidad del alias opcional con el que
        // se consume. Al situarse sobre WITH cte o FROM cte se renombran solo la
        // declaración y referencias a la CTE; cte AS x conserva x y sus calificadores.
        var cte = _scopes.Values.SelectMany(scope => scope.Ctes)
            .FirstOrDefault(symbol => symbol.Name.Span.Contains(offset));
        var cteRelation = _scopes.Values.SelectMany(scope => scope.Relations)
            .FirstOrDefault(symbol => symbol.Cte is not null
                                      && symbol.Syntax.NameParts.Any(part => part.Span.Contains(offset)));
        cte ??= cteRelation?.Cte;
        if (cte is not null)
        {
            return _scopes.Values.SelectMany(scope => scope.Relations)
                .Where(symbol => ReferenceEquals(symbol.Cte, cte))
                .Select(symbol => symbol.Syntax.NameParts.Last().Span)
                .Append(cte.Name.Span)
                .Distinct()
                .OrderBy(span => span.Start)
                .ToList();
        }

        var binding = _scopes.Values.SelectMany(scope => scope.ColumnBindings)
            .FirstOrDefault(item => item.Syntax.Span.Contains(offset));
        if (binding is { Column: not null }
            && binding.Syntax.Name.Span.Contains(offset)
            && (binding.Syntax.Qualifier is null || !binding.Syntax.Qualifier.Value.Span.Contains(offset)))
        {
            return _scopes.Values.SelectMany(scope => scope.ColumnBindings)
                .Where(item => item.Status == SqlResolutionStatus.Resolved
                    && ReferenceEquals(item.Relation, binding.Relation)
                    && item.Column is not null
                    && string.Equals(item.Column.Name, binding.Column.Name, StringComparison.OrdinalIgnoreCase))
                .Select(item => item.Syntax.Name.Span)
                .Distinct()
                .OrderBy(span => span.Start)
                .ToList();
        }
        if (binding is not null
            && binding.Syntax.Name.Span.Contains(offset)
            && (binding.Syntax.Qualifier is null || !binding.Syntax.Qualifier.Value.Span.Contains(offset)))
        {
            // Sin catálogo detallado no sabemos qué columna representa el texto. No
            // degradar a "renombrar alias", porque sería una refactorización distinta.
            return [];
        }

        var function = _scopes.Values.SelectMany(scope => scope.FunctionBindings)
            .FirstOrDefault(item => item.Syntax.NameParts.Any(part => part.Span.Contains(offset)));
        if (function is not null)
        {
            var targetName = function.Syntax.NameParts.Last().LookupName;
            var targetRoutine = outline
                .FirstOrDefault(symbol => symbol.Kind == SqlDocumentSymbolKind.Routine
                                          && symbol.Name.Split('.').Last().Equals(
                                              targetName, StringComparison.OrdinalIgnoreCase));
            var calls = _scopes.Values.SelectMany(scope => scope.FunctionBindings)
                .Where(item => function.Selected is not null
                    ? Equals(item.Selected, function.Selected)
                    : item.Syntax.NameParts.Last().LookupName.Equals(targetName, StringComparison.OrdinalIgnoreCase))
                .Select(item => item.Syntax.NameParts.Last().Span);
            return (targetRoutine is null ? calls : calls.Append(targetRoutine.Span))
                .Distinct().OrderBy(span => span.Start).ToList();
        }

        var relation = binding?.Relation ?? _scopes.Values.SelectMany(scope => scope.Relations)
            .FirstOrDefault(symbol => symbol.Name.Span.Contains(offset));
        if (relation is null) return [];

        return _scopes.Values.SelectMany(scope => scope.ColumnBindings)
            .Where(item => ReferenceEquals(item.Relation, relation) && item.Syntax.Qualifier is not null)
            .Select(item => item.Syntax.Qualifier!.Value.Span)
            .Append(relation.Name.Span)
            .Distinct()
            .OrderBy(span => span.Start)
            .ToList();
    }

    private static IEnumerable<SqlDocumentSymbol> FlattenSymbols(SqlDocumentSymbol symbol)
    {
        yield return symbol;
        foreach (var child in symbol.Children)
            foreach (var nested in FlattenSymbols(child)) yield return nested;
    }

    /// <summary>Crea ediciones de rename estructural únicamente para referencias enlazadas.</summary>
    public IReadOnlyList<SqlTextEdit> CreateRenameEdits(int offset, string newName)
    {
        if (string.IsNullOrWhiteSpace(newName)) return [];
        var preserveDelimitedIdentity = _scopes.Values.SelectMany(scope => scope.Relations)
                .Any(relation => relation.Name.Span.Contains(offset) && relation.Name.IsQuoted)
            || _scopes.Values.SelectMany(scope => scope.Ctes)
                .Any(cte => cte.Name.Span.Contains(offset) && cte.Name.IsQuoted)
            || _scopes.Values.SelectMany(scope => scope.FunctionBindings)
                .SelectMany(binding => binding.Syntax.NameParts)
                .Any(part => part.Span.Contains(offset) && part.IsQuoted)
            || _scopes.Values.SelectMany(scope => scope.ColumnBindings).Any(binding =>
                binding.Syntax.Span.Contains(offset)
                && ((binding.Syntax.Qualifier?.IsQuoted == true
                     && binding.Syntax.Qualifier.Value.Span.Contains(offset))
                    || (binding.Syntax.Name.IsQuoted && binding.Syntax.Name.Span.Contains(offset))));
        var replacement = preserveDelimitedIdentity || NeedsQuoting(newName)
            ? $"\"{newName.Replace("\"", "\"\"", StringComparison.Ordinal)}\""
            : newName;
        return FindUsages(offset).Select(span => new SqlTextEdit(span, replacement)).ToList();
    }

    private SqlQueryScope BindScope(SqlQuerySyntax syntax, SqlQueryScope? parent)
    {
        if (_scopes.TryGetValue(syntax, out var existing)) return existing;
        var scope = new SqlQueryScope { Syntax = syntax, Parent = parent };
        _scopes[syntax] = scope;

        // PostgreSQL hace visibles los CTE en orden. En WITH RECURSIVE el propio CTE
        // también puede verse; el AST conserva el símbolo aunque su salida se complete después.
        foreach (var cteSyntax in syntax.Ctes)
        {
            var cteScope = BindScope(cteSyntax.Query, scope);
            var cte = new SqlCteSymbol { Syntax = cteSyntax, Name = cteSyntax.Name, Scope = cteScope };
            cte.Columns = cteSyntax.DeclaredColumns.Count > 0
                ? cteSyntax.DeclaredColumns.Select((name, index) => new SqlOutputColumnSymbol(
                    name.Value,
                    index < cteScope.OutputColumns.Count ? cteScope.OutputColumns[index].TypeName : null,
                    name.Span)).ToList()
                : cteScope.OutputColumns;
            cte.HasCompleteColumnMetadata = cteSyntax.DeclaredColumns.Count > 0 || cteScope.OutputColumnsComplete;
            scope.Ctes.Add(cte);
        }

        foreach (var relationSyntax in syntax.Relations)
            scope.Relations.Add(BindRelation(scope, relationSyntax));

        // Subconsultas de expresiones (EXISTS/IN) que no son CTE ni FROM derivado.
        foreach (var child in syntax.Children)
            if (!_scopes.ContainsKey(child)) BindScope(child, scope);

        foreach (var reference in syntax.ColumnReferences)
            scope.ColumnBindings.Add(BindColumn(scope, reference));
        // Las funciones internas se enlazan primero para que una llamada exterior
        // pueda utilizar el tipo de retorno real de cada argumento anidado.
        foreach (var call in syntax.FunctionCalls.OrderBy(call => call.Span.Length))
            scope.FunctionBindings.Add(BindFunction(scope, call));

        scope.OutputColumns = BuildOutputColumns(scope);
        if (scope.OutputColumns.Count == 0 && syntax.IsSetOperationContainer)
        {
            var firstBranch = syntax.Children.FirstOrDefault(child => !child.IsCteBody);
            if (firstBranch is not null && _scopes.TryGetValue(firstBranch, out var branchScope))
            {
                scope.OutputColumns = branchScope.OutputColumns;
                scope.OutputColumnsComplete = branchScope.OutputColumnsComplete;
            }
        }
        // Las CTE enlazadas antes de conocer completamente una salida recursiva se refrescan.
        foreach (var cte in scope.Ctes.Where(cte => cte.Syntax.DeclaredColumns.Count == 0))
        {
            cte.Columns = cte.Scope.OutputColumns;
            cte.HasCompleteColumnMetadata = cte.Scope.OutputColumnsComplete;
        }
        foreach (var relation in scope.Relations)
        {
            if (relation.Cte is not null) relation.Columns = relation.Cte.Columns;
            else if (relation.DerivedScope is not null) relation.Columns = relation.DerivedScope.OutputColumns;
        }
        return scope;
    }

    private SqlRelationSymbol BindRelation(SqlQueryScope scope, SqlRelationSyntax syntax)
    {
        if (syntax.Kind == SqlRelationKind.Derived && syntax.DerivedQuery is not null)
        {
            var child = BindScope(syntax.DerivedQuery, scope);
            var name = syntax.Alias ?? new SqlIdentifier("subquery", false, syntax.Span);
            return new SqlRelationSymbol
            {
                Syntax = syntax,
                Name = name,
                DisplayName = $"$derived:{name.Value}",
                DerivedScope = child,
                Columns = child.OutputColumns,
                HasCompleteColumnMetadata = child.OutputColumnsComplete
            };
        }

        var objectName = syntax.NameParts.LastOrDefault();
        var effective = syntax.Alias ?? objectName;
        if (syntax.Kind == SqlRelationKind.Function)
        {
            return new SqlRelationSymbol
            {
                Syntax = syntax,
                Name = effective,
                ObjectName = objectName.Value,
                DisplayName = $"$function:{string.Join('.', syntax.NameParts.Select(part => part.Value))}"
            };
        }

        if (syntax.NameParts.Count == 1)
        {
            var cte = FindCte(scope, objectName);
            if (cte is not null)
            {
                return new SqlRelationSymbol
                {
                    Syntax = syntax,
                    Name = effective,
                    ObjectName = cte.Name.Value,
                    DisplayName = $"$cte:{cte.Name.Value}",
                    Cte = cte,
                    Columns = cte.Columns,
                    HasCompleteColumnMetadata = cte.HasCompleteColumnMetadata
                };
            }
        }

        var resolved = ResolveRelation(syntax.NameParts);
        var display = syntax.NameParts.Count == 0
            ? objectName.Value
            : string.Join('.', syntax.NameParts.Select(part => part.Value));
        var symbol = new SqlRelationSymbol
        {
            Syntax = syntax,
            Name = effective,
            Schema = resolved.Schema,
            ObjectName = resolved.Name ?? objectName.Value,
            DisplayName = resolved.Schema is null || resolved.Name is null ? display : $"{resolved.Schema}.{resolved.Name}",
            Table = resolved.Table,
            View = resolved.View
        };

        if (resolved.Schema is not null && resolved.Name is not null
            && _details.TryGetValue($"{resolved.Schema}.{resolved.Name}", out var detail))
        {
            symbol.Columns = detail.Columns.Select(column =>
                new SqlOutputColumnSymbol(column.Name, column.DataType, syntax.Span)).ToList();
            symbol.HasCompleteColumnMetadata = true;
        }

        if (resolved.Table is null && resolved.View is null && _options.ReportMissingObjects)
            _diagnostics.Add(new SqlSemanticDiagnostic(
                "SQL_S001",
                $"La relación «{display}» no existe o no es visible en search_path ({string.Join(", ", SearchPath)}).",
                syntax.NameParts.Count > 0
                    ? new SqlSourceSpan(syntax.NameParts[0].Span.Start, syntax.NameParts[^1].Span.End)
                    : syntax.Span,
                SqlSemanticDiagnosticSeverity.Error));
        return symbol;
    }

    private SqlColumnBinding BindColumn(SqlQueryScope scope, SqlColumnReferenceSyntax syntax)
    {
        if (syntax.Qualifier is not null)
        {
            var relation = VisibleRelations(scope).FirstOrDefault(item => IdentifiersMatch(syntax.Qualifier.Value, item.Name));
            if (relation is null)
            {
                _diagnostics.Add(new SqlSemanticDiagnostic(
                    "SQL_S002", $"El alias o relación «{syntax.Qualifier.Value.Value}» no existe en este ámbito.",
                    syntax.Qualifier.Value.Span, SqlSemanticDiagnosticSeverity.Error));
                return new SqlColumnBinding { Syntax = syntax, Status = SqlResolutionStatus.Unresolved };
            }

            if (!relation.HasCompleteColumnMetadata)
                return new SqlColumnBinding { Syntax = syntax, Status = SqlResolutionStatus.Deferred, Relation = relation };
            var column = relation.Columns.FirstOrDefault(item => IdentifierMatchesCatalog(syntax.Name, item.Name));
            if (column is null)
            {
                _diagnostics.Add(new SqlSemanticDiagnostic(
                    "SQL_S003", $"La columna «{syntax.Name.Value}» no existe en «{relation.DisplayName}».",
                    syntax.Name.Span, SqlSemanticDiagnosticSeverity.Error));
                return new SqlColumnBinding { Syntax = syntax, Status = SqlResolutionStatus.Unresolved, Relation = relation };
            }
            return new SqlColumnBinding { Syntax = syntax, Status = SqlResolutionStatus.Resolved, Relation = relation, Column = column };
        }

        // PostgreSQL permite utilizar los nombres de salida de SELECT en ORDER BY.
        // Deben resolverse antes que las columnas de entrada; GROUP BY también los
        // admite, pero allí una columna de entrada del mismo nombre tiene prioridad.
        if (syntax.Context == SqlReferenceContext.OrderBy
            && TryBindOutputAlias(scope, syntax, out var orderBinding))
            return orderBinding;

        var visible = VisibleRelations(scope).ToList();
        var complete = visible.Where(item => item.HasCompleteColumnMetadata).ToList();
        var candidates = complete.Where(relation => relation.Columns.Any(column => IdentifierMatchesCatalog(syntax.Name, column.Name))).ToList();
        if (candidates.Count > 1)
        {
            _diagnostics.Add(new SqlSemanticDiagnostic(
                "SQL_S004",
                $"La columna «{syntax.Name.Value}» es ambigua; existe en {string.Join(", ", candidates.Select(item => item.Name.Value))}.",
                syntax.Name.Span, SqlSemanticDiagnosticSeverity.Error));
            return new SqlColumnBinding { Syntax = syntax, Status = SqlResolutionStatus.Ambiguous, Candidates = candidates };
        }
        if (candidates.Count == 1)
        {
            var relation = candidates[0];
            return new SqlColumnBinding
            {
                Syntax = syntax,
                Status = SqlResolutionStatus.Resolved,
                Relation = relation,
                Column = relation.Columns.First(column => IdentifierMatchesCatalog(syntax.Name, column.Name))
            };
        }

        if (syntax.Context == SqlReferenceContext.GroupBy
            && TryBindOutputAlias(scope, syntax, out var groupBinding))
            return groupBinding;

        // Si alguna tabla aún carece de detalle, no inventamos un error. Se resolverá
        // cuando el cargador lazy incorpore columnas al siguiente análisis.
        if (visible.Any(item => !item.HasCompleteColumnMetadata))
            return new SqlColumnBinding { Syntax = syntax, Status = SqlResolutionStatus.Deferred };
        if (visible.Count > 0)
        {
            _diagnostics.Add(new SqlSemanticDiagnostic(
                "SQL_S003", $"La columna «{syntax.Name.Value}» no existe en las relaciones visibles.",
                syntax.Name.Span, SqlSemanticDiagnosticSeverity.Error));
        }
        return new SqlColumnBinding { Syntax = syntax, Status = SqlResolutionStatus.Unresolved };
    }

    private bool TryBindOutputAlias(
        SqlQueryScope scope,
        SqlColumnReferenceSyntax syntax,
        out SqlColumnBinding binding)
    {
        // ORDER BY al final de UNION/INTERSECT/EXCEPT nombra la salida combinada,
        // cuyos nombres proceden de la primera rama, no de la rama textual final.
        var outputSyntax = syntax.Context == SqlReferenceContext.OrderBy
                           && scope.Parent?.Syntax.IsSetOperationContainer == true
            ? scope.Parent.Syntax.Children.FirstOrDefault(child => !child.IsCteBody) ?? scope.Syntax
            : scope.Syntax;
        var matches = outputSyntax.SelectItems
            .Where(item => item.Alias is { } alias && IdentifiersMatch(syntax.Name, alias))
            .ToList();
        if (matches.Count == 0)
        {
            binding = null!;
            return false;
        }

        if (matches.Count > 1)
        {
            _diagnostics.Add(new SqlSemanticDiagnostic(
                "SQL_S004",
                $"El alias de salida «{syntax.Name.Value}» es ambiguo; aparece {matches.Count} veces en SELECT.",
                syntax.Name.Span,
                SqlSemanticDiagnosticSeverity.Error));
            binding = new SqlColumnBinding
            {
                Syntax = syntax,
                Status = SqlResolutionStatus.Ambiguous
            };
            return true;
        }

        var item = matches[0];
        binding = new SqlColumnBinding
        {
            Syntax = syntax,
            Status = SqlResolutionStatus.Resolved,
            Column = new SqlOutputColumnSymbol(
                item.Alias!.Value.Value,
                item.ExpressionHint.TypeName,
                item.Alias.Value.Span)
        };
        return true;
    }

    private SqlFunctionBinding BindFunction(SqlQueryScope scope, SqlFunctionCallSyntax syntax)
    {
        var name = syntax.NameParts[^1];
        var schema = syntax.NameParts.Count > 1 ? syntax.NameParts[^2] : (SqlIdentifier?)null;
        var arguments = syntax.Arguments.Select(argument =>
        {
            var type = ResolveExpressionType(scope, argument.Expression) ?? argument.TypeName;
            return type is { Length: > 0 }
                ? argument with { TypeName = type }
                : argument;
        }).ToList();
        var namedCandidates = _catalog.Functions.Where(function =>
                name.Matches(function.Name)
                && (schema is null
                    ? IsSchemaVisible(function.Schema)
                    : schema.Value.Matches(function.Schema)))
            .ToList();
        var candidates = namedCandidates.Where(function => AcceptsArgumentCount(function, arguments.Count)).ToList();

        if (namedCandidates.Count == 0 && schema is null && KnownBuiltins.Contains(name.Value))
            return new SqlFunctionBinding { Syntax = syntax, Status = SqlResolutionStatus.Deferred };

        var scored = candidates
            .Select(function => (Function: function, Score: FunctionCompatibilityScore(function, arguments)))
            .Where(candidate => candidate.Score >= 0)
            .ToList();
        var bestScore = scored.Count == 0 ? -1 : scored.Max(candidate => candidate.Score);
        var typed = scored.Where(candidate => candidate.Score == bestScore)
            .Select(candidate => candidate.Function)
            .ToList();
        if (typed.Count == 1)
            return new SqlFunctionBinding { Syntax = syntax, Status = SqlResolutionStatus.Resolved, Candidates = candidates, Selected = typed[0] };
        if (typed.Count > 1)
        {
            if (_options.ReportMissingFunctions)
                _diagnostics.Add(new SqlSemanticDiagnostic(
                    "SQL_S005",
                    $"La llamada a «{name.Value}» es ambigua; coinciden {typed.Count} sobrecargas.",
                    name.Span, SqlSemanticDiagnosticSeverity.Error));
            return new SqlFunctionBinding { Syntax = syntax, Status = SqlResolutionStatus.Ambiguous, Candidates = typed };
        }

        if (_options.ReportMissingFunctions)
        {
            var reason = namedCandidates.Count == 0
                ? "la función no existe en el search_path actual"
                : candidates.Count == 0
                    ? $"ninguna sobrecarga acepta {arguments.Count} argumento(s)"
                    : "los tipos de los argumentos no son compatibles";
            _diagnostics.Add(new SqlSemanticDiagnostic(
                "SQL_S005",
                $"No se puede resolver «{name.Value}»: {reason}.",
                name.Span, SqlSemanticDiagnosticSeverity.Error));
        }
        return new SqlFunctionBinding { Syntax = syntax, Status = SqlResolutionStatus.Unresolved };
    }

    private IReadOnlyList<SqlOutputColumnSymbol> BuildOutputColumns(SqlQueryScope scope)
    {
        var output = new List<SqlOutputColumnSymbol>();
        var ordinal = 0;
        foreach (var item in scope.Syntax.SelectItems)
        {
            ordinal++;
            if (item.IsWildcard)
            {
                var relations = item.WildcardQualifier is null
                    ? scope.Relations
                    : scope.Relations.Where(relation =>
                        IdentifiersMatch(item.WildcardQualifier.Value, relation.Name)).ToList();
                if (relations.Count == 0 || relations.Any(relation => !relation.HasCompleteColumnMetadata))
                    scope.OutputColumnsComplete = false;
                foreach (var relation in relations.Where(relation => relation.HasCompleteColumnMetadata))
                    output.AddRange(relation.Columns);
                continue;
            }

            var name = item.Alias ?? item.NaturalName;
            var binding = scope.ColumnBindings.FirstOrDefault(column =>
                column.Syntax.Span.Start >= item.Span.Start && column.Syntax.Span.End <= item.Span.End);
            var function = scope.FunctionBindings.FirstOrDefault(call =>
                call.Syntax.Span.Start >= item.Span.Start && call.Syntax.Span.End <= item.Span.End);
            var expressionType = ResolveExpressionType(scope, item.Expression);
            output.Add(new SqlOutputColumnSymbol(
                name?.Value ?? $"?column?{ordinal}",
                expressionType ?? function?.InferredType ?? binding?.Column?.TypeName ?? item.ExpressionHint.TypeName,
                name?.Span ?? item.Span));
        }
        return output;
    }

    private string? ResolveExpressionType(SqlQueryScope scope, SqlExpressionSyntax? expression)
    {
        return expression switch
        {
            null => null,
            SqlUnknownExpressionSyntax => null,
            SqlLiteralExpressionSyntax literal => literal.LiteralKind == SqlExpressionHintKind.Null
                ? "null"
                : literal.TypeName,
            SqlColumnExpressionSyntax column => scope.ColumnBindings.FirstOrDefault(binding =>
                binding.Syntax.Span == column.Reference.Span)?.Column?.TypeName,
            SqlFunctionExpressionSyntax function => scope.FunctionBindings.FirstOrDefault(binding =>
                binding.Syntax.Span == function.Span)?.InferredType,
            SqlParenthesizedExpressionSyntax parenthesized =>
                ResolveExpressionType(scope, parenthesized.Expression),
            SqlCastExpressionSyntax cast => cast.TypeName,
            SqlUnaryExpressionSyntax unary when unary.Operator == "NOT" => "boolean",
            SqlUnaryExpressionSyntax unary => ResolveExpressionType(scope, unary.Operand),
            SqlQuantifiedComparisonExpressionSyntax => "boolean",
            SqlBinaryExpressionSyntax binary when IsBooleanExpressionOperator(binary.Operator) => "boolean",
            SqlBinaryExpressionSyntax binary when binary.Operator == "||" => "text",
            SqlBinaryExpressionSyntax binary => PostgresTypeSystem.CommonType(
                [ResolveExpressionType(scope, binary.Left), ResolveExpressionType(scope, binary.Right)]),
            SqlArrayExpressionSyntax array => ResolveArrayType(scope, array),
            SqlCaseExpressionSyntax @case => PostgresTypeSystem.CommonType(
                @case.Whens.Select(item => ResolveExpressionType(scope, item.Result))
                    .Append(ResolveExpressionType(scope, @case.ElseExpression))),
            _ => null
        };
    }

    private string? ResolveArrayType(SqlQueryScope scope, SqlArrayExpressionSyntax array)
    {
        var elementType = PostgresTypeSystem.CommonType(
            array.Elements.Select(element => ResolveExpressionType(scope, element)));
        return elementType is null ? null : $"{elementType}[]";
    }

    private static bool IsBooleanExpressionOperator(string value)
        => value is "OR" or "AND" or "=" or "<>" or "!=" or "<" or ">" or "<=" or ">="
            or "~~" or "!~~" or "~" or "!~";

    private IEnumerable<SqlRelationSymbol> VisibleRelations(SqlQueryScope scope)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var current = scope; current is not null; current = current.Parent)
        {
            foreach (var relation in current.Relations)
                if (names.Add(relation.Name.LookupName))
                    yield return relation;
            if (!current.Syntax.CanReferenceParentRelations) break;
        }
    }

    private SqlCteSymbol? FindCte(SqlQueryScope scope, SqlIdentifier name)
    {
        for (var current = scope; current is not null; current = current.Parent)
        {
            var found = current.Ctes.LastOrDefault(cte => IdentifiersMatch(name, cte.Name));
            if (found is not null) return found;
        }

        // Durante el enlace del cuerpo de WITH RECURSIVE el símbolo definitivo aún
        // no fue agregado al padre. Se expone una identidad provisional para que la
        // autorreferencia se resuelva sin mezclar relaciones del consumidor.
        var cteBodyScope = AncestorsAndSelf(scope).FirstOrDefault(candidate => candidate.Syntax.IsCteBody);
        if (cteBodyScope?.Parent?.Syntax.IsRecursiveWith == true)
        {
            var recursiveSyntax = cteBodyScope.Parent.Syntax.Ctes.FirstOrDefault(cte =>
                ReferenceEquals(cte.Query, cteBodyScope.Syntax) && IdentifiersMatch(name, cte.Name));
            if (recursiveSyntax is not null)
            {
                return new SqlCteSymbol
                {
                    Syntax = recursiveSyntax,
                    Name = recursiveSyntax.Name,
                    Scope = cteBodyScope,
                    Columns = recursiveSyntax.DeclaredColumns.Select(column =>
                        new SqlOutputColumnSymbol(column.Value, null, column.Span)).ToList()
                };
            }
        }
        return null;
    }

    private static IEnumerable<SqlQueryScope> AncestorsAndSelf(SqlQueryScope scope)
    {
        for (var current = scope; current is not null; current = current.Parent)
            yield return current;
    }

    private (string? Schema, string? Name, TableInfo? Table, ViewInfo? View) ResolveRelation(
        IReadOnlyList<SqlIdentifier> parts)
    {
        if (parts.Count == 0) return default;
        var name = parts[^1];
        if (parts.Count > 1)
        {
            var schema = parts[^2];
            var table = _catalog.Tables.FirstOrDefault(item => schema.Matches(item.Schema) && name.Matches(item.Name));
            var view = _catalog.Views.FirstOrDefault(item => schema.Matches(item.Schema) && name.Matches(item.Name));
            return table is not null ? (table.Schema, table.Name, table, null)
                : view is not null ? (view.Schema, view.Name, null, view)
                : default;
        }

        foreach (var path in SearchPath.Where(path => path != "$user"))
        {
            var table = _catalog.Tables.FirstOrDefault(item =>
                string.Equals(item.Schema, path, StringComparison.OrdinalIgnoreCase) && name.Matches(item.Name));
            if (table is not null) return (table.Schema, table.Name, table, null);
            var view = _catalog.Views.FirstOrDefault(item =>
                string.Equals(item.Schema, path, StringComparison.OrdinalIgnoreCase) && name.Matches(item.Name));
            if (view is not null) return (view.Schema, view.Name, null, view);
        }
        return default;
    }

    private bool IsSchemaVisible(string schema)
        => SearchPath.Any(path => path != "$user" && string.Equals(path, schema, StringComparison.OrdinalIgnoreCase))
           || string.Equals(schema, "pg_catalog", StringComparison.OrdinalIgnoreCase);

    private static IReadOnlyList<string> ExtractSearchPath(
        SqlSyntaxTree syntax,
        IReadOnlyList<string> initialSearchPath)
    {
        var result = initialSearchPath.ToList();
        var code = syntax.Tokens.Where(token => token.Kind is not Sql.Lexing.SqlTokenKind.Whitespace
            and not Sql.Lexing.SqlTokenKind.Comment
            and not Sql.Lexing.SqlTokenKind.EndOfInput).ToList();
        for (var i = 0; i < code.Count - 2; i++)
        {
            if (!code[i].IsKeyword("SET")) continue;
            var cursor = i + 1;
            if (code[cursor].IsKeyword("LOCAL") || code[cursor].IsKeyword("SESSION")) cursor++;
            if (cursor >= code.Count || !code[cursor].Text.Equals("search_path", StringComparison.OrdinalIgnoreCase)) continue;
            cursor++;
            if (cursor < code.Count && (code[cursor].IsKeyword("TO") || code[cursor].IsOperator("="))) cursor++;
            var parsed = new List<string>();
            while (cursor < code.Count && !code[cursor].IsPunctuation(";"))
            {
                if (code[cursor].Kind is Sql.Lexing.SqlTokenKind.Identifier
                    or Sql.Lexing.SqlTokenKind.QuotedIdentifier
                    or Sql.Lexing.SqlTokenKind.Keyword)
                    parsed.Add(SqlIdentifier.FromToken(code[cursor]).Value);
                cursor++;
            }
            if (parsed.Count > 0) result = parsed;
        }
        return result;
    }

    private static int ArgumentCount(string signature)
    {
        if (string.IsNullOrWhiteSpace(signature)) return 0;
        var count = 1;
        var depth = 0;
        foreach (var character in signature)
        {
            if (character == '(' || character == '[') depth++;
            else if (character == ')' || character == ']') depth--;
            else if (character == ',' && depth == 0) count++;
        }
        return count;
    }

    private static bool AcceptsArgumentCount(FunctionInfo function, int supplied)
    {
        var declared = FunctionArgumentTypes(function).Count;
        var minimum = Math.Max(0, declared - function.DefaultArgumentCount);
        return supplied >= minimum && (function.IsVariadic || supplied <= declared);
    }

    private static int FunctionCompatibilityScore(FunctionInfo function, IReadOnlyList<SqlExpressionHint> arguments)
    {
        var types = FunctionArgumentTypes(function);
        if (!AcceptsArgumentCount(function, arguments.Count)) return -1;
        var score = function.IsVariadic ? 0 : 2;
        for (var i = 0; i < arguments.Count; i++)
        {
            var actual = arguments[i].TypeName;
            if (actual is null)
            {
                score++;
                continue;
            }
            var expectedIndex = Math.Min(i, Math.Max(0, types.Count - 1));
            var expected = types.Count == 0 ? string.Empty : types[expectedIndex];
            if (function.IsVariadic && i >= types.Count - 1 && expected.EndsWith("[]", StringComparison.Ordinal))
                expected = expected[..^2];
            if (!PostgresTypeSystem.CanPassArgument(actual, expected)) return -1;
            var actualType = PostgresTypeSystem.Normalize(actual);
            var expectedType = PostgresTypeSystem.Normalize(expected);
            score += actualType.Length > 0
                     && string.Equals(actualType, expectedType, StringComparison.OrdinalIgnoreCase)
                ? 100
                : actualType is "unknown" or "null" ? 1 : 10;
        }
        return score;
    }

    private static IReadOnlyList<string> FunctionArgumentTypes(FunctionInfo function)
        => function.ArgumentTypes is { Count: > 0 }
            ? function.ArgumentTypes
            : SplitSignature(function.IdentityArguments);

    private static IReadOnlyList<string> SplitSignature(string signature)
    {
        if (string.IsNullOrWhiteSpace(signature)) return [];
        var result = new List<string>();
        var start = 0;
        var depth = 0;
        for (var i = 0; i <= signature.Length; i++)
        {
            if (i < signature.Length)
            {
                if (signature[i] is '(' or '[') depth++;
                else if (signature[i] is ')' or ']') depth--;
            }
            if (i != signature.Length && !(signature[i] == ',' && depth == 0)) continue;
            var part = signature[start..i].Trim();
            var words = part.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            result.Add(words.Length == 0 ? part : words[^1]);
            start = i + 1;
        }
        return result;
    }

    private static bool IdentifierMatchesCatalog(SqlIdentifier identifier, string catalogName)
        => identifier.Matches(catalogName);
    private static bool IdentifiersMatch(SqlIdentifier left, SqlIdentifier right)
        => left.IsQuoted || right.IsQuoted
            ? left.IsQuoted == right.IsQuoted && string.Equals(left.Value, right.Value, StringComparison.Ordinal)
            : string.Equals(left.Value, right.Value, StringComparison.OrdinalIgnoreCase);
    private static bool NeedsQuoting(string identifier)
        => identifier.Length == 0 || !(char.IsLetter(identifier[0]) || identifier[0] == '_')
           || identifier.Skip(1).Any(character => !(char.IsLetterOrDigit(character) || character is '_' or '$'))
           || SqlKeywords.Is(identifier);
}
