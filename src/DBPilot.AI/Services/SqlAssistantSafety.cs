using System.Text.RegularExpressions;

namespace DBPilot.AI.Services;

public static partial class SqlAssistantSafety
{
    private const int MaxSqlLength = 20_000;

    public static string PrepareSql(string? sql, bool anonymizeLiterals)
    {
        if (string.IsNullOrWhiteSpace(sql))
            return string.Empty;

        var result = sql.Length > MaxSqlLength ? sql[..MaxSqlLength] + "\n-- [SQL truncado por seguridad]" : sql;
        result = PasswordAssignmentRegex().Replace(result, "$1'[PROTEGIDO]'");
        result = ConnectionSecretRegex().Replace(result, "$1=[PROTEGIDO]");
        return anonymizeLiterals ? SqlLiteralRegex().Replace(result, "'?'") : result;
    }

    [GeneratedRegex(@"(?is)(\bPASSWORD\s+)(?:'(?:''|[^'])*'|\S+)")]
    private static partial Regex PasswordAssignmentRegex();

    [GeneratedRegex(@"(?i)(password|pwd|api[_-]?key|token)\s*=\s*[^\s;]+")]
    private static partial Regex ConnectionSecretRegex();

    [GeneratedRegex(@"'(?:''|[^'])*'")]
    private static partial Regex SqlLiteralRegex();
}

public static partial class SqlSuggestionExtractor
{
    public static string? Extract(string? response)
    {
        if (string.IsNullOrWhiteSpace(response))
            return null;

        var match = SqlFenceRegex().Match(response);
        return match.Success ? match.Groups[1].Value.Trim() : null;
    }

    [GeneratedRegex(@"```(?:sql|postgresql)\s*\r?\n([\s\S]*?)```", RegexOptions.IgnoreCase)]
    private static partial Regex SqlFenceRegex();
}
