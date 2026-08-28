using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using DBPilot.Domain.ValueObjects;

namespace DBPilot.Application.Sql;

public enum SqlParameterMarkerKind
{
    Named,
    Anonymous,
    ScriptVariable
}

public sealed record SqlParameterDefinition(
    string Key,
    string DisplayName,
    SqlParameterMarkerKind Kind,
    string? DefaultValue,
    bool RequiresPrompt);

public sealed record SqlParameterInput(string? Value, SqlQueryParameterType Type = SqlQueryParameterType.Auto);

public sealed record PreparedSqlCommand(
    string Sql,
    IReadOnlyList<SqlQueryParameter> Parameters,
    IReadOnlyList<string> ClientMessages);

/// <summary>
/// Resultado inmutable del reconocimiento de parámetros. La reescritura conserva
/// strings, comentarios, bloques dollar-quoted y operadores JSON de PostgreSQL.
/// </summary>
public sealed class SqlParameterAnalysis
{
    private const char VariableStart = '\u001e';
    private const char VariableEnd = '\u001f';

    internal SqlParameterAnalysis(
        string template,
        IReadOnlyList<SqlParameterDefinition> definitions,
        IReadOnlyList<string> messages)
    {
        Template = template;
        Definitions = definitions;
        ClientMessages = messages;
        var normalized = string.Join('|', definitions.Select(item => $"{item.Kind}:{item.Key}"));
        Signature = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))[..16];
    }

    public string Template { get; }
    public IReadOnlyList<SqlParameterDefinition> Definitions { get; }
    public IReadOnlyList<string> ClientMessages { get; }
    public string Signature { get; }
    public bool RequiresPrompt => Definitions.Any(definition => definition.RequiresPrompt);

    public PreparedSqlCommand Prepare(IReadOnlyDictionary<string, SqlParameterInput>? inputs = null)
    {
        inputs ??= new Dictionary<string, SqlParameterInput>();
        var sql = Template;
        var parameters = new List<SqlQueryParameter>();

        foreach (var definition in Definitions)
        {
            inputs.TryGetValue(definition.Key, out var input);
            var valueText = input?.Value ?? definition.DefaultValue;
            var type = input?.Type ?? SqlQueryParameterType.Auto;
            if (definition.Kind == SqlParameterMarkerKind.ScriptVariable)
            {
                sql = sql.Replace(
                    $"{VariableStart}{definition.Key}{VariableEnd}",
                    valueText ?? string.Empty,
                    StringComparison.Ordinal);
                continue;
            }

            parameters.Add(new SqlQueryParameter(
                ParameterName(definition.Key),
                ConvertValue(valueText, type),
                NormalizeType(valueText, type)));
        }

        return new PreparedSqlCommand(sql, parameters, ClientMessages);
    }

    internal static string VariableToken(string key) => $"{VariableStart}{key}{VariableEnd}";
    internal static string ParameterName(string key) => "dbp_" + Regex.Replace(key, "[^A-Za-z0-9_]", "_");

    private static SqlQueryParameterType NormalizeType(string? value, SqlQueryParameterType type)
        => type == SqlQueryParameterType.Auto && string.Equals(value?.Trim(), "NULL", StringComparison.OrdinalIgnoreCase)
            ? SqlQueryParameterType.Null
            : type;

    private static object? ConvertValue(string? value, SqlQueryParameterType type)
    {
        if (type == SqlQueryParameterType.Null || string.Equals(value?.Trim(), "NULL", StringComparison.OrdinalIgnoreCase))
            return null;
        value ??= string.Empty;
        var culture = CultureInfo.InvariantCulture;
        return type switch
        {
            SqlQueryParameterType.Text or SqlQueryParameterType.Json => value,
            SqlQueryParameterType.Integer => int.Parse(value, NumberStyles.Integer, culture),
            SqlQueryParameterType.Bigint => long.Parse(value, NumberStyles.Integer, culture),
            SqlQueryParameterType.Decimal => decimal.Parse(value, NumberStyles.Number, culture),
            SqlQueryParameterType.Boolean => ParseBoolean(value),
            SqlQueryParameterType.Date => DateOnly.Parse(value, culture),
            SqlQueryParameterType.Timestamp => DateTime.Parse(value, culture, DateTimeStyles.AllowWhiteSpaces),
            SqlQueryParameterType.TimestampWithTimeZone => DateTimeOffset.Parse(value, culture, DateTimeStyles.AllowWhiteSpaces),
            SqlQueryParameterType.Uuid => Guid.Parse(value),
            _ => InferValue(value)
        };
    }

    private static object InferValue(string value)
    {
        var trimmed = value.Trim();
        if (bool.TryParse(trimmed, out var boolean)) return boolean;
        if (long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var integer)) return integer;
        if (decimal.TryParse(trimmed, NumberStyles.Number, CultureInfo.InvariantCulture, out var number)) return number;
        if (Guid.TryParse(trimmed, out var guid)) return guid;
        if (DateOnly.TryParseExact(trimmed, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var date)) return date;
        if (DateTimeOffset.TryParse(trimmed, CultureInfo.InvariantCulture,
                DateTimeStyles.AllowWhiteSpaces, out var timestamp) &&
            (trimmed.Contains('T') || trimmed.Contains(':'))) return timestamp;
        return value;
    }

    private static bool ParseBoolean(string value) => value.Trim().ToLowerInvariant() switch
    {
        "true" or "t" or "1" or "yes" or "sí" or "si" => true,
        "false" or "f" or "0" or "no" => false,
        _ => throw new FormatException($"'{value}' no es un valor booleano válido.")
    };
}

