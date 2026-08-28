using DBPilot.Domain.Entities;

namespace DBPilot.Application.Scripting;

public interface ITableScriptGenerator
{
    /// <summary>Builds the full CREATE TABLE script (columns, constraints, indexes, comments) for the given table detail.</summary>
    string GenerateCreateScript(DatabaseTable table);

    /// <summary>Builds a plain "SELECT * FROM table;" - a starting point, not a saved query.</summary>
    string GenerateSelectScript(DatabaseTable table);

    /// <summary>Builds an INSERT INTO template with one placeholder comment per column - fill in the values manually. For a real data dump, use Export, not this.</summary>
    string GenerateInsertScript(DatabaseTable table);
}
