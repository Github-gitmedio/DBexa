using System;
using System.Collections.Generic;
using DBPilot.Presentation.Sql;

namespace DBPilot.Presentation.Sql.Lexing;

/// <summary>
/// Conjunto amplio de palabras clave de PostgreSQL, usado por el lexer para clasificar
/// identificadores y por las reglas (p. ej. detección de typos). Sin distinción de mayúsculas.
/// </summary>
internal static class SqlKeywords
{
    public static readonly HashSet<string> Set = new(
        PostgresSyntaxCatalog.AllRecognizedWords, StringComparer.OrdinalIgnoreCase);

    /// <summary>Palabras clave habitualmente mal escritas, candidatas a sugerencia de typo.</summary>
    public static readonly HashSet<string> TypoCandidates = new(StringComparer.OrdinalIgnoreCase)
    {
        "SELECT","FROM","WHERE","ORDER","GROUP","HAVING","JOIN","INNER","LEFT","RIGHT","FULL","OUTER",
        "UNION","INTERSECT","EXCEPT","INSERT","UPDATE","DELETE","INTO","VALUES","SET","CREATE","TABLE",
        "DROP","ALTER","DISTINCT","BETWEEN","CASE","WHEN","THEN","ELSE","END","RETURNING","REFERENCES",
        "CONSTRAINT","PRIMARY","FOREIGN","DECLARE","BEGIN","EXCEPTION","RAISE","LOOP","FUNCTION","PROCEDURE"
    };

    public static bool Is(string word) => Set.Contains(word);
}
