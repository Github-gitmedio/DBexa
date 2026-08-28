using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using DBPilot.Application.Sql;
using DBPilot.Domain.Entities;
using DBPilot.Presentation.Sql.Semantics;
using DBPilot.Presentation.Sql.Lexing;
using ICSharpCode.AvalonEdit.CodeCompletion;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Editing;

namespace DBPilot.Presentation.Helpers;

// ---------------------------------------------------------------------------
// Enumerations & value types
// ---------------------------------------------------------------------------

public enum SqlClause
{
    Default,
    From,
    Join,
    Select,
    Where,
    DotMember,
    GroupBy,
    OrderBy,
    Having,
    On,
    Set,          // UPDATE … SET
    InsertColumns // INSERT INTO t (…)
}

public enum SqlCompletionKind
{
    Keyword,
    Schema,
    Table,
    View,
    Column,
    Function,
    Procedure,
    DataType,
    Snippet,
    Alias
}

/// <summary>
/// Significado semántico de la cadena situada antes del último punto.
/// Permite distinguir <c>esquema.</c> de <c>alias.</c> y de
/// <c>esquema.relacion.</c> sin cambiar el contrato histórico MemberOwner.
/// </summary>
public enum SqlCompletionQualifierKind
{
    None,
    Unresolved,
    Schema,
    Relation
}

public readonly record struct SqlCompletionQualifierPart(string Value, bool IsQuoted);

public readonly record struct SqlCatalogRelation(string Schema, string Name, bool IsView);

/// <summary>
/// Full context of the caret position analysed from the SQL text.
/// </summary>
public sealed record CompletionContext(
    SqlClause Clause,
    string Prefix,
    string? MemberOwner,
    IReadOnlyDictionary<string, string> Aliases,
    /// <summary>Depth of subquery nesting at caret (0 = top-level).</summary>
    int SubqueryDepth = 0,
    /// <summary>True when caret is inside a CTE definition.</summary>
    bool InsideCte = false)
{
    /// <summary>
    /// Columnas expuestas por relaciones virtuales (CTE y subconsultas con alias).
    /// La clave es el alias visible en el ámbito actual.
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> DerivedColumns { get; init; } =
        new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Modelo AST/binder que originó el contexto. Es opcional para conservar
    /// compatibilidad con consumidores y documentos sin catálogo cargado.
    /// </summary>
    public SqlSemanticModel? SemanticModel { get; init; }
    public bool MemberOwnerQuoted { get; init; }

    /// <summary>Cláusula real que contiene un acceso calificado.</summary>
    public SqlClause EnclosingClause { get; init; } = Clause;

    /// <summary>Cadena completa antes del punto: alias, esquema o esquema.relación.</summary>
    public IReadOnlyList<SqlCompletionQualifierPart> QualifierParts { get; init; } = [];

    public SqlCompletionQualifierKind QualifierKind { get; init; } = SqlCompletionQualifierKind.None;
}

/// <summary>
/// A single completion item with enough metadata for rich UI rendering
/// and intelligent ranking. Implements <see cref="ICompletionData"/> so it can
/// be added directly to AvalonEdit's completion window.
/// </summary>
public sealed record SqlCompletionData(
    string Text,
    string Description,
    SqlCompletionKind Kind,
    /// <summary>Higher = shown earlier in the list.</summary>
    int RelevanceScore = 0,
    /// <summary>Optional insert text (for snippets that differ from display text).</summary>
    string? InsertText = null,
    /// <summary>Detail line shown in a secondary column (e.g. column data type).</summary>
    string? Detail = null) : ICompletionData
{
    // --- Implementación de ICompletionData (AvalonEdit) -----------------------

    /// <summary>Prioridad usada por AvalonEdit para ordenar su lista filtrada.</summary>
    public double Priority => RelevanceScore;

    public ImageSource? Image => null;

    // Implementación explícita: la interfaz pide 'object'; el record expone
    // 'string Description' (posicional) que es lo que se devuelve aquí.
    object ICompletionData.Description => Description;

    private FrameworkElement? _content;
    public object Content => _content ??= SqlCompletionVisuals.BuildContent(Text, Kind);

    public void Complete(TextArea area, ISegment completionSegment, EventArgs insertionRequestEventArgs)
        => SqlCompletionVisuals.Complete(area, completionSegment, InsertText ?? Text);
}

// ---------------------------------------------------------------------------
// Main provider
// ---------------------------------------------------------------------------

public static class SqlCompletionProvider
{
    // -----------------------------------------------------------------------
    // Regex constants
    // -----------------------------------------------------------------------

    /// <summary>
    /// Keywords that can follow a table name in FROM/JOIN — used to prevent
    /// them from being mistakenly captured as aliases.
    /// </summary>
    private const string FromClauseKeywords =
        "SELECT|WHERE|GROUP|ORDER|HAVING|LIMIT|OFFSET|FETCH|UNION|INTERSECT|EXCEPT|" +
        "JOIN|INNER|LEFT|RIGHT|FULL|OUTER|CROSS|NATURAL|ON|USING|WINDOW|WITH|RETURNING|FOR|SET";

