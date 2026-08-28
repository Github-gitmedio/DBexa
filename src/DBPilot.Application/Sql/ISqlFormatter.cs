namespace DBPilot.Application.Sql;

/// <summary>
/// Strategy contract so formatting can vary per SQL dialect in the future.
/// </summary>
public interface ISqlFormatter
{
    string Format(string sqlText);
}
