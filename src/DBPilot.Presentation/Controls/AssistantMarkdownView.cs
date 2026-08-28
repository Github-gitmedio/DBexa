using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Navigation;

namespace DBPilot.Presentation.Controls;

/// <summary>
/// Visor Markdown ligero y seleccionable para las explicaciones del asistente.
/// Interpreta únicamente presentación segura; nunca procesa HTML incrustado.
/// </summary>
public sealed partial class AssistantMarkdownView : RichTextBox
{
    public static readonly DependencyProperty MarkdownProperty = DependencyProperty.Register(
        nameof(Markdown), typeof(string), typeof(AssistantMarkdownView),
        new FrameworkPropertyMetadata(string.Empty, OnMarkdownChanged));

    public AssistantMarkdownView()
    {
        IsReadOnly = true;
        IsReadOnlyCaretVisible = true;
        IsDocumentEnabled = true;
        AcceptsReturn = true;
        BorderThickness = new Thickness(0);
        Padding = new Thickness(0);
        Background = Brushes.Transparent;
        VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
        Document = CreateDocument(string.Empty);
    }

    public string Markdown
    {
        get => (string)GetValue(MarkdownProperty);
        set => SetValue(MarkdownProperty, value);
    }

    private static void OnMarkdownChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        if (sender is AssistantMarkdownView view)
            view.Document = view.CreateDocument((string?)args.NewValue ?? string.Empty);
    }

    private FlowDocument CreateDocument(string markdown)
    {
        var document = new FlowDocument
        {
            PagePadding = new Thickness(0),
            ColumnWidth = double.PositiveInfinity,
            TextAlignment = TextAlignment.Left
        };
        if (string.IsNullOrWhiteSpace(markdown))
            return document;

        var lines = markdown.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var paragraph = new StringBuilder();
        System.Windows.Documents.List? activeList = null;
        bool? activeListIsOrdered = null;

        void FlushParagraph()
        {
            var value = paragraph.ToString().Trim();
            paragraph.Clear();
            if (value.Length == 0) return;
            var block = NewParagraph(new Thickness(0, 2, 0, 8));
            AddInlineMarkdown(block.Inlines, value);
            document.Blocks.Add(block);
        }

        void EndList()
        {
            activeList = null;
            activeListIsOrdered = null;
        }

        foreach (var rawLine in lines)
        {
            var line = rawLine.TrimEnd();
            if (string.IsNullOrWhiteSpace(line))
            {
                FlushParagraph();
                EndList();
                continue;
            }

            var heading = HeadingRegex().Match(line);
            if (heading.Success)
            {
                FlushParagraph();
                EndList();
                var level = heading.Groups["marks"].Length;
                var headingParagraph = NewParagraph(new Thickness(0, level == 1 ? 6 : 4, 0, 7));
                headingParagraph.FontWeight = FontWeights.SemiBold;
                headingParagraph.FontSize = level switch { 1 => 18, 2 => 16, 3 => 14, _ => 13 };
                AddInlineMarkdown(headingParagraph.Inlines, heading.Groups["text"].Value);
                document.Blocks.Add(headingParagraph);
                continue;
            }

            var orderedItem = OrderedItemRegex().Match(line);
            var bulletItem = BulletItemRegex().Match(line);
            if (orderedItem.Success || bulletItem.Success)
            {
                FlushParagraph();
                var isOrdered = orderedItem.Success;
                if (activeList is null || activeListIsOrdered != isOrdered)
                {
                    activeList = new System.Windows.Documents.List
                    {
                        MarkerStyle = isOrdered ? TextMarkerStyle.Decimal : TextMarkerStyle.Disc,
                        Margin = new Thickness(18, 1, 0, 7),
                        Padding = new Thickness(0)
                    };
                    document.Blocks.Add(activeList);
                    activeListIsOrdered = isOrdered;
                }

                var itemText = (isOrdered ? orderedItem : bulletItem).Groups["text"].Value;
                var itemParagraph = NewParagraph(new Thickness(0, 1, 0, 3));
                AddInlineMarkdown(itemParagraph.Inlines, itemText);
                activeList.ListItems.Add(new ListItem(itemParagraph));
                continue;
            }

            var quote = QuoteRegex().Match(line);
            if (quote.Success)
            {
                FlushParagraph();
                EndList();
                var quoteParagraph = NewParagraph(new Thickness(12, 3, 0, 8));
                quoteParagraph.FontStyle = FontStyles.Italic;
                quoteParagraph.SetResourceReference(TextElement.ForegroundProperty, "MaterialDesignBodyLight");
                AddInlineMarkdown(quoteParagraph.Inlines, quote.Groups["text"].Value);
                document.Blocks.Add(quoteParagraph);
                continue;
            }

            EndList();
            if (paragraph.Length > 0) paragraph.AppendLine();
            paragraph.Append(line);
        }

        FlushParagraph();
        return document;
    }

    private Paragraph NewParagraph(Thickness margin) => new()
    {
        Margin = margin,
        LineHeight = Math.Max(FontSize * 1.42, 17),
        TextAlignment = TextAlignment.Left
    };

    private void AddInlineMarkdown(InlineCollection target, string text)
    {
        var offset = 0;
        foreach (Match match in InlineRegex().Matches(text))
        {
            AddPlainText(target, text[offset..match.Index]);
            if (match.Groups["bold"].Success)
                target.Add(new Bold(new Run(match.Groups["bold"].Value)));
            else if (match.Groups["italic"].Success)
                target.Add(new Italic(new Run(match.Groups["italic"].Value)));
            else if (match.Groups["code"].Success)
            {
                var code = new Run(match.Groups["code"].Value)
                {
                    FontFamily = new FontFamily("JetBrains Mono, Cascadia Mono, Consolas"),
                    FontSize = Math.Max(FontSize - 0.5, 10)
                };
                code.SetResourceReference(TextElement.BackgroundProperty, "MaterialDesignSelection");
                target.Add(code);
            }
            else if (match.Groups["label"].Success)
                target.Add(CreateLink(match.Groups["label"].Value, match.Groups["url"].Value));
            offset = match.Index + match.Length;
        }

        AddPlainText(target, text[offset..]);
    }

    private static void AddPlainText(InlineCollection target, string text)
    {
        var pieces = text.Split('\n');
        for (var index = 0; index < pieces.Length; index++)
        {
            if (index > 0) target.Add(new LineBreak());
            if (pieces[index].Length > 0) target.Add(new Run(pieces[index]));
        }
    }

    private Inline CreateLink(string label, string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            return new Run($"{label} ({url})");

        var link = new Hyperlink(new Run(label))
        {
            NavigateUri = uri,
            ToolTip = url,
            Cursor = Cursors.Hand
        };
        link.SetResourceReference(TextElement.ForegroundProperty, "PrimaryHueMidBrush");
        link.RequestNavigate += OpenLink;
        return link;
    }

    private static void OpenLink(object sender, RequestNavigateEventArgs args)
    {
        if (args.Uri.Scheme is not ("http" or "https")) return;
        Process.Start(new ProcessStartInfo(args.Uri.AbsoluteUri) { UseShellExecute = true });
        args.Handled = true;
    }

    [GeneratedRegex(@"^\s*(?<marks>#{1,6})\s+(?<text>.+)$")]
    private static partial Regex HeadingRegex();

    [GeneratedRegex(@"^\s*\d+[.)]\s+(?<text>.+)$")]
    private static partial Regex OrderedItemRegex();

    [GeneratedRegex(@"^\s*[-+*]\s+(?<text>.+)$")]
    private static partial Regex BulletItemRegex();

    [GeneratedRegex(@"^\s*>\s?(?<text>.+)$")]
    private static partial Regex QuoteRegex();

    [GeneratedRegex(@"\*\*(?<bold>.+?)\*\*|`(?<code>[^`]+)`|\*(?<italic>[^*\r\n]+?)\*|\[(?<label>[^\]]+)\]\((?<url>[^)]+)\)")]
    private static partial Regex InlineRegex();
}
