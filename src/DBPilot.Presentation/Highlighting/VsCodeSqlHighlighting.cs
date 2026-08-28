using System.Reflection;
using System.Xml;
using DBPilot.Presentation.Sql;
using ICSharpCode.AvalonEdit.Highlighting;
using ICSharpCode.AvalonEdit.Highlighting.Xshd;

namespace DBPilot.Presentation.Highlighting;

public static class VsCodeSqlHighlighting
{
    private const string ResourceName = "DBPilot.Presentation.Resources.VsCodeSql.xshd";

    private static IHighlightingDefinition? _definition;

    public static IHighlightingDefinition Definition => _definition ??= Load();

    private static IHighlightingDefinition Load()
    {
        var assembly = Assembly.GetExecutingAssembly();
        using var stream = assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"Embedded highlighting resource '{ResourceName}' not found.");
        using var reader = XmlReader.Create(stream);
        var syntax = HighlightingLoader.LoadXshd(reader);
        var main = syntax.Elements.OfType<XshdRuleSet>().Single(ruleSet => ruleSet.Name is null);

        // Las listas del recurso conservan spans/reglas y sirven como fallback legible. Las
        // categorías se regeneran desde el catálogo compartido para que resaltado, lexer y
        // diagnósticos nunca queden desincronizados al incorporar una versión de PostgreSQL.
        foreach (var keywords in main.Elements.OfType<XshdKeywords>().ToList())
            main.Elements.Remove(keywords);

        AddKeywords(main, "DataType", PostgresSyntaxCatalog.DataTypes);
        AddKeywords(main, "Function", PostgresSyntaxCatalog.Functions
            .Where(word => !PostgresSyntaxCatalog.DataTypes.Contains(word)));
        AddKeywords(main, "Keyword", PostgresSyntaxCatalog.Keywords
            .Where(word => !PostgresSyntaxCatalog.DataTypes.Contains(word)
                           && !PostgresSyntaxCatalog.Functions.Contains(word)
                           && !PostgresSyntaxCatalog.Constants.Contains(word)));
        AddKeywords(main, "Constant", PostgresSyntaxCatalog.Constants);

        return HighlightingLoader.Load(syntax, HighlightingManager.Instance);
    }

    private static void AddKeywords(XshdRuleSet ruleSet, string color, IEnumerable<string> words)
    {
        var keywords = new XshdKeywords
        {
            ColorReference = new XshdReference<XshdColor>(null, color)
        };
        foreach (var word in words.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(word => word))
            keywords.Words.Add(word);
        ruleSet.Elements.Add(keywords);
    }
}