    // FROM/JOIN  + schema-qualified or simple table name  + optional alias
    private static readonly Regex FromJoinRegex = new(
        @"\b(?:FROM|JOIN)\s+" +
        @"([A-Za-z_][\w]*(?:\.[A-Za-z_][\w]*)?)" +
        @"(?:\s+(?:AS\s+)?" +
        @"(?!" + FromClauseKeywords + @"\b)" +
        @"([A-Za-z_][\w]*))?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // CTE alias:  WITH alias AS (
    private static readonly Regex CteAliasRegex = new(
        @"\bWITH\s+([A-Za-z_][\w]*)\s+AS\s*\(",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // UPDATE table [AS alias]
    private static readonly Regex UpdateTableRegex = new(
        @"\bUPDATE\s+([A-Za-z_][\w]*(?:\.[A-Za-z_][\w]*)?)(?:\s+(?:AS\s+)?([A-Za-z_][\w]*))?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // INSERT INTO table (col1, col2, …)
    private static readonly Regex InsertTableRegex = new(
        @"\bINSERT\s+INTO\s+([A-Za-z_][\w]*(?:\.[A-Za-z_][\w]*)?)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex IdentifierRegex = new(@"\b[A-Za-z_]+\b", RegexOptions.Compiled);

    // Detects subquery boundaries — used to count nesting depth
    private static readonly Regex SubqueryOpenRegex = new(@"\(", RegexOptions.Compiled);
    private static readonly Regex SubqueryCloseRegex = new(@"\)", RegexOptions.Compiled);

    // -----------------------------------------------------------------------
    // Static vocabulary
    // -----------------------------------------------------------------------

    private static readonly HashSet<string> Keywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "SELECT","FROM","WHERE","INSERT","INTO","VALUES","UPDATE","SET","DELETE","CREATE","ALTER","TABLE","DROP",
        "JOIN","INNER","LEFT","RIGHT","FULL","OUTER","ON","GROUP","BY","ORDER","HAVING","AS","AND","OR","NOT",
        "NULL","IS","IN","BETWEEN","LIKE","ILIKE","DISTINCT","LIMIT","OFFSET","UNION","ALL","CASE","WHEN",
        "THEN","ELSE","END","WITH","RETURNING","CAST","PRIMARY","KEY","FOREIGN","REFERENCES","DEFAULT",
        "CONSTRAINT","UNIQUE","CHECK","INDEX","SCHEMA","DATABASE","GRANT","REVOKE","BEGIN","COMMIT",
        "ROLLBACK","TRANSACTION","EXISTS","ANY","SOME","INTERSECT","EXCEPT","NATURAL","CROSS","WINDOW",
        "OVER","PARTITION","ROWS","RANGE","FILTER","LATERAL","RECURSIVE","MATERIALIZED","CONCURRENTLY",
        "EXPLAIN","ANALYZE","VERBOSE","COST","ROWS","WIDTH","BUFFERS","FORMAT","JSON","TEXT","XML","YAML",
        "DO","LANGUAGE","PLPGSQL","DECLARE","BEGIN","END","IF","THEN","ELSIF","ELSE","LOOP","FOR",
        "FOREACH","WHILE","RETURN","RAISE","NOTICE","WARNING","EXCEPTION","USING","PERFORM"
    };

    // High-frequency keywords boosted at top of list. Solo palabras simples: el
    // vocabulario 'Keywords' se compone de tokens individuales, así que entradas
    // multi-palabra ("INNER JOIN", "GROUP BY"…) nunca llegarían a coincidir.
    private static readonly HashSet<string> HighFrequencyKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "SELECT","FROM","WHERE","JOIN","HAVING","LIMIT","UPDATE","WITH","UNION","ON","AND","OR"
    };

    // Common PostgreSQL built-in functions with signatures
    private static readonly (string Name, string Signature, string Returns, string Category)[] BuiltinFunctions =
    [
        // Aggregate
        ("COUNT",    "COUNT(expression)",              "bigint",            "Aggregate"),
        ("SUM",      "SUM(expression)",                "numeric",           "Aggregate"),
        ("AVG",      "AVG(expression)",                "numeric",           "Aggregate"),
        ("MIN",      "MIN(expression)",                "same as input",     "Aggregate"),
        ("MAX",      "MAX(expression)",                "same as input",     "Aggregate"),
        ("ARRAY_AGG","ARRAY_AGG(expression)",          "array",             "Aggregate"),
        ("STRING_AGG","STRING_AGG(expression, delimiter)","text",           "Aggregate"),
        ("BOOL_AND", "BOOL_AND(expression)",           "boolean",           "Aggregate"),
        ("BOOL_OR",  "BOOL_OR(expression)",            "boolean",           "Aggregate"),
        ("EVERY",    "EVERY(expression)",              "boolean",           "Aggregate"),
        ("JSON_AGG", "JSON_AGG(expression)",           "json",              "Aggregate"),
        ("JSONB_AGG","JSONB_AGG(expression)",          "jsonb",             "Aggregate"),
        // Window
        ("ROW_NUMBER","ROW_NUMBER()",                  "bigint",            "Window"),
        ("RANK",      "RANK()",                        "bigint",            "Window"),
        ("DENSE_RANK","DENSE_RANK()",                  "bigint",            "Window"),
        ("NTILE",     "NTILE(buckets)",                "integer",           "Window"),
        ("LAG",       "LAG(value [,offset [,default]])","same as value",    "Window"),
        ("LEAD",      "LEAD(value [,offset [,default]])","same as value",   "Window"),
        ("FIRST_VALUE","FIRST_VALUE(value)",           "same as value",     "Window"),
        ("LAST_VALUE", "LAST_VALUE(value)",            "same as value",     "Window"),
        ("NTH_VALUE",  "NTH_VALUE(value, nth)",       "same as value",     "Window"),
        ("CUME_DIST",  "CUME_DIST()",                 "double precision",   "Window"),
        ("PERCENT_RANK","PERCENT_RANK()",              "double precision",   "Window"),
        // String
        ("LOWER",      "LOWER(string)",                "text",              "String"),
        ("UPPER",      "UPPER(string)",                "text",              "String"),
        ("TRIM",       "TRIM([leading|trailing|both] [characters] FROM string)","text","String"),
        ("LTRIM",      "LTRIM(string [,characters])",  "text",              "String"),
        ("RTRIM",      "RTRIM(string [,characters])",  "text",              "String"),
        ("BTRIM",      "BTRIM(string [,characters])",  "text",              "String"),
        ("LENGTH",     "LENGTH(string)",               "integer",           "String"),
        ("CHAR_LENGTH","CHAR_LENGTH(string)",          "integer",           "String"),
        ("SUBSTRING",  "SUBSTRING(string [FROM int] [FOR int])","text",     "String"),
        ("REPLACE",    "REPLACE(string, from, to)",    "text",              "String"),
        ("SPLIT_PART", "SPLIT_PART(string, delimiter, field)","text",       "String"),
        ("REGEXP_REPLACE","REGEXP_REPLACE(string, pattern, replacement [,flags])","text","String"),
        ("REGEXP_MATCH","REGEXP_MATCH(string, pattern [,flags])","text[]",  "String"),
        ("CONCAT",     "CONCAT(val1, val2, …)",        "text",              "String"),
        ("CONCAT_WS",  "CONCAT_WS(sep, val1, val2, …)","text",             "String"),
        ("FORMAT",     "FORMAT(formatstr [,formatarg …])","text",           "String"),
        ("INITCAP",    "INITCAP(string)",              "text",              "String"),
        ("LEFT",       "LEFT(string, n)",              "text",              "String"),
        ("RIGHT",      "RIGHT(string, n)",             "text",              "String"),
        ("LPAD",       "LPAD(string, length [,fill])","text",               "String"),
        ("RPAD",       "RPAD(string, length [,fill])","text",               "String"),
        ("REPEAT",     "REPEAT(string, number)",       "text",              "String"),
        ("REVERSE",    "REVERSE(string)",              "text",              "String"),
        ("POSITION",   "POSITION(substring IN string)","integer",           "String"),
        ("STRPOS",     "STRPOS(string, substring)",    "integer",           "String"),
        ("QUOTE_IDENT","QUOTE_IDENT(string)",          "text",              "String"),
        ("QUOTE_LITERAL","QUOTE_LITERAL(string)",      "text",              "String"),
        ("MD5",        "MD5(string)",                  "text",              "String"),
        ("ENCODE",     "ENCODE(data, format)",         "text",              "String"),
        ("DECODE",     "DECODE(string, format)",       "bytea",             "String"),
        // Date / Time
        ("NOW",        "NOW()",                        "timestamptz",       "Date/Time"),
        ("CURRENT_TIMESTAMP","CURRENT_TIMESTAMP",      "timestamptz",       "Date/Time"),
        ("CURRENT_DATE","CURRENT_DATE",                "date",              "Date/Time"),
        ("CURRENT_TIME","CURRENT_TIME",                "timetz",            "Date/Time"),
        ("CLOCK_TIMESTAMP","CLOCK_TIMESTAMP()",        "timestamptz",       "Date/Time"),
        ("DATE_TRUNC", "DATE_TRUNC(field, source)",    "timestamp",         "Date/Time"),
        ("DATE_PART",  "DATE_PART(field, source)",     "double precision",  "Date/Time"),
        ("EXTRACT",    "EXTRACT(field FROM source)",   "double precision",  "Date/Time"),
        ("AGE",        "AGE(timestamp) / AGE(ts1, ts2)","interval",         "Date/Time"),
        ("TO_DATE",    "TO_DATE(text, format)",        "date",              "Date/Time"),
        ("TO_TIMESTAMP","TO_TIMESTAMP(text, format)",  "timestamptz",       "Date/Time"),
        ("TO_CHAR",    "TO_CHAR(value, format)",       "text",              "Date/Time"),
        ("MAKE_DATE",  "MAKE_DATE(year, month, day)",  "date",              "Date/Time"),
        ("MAKE_INTERVAL","MAKE_INTERVAL([fields])",    "interval",          "Date/Time"),
        ("TIMEZONE",   "TIMEZONE(zone, timestamp)",    "timestamp",         "Date/Time"),
        // Math
        ("ABS",        "ABS(x)",                       "same as input",     "Math"),
        ("CEIL",       "CEIL(x)",                      "integer/numeric",   "Math"),
        ("CEILING",    "CEILING(x)",                   "integer/numeric",   "Math"),
        ("FLOOR",      "FLOOR(x)",                     "integer/numeric",   "Math"),
        ("ROUND",      "ROUND(x [,s])",                "numeric",           "Math"),
        ("TRUNC",      "TRUNC(x [,s])",                "numeric",           "Math"),
        ("POWER",      "POWER(base, exp)",             "numeric",           "Math"),
        ("SQRT",       "SQRT(x)",                      "double precision",  "Math"),
        ("EXP",        "EXP(x)",                       "double precision",  "Math"),
        ("LN",         "LN(x)",                        "double precision",  "Math"),
        ("LOG",        "LOG(b, x) / LOG(x)",           "numeric",           "Math"),
        ("MOD",        "MOD(y, x)",                    "same as input",     "Math"),
        ("GREATEST",   "GREATEST(val1, …)",            "same as input",     "Math"),
        ("LEAST",      "LEAST(val1, …)",               "same as input",     "Math"),
        ("RANDOM",     "RANDOM()",                     "double precision",  "Math"),
        ("SIGN",       "SIGN(x)",                      "same as input",     "Math"),
        // JSON
        ("JSON_BUILD_OBJECT","JSON_BUILD_OBJECT(key, val, …)","json",       "JSON"),
        ("JSON_BUILD_ARRAY", "JSON_BUILD_ARRAY(val, …)",      "json",       "JSON"),
        ("JSON_OBJECT_KEYS", "JSON_OBJECT_KEYS(json)",        "SETOF text", "JSON"),
        ("JSONB_SET",  "JSONB_SET(target, path, new_value [,create_if_missing])","jsonb","JSON"),
        ("JSONB_PRETTY","JSONB_PRETTY(jsonb)",          "text",              "JSON"),
        ("JSON_EXTRACT_PATH","JSON_EXTRACT_PATH(json, path …)","json",      "JSON"),
        ("JSONB_ARRAY_LENGTH","JSONB_ARRAY_LENGTH(jsonb)","integer",         "JSON"),
        // Type / Casting
        ("CAST",       "CAST(expression AS type)",     "varies",            "Type"),
        ("COALESCE",   "COALESCE(val, …)",             "same as first non-null","Conditional"),
        ("NULLIF",     "NULLIF(val1, val2)",           "same as val1",      "Conditional"),
        ("IIF",        "IIF(condition, true_val, false_val)","varies",       "Conditional"),
        ("DECODE",     "DECODE(expr, search, result [,…] [,default])","varies","Conditional"),
        // Array
        ("ARRAY_LENGTH","ARRAY_LENGTH(array, dim)",    "integer",           "Array"),
        ("ARRAY_APPEND","ARRAY_APPEND(array, element)","array",             "Array"),
        ("ARRAY_PREPEND","ARRAY_PREPEND(element, array)","array",           "Array"),
        ("ARRAY_CAT",   "ARRAY_CAT(array1, array2)",  "array",             "Array"),
        ("ARRAY_DIMS",  "ARRAY_DIMS(array)",           "text",              "Array"),
        ("ARRAY_FILL",  "ARRAY_FILL(value, dimensions [,lower_bounds])","array","Array"),
        ("ARRAY_POSITION","ARRAY_POSITION(array, target [,subscript])","integer","Array"),
        ("ARRAY_REMOVE","ARRAY_REMOVE(array, element)","array",             "Array"),
        ("ARRAY_REPLACE","ARRAY_REPLACE(array, from, to)","array",          "Array"),
        ("UNNEST",      "UNNEST(array)",               "SETOF anyelement",  "Array"),
        ("CARDINALITY", "CARDINALITY(array)",          "integer",           "Array"),
        // System
        ("PG_TYPEOF",   "PG_TYPEOF(any)",              "regtype",           "System"),
        ("PG_SIZE_PRETTY","PG_SIZE_PRETTY(bigint)",    "text",              "System"),
        ("VERSION",     "VERSION()",                   "text",              "System"),
        ("CURRENT_USER","CURRENT_USER",                "name",              "System"),
        ("SESSION_USER","SESSION_USER",                "name",              "System"),
        ("CURRENT_SCHEMA","CURRENT_SCHEMA()",          "name",              "System"),
        ("OID",         "OID",                         "oid",               "System"),
        ("GEN_RANDOM_UUID","GEN_RANDOM_UUID()",        "uuid",              "System"),
        ("UUID_GENERATE_V4","UUID_GENERATE_V4()",      "uuid",              "System"),
        ("GENERATE_SERIES","GENERATE_SERIES(start, stop [,step])","SETOF","System"),
    ];

    // Code snippets for common SQL patterns
    private static readonly (string Label, string Insert, string Description)[] Snippets =
    [
        ("SELECT *",          "SELECT *\nFROM ",                                       "Consulta básica"),
        ("SELECT cols",       "SELECT ${1:columnas}\nFROM ${2:tabla}",                 "Selección de columnas"),
        ("SELECT … WHERE",    "SELECT *\nFROM ${1:tabla}\nWHERE ${2:condición}",       "Consulta con filtro"),
        ("INNER JOIN",        "INNER JOIN ${1:tabla} ON ${2:condición}",               "Unión interna"),
        ("LEFT JOIN",         "LEFT JOIN ${1:tabla} ON ${2:condición}",                "Unión externa izquierda"),
        ("GROUP BY … HAVING","GROUP BY ${1:col}\nHAVING ${2:condición}",              "Agrupación con filtro"),
        ("ORDER BY ASC",      "ORDER BY ${1:col} ASC",                                 "Orden ascendente"),
        ("ORDER BY DESC",     "ORDER BY ${1:col} DESC",                                "Orden descendente"),
        ("CASE WHEN",         "CASE\n  WHEN ${1:cond} THEN ${2:val}\n  ELSE ${3:val}\nEND","Expresión condicional"),
        ("WITH CTE",          "WITH ${1:cte_name} AS (\n  ${2:SELECT …}\n)\n${3:SELECT …}","CTE (expresión de tabla común)"),
        ("INSERT INTO",       "INSERT INTO ${1:tabla} (${2:cols})\nVALUES (${3:vals})","Inserción de fila"),
        ("INSERT SELECT",     "INSERT INTO ${1:tabla} (${2:cols})\nSELECT ${3:cols}\nFROM ${4:origen}","Inserción desde SELECT"),
        ("UPDATE SET",        "UPDATE ${1:tabla}\nSET ${2:col} = ${3:val}\nWHERE ${4:cond}","Actualización de filas"),
        ("DELETE WHERE",      "DELETE FROM ${1:tabla}\nWHERE ${2:cond}",               "Eliminación de filas"),
        ("CREATE TABLE",      "CREATE TABLE ${1:esquema}.${2:tabla} (\n  id SERIAL PRIMARY KEY,\n  ${3:col} ${4:tipo} NOT NULL\n);","Crear tabla"),
        ("WINDOW FUNCTION",   "SELECT ${1:col},\n  ROW_NUMBER() OVER (PARTITION BY ${2:col} ORDER BY ${3:col}) AS rn\nFROM ${4:tabla}","Función de ventana"),
        ("COALESCE",          "COALESCE(${1:expr}, ${2:valor_default})","Valor por defecto cuando es NULL"),
        ("CAST",              "CAST(${1:expr} AS ${2:tipo})","Conversión de tipo explícita"),
        ("EXISTS",            "EXISTS (\n  SELECT 1 FROM ${1:tabla} WHERE ${2:cond}\n)","Subquery de existencia"),
        ("EXPLAIN ANALYZE",   "EXPLAIN (ANALYZE, BUFFERS, FORMAT TEXT)\n${1:query}","Plan de ejecución detallado"),
    ];

    // PostgreSQL data types
    private static readonly string[] PgDataTypes =
    [
        "bigint","bigserial","boolean","bytea","character","character varying","cidr","date",
        "double precision","inet","integer","interval","json","jsonb","macaddr","money",
        "numeric","oid","real","serial","smallint","smallserial","text","time","timestamp",
        "timestamptz","timetz","tsquery","tsvector","uuid","varchar","xml","int","int2",
        "int4","int8","float4","float8","bool","bit","varbit","point","line","lseg",
        "box","path","polygon","circle","pg_lsn","xid","cid","name","char","bpchar"
    ];

    // -----------------------------------------------------------------------
    // Frequency / usage tracking (shared across provider lifetime)
    // -----------------------------------------------------------------------

    private static readonly ConcurrentDictionary<string, int> UsageFrequency =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Call this every time the user accepts a completion item so future
    /// suggestions can be ranked by personal usage frequency.
    /// </summary>
    public static void RecordUsage(string completionText)
    {
        UsageFrequency.AddOrUpdate(completionText, 1, (_, prev) => prev + 1);
    }

    // -----------------------------------------------------------------------
    // Context analysis
    // -----------------------------------------------------------------------

    /// <summary>
    /// Full analysis of the text up to the caret position.
    /// Isolates the current SQL statement, tracks aliases from
    /// FROM/JOIN/UPDATE/INSERT/CTE, and classifies the clause.
    /// </summary>
    /// <summary>
    /// Analiza únicamente el texto ANTES del caret. Los alias se extraen de esa
    /// porción (hacia atrás). Sobrecarga mantenida por compatibilidad con los
    /// tooltips y la resolución contextual puntual.
    /// </summary>
    public static CompletionContext Analyze(string textBeforeCaret)
    {
        var stmtStart = textBeforeCaret.LastIndexOf(';') + 1;
        var statement = textBeforeCaret[stmtStart..];
        return BuildContext(textBeforeCaret, statement, statement.Length);
    }

    /// <summary>
    /// Analiza el documento completo en la posición del caret. A diferencia de la
    /// sobrecarga de un argumento, extrae los alias de la SENTENCIA COMPLETA (no
    /// solo de lo escrito antes del caret), de modo que un alias definido DESPUÉS
    /// del caret —caso típico "SELECT p.id\nFROM public.pasajeros P"— se resuelve
    /// correctamente al escribir "p.".
    /// </summary>
    public static CompletionContext Analyze(string fullText, int caretOffset)
    {
        caretOffset = Math.Clamp(caretOffset, 0, fullText.Length);
        var textBeforeCaret = fullText[..caretOffset];

        var stmtStart = textBeforeCaret.LastIndexOf(';') + 1;
        var nextSemi = fullText.IndexOf(';', caretOffset);
        var stmtEnd = nextSemi < 0 ? fullText.Length : nextSemi;

        return BuildContext(textBeforeCaret, fullText[stmtStart..stmtEnd], caretOffset - stmtStart);
    }

    /// <summary>
    /// Análisis semántico preferido por el editor. El lexer/parser AST resuelve el
    /// ámbito real; el clasificador tolerante existente queda limitado a identificar
    /// la cláusula/prefijo mientras el usuario escribe SQL incompleto.
    /// </summary>
    public static CompletionContext Analyze(
        string fullText,
        int caretOffset,
        SqlSchemaCatalog catalog,
        IReadOnlyList<DatabaseTable>? detailedTables = null,
        IReadOnlyList<string>? searchPath = null)
    {
        var lexical = Analyze(fullText, caretOffset);
        try
        {
            var semantic = SqlSemanticModel.Bind(fullText, catalog, new SqlSemanticOptions
            {
                DetailedTables = detailedTables ?? [],
                SearchPath = searchPath,
                ReportMissingObjects = false,
                ReportMissingFunctions = false
            });
            var scope = semantic.GetCompletionScope(Math.Clamp(caretOffset, 0, fullText.Length));
            if (scope is null)
                return ClassifyQualifier(
                    lexical with { SemanticModel = semantic }, catalog, caretOffset);

            return ClassifyQualifier(lexical with
            {
                Aliases = scope.Aliases,
                DerivedColumns = scope.DerivedColumns,
                SubqueryDepth = scope.Depth,
                InsideCte = scope.InsideCte,
                SemanticModel = semantic
            }, catalog, caretOffset);
        }
        catch
        {
            // El editor debe seguir ofreciendo completado mientras la sentencia está
            // a medio escribir. La ruta histórica se conserva como fallback seguro.
            return ClassifyQualifier(lexical, catalog, caretOffset);
        }
    }

    private static CompletionContext BuildContext(string textBeforeCaret, string statement, int localCaretOffset)
    {
        localCaretOffset = Math.Clamp(localCaretOffset, 0, statement.Length);
        var scope = SqlScopeAnalyzer.Analyze(statement, localCaretOffset);

        var prefix = ReadWordBackwards(textBeforeCaret, out var wordStart);
        var scopedBeforeCaret = statement[scope.ScopeStartOffset..localCaretOffset];
        var scopedWordStart = Math.Max(0, scopedBeforeCaret.Length - prefix.Length);
        var enclosingClause = ClassifyClause(scopedBeforeCaret, scopedWordStart);

        // Acceso calificado: alias., esquema. o esquema.relación.
        if (TryReadMemberAccess(textBeforeCaret, wordStart, out var qualifierParts))
        {
            var owner = qualifierParts[^1];
            return new CompletionContext(SqlClause.DotMember, prefix, owner.Value, scope.Aliases, scope.Depth, scope.InsideCte)
            {
                DerivedColumns = scope.DerivedColumns,
                MemberOwnerQuoted = owner.IsQuoted,
                EnclosingClause = enclosingClause,
                QualifierParts = qualifierParts,
                QualifierKind = SqlCompletionQualifierKind.Unresolved
            };
        }

        return new CompletionContext(
            enclosingClause,
            prefix, null, scope.Aliases, scope.Depth, scope.InsideCte)
        {
            DerivedColumns = scope.DerivedColumns
        };
    }

    private static CompletionContext ClassifyQualifier(
        CompletionContext context,
        SqlSchemaCatalog catalog,
        int caretOffset)
    {
        if (context.Clause != SqlClause.DotMember || context.QualifierParts.Count == 0)
            return context;

        // Dos componentes antes del último punto significan una relación cualificada:
        // esquema.tabla. El último componente sigue siendo MemberOwner para no romper
        // consumidores anteriores.
        if (context.QualifierParts.Count >= 2)
            return context with { QualifierKind = SqlCompletionQualifierKind.Relation };

        var qualifier = context.QualifierParts[0];
        // En la posición donde PostgreSQL espera el nombre de una relación, el
        // primer componente siempre es el esquema. El parser tolerante puede crear
        // temporalmente una relación incompleta llamada igual al esquema; no debe
        // ganar frente a este contexto sintáctico inequívoco.
        if (context.EnclosingClause is SqlClause.From or SqlClause.Join
            or SqlClause.InsertColumns)
            return context with { QualifierKind = SqlCompletionQualifierKind.Schema };

        var visible = context.SemanticModel?.ResolveVisibleRelation(
            caretOffset, qualifier.Value, qualifier.IsQuoted);
        if (visible is not null || context.Aliases.ContainsKey(qualifier.Value))
            return context with { QualifierKind = SqlCompletionQualifierKind.Relation };

        var schemaExists = CatalogSchemas(catalog).Any(schema =>
            IdentifierMatches(qualifier, schema));
        if (schemaExists)
            return context with { QualifierKind = SqlCompletionQualifierKind.Schema };

        return context;
    }

    // -----------------------------------------------------------------------
    // Suggestion builders
    // -----------------------------------------------------------------------

    /// <summary>
    /// Returns all object-level suggestions (schemas, tables, views, functions,
    /// procedures, data types, keywords, snippets) ranked by relevance.
    /// </summary>
    public static IEnumerable<SqlCompletionData> ObjectSuggestions(
        CompletionContext context, SqlSchemaCatalog catalog)
    {
        if (context.QualifierKind == SqlCompletionQualifierKind.Schema)
            return SchemaObjectSuggestions(context, catalog);

        var results = new List<SqlCompletionData>();
        var clause = context.Clause == SqlClause.DotMember
            ? context.EnclosingClause
            : context.Clause;
        var relationsOnly = clause is SqlClause.From or SqlClause.Join;

        // --- Snippets (only at top level, not mid-expression) ---
        if (clause is SqlClause.Default or SqlClause.Select && string.IsNullOrEmpty(context.Prefix))
        {
            foreach (var (label, insert, desc) in Snippets)
                results.Add(new SqlCompletionData(label, desc, SqlCompletionKind.Snippet,
                    RelevanceScore: ScoreUsage(label, baseScore: 90),
                    InsertText: insert));
        }

        // --- Schemas ---
        var schemas = catalog.Tables.Select(t => t.Schema)
            .Concat(catalog.Views.Select(v => v.Schema))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(s => s);
        foreach (var schema in schemas)
            results.Add(new SqlCompletionData(schema,
                $"Esquema  {schema}", SqlCompletionKind.Schema,
                RelevanceScore: ScoreUsage(schema, baseScore: 60)));

        // --- Tables ---
        foreach (var table in catalog.Tables)
            AddQualifiedAndBare(results, table.Schema, table.Name, "Tabla",
                SqlCompletionKind.Table, baseScore: 80);

        // --- Views ---
        foreach (var view in catalog.Views)
            AddQualifiedAndBare(results, view.Schema, view.Name, "Vista",
                SqlCompletionKind.View, baseScore: 75);

        if (relationsOnly)
        {
            // Si ya se escribió al menos una tabla/alias en el FROM/JOIN, ofrecer
            // también las palabras clave para continuar la consulta (JOIN, WHERE,
            // GROUP BY, …). Justo después de "FROM " (sin tabla todavía) seguimos
            // mostrando solo tablas para no ensuciar la lista.
            if (context.Aliases.Count > 0)
            {
                foreach (var kw in Keywords)
                    results.Add(new SqlCompletionData(kw, "Palabra reservada SQL",
                        SqlCompletionKind.Keyword,
                        RelevanceScore: ScoreUsage(kw, HighFrequencyKeywords.Contains(kw) ? 85 : 30)));
            }

            ApplyRelevanceSorting(results, context);
            return results;
        }

        // --- Built-in functions ---
        foreach (var (name, sig, ret, cat) in BuiltinFunctions)
            results.Add(new SqlCompletionData(
                name,
                $"[{cat}]  {sig}  →  {ret}",
                SqlCompletionKind.Function,
                RelevanceScore: ScoreBuiltinFunction(name, clause),
                Detail: ret));

        // --- User-defined functions ---
        foreach (var function in catalog.Functions)
            AddQualifiedAndBare(results, function.Schema, function.Name,
                $"Función UDF  →  {function.ReturnType}", SqlCompletionKind.Function,
                baseScore: 70, detail: function.ReturnType);

        // --- Stored procedures ---
        foreach (var procedure in catalog.Procedures)
            AddQualifiedAndBare(results, procedure.Schema, procedure.Name,
                "Procedimiento almacenado", SqlCompletionKind.Procedure, baseScore: 55);

        // --- Data types (DDL contexts) ---
        if (clause is SqlClause.Default or SqlClause.Set)
            foreach (var dt in PgDataTypes)
                results.Add(new SqlCompletionData(dt, $"Tipo PostgreSQL  {dt}",
                    SqlCompletionKind.DataType, RelevanceScore: ScoreUsage(dt, baseScore: 40)));

        // --- Keywords & SQL clauses ---
        if (clause is SqlClause.Default or SqlClause.Select or SqlClause.Where
            or SqlClause.GroupBy or SqlClause.OrderBy or SqlClause.Having)
        {
            foreach (var kw in Keywords)
            {
                var isHighFreq = HighFrequencyKeywords.Contains(kw);
                results.Add(new SqlCompletionData(kw, "Palabra reservada SQL",
                    SqlCompletionKind.Keyword,
                    RelevanceScore: ScoreUsage(kw, baseScore: isHighFreq ? 85 : 30)));
            }
        }

        // --- Aliases registered in query (for WHERE / SELECT / ON) ---
        if (clause is SqlClause.Where or SqlClause.Select or SqlClause.On
            or SqlClause.Having or SqlClause.GroupBy or SqlClause.OrderBy)
        {
            foreach (var alias in context.Aliases.Keys)
                results.Add(new SqlCompletionData(
                    alias,
                    $"Alias de tabla  →  {context.Aliases[alias]}",
                    SqlCompletionKind.Alias,
                    RelevanceScore: ScoreUsage(alias, baseScore: 95))); // aliases are very contextual
        }

        ApplyRelevanceSorting(results, context);
        return results;
    }

    /// <summary>
    /// Objetos pertenecientes exclusivamente al esquema escrito antes del punto.
    /// El texto insertado es solo el miembro porque el esquema ya está en el editor.
    /// </summary>
    public static IEnumerable<SqlCompletionData> SchemaObjectSuggestions(
        CompletionContext context,
        SqlSchemaCatalog catalog)
    {
        if (context.QualifierParts.Count == 0)
            return [];

        var schema = context.QualifierParts[0];
        var clause = context.EnclosingClause;
        var relationsOnly = clause is SqlClause.From or SqlClause.Join
            or SqlClause.InsertColumns;
        var results = new List<SqlCompletionData>();

        foreach (var table in catalog.Tables.Where(table => IdentifierMatches(schema, table.Schema)))
            AddSchemaMember(results, table.Schema, table.Name, "Tabla",
                SqlCompletionKind.Table, 105);

        foreach (var view in catalog.Views.Where(view => IdentifierMatches(schema, view.Schema)))
            AddSchemaMember(results, view.Schema, view.Name, "Vista",
                SqlCompletionKind.View, 100);

        if (!relationsOnly)
        {
            foreach (var function in catalog.Functions.Where(function =>
                         IdentifierMatches(schema, function.Schema)))
                AddSchemaMember(results, function.Schema, function.Name,
                    $"Función UDF  →  {function.ReturnType}",
                    SqlCompletionKind.Function, 90, function.ReturnType);

            foreach (var procedure in catalog.Procedures.Where(procedure =>
                         IdentifierMatches(schema, procedure.Schema)))
                AddSchemaMember(results, procedure.Schema, procedure.Name,
                    "Procedimiento almacenado", SqlCompletionKind.Procedure, 80);
        }

        ApplyRelevanceSorting(results, context);
        return results;
    }

    /// <summary>
    /// Columns for a specific table, enriched with PK / nullable / comment metadata.
    /// </summary>
    public static IEnumerable<SqlCompletionData> ColumnSuggestions(DatabaseTable table)
    {
        foreach (var col in table.Columns)
        {
            var desc = col.DataType;
            if (col.IsPrimaryKey) desc += "  ·  PK";
            desc += col.IsNullable ? "  ·  NULL" : "  ·  NOT NULL";
            if (!string.IsNullOrWhiteSpace(col.Comment)) desc += $"  ·  {col.Comment}";

            // PK columns get highest priority, then non-nullable, then rest
            var score = col.IsPrimaryKey ? 100 : col.IsNullable ? 75 : 85;
            score = ScoreUsage(col.Name, baseScore: score);

            yield return new SqlCompletionData(
                col.Name,
                $"{table.Schema.Value}.{table.Name.Value}.{col.Name}  —  {desc}",
                SqlCompletionKind.Column,
                RelevanceScore: score,
                InsertText: CompletionIdentifier(col.Name),
                Detail: col.DataType);
        }
    }

    private static bool TryReadMemberAccess(
        string textBeforeCaret,
        int wordStart,
        out IReadOnlyList<SqlCompletionQualifierPart> qualifierParts)
    {
        qualifierParts = [];
        if (wordStart <= 0)
            return false;

        var tokens = SqlLexer.Tokenize(textBeforeCaret[..wordStart])
            .Where(token => token.Kind is not SqlTokenKind.Whitespace
                and not SqlTokenKind.Comment
                and not SqlTokenKind.EndOfInput)
            .ToList();
        if (tokens.Count < 2 || !tokens[^1].IsPunctuation("."))
            return false;

        var reversed = new List<SqlCompletionQualifierPart>();
        var index = tokens.Count - 2;
        while (index >= 0)
        {
            var token = tokens[index];
            if (token.Kind is not (SqlTokenKind.Identifier or SqlTokenKind.Keyword
                or SqlTokenKind.QuotedIdentifier))
                break;

            var identifier = SqlIdentifier.FromToken(token);
            reversed.Add(new SqlCompletionQualifierPart(identifier.Value, identifier.IsQuoted));
            index--;
            if (index < 0 || !tokens[index].IsPunctuation("."))
                break;
            index--;
        }

        if (reversed.Count == 0)
            return false;

        reversed.Reverse();
        qualifierParts = reversed;
        return true;
    }

    /// <summary>
    /// Sugerencias JOIN derivadas de FOREIGN KEY reales. El texto insertado incluye tabla,
    /// alias y condición ON para todas las columnas de una FK simple o compuesta.
    /// </summary>
    public static IEnumerable<SqlCompletionData> RelationshipSuggestions(
        DatabaseTable sourceTable,
        string sourceAlias)
    {
        foreach (var fk in sourceTable.Constraints.Where(constraint =>
                     constraint.Type == DBPilot.Domain.Enums.ConstraintType.ForeignKey &&
                     !string.IsNullOrWhiteSpace(constraint.ReferencedTable) &&
                     constraint.Columns.Count > 0 &&
                     constraint.Columns.Count == (constraint.ReferencedColumns?.Count ?? 0)))
        {
            var target = fk.ReferencedTable!;
            var targetName = target.Split('.').Last().Trim('"');
            var targetAlias = BuildRelationshipAlias(targetName, sourceAlias);
            var conditions = string.Join(" AND ", fk.Columns.Zip(fk.ReferencedColumns!,
                (local, referenced) =>
                    $"{sourceAlias}.{QuoteCompletionIdentifier(local)} = {targetAlias}.{QuoteCompletionIdentifier(referenced)}"));
            var insert = $"{target} {targetAlias} ON {conditions}";

            yield return new SqlCompletionData(
                $"{target}  [FK {fk.Name}]",
                $"Relación FK {fk.Name}: {string.Join(", ", fk.Columns)} → {target} ({string.Join(", ", fk.ReferencedColumns!)})",
                SqlCompletionKind.Snippet,
                RelevanceScore: 125,
                InsertText: insert,
                Detail: $"ON DELETE {fk.DeleteAction ?? "NO ACTION"} · ON UPDATE {fk.UpdateAction ?? "NO ACTION"}");
        }
    }

    private static string BuildRelationshipAlias(string tableName, string sourceAlias)
    {
        var letters = tableName.Where(char.IsLetterOrDigit).ToArray();
        var candidate = letters.Length == 0 ? "rel" : char.ToLowerInvariant(letters[0]).ToString();
        return candidate.Equals(sourceAlias, StringComparison.OrdinalIgnoreCase) ? $"{candidate}2" : candidate;
    }

    private static string QuoteCompletionIdentifier(string identifier) =>
        Regex.IsMatch(identifier, "^[A-Za-z_][A-Za-z0-9_$]*$")
            ? identifier
            : $"\"{identifier.Replace("\"", "\"\"")}\"";

