namespace DBPilot.Application.Sql;

public interface ISqlValidator
{
    IReadOnlyList<string> Validate(string sqlText);
}
