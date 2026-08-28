namespace DBPilot.Application.Sql;

/// <summary>
/// Minimal structural validation (balanced parentheses/quotes, non-empty text).
/// A future dialect-aware strategy can be swapped in via <see cref="ISqlValidator"/>.
/// </summary>
public sealed class DefaultSqlValidator : ISqlValidator
{
    public IReadOnlyList<string> Validate(string sqlText)
    {
        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(sqlText))
        {
            errors.Add("The query is empty.");
            return errors;
        }

        var parenBalance = 0;
        var insideSingleQuote = false;

        foreach (var c in sqlText)
        {
            if (c == '\'') insideSingleQuote = !insideSingleQuote;
            if (insideSingleQuote) continue;

            if (c == '(') parenBalance++;
            if (c == ')') parenBalance--;

            if (parenBalance < 0)
            {
                errors.Add("Unbalanced parentheses: unexpected ')'.");
                break;
            }
        }

        if (parenBalance > 0)
            errors.Add("Unbalanced parentheses: missing ')'.");

        if (insideSingleQuote)
            errors.Add("Unterminated string literal.");

        return errors;
    }
}