    /// <summary>
    /// Suggestions after "alias." — columns of the resolved table plus
    /// unqualified function names (bare names avoid "alias.schema.func" patterns).
    /// </summary>
    public static IEnumerable<SqlCompletionData> MemberSuggestions(
        DatabaseTable? table,
        SqlSchemaCatalog catalog,
        IEnumerable<string>? derivedColumns = null,
        bool includeFallbackFunctions = true)
    {
        var hasRelationColumns = false;
        if (table is not null)
        {
            foreach (var col in ColumnSuggestions(table))
            {
                hasRelationColumns = true;
                yield return col;
            }
        }

        if (derivedColumns is not null)
        {
            foreach (var column in derivedColumns.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                hasRelationColumns = true;
                yield return new SqlCompletionData(
                    column,
                    "Columna proyectada por CTE o subconsulta",
                    SqlCompletionKind.Column,
                    RelevanceScore: ScoreUsage(column, baseScore: 92),
                    InsertText: CompletionIdentifier(column));
            }
        }

        // Una relación resuelta sólo expone sus columnas. Las funciones globales no
        // son miembros de una tabla PostgreSQL y mezclarlas aquí ocultaba las columnas
        // relevantes. Se conservan únicamente como fallback para alias incompletos.
        if (hasRelationColumns)
            yield break;

        if (!includeFallbackFunctions)
            yield break;

        // Built-in functions (unqualified, ordered by category relevance)
        foreach (var (name, sig, ret, cat) in BuiltinFunctions)
            yield return new SqlCompletionData(
                name,
                $"[{cat}]  {sig}  →  {ret}",
                SqlCompletionKind.Function,
                RelevanceScore: 50,
                Detail: ret);

        // User-defined functions (unqualified names)
        foreach (var func in catalog.Functions)
            yield return new SqlCompletionData(
                func.Name,
                $"Función UDF  →  {func.ReturnType}",
                SqlCompletionKind.Function,
                RelevanceScore: ScoreUsage(func.Name, baseScore: 70),
                Detail: func.ReturnType);
    }