/// <summary>
/// Reconoce los marcadores del editor y comandos cliente @set/@unset/@echo sin
/// confundir casts ::, asignaciones :=, strings, comentarios ni operadores JSON.
/// </summary>
public static partial class SqlParameterProcessor
{
    [GeneratedRegex(@"^\s*@(?<command>set|unset|echo)\b(?<body>.*)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ClientCommandRegex();

    [GeneratedRegex(@"^\s*(?<name>[A-Za-z_][A-Za-z0-9_$]*)\s*(?:=\s*)?(?<value>.*)$",
        RegexOptions.CultureInvariant)]
    private static partial Regex SetCommandRegex();

    public static SqlParameterAnalysis Analyze(string? source)
    {
        var variables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var messages = new List<string>();
        var serverSql = StripClientCommands(source ?? string.Empty, variables, messages);
        var definitions = new List<SqlParameterDefinition>();
        var byKey = new Dictionary<string, SqlParameterDefinition>(StringComparer.OrdinalIgnoreCase);
        var template = Rewrite(serverSql, variables, definitions, byKey);
        return new SqlParameterAnalysis(template, definitions, messages);
    }

    private static string StripClientCommands(
        string sql,
        IDictionary<string, string> variables,
        ICollection<string> messages)
    {
        var output = new StringBuilder(sql.Length);
        using var reader = new StringReader(sql);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            var match = ClientCommandRegex().Match(line);
            if (!match.Success)
            {
                output.AppendLine(line);
                continue;
            }

            var command = match.Groups["command"].Value.ToLowerInvariant();
            var body = match.Groups["body"].Value;
            if (command == "echo")
            {
                messages.Add(ExpandKnownVariables(body.Trim(), variables));
                continue;
            }

            var assignment = SetCommandRegex().Match(body);
            if (!assignment.Success) continue;
            var name = assignment.Groups["name"].Value;
            if (command == "unset") variables.Remove(name);
            else variables[name] = assignment.Groups["value"].Value.Trim();
        }
        return output.ToString().TrimEnd();
    }

    private static string Rewrite(
        string sql,
        IReadOnlyDictionary<string, string> variables,
        ICollection<SqlParameterDefinition> definitions,
        IDictionary<string, SqlParameterDefinition> byKey)
    {
        var output = new StringBuilder(sql.Length + 32);
        var anonymousIndex = 0;
        var i = 0;
        while (i < sql.Length)
        {
            if (TryCopyProtectedRegion(sql, ref i, output)) continue;

            if (sql[i] == '$' && i + 2 < sql.Length && sql[i + 1] == '{')
            {
                var close = sql.IndexOf('}', i + 2);
                if (close > i + 2)
                {
                    var name = sql[(i + 2)..close];
                    if (IsIdentifier(name))
                    {
                        if (variables.TryGetValue(name, out var known)) output.Append(known);
                        else
                        {
                            var key = "var_" + name;
                            AddDefinition(byKey, definitions, new SqlParameterDefinition(
                                key, "${" + name + "}", SqlParameterMarkerKind.ScriptVariable, null, true));
                            output.Append(SqlParameterAnalysis.VariableToken(key));
                        }
                        i = close + 1;
                        continue;
                    }
                }
            }

            if (sql[i] == ':' && i + 1 < sql.Length && IsIdentifierStart(sql[i + 1])
                && (i == 0 || sql[i - 1] != ':'))
            {
                var end = i + 2;
                while (end < sql.Length && IsIdentifierPart(sql[end])) end++;
                var name = sql[(i + 1)..end];
                var key = "named_" + name;
                variables.TryGetValue(name, out var defaultValue);
                AddDefinition(byKey, definitions, new SqlParameterDefinition(
                    key, ":" + name, SqlParameterMarkerKind.Named, defaultValue, defaultValue is null));
                output.Append('@').Append(SqlParameterAnalysis.ParameterName(key));
                i = end;
                continue;
            }

            if (sql[i] == '?' && IsAnonymousMarker(sql, i))
            {
                anonymousIndex++;
                var key = "anonymous_" + anonymousIndex.ToString(CultureInfo.InvariantCulture);
                AddDefinition(byKey, definitions, new SqlParameterDefinition(
                    key, $"? ({anonymousIndex})", SqlParameterMarkerKind.Anonymous, null, true));
                output.Append('@').Append(SqlParameterAnalysis.ParameterName(key));
                i++;
                continue;
            }

            output.Append(sql[i++]);
        }
        return output.ToString();
    }

    private static void AddDefinition(
        IDictionary<string, SqlParameterDefinition> byKey,
        ICollection<SqlParameterDefinition> definitions,
        SqlParameterDefinition definition)
    {
        if (byKey.ContainsKey(definition.Key)) return;
        byKey[definition.Key] = definition;
        definitions.Add(definition);
    }

    private static bool TryCopyProtectedRegion(string sql, ref int offset, StringBuilder output)
    {
        var start = offset;
        if (sql[offset] == '-' && offset + 1 < sql.Length && sql[offset + 1] == '-')
        {
            offset += 2;
            while (offset < sql.Length && sql[offset] != '\n') offset++;
        }
        else if (sql[offset] == '/' && offset + 1 < sql.Length && sql[offset + 1] == '*')
        {
            offset += 2;
            var depth = 1;
            while (offset < sql.Length && depth > 0)
            {
                if (offset + 1 < sql.Length && sql[offset] == '/' && sql[offset + 1] == '*') { depth++; offset += 2; }
                else if (offset + 1 < sql.Length && sql[offset] == '*' && sql[offset + 1] == '/') { depth--; offset += 2; }
                else offset++;
            }
        }
        else if (sql[offset] == '\'' || IsPrefixedString(sql, offset))
        {
            offset += sql[offset] == '\'' ? 1 : sql[offset] is 'u' or 'U' ? 3 : 2;
            while (offset < sql.Length)
            {
                if (sql[offset] == '\'' && offset + 1 < sql.Length && sql[offset + 1] == '\'') { offset += 2; continue; }
                if (sql[offset++] == '\'') break;
            }
        }
        else if (sql[offset] == '"')
        {
            offset++;
            while (offset < sql.Length)
            {
                if (sql[offset] == '"' && offset + 1 < sql.Length && sql[offset + 1] == '"') { offset += 2; continue; }
                if (sql[offset++] == '"') break;
            }
        }
        else if (sql[offset] == '$' && TryDollarQuotedEnd(sql, offset, out var end)) offset = end;
        else return false;

        output.Append(sql, start, offset - start);
        return true;
    }

    private static bool IsAnonymousMarker(string sql, int offset)
    {
        if (offset + 1 < sql.Length && sql[offset + 1] is '|' or '&') return false;
        var previous = offset - 1;
        while (previous >= 0 && char.IsWhiteSpace(sql[previous])) previous--;
        if (previous < 0) return true;
        if (sql[previous] is '@' or '#' or '?' or '|' or '&') return false;
        if (sql[previous] is '=' or '<' or '>' or '!' or '(' or ',' or '+' or '-' or '*' or '/' or '%') return true;
        if (char.IsLetterOrDigit(sql[previous]) || sql[previous] is '_' or ')' or ']' or '\'' or '"')
        {
            var wordEnd = previous + 1;
            var wordStart = previous;
            while (wordStart > 0 && IsIdentifierPart(sql[wordStart - 1])) wordStart--;
            var word = sql[wordStart..wordEnd];
            return ValueIntroducers.Contains(word);
        }
        return true;
    }

    private static readonly HashSet<string> ValueIntroducers = new(StringComparer.OrdinalIgnoreCase)
    {
        "SELECT", "VALUES", "VALUE", "WHERE", "AND", "OR", "NOT", "WHEN", "THEN",
        "ELSE", "IN", "IS", "AS", "SET", "RETURNING", "LIMIT", "OFFSET", "HAVING"
    };

    private static bool TryDollarQuotedEnd(string sql, int start, out int end)
    {
        end = start;
        var cursor = start + 1;
        while (cursor < sql.Length && IsIdentifierPart(sql[cursor])) cursor++;
        if (cursor >= sql.Length || sql[cursor] != '$') return false;
        var tag = sql[start..(cursor + 1)];
        var close = sql.IndexOf(tag, cursor + 1, StringComparison.Ordinal);
        end = close < 0 ? sql.Length : close + tag.Length;
        return true;
    }

    private static bool IsPrefixedString(string text, int offset)
        => offset + 1 < text.Length && text[offset] is 'e' or 'E' or 'b' or 'B' or 'x' or 'X'
                                      && text[offset + 1] == '\''
           || offset + 2 < text.Length && text[offset] is 'u' or 'U'
                                      && text[offset + 1] == '&' && text[offset + 2] == '\'';

    private static string ExpandKnownVariables(string text, IDictionary<string, string> variables)
        => Regex.Replace(text, @"\$\{(?<name>[A-Za-z_][A-Za-z0-9_$]*)\}", match =>
            variables.TryGetValue(match.Groups["name"].Value, out var value) ? value : match.Value);

    private static bool IsIdentifier(string value)
        => value.Length > 0 && IsIdentifierStart(value[0]) && value.Skip(1).All(IsIdentifierPart);

    private static bool IsIdentifierStart(char value) => char.IsLetter(value) || value == '_';
    private static bool IsIdentifierPart(char value) => char.IsLetterOrDigit(value) || value is '_' or '$';
}
