using System;

namespace DBPilot.Presentation.Sql.Diagnostics;

/// <summary>
/// Distancia de edición (Levenshtein) insensible a mayúsculas, para sugerir palabras clave
/// ante errores tipográficos.
/// </summary>
internal static class Levenshtein
{
    public static int Distance(string a, string b)
    {
        if (a.Length == 0) return b.Length;
        if (b.Length == 0) return a.Length;

        var prev = new int[b.Length + 1];
        var curr = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++) prev[j] = j;

        for (var i = 1; i <= a.Length; i++)
        {
            curr[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var cost = char.ToLowerInvariant(a[i - 1]) == char.ToLowerInvariant(b[j - 1]) ? 0 : 1;
            var c1 = curr[j - 1] + 1;
            var c2 = prev[j] + 1;
            var c3 = prev[j - 1] + cost;
                curr[j] = Math.Min(c1, Math.Min(c2, c3));
            }
            (prev, curr) = (curr, prev);
        }
        return prev[b.Length];
    }
}