    // -----------------------------------------------------------------------
    // Resolution helpers
    // -----------------------------------------------------------------------

    /// <summary>
    /// Resolves a simple or schema-qualified table reference to its
    /// <see cref="TableInfo"/> in the catalog.
    /// </summary>
    public static TableInfo? ResolveTable(SqlSchemaCatalog catalog, string reference)
    {
        if (string.IsNullOrWhiteSpace(reference))
            return null;

        var dot = reference.IndexOf('.');
        if (dot >= 0)
        {
            var schema = reference[..dot];
            var name = reference[(dot + 1)..];
            return catalog.Tables.FirstOrDefault(t =>
                string.Equals(t.Schema, schema, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));
        }

        return catalog.Tables.FirstOrDefault(t =>
            string.Equals(t.Name, reference, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Resuelve la cadena <c>esquema.relación.</c> conservando las reglas de
    /// mayúsculas de los identificadores entrecomillados. Incluye tablas y vistas.
    /// </summary>
    public static SqlCatalogRelation? ResolveQualifiedRelation(
        SqlSchemaCatalog catalog,
        CompletionContext context)
    {
        if (context.QualifierKind != SqlCompletionQualifierKind.Relation ||
            context.QualifierParts.Count < 2)
            return null;

        var schema = context.QualifierParts[^2];
        var relation = context.QualifierParts[^1];
        var table = catalog.Tables.FirstOrDefault(candidate =>
            IdentifierMatches(schema, candidate.Schema) &&
            IdentifierMatches(relation, candidate.Name));
        if (table is not null)
            return new SqlCatalogRelation(table.Schema, table.Name, false);

        var view = catalog.Views.FirstOrDefault(candidate =>
            IdentifierMatches(schema, candidate.Schema) &&
            IdentifierMatches(relation, candidate.Name));
        return view is null ? null : new SqlCatalogRelation(view.Schema, view.Name, true);
    }

    /// <summary>
    /// Resolves all FROM/JOIN/UPDATE/INSERT tables in the context to their
    /// catalog entries (deduplicating by reference).
    /// </summary>
    public static IReadOnlyList<TableInfo> ResolveFromTables(
        CompletionContext context, SqlSchemaCatalog catalog)
    {
        var result = new List<TableInfo>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var reference in context.Aliases.Values)
        {
            if (!seen.Add(reference)) continue;
            var table = ResolveTable(catalog, reference);
            if (table is not null) result.Add(table);
        }

        return result;
    }

    /// <summary>
    /// Alias definidos en una sentencia SQL, junto al rango de offsets que ocupa.
    /// Pensado para el resaltado semántico de alias en el editor.
    /// </summary>
    public readonly record struct StatementAliases(
        int Start, int End, IReadOnlyCollection<string> Names);

    /// <summary>
    /// Recorre el texto sentencia a sentencia (separadas por ';') y devuelve, para
    /// cada una, los alias definidos: FROM/JOIN (tabla o subconsulta), UPDATE y
    /// CTE. Soporta alias de subconsulta tipo "FROM (SELECT …) T".
    /// </summary>
    public static IReadOnlyList<StatementAliases> GetStatementAliases(string fullText)
    {
        try
        {
            var tree = PostgresAstParser.Parse(fullText);
            var astResult = new List<StatementAliases>();
            foreach (var statement in tree.Statements)
            {
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (statement.Query is not null)
                {
                    foreach (var query in statement.Query.DescendantsAndSelf())
                    {
                        foreach (var relation in query.Relations.Where(relation => relation.Alias is not null))
                            names.Add(relation.Alias!.Value.Value);
                        foreach (var cte in query.Ctes)
                            names.Add(cte.Name.Value);
                    }
                }
                astResult.Add(new StatementAliases(statement.Span.Start, statement.Span.End, names));
            }
            if (astResult.Count > 0) return astResult;
        }
        catch
        {
            // Documento transitoriamente incompleto: conservar el resaltado previo.
        }

        var fallback = new List<StatementAliases>();
        var start = 0;
        for (var i = 0; i <= fullText.Length; i++)
        {
            if (i != fullText.Length && fullText[i] != ';') continue;
            var statement = fullText[start..i];
            if (!string.IsNullOrWhiteSpace(statement))
            {
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                CollectStatementAliases(statement, names);
                fallback.Add(new StatementAliases(start, i, names));
            }
            start = i + 1;
        }
        return fallback;
    }

    // -----------------------------------------------------------------------
    // Alias scanning (sentencia a sentencia) — compartido por completado y
    // resaltado. Maneja tablas simples, cualificadas y subconsultas balanceadas.
    // -----------------------------------------------------------------------

    private static readonly HashSet<string> ContinuationKeywords =
        new(FromClauseKeywords.Split('|'), StringComparer.OrdinalIgnoreCase);

    private static void CollectStatementAliases(string text, HashSet<string> aliases)
    {
        CollectRelationAliases(text, "FROM", aliases);
        CollectRelationAliases(text, "JOIN", aliases);
        CollectRelationAliases(text, "UPDATE", aliases);
        foreach (Match m in CteAliasRegex.Matches(text))
            aliases.Add(m.Groups[1].Value);
    }

    /// <summary>
    /// Tras cada aparición de <paramref name="keyword"/> (FROM/JOIN/UPDATE) captura
    /// el alias opcional, saltando la tabla o la subconsulta balanceada que haya
    /// de por medio.  "FROM public.t P", "JOIN t AS D", "FROM (SELECT …) T".
    /// </summary>
    private static void CollectRelationAliases(string text, string keyword, HashSet<string> aliases)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (!TryMatchKeyword(text, i, keyword)) continue;

            var j = SkipWhitespace(text, i + keyword.Length);
            if (j >= text.Length) continue;

            if (text[j] == '(')
            {
                var close = MatchBalancedParen(text, j);
                if (close < 0) continue;                 // subconsulta sin cerrar: ignorar
                j = SkipWhitespace(text, close + 1);
            }
            else
            {
                j = ReadQualifiedIdentifier(text, j);
                if (j < 0) continue;
                j = SkipWhitespace(text, j);
            }

            // alias opcional: [AS] ident  (que no sea palabra reservada de continuación)
            j = SkipWhitespace(text, j + TryMatchAs(text, j));
            if (TryReadIdentifier(text, j, out var alias) >= 0 && !IsContinuationKeyword(alias))
                aliases.Add(alias);
        }
    }

