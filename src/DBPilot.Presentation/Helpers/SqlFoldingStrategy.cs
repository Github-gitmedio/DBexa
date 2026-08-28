using System.Collections.Generic;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Folding;

namespace DBPilot.Presentation.Helpers;

internal static class SqlFoldingStrategy
{
    public static NewFolding[] BuildFoldings(IDocument document)
    {
        var text = document.Text;
        var foldings = new List<NewFolding>();
        var stack = new Stack<int>();
        var i = 0;

        while (i < text.Length)
        {
            if (i + 1 < text.Length && text[i] == '-' && text[i + 1] == '-')
            {
                var newline = text.IndexOf('\n', i);
                i = newline < 0 ? text.Length : newline + 1;
                continue;
            }

            if (i + 1 < text.Length && text[i] == '/' && text[i + 1] == '*')
            {
                var close = text.IndexOf("*/", i + 2, System.StringComparison.Ordinal);
                i = close < 0 ? text.Length : close + 2;
                continue;
            }

            if (text[i] == '\'')
            {
                var close = text.IndexOf('\'', i + 1);
                i = close < 0 ? text.Length : close + 1;
                continue;
            }

            if (char.IsLetter(text[i]))
            {
                var start = i;
                while (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] == '_'))
                    i++;

                switch (text.Substring(start, i - start).ToUpperInvariant())
                {
                    case "BEGIN":
                    case "CASE":
                    case "LOOP":
                        stack.Push(start);
                        break;
                    case "END" when stack.Count > 0:
                        var open = stack.Pop();
                        if (i - open > 1)
                            foldings.Add(new NewFolding(open, i));
                        break;
                }
                continue;
            }

            i++;
        }

        foldings.Sort((a, b) => a.StartOffset.CompareTo(b.StartOffset));
        return foldings.ToArray();
    }
}
