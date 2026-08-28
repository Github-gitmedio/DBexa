using System.Text;
using DBPilot.Application.AI;

namespace DBPilot.AI.Services;

public sealed record DbaSqlPolicyDecision(
    DbaAgentRisk Risk,
    bool CanExecute,
    bool IsReadOnly,
    bool IsTransactional,
    string Summary,
    IReadOnlyList<string> Statements,
    IReadOnlyList<string> Tokens);

/// <summary>Clasificador determinista. La seguridad de ejecución nunca depende del modelo.</summary>
public static class DbaAgentSqlPolicy
{
    private static readonly HashSet<string> ReadOnlyStarts = new(StringComparer.OrdinalIgnoreCase)
        { "SELECT", "WITH", "VALUES", "TABLE", "SHOW", "EXPLAIN" };
    private static readonly HashSet<string> DataChanges = new(StringComparer.OrdinalIgnoreCase)
        { "INSERT", "UPDATE", "DELETE", "MERGE", "CALL" };
    private static readonly HashSet<string> SchemaChanges = new(StringComparer.OrdinalIgnoreCase)
        { "CREATE", "ALTER", "COMMENT" };
    private static readonly HashSet<string> Destructive = new(StringComparer.OrdinalIgnoreCase)
        { "DROP", "TRUNCATE" };
    private static readonly HashSet<string> Administrative = new(StringComparer.OrdinalIgnoreCase)
        { "GRANT", "REVOKE", "REASSIGN", "SECURITY", "REFRESH", "ANALYZE" };
    private static readonly HashSet<string> UnsafeCallableNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "NEXTVAL", "SETVAL", "PG_TERMINATE_BACKEND", "PG_CANCEL_BACKEND", "PG_RELOAD_CONF",
        "PG_ROTATE_LOGFILE", "PG_ADVISORY_LOCK", "PG_ADVISORY_XACT_LOCK", "LO_IMPORT", "LO_EXPORT",
        "PG_WRITE_FILE", "PG_READ_FILE", "PG_READ_BINARY_FILE", "PG_LS_DIR", "PG_LOGDIR_LS",
        "DBLINK", "DBLINK_EXEC", "DBLINK_CONNECT", "DBLINK_CONNECT_U", "DBLINK_DISCONNECT",
        "SET_CONFIG", "PG_NOTIFY", "PG_CREATE_LOGICAL_REPLICATION_SLOT",
        "PG_CREATE_PHYSICAL_REPLICATION_SLOT", "PG_DROP_REPLICATION_SLOT"
    };

    public static DbaSqlPolicyDecision Classify(string? sql)
    {
        if (string.IsNullOrWhiteSpace(sql))
            return new(DbaAgentRisk.Prohibited, false, false, false,
                "No existe una sentencia SQL para evaluar.", [], []);

        var statements = SplitStatements(sql);
        var tokens = Tokenize(sql);
        if (tokens.Count == 0)
            return new(DbaAgentRisk.Prohibited, false, false, false,
                "La sentencia no contiene instrucciones SQL reconocibles.", statements, tokens);

        if (ContainsSequence(tokens, "ALTER", "SYSTEM") ||
            IsSelectInto(tokens) ||
            ContainsSequence(tokens, "SECURITY", "DEFINER") ||
            ContainsSequence(tokens, "CREATE", "SERVER") ||
            ContainsSequence(tokens, "ALTER", "SERVER") ||
            ContainsSequence(tokens, "CREATE", "FOREIGN") ||
            ContainsSequence(tokens, "IMPORT", "FOREIGN") ||
            ContainsSequence(tokens, "CREATE", "DATABASE") ||
            ContainsSequence(tokens, "DROP", "DATABASE") ||
            ContainsSequence(tokens, "CREATE", "TABLESPACE") ||
            ContainsSequence(tokens, "DROP", "TABLESPACE") ||
            ContainsSequence(tokens, "COPY", "PROGRAM") ||
            ContainsSequence(tokens, "REINDEX", "CONCURRENTLY") ||
            ContainsSequence(tokens, "SET", "ROLE") ||
            ContainsSequence(tokens, "SET", "SESSION") ||
            ContainsSequence(tokens, "SET", "TRANSACTION") ||
            ContainsSequence(tokens, "RESET", "ROLE") ||
            tokens.Contains("CONCURRENTLY") ||
            tokens.Any(UnsafeCallableNames.Contains) ||
            tokens.Any(token => token is "VACUUM" or "CHECKPOINT" or "LOAD" or "DO" or "CALL"
                or "BEGIN" or "COMMIT" or "ROLLBACK" or "SAVEPOINT" or "RELEASE"
                or "PREPARE" or "EXECUTE" or "DEALLOCATE" or "DISCARD"
                or "LISTEN" or "UNLISTEN" or "NOTIFY" or "CLUSTER"))
            return new(DbaAgentRisk.Prohibited, false, false, false,
                "La operación requiere un flujo administrativo especializado y no puede ejecutarse desde el chat.",
                statements, tokens);

        var hasDestructive = tokens.Any(Destructive.Contains);
        var hasSchema = tokens.Any(SchemaChanges.Contains);
        var hasDataChange = tokens.Any(DataChanges.Contains);
        var hasAdministrative = tokens.Any(Administrative.Contains);
        var explainAnalyze = ContainsSequence(tokens, "EXPLAIN", "ANALYZE") ||
                             (tokens.Contains("EXPLAIN") && tokens.Contains("ANALYZE"));

        var risk = hasDestructive ? DbaAgentRisk.Destructive
            : hasAdministrative || explainAnalyze ? DbaAgentRisk.Administrative
            : hasSchema ? DbaAgentRisk.SchemaChange
            : hasDataChange ? DbaAgentRisk.DataChange
            : DbaAgentRisk.ReadOnly;
        var first = tokens[0];
        var readOnly = risk == DbaAgentRisk.ReadOnly && ReadOnlyStarts.Contains(first);
        if (risk == DbaAgentRisk.ReadOnly && !readOnly)
            return new(DbaAgentRisk.Prohibited, false, false, false,
                $"La instrucción inicial «{first}» no está permitida por el ejecutor seguro.", statements, tokens);

        var summary = risk switch
        {
            DbaAgentRisk.ReadOnly => "Consulta de sólo lectura; se ejecutará con límite, timeout y transacción READ ONLY.",
            DbaAgentRisk.DataChange => "La sentencia modifica datos y exige confirmación explícita.",
            DbaAgentRisk.SchemaChange => "La sentencia modifica el esquema y exige confirmación explícita.",
            DbaAgentRisk.Administrative => "La sentencia afecta el estado administrativo o ejecuta trabajo real y exige confirmación.",
            DbaAgentRisk.Destructive => "Operación destructiva: exige confirmación reforzada y una transacción reversible.",
            _ => "Operación no permitida."
        };
        return new(risk, true, readOnly, true, summary, statements, tokens);
    }

    public static IReadOnlyList<string> Tokenize(string sql)
    {
        var tokens = new List<string>();
        for (var index = 0; index < sql.Length;)
        {
            var c = sql[index];
            if (char.IsWhiteSpace(c)) { index++; continue; }
            if (c == '-' && index + 1 < sql.Length && sql[index + 1] == '-')
            {
                index += 2;
                while (index < sql.Length && sql[index] is not '\r' and not '\n') index++;
                continue;
            }
            if (c == '/' && index + 1 < sql.Length && sql[index + 1] == '*')
            {
                index += 2;
                var depth = 1;
                while (index < sql.Length && depth > 0)
                {
                    if (index + 1 < sql.Length && sql[index] == '/' && sql[index + 1] == '*') { depth++; index += 2; }
                    else if (index + 1 < sql.Length && sql[index] == '*' && sql[index + 1] == '/') { depth--; index += 2; }
                    else index++;
                }
                continue;
            }
            if (c == '\'') { SkipQuoted(sql, ref index, '\''); continue; }
            if (c == '"') { SkipQuoted(sql, ref index, '"'); continue; }
            if (c == '$' && TrySkipDollarQuote(sql, ref index)) continue;
            if (char.IsLetter(c) || c == '_')
            {
                var start = index++;
                while (index < sql.Length && (char.IsLetterOrDigit(sql[index]) || sql[index] is '_' or '$')) index++;
                tokens.Add(sql[start..index].ToUpperInvariant());
                continue;
            }
            index++;
        }
        return tokens;
    }

    private static IReadOnlyList<string> SplitStatements(string sql)
    {
        var result = new List<string>();
        var buffer = new StringBuilder();
        var state = SqlScanState.Normal;
        var dollarTag = string.Empty;
        for (var i = 0; i < sql.Length; i++)
        {
            var c = sql[i];
            buffer.Append(c);
            if (state == SqlScanState.SingleQuote)
            {
                if (c == '\'' && i + 1 < sql.Length && sql[i + 1] == '\'') buffer.Append(sql[++i]);
                else if (c == '\'') state = SqlScanState.Normal;
                continue;
            }
            if (state == SqlScanState.DoubleQuote)
            {
                if (c == '"' && i + 1 < sql.Length && sql[i + 1] == '"') buffer.Append(sql[++i]);
                else if (c == '"') state = SqlScanState.Normal;
                continue;
            }
            if (state == SqlScanState.LineComment)
            {
                if (c is '\r' or '\n') state = SqlScanState.Normal;
                continue;
            }
            if (state == SqlScanState.BlockComment)
            {
                if (c == '*' && i + 1 < sql.Length && sql[i + 1] == '/') { buffer.Append(sql[++i]); state = SqlScanState.Normal; }
                continue;
            }
            if (state == SqlScanState.DollarQuote)
            {
                if (c == '$' && sql.AsSpan(i).StartsWith(dollarTag, StringComparison.Ordinal))
                {
                    for (var j = 1; j < dollarTag.Length; j++) buffer.Append(sql[++i]);
                    state = SqlScanState.Normal;
                }
                continue;
            }
            if (c == '\'') state = SqlScanState.SingleQuote;
            else if (c == '"') state = SqlScanState.DoubleQuote;
            else if (c == '-' && i + 1 < sql.Length && sql[i + 1] == '-') { buffer.Append(sql[++i]); state = SqlScanState.LineComment; }
            else if (c == '/' && i + 1 < sql.Length && sql[i + 1] == '*') { buffer.Append(sql[++i]); state = SqlScanState.BlockComment; }
            else if (c == '$' && TryReadDollarTag(sql, i, out dollarTag)) state = SqlScanState.DollarQuote;
            else if (c == ';')
            {
                var statement = buffer.ToString().Trim();
                if (statement.Length > 1) result.Add(statement);
                buffer.Clear();
            }
        }
        var tail = buffer.ToString().Trim();
        if (tail.Length > 0) result.Add(tail);
        return result;
    }

    private static void SkipQuoted(string sql, ref int index, char quote)
    {
        index++;
        while (index < sql.Length)
        {
            if (sql[index] != quote) { index++; continue; }
            if (index + 1 < sql.Length && sql[index + 1] == quote) { index += 2; continue; }
            index++;
            return;
        }
    }

    private static bool TrySkipDollarQuote(string sql, ref int index)
    {
        if (!TryReadDollarTag(sql, index, out var tag)) return false;
        index += tag.Length;
        var close = sql.IndexOf(tag, index, StringComparison.Ordinal);
        index = close < 0 ? sql.Length : close + tag.Length;
        return true;
    }

    private static bool TryReadDollarTag(string sql, int index, out string tag)
    {
        tag = string.Empty;
        if (sql[index] != '$') return false;
        var end = sql.IndexOf('$', index + 1);
        if (end < 0) return false;
        var name = sql.AsSpan(index + 1, end - index - 1);
        if (name.Length > 0)
        {
            if (!char.IsLetter(name[0]) && name[0] != '_') return false;
            for (var i = 0; i < name.Length; i++)
                if (!char.IsLetterOrDigit(name[i]) && name[i] != '_') return false;
        }
        tag = sql[index..(end + 1)];
        return true;
    }

    private static bool ContainsSequence(IReadOnlyList<string> tokens, string first, string second)
    {
        for (var i = 0; i + 1 < tokens.Count; i++)
            if (tokens[i].Equals(first, StringComparison.OrdinalIgnoreCase) &&
                tokens[i + 1].Equals(second, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static bool IsSelectInto(IReadOnlyList<string> tokens)
    {
        for (var i = 0; i < tokens.Count; i++)
        {
            if (!tokens[i].Equals("SELECT", StringComparison.OrdinalIgnoreCase)) continue;
            for (var j = i + 1; j < tokens.Count && j < i + 100; j++)
            {
                if (tokens[j].Equals("INTO", StringComparison.OrdinalIgnoreCase)) return true;
                if (tokens[j] is "FROM" or "UNION" or "INTERSECT" or "EXCEPT") break;
            }
        }
        return false;
    }

    private enum SqlScanState { Normal, SingleQuote, DoubleQuote, LineComment, BlockComment, DollarQuote }
}