    private static bool IsContinuationKeyword(string ident)
        => ContinuationKeywords.Contains(ident);

    private static bool TryMatchKeyword(string text, int i, string keyword)
    {
        if (i + keyword.Length > text.Length) return false;
        for (var k = 0; k < keyword.Length; k++)
            if (char.ToUpperInvariant(text[i + k]) != keyword[k]) return false;
        if (i > 0 && IsIdentifierChar(text[i - 1])) return false;
        if (i + keyword.Length < text.Length && IsIdentifierChar(text[i + keyword.Length])) return false;
        return true;
    }

    private static int SkipWhitespace(string text, int i)
    {
        while (i < text.Length && char.IsWhiteSpace(text[i])) i++;
        return i;
    }

    private static int TryMatchAs(string text, int i)
    {
        if (i + 2 <= text.Length
            && (text[i] == 'A' || text[i] == 'a')
            && (text[i + 1] == 'S' || text[i + 1] == 's')
            && (i + 2 == text.Length || !IsIdentifierChar(text[i + 2])))
        {
            var j = i + 2;
            while (j < text.Length && char.IsWhiteSpace(text[j])) j++;
            return j - i;
        }
        return 0;
    }

    private static int TryReadIdentifier(string text, int i, out string ident)
    {
        ident = string.Empty;
        if (i >= text.Length || !IsIdentStart(text[i])) return -1;
        var start = i++;
        while (i < text.Length && IsIdentifierChar(text[i])) i++;
        ident = text[start..i];
        return i;
    }

