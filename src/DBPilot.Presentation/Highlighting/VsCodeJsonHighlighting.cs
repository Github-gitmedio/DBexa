using System.Reflection;
using ICSharpCode.AvalonEdit.Highlighting;
using ICSharpCode.AvalonEdit.Highlighting.Xshd;

namespace DBPilot.Presentation.Highlighting;

public static class VsCodeJsonHighlighting
{
    private static IHighlightingDefinition? _definition;
    public static IHighlightingDefinition Definition => _definition ??= Load();

    private static IHighlightingDefinition Load()
    {
        var assembly = Assembly.GetExecutingAssembly();
        using var stream = assembly.GetManifestResourceStream("DBPilot.Presentation.Resources.VsCodeJson.xshd")
                           ?? throw new InvalidOperationException("No se encontró el resaltador JSON integrado.");
        using var reader = new System.Xml.XmlTextReader(stream);
        return HighlightingLoader.Load(reader, HighlightingManager.Instance);
    }
}
