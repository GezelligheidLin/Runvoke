using Markdig;
using Markdig.Extensions.EmphasisExtras;
using Markdig.Extensions.Tables;
using Markdig.Extensions.TaskLists;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace Runvoke.WinUI.Core;

[Flags]
internal enum AiTextStyle { Normal = 0, Bold = 1, Italic = 2, Strike = 4, Code = 8 }

internal readonly record struct AiSpan(string Text, AiTextStyle Style = AiTextStyle.Normal, Uri? Link = null);
internal sealed record AiBlockStyle(int Indent = 0, string Marker = "", int Quote = 0,
    int Heading = 0, string? CodeLanguage = null, bool Rule = false);
internal sealed record AiCell(List<AiSpan> Spans, TableColumnAlign? Alignment, bool Header);
internal sealed record AiReplyBlock(AiBlockStyle Style, List<AiSpan> Spans, List<List<AiCell>>? Rows = null);

internal static class AiReplyLayout
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .DisableHtml()
        .UseEmphasisExtras(EmphasisExtraOptions.Strikethrough)
        .UseAutoLinks()
        .UseTaskLists()
        .UsePipeTables(new PipeTableOptions { RequireHeaderSeparator = true })
        .Build();

    internal static List<AiReplyBlock> Parse(string text, bool streaming)
    {
        var result = new List<AiReplyBlock>();
        try
        {
            var document = Markdown.Parse(text, Pipeline);
            foreach (var block in document) Visit(block, new AiBlockStyle());
        }
        catch (ArgumentException)
        {
            // Markdig rejects excessively deep nesting. Keep the original reply readable.
            return [new(new AiBlockStyle(), [new(text)])];
        }
        return result;

        void Visit(Block block, AiBlockStyle style)
        {
            switch (block)
            {
                case ThematicBreakBlock:
                    result.Add(new(style with { Rule = true }, []));
                    break;
                case CodeBlock code:
                    var fence = code as FencedCodeBlock;
                    var body = code.Lines.ToString();
                    if (streaming && fence is { ClosingFencedCharCount: 0 } && !text.EndsWith('\n'))
                    {
                        var start = body.LastIndexOf('\n') + 1;
                        var last = body.AsSpan(start).TrimStart(' ');
                        if (last.Length < fence.OpeningFencedCharCount && last.Trim(fence.FencedChar).IsEmpty)
                            body = body[..start];
                    }
                    body = body.Trim('\r', '\n');
                    if (body.Length > 0)
                        result.Add(new(style with { CodeLanguage = fence?.Info ?? "" }, [new(body)]));
                    break;
                case Table table:
                    var rows = new List<List<AiCell>>();
                    foreach (TableRow row in table)
                    {
                        var cells = new List<AiCell>();
                        foreach (TableCell cell in row)
                        {
                            var alignment = cells.Count < table.ColumnDefinitions.Count
                                ? table.ColumnDefinitions[cells.Count].Alignment : null;
                            cells.Add(new(Spans((cell.FirstOrDefault() as LeafBlock)?.Inline), alignment, row.IsHeader));
                        }
                        rows.Add(cells);
                    }
                    result.Add(new(style, [], rows));
                    break;
                case ListBlock list:
                    int.TryParse(list.OrderedStart, out var number);
                    foreach (ListItemBlock item in list)
                    {
                        var marker = list.IsOrdered ? $"{number++}{list.OrderedDelimiter}" : "•";
                        if ((item.FirstOrDefault() as ParagraphBlock)?.Inline?.FirstChild is TaskList task)
                            marker = task.Checked ? "☑" : "☐";
                        Visit(item, style with { Marker = marker, Indent = style.Indent + 1 });
                    }
                    break;
                case ContainerBlock container:
                    if (container is QuoteBlock) style = style with { Quote = style.Quote + 1 };
                    foreach (var child in container)
                    {
                        Visit(child, style);
                        style = style with { Marker = "" };
                    }
                    break;
                case LeafBlock { Inline: { } inline } leaf:
                    var spans = Spans(inline);
                    if (streaming && leaf.Span.End == text.Length - 1)
                        PreviewTail(spans, text);
                    if (spans.Count > 0)
                        result.Add(new(style with { Heading = (leaf as HeadingBlock)?.Level ?? 0 }, spans));
                    break;
            }
        }
    }

    // Only preview unfinished delimiters on the active line. Final snapshots always use the real parse.
    private static void PreviewTail(List<AiSpan> spans, string text)
    {
        if (spans.Count == 0) return;
        var line = text.AsSpan(text.LastIndexOf('\n') + 1);
        if (line.Contains('\\')) return;
        var last = spans[^1];
        if (last.Style == AiTextStyle.Normal && last.Text.Trim() is "`" or "``" or "~" or "~~" &&
            (spans.Count == 1 || spans[^2].Text == "\n"))
        {
            spans.RemoveAt(spans.Count - 1);
            if (spans.Count > 0) spans.RemoveAt(spans.Count - 1);
            return;
        }
        if (last.Link != null) return;
        if (last.Style == AiTextStyle.Normal && last.Text.LastIndexOf('`') is var tick && tick >= 0 &&
            line.Count('`') % 2 == 1)
        {
            spans.RemoveAt(spans.Count - 1);
            if (tick > 0) spans.Add(new(last.Text[..tick]));
            if (tick + 1 < last.Text.Length) spans.Add(new(last.Text[(tick + 1)..], AiTextStyle.Code));
            return;
        }
        if (last is { Text: "*" or "**", Style: AiTextStyle.Normal })
        {
            spans.RemoveAt(spans.Count - 1);
            return;
        }
        if (spans.Count < 2 || spans[^2].Style != AiTextStyle.Normal) return;
        if ((spans[^2].Text == "**" && last.Style == AiTextStyle.Normal) ||
            (spans[^2].Text == "*" && last.Style == AiTextStyle.Italic && line.Contains("**", StringComparison.Ordinal)))
        {
            spans.RemoveAt(spans.Count - 2);
            spans[^1] = last with { Style = AiTextStyle.Bold };
        }
    }

    private static List<AiSpan> Spans(ContainerInline? root)
    {
        var spans = new List<AiSpan>();
        if (root != null) Add(root, AiTextStyle.Normal, null);
        return spans;

        void Add(ContainerInline children, AiTextStyle style, Uri? link)
        {
            foreach (var inline in children)
            {
                switch (inline)
                {
                    case LiteralInline literal:
                        var value = literal.Content.ToString();
                        if (literal.PreviousSibling is TaskList) value = value.TrimStart();
                        if (value.Length > 0) spans.Add(new(value, style, link));
                        break;
                    case LineBreakInline:
                        spans.Add(new("\n", style, link));
                        break;
                    case CodeInline code:
                        spans.Add(new(code.Content, style | AiTextStyle.Code, link));
                        break;
                    case EmphasisInline emphasis:
                        var flag = emphasis.DelimiterChar == '~' ? AiTextStyle.Strike :
                            emphasis.DelimiterCount == 2 ? AiTextStyle.Bold : AiTextStyle.Italic;
                        Add(emphasis, style | flag, link);
                        break;
                    case LinkInline reference:
                        Add(reference, style, reference.IsImage ? null : WebLink(reference.Url));
                        break;
                    case AutolinkInline auto:
                        spans.Add(new(auto.Url, style, WebLink(auto.Url)));
                        break;
                    case HtmlEntityInline entity:
                        spans.Add(new(entity.Transcoded.ToString(), style, link));
                        break;
                }
            }
        }
    }

    private static Uri? WebLink(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
            && uri.Host.Length > 0 && uri.UserInfo.Length == 0 ? uri : null;
}