    private static int ReadQualifiedIdentifier(string text, int i)
    {
        if (!ReadIdentPart(text, ref i)) return -1;
        while (i + 1 < text.Length && text[i] == '.')
        {
            var after = i + 1;
            if (!ReadIdentPart(text, ref after)) break;
            i = after;
        }
        return i;
    }

    private static bool ReadIdentPart(string text, ref int i)
    {
        if (i >= text.Length || !IsIdentStart(text[i])) return false;
        i++;
        while (i < text.Length && IsIdentifierChar(text[i])) i++;
        return true;
    }

    /// <summary>
    /// Devuelve el índice del ')' que cierra el paréntesis abierto en
    /// <paramref name="open"/>, respetando anidamiento, strings y comentarios.
    /// -1 si no está balanceado.
    /// </summary>
    private static int MatchBalancedParen(string text, int open)
    {
        var depth = 0;
        for (var i = open; i < text.Length; i++)
        {
            var c = text[i];

            if (c == '-' && i + 1 < text.Length && text[i + 1] == '-')
            { i = IndexOfNewline(text, i + 2) ; continue; }
            if (c == '/' && i + 1 < text.Length && text[i + 1] == '*')
            {
                i += 2;
                while (i + 1 < text.Length && !(text[i] == '*' && text[i + 1] == '/')) i++;
                i++; continue;
            }
            if (c == '\'')
            {
                i++;
                while (i < text.Length)
                {
                    if (text[i] == '\'')
                    { if (i + 1 < text.Length && text[i + 1] == '\'') { i += 2; continue; } i++; break; }
                    i++;
                }
                i--; continue;
            }

            if (c == '(') depth++;
            else if (c == ')') { depth--; if (depth == 0) return i; }
        }
        return -1;
    }

