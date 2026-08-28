using System.Collections.Generic;

namespace DBPilot.Presentation.Helpers;

internal static class SqlSnippets
{
    public static readonly Dictionary<string, string> Templates = new(System.StringComparer.OrdinalIgnoreCase)
    {
        ["sel"] = "SELECT\n    *\nFROM ",
        ["ins"] = "INSERT INTO table_name (col1, col2)\nVALUES (val1, val2);",
        ["upd"] = "UPDATE table_name\nSET col1 = value1\nWHERE ;",
        ["del"] = "DELETE FROM table_name\nWHERE ;",
        ["jn"] = "INNER JOIN table_name ON left.id = right.id",
        ["lj"] = "LEFT JOIN table_name ON left.id = right.id",
        ["rj"] = "RIGHT JOIN table_name ON left.id = right.id",
        ["cte"] = "WITH cte_name AS (\n    SELECT\n)\nSELECT * FROM cte_name;",
        ["crp"] = "CREATE OR REPLACE PROCEDURE name()\nLANGUAGE plpgsql\nAS $$\nBEGIN\n    \nEND;\n$$;",
        ["crf"] = "CREATE OR REPLACE FUNCTION name()\nRETURNS void\nLANGUAGE plpgsql\nAS $$\nBEGIN\n    \nEND;\n$$;"
    };
}