    private static int IndexOfNewline(string text, int from)
    {
        for (var i = from; i < text.Length; i++)
            if (text[i] == '\n') return i;
        return text.Length - 1;
    }

    private static bool IsIdentStart(char c) => char.IsLetter(c) || c == '_';

    // -----------------------------------------------------------------------
    // Filtering & ranking (called by the editor's text-change handler)
    // -----------------------------------------------------------------------

    /// <summary>
    /// Fast prefix-based filter + fuzzy score applied on top of base relevance.
    /// Suitable for call on every keystroke without blocking the UI.
    /// </summary>
    public static IEnumerable<SqlCompletionData> Filter(
        IEnumerable<SqlCompletionData> items,
        string prefix,
        int maxResults = 150)
    {
        if (string.IsNullOrEmpty(prefix))
            return items.OrderByDescending(i => i.RelevanceScore).Take(maxResults);

        return items
            .Select(item => (item, fuzzy: FuzzyScore(item.Text, prefix)))
            .Where(x => x.fuzzy > 0)
            .OrderByDescending(x => x.item.RelevanceScore + x.fuzzy * 5)
            .Take(maxResults)
            .Select(x => x.item);
    }

    // -----------------------------------------------------------------------
    // Private helpers
    // -----------------------------------------------------------------------

    private static void AddQualifiedAndBare(
        List<SqlCompletionData> results,
        string schema, string name,
        string label, SqlCompletionKind kind,
        int baseScore = 70,
        string? detail = null)
    {
        var qualified = $"{schema}.{name}";
        var description = $"{label}  {qualified}";
        var score = ScoreUsage(name, baseScore);

        results.Add(new SqlCompletionData(qualified, description, kind,
            RelevanceScore: ScoreUsage(qualified, baseScore - 2), Detail: detail));
        results.Add(new SqlCompletionData(name, description, kind,
            RelevanceScore: score, Detail: detail));
    }

    private static void AddSchemaMember(
        List<SqlCompletionData> results,
        string schema,
        string name,
        string label,
        SqlCompletionKind kind,
        int baseScore,
        string? detail = null)
    {
        results.Add(new SqlCompletionData(
            name,
            $"{label}  {schema}.{name}",
            kind,
            RelevanceScore: ScoreUsage($"{schema}.{name}", baseScore),
            InsertText: CompletionIdentifier(name),
            Detail: detail));
    }

    private static IEnumerable<string> CatalogSchemas(SqlSchemaCatalog catalog)
        => catalog.Tables.Select(table => table.Schema)
            .Concat(catalog.Views.Select(view => view.Schema))
            .Concat(catalog.Functions.Select(function => function.Schema))
            .Concat(catalog.Procedures.Select(procedure => procedure.Schema))
            .Distinct(StringComparer.OrdinalIgnoreCase);

    private static bool IdentifierMatches(SqlCompletionQualifierPart identifier, string catalogName)
        => identifier.IsQuoted
            ? string.Equals(identifier.Value, catalogName, StringComparison.Ordinal)
            : string.Equals(identifier.Value, catalogName, StringComparison.OrdinalIgnoreCase);

    private static string CompletionIdentifier(string identifier)
        => Regex.IsMatch(identifier, "^[a-z_][a-z0-9_$]*$") && !SqlKeywords.Is(identifier)
            ? identifier
            : $"\"{identifier.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";

    private static void ApplyRelevanceSorting(
        List<SqlCompletionData> results, CompletionContext context)
    {
        // Stable sort: primary key is RelevanceScore descending,
        // secondary is alphabetical ascending for equal scores.
        results.Sort((a, b) =>
        {
            var cmp = b.RelevanceScore.CompareTo(a.RelevanceScore);
            return cmp != 0 ? cmp : string.Compare(a.Text, b.Text, StringComparison.OrdinalIgnoreCase);
        });
    }

    /// <summary>
    /// Adds the personal usage frequency bonus on top of a static base score.
    /// </summary>
    private static int ScoreUsage(string text, int baseScore)
    {
        if (UsageFrequency.TryGetValue(text, out var freq))
            baseScore += Math.Min(freq * 3, 30); // cap frequency bonus at +30
        return baseScore;
    }

    /// <summary>
    /// Boosts built-in aggregate / window functions in GROUP BY / HAVING / SELECT contexts.
    /// </summary>
    private static int ScoreBuiltinFunction(string name, SqlClause clause)
    {
        var baseScore = clause switch
        {
            SqlClause.Select => 70,
            SqlClause.Where => 65,
            SqlClause.Having => 75,
            SqlClause.GroupBy => 60,
            SqlClause.OrderBy => 60,
            _ => 55
        };
        return ScoreUsage(name, baseScore);
    }

    /// <summary>
    /// Simple contiguous-subsequence fuzzy match.
    /// Returns 0 when prefix is not a subsequence; higher = better match.
    /// </summary>
    private static int FuzzyScore(string candidate, string prefix)
    {
        if (candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return 100 + (prefix.Length * 3); // exact prefix wins

        // Subsequence check
        var pi = 0;
        var consecutiveBonus = 0;
        var score = 0;
        for (var ci = 0; ci < candidate.Length && pi < prefix.Length; ci++)
        {
            if (char.ToUpperInvariant(candidate[ci]) == char.ToUpperInvariant(prefix[pi]))
            {
                consecutiveBonus += 2;
                score += consecutiveBonus;
                pi++;
            }
            else
            {
                consecutiveBonus = 0;
            }
        }

        return pi == prefix.Length ? score : 0;
    }

    private static SqlClause ClassifyClause(string text, int wordStart)
    {
        var beforeWord = text[..wordStart];

        // Restrict to current statement
        var lastSemicolon = beforeWord.LastIndexOf(';');
        if (lastSemicolon >= 0)
            beforeWord = beforeWord[(lastSemicolon + 1)..];

        var tokens = IdentifierRegex.Matches(beforeWord);
        for (var i = tokens.Count - 1; i >= 0; i--)
        {
            switch (tokens[i].Value.ToUpperInvariant())
            {
                case "FROM": return SqlClause.From;
                case "JOIN": return SqlClause.Join;
                case "SELECT": return SqlClause.Select;
                case "WHERE":
                case "ON":
                case "AND":
                case "OR":
                case "NOT": return SqlClause.Where;
                case "HAVING": return SqlClause.Having;
                case "BY":
                    {
                        // Peek one more token back to distinguish GROUP BY vs ORDER BY
                        if (i > 0)
                        {
                            return tokens[i - 1].Value.ToUpperInvariant() switch
                            {
                                "ORDER" => SqlClause.OrderBy,
                                "GROUP" => SqlClause.GroupBy,
                                _ => SqlClause.Where
                            };
                        }
                        return SqlClause.Where;
                    }
                case "SET": return SqlClause.Set;
                case "VALUES":
                case "INTO": return SqlClause.InsertColumns;
            }
        }

        return SqlClause.Default;
    }

    private static string ReadWordBackwards(string text, out int wordStart)
    {
        var i = text.Length;
        while (i > 0 && IsIdentifierChar(text[i - 1]))
            i--;

        wordStart = i;
        return text[i..];
    }

    private static bool IsIdentifierChar(char c) => char.IsLetterOrDigit(c) || c == '_';
}
