using System;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace MiniNotion;

/// <summary>
/// Zero-copy ReadOnlySpan-based block Markdown renderer for WPF FlowDocument.
/// Supports H1-H6, checklists, bullet/ordered lists (with indent), blockquotes (nested),
/// fenced code blocks (``` / ~~~), horizontal rules, and GFM tables.
/// </summary>
public static class MarkdownParser
{
    private static readonly SolidColorBrush QuoteBorderBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x5A, 0x5A, 0x5A)));
    private static readonly SolidColorBrush RuleBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x38, 0x38, 0x38)));
    private static readonly SolidColorBrush TableHeaderBg = Freeze(new SolidColorBrush(Color.FromRgb(0x28, 0x28, 0x28)));

    private static SolidColorBrush Freeze(SolidColorBrush b) { b.Freeze(); return b; }

    private static string? _baseDir;
    private static Action<string>? _onWikiLink;

    public static void Render(FlowDocument doc, ReadOnlySpan<char> markdown, Action<int, bool>? onToggleCheckbox = null, string? baseDir = null, Action<string>? onWikiLink = null)
    {
        _baseDir = baseDir;
        _onWikiLink = onWikiLink;
        doc.Blocks.Clear();
        bool inCode = false;
        char codeFence = '\0';
        Paragraph? codePara = null;
        StringBuilder? codeBuf = null;
        Table? currentTable = null;
        bool tableHeaderDone = false;

        int pos = 0;
        while (pos <= markdown.Length)
        {
            int lineStart = pos;
            ReadOnlySpan<char> line = NextLine(markdown, ref pos);
            ReadOnlySpan<char> trimmedStart = line.TrimStart();

            if (!inCode && (trimmedStart.StartsWith("```") || trimmedStart.StartsWith("~~~")))
            {
                currentTable = null;
                inCode = true;
                codeFence = trimmedStart[0];
                codeBuf = new StringBuilder();
                codePara = CreateCodeParagraph();
                doc.Blocks.Add(CreateCodeHeader(codeBuf));
                doc.Blocks.Add(codePara);
                continue;
            }

            if (inCode && codePara is not null)
            {
                if (trimmedStart.Length >= 3 && trimmedStart[0] == codeFence && trimmedStart[1] == codeFence && trimmedStart[2] == codeFence)
                {
                    inCode = false;
                    codePara = null;
                    codeBuf = null;
                }
                else
                {
                    if (codePara.Inlines.Count > 0)
                    {
                        codePara.Inlines.Add(new LineBreak());
                        codeBuf?.AppendLine();
                    }
                    codeBuf?.Append(line);
                    CodeHighlighter.AppendLine(codePara.Inlines, line, MarkdownInline.IsDark);
                }
                continue;
            }

            if (line.IsWhiteSpace())
            {
                currentTable = null;
                continue;
            }

            if (trimmedStart.Length >= 2 && trimmedStart[0] == '|' && trimmedStart[^1] == '|')
            {
                if (IsTableSeparator(trimmedStart))
                {
                    tableHeaderDone = true;
                    continue;
                }
                if (currentTable is null)
                {
                    currentTable = CreateTable();
                    tableHeaderDone = false;
                    doc.Blocks.Add(currentTable);
                }
                AddTableRow(currentTable, trimmedStart, isHeader: !tableHeaderDone);
                continue;
            }

            currentTable = null;
            doc.Blocks.Add(ParseBlock(line, lineStart, onToggleCheckbox));
        }
    }

    private static ReadOnlySpan<char> NextLine(ReadOnlySpan<char> src, ref int pos)
    {
        int relNl = src[pos..].IndexOf('\n');
        ReadOnlySpan<char> line;
        if (relNl < 0)
        {
            line = src[pos..];
            pos = src.Length + 1;
        }
        else
        {
            line = src.Slice(pos, relNl);
            pos += relNl + 1;
        }
        return !line.IsEmpty && line[^1] == '\r' ? line[..^1] : line;
    }

    private static Block ParseBlock(ReadOnlySpan<char> line, int lineStart, Action<int, bool>? onToggleCheckbox)
    {
        int indentSpaces = 0;
        while (indentSpaces < line.Length && line[indentSpaces] == ' ') indentSpaces++;
        ReadOnlySpan<char> content = line[indentSpaces..];
        double indentPx = Math.Min(indentSpaces / 2, 6) * 16;

        if (IsHorizontalRule(content))
        {
            return new Paragraph
            {
                BorderBrush = RuleBrush,
                BorderThickness = new Thickness(0, 0, 0, 1),
                Margin = new Thickness(0, 10, 0, 10),
                FontSize = 1
            };
        }

        int hLevel = CountHeadingLevel(content);
        if (hLevel > 0)
        {
            double size = hLevel switch { 1 => 28, 2 => 23, 3 => 19, 4 => 16, 5 => 14, _ => 13 };
            return Heading(content[(hLevel + 1)..], size, hLevel <= 2 ? 18 : 12);
        }

        if (content.StartsWith("- [ ] ") || content.StartsWith("* [ ] "))
            return CheckItem(content[6..], false, indentPx, lineStart + indentSpaces + 3, onToggleCheckbox);

        if (content.StartsWith("- [x] ") || content.StartsWith("- [X] ") || content.StartsWith("* [x] ") || content.StartsWith("* [X] "))
            return CheckItem(content[6..], true, indentPx, lineStart + indentSpaces + 3, onToggleCheckbox);

        if (content.StartsWith("- ") || content.StartsWith("* ") || content.StartsWith("+ "))
        {
            var p = new Paragraph { Margin = new Thickness(16 + indentPx, 2, 0, 2), Foreground = MarkdownInline.TextBrush };
            p.Inlines.Add(new Run("•  ") { Foreground = MarkdownInline.MutedBrush });
            MarkdownInline.Append(p.Inlines, content[2..], _baseDir, _onWikiLink);
            return p;
        }

        if (TryOrderedList(content, out var numPrefix, out var rest))
        {
            var p = new Paragraph { Margin = new Thickness(16 + indentPx, 2, 0, 2), Foreground = MarkdownInline.TextBrush };
            p.Inlines.Add(new Run(numPrefix.ToString() + " ") { Foreground = MarkdownInline.MutedBrush });
            MarkdownInline.Append(p.Inlines, rest, _baseDir, _onWikiLink);
            return p;
        }

        if (content.StartsWith(">"))
        {
            int level = 0;
            while (level < content.Length && content[level] == '>') level++;
            ReadOnlySpan<char> quoteBody = content[level..].TrimStart();
            var p = new Paragraph
            {
                BorderBrush = QuoteBorderBrush,
                BorderThickness = new Thickness(3, 0, 0, 0),
                Padding = new Thickness(10, 2, 0, 2),
                Margin = new Thickness((level - 1) * 14, 4, 0, 4),
                Foreground = MarkdownInline.MutedBrush
            };
            MarkdownInline.Append(p.Inlines, quoteBody, _baseDir, _onWikiLink);
            return p;
        }

        var body = new Paragraph { Margin = new Thickness(0, 2, 0, 4), Foreground = MarkdownInline.TextBrush };
        MarkdownInline.Append(body.Inlines, line, _baseDir, _onWikiLink);
        return body;
    }

    private static Paragraph Heading(ReadOnlySpan<char> text, double size, double topMargin)
    {
        var p = new Paragraph { FontSize = size, FontWeight = FontWeights.SemiBold, Foreground = MarkdownInline.TextBrush, Margin = new Thickness(0, topMargin, 0, 6) };
        MarkdownInline.Append(p.Inlines, text, _baseDir, _onWikiLink);
        return p;
    }

    private static Paragraph CheckItem(ReadOnlySpan<char> text, bool checkedItem, double indentPx, int checkCharIndex, Action<int, bool>? onToggle)
    {
        var p = new Paragraph { Margin = new Thickness(4 + indentPx, 2, 0, 2), Foreground = checkedItem ? MarkdownInline.MutedBrush : MarkdownInline.TextBrush };
        var cb = new CheckBox { IsChecked = checkedItem, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0), Cursor = System.Windows.Input.Cursors.Hand };
        if (onToggle is not null) cb.Click += (_, _) => onToggle(checkCharIndex, cb.IsChecked == true);
        p.Inlines.Add(new InlineUIContainer(cb) { BaselineAlignment = BaselineAlignment.Center });
        if (checkedItem) p.TextDecorations = TextDecorations.Strikethrough;
        MarkdownInline.Append(p.Inlines, text, _baseDir, _onWikiLink);
        return p;
    }

    private static BlockUIContainer CreateCodeHeader(StringBuilder codeBuf)
    {
        var copyBtn = new Button
        {
            Content = "복사",
            FontSize = 11,
            Padding = new Thickness(8, 2, 8, 2),
            Background = Brushes.Transparent,
            Foreground = MarkdownInline.MutedBrush,
            BorderThickness = new Thickness(1),
            BorderBrush = RuleBrush,
            Cursor = System.Windows.Input.Cursors.Hand,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        copyBtn.Click += (_, _) =>
        {
            Clipboard.SetText(codeBuf.ToString());
            copyBtn.Content = "복사됨";
        };
        return new BlockUIContainer(copyBtn) { Margin = new Thickness(0, 6, 0, 2) };
    }

    private static Paragraph CreateCodeParagraph() => new()
    {
        FontFamily = MarkdownInline.MonoFont, FontSize = 13, Background = MarkdownInline.CodeBgBrush,
        Foreground = MarkdownInline.TextBrush, Padding = new Thickness(12, 8, 12, 8), Margin = new Thickness(0, 0, 0, 6)
    };

    private static Table CreateTable()
    {
        var t = new Table { CellSpacing = 0, BorderBrush = RuleBrush, BorderThickness = new Thickness(1), Margin = new Thickness(0, 6, 0, 6) };
        t.RowGroups.Add(new TableRowGroup());
        return t;
    }

    private static void AddTableRow(Table table, ReadOnlySpan<char> line, bool isHeader)
    {
        var row = new TableRow { Background = isHeader ? TableHeaderBg : Brushes.Transparent };
        ReadOnlySpan<char> inner = line[1..^1];
        while (true)
        {
            int pipe = inner.IndexOf('|');
            ReadOnlySpan<char> cellSpan = pipe < 0 ? inner : inner[..pipe];
            var cellPara = new Paragraph { Margin = new Thickness(0), Foreground = MarkdownInline.TextBrush, FontWeight = isHeader ? FontWeights.SemiBold : FontWeights.Normal };
            MarkdownInline.Append(cellPara.Inlines, cellSpan.Trim(), _baseDir, _onWikiLink);
            row.Cells.Add(new TableCell(cellPara) { Padding = new Thickness(8, 5, 8, 5), BorderBrush = RuleBrush, BorderThickness = new Thickness(0, 0, 1, 1) });
            if (pipe < 0) break;
            inner = inner[(pipe + 1)..];
        }
        table.RowGroups[0].Rows.Add(row);
    }

    private static bool IsTableSeparator(ReadOnlySpan<char> line)
    {
        foreach (char c in line)
            if (c != '|' && c != '-' && c != ':' && c != ' ') return false;
        return line.Contains('-');
    }

    private static bool IsHorizontalRule(ReadOnlySpan<char> s) =>
        s.Length >= 3 && (s[0] == '-' || s[0] == '*' || s[0] == '_') && !s.TrimEnd().ContainsAnyExcept(s[0], ' ');

    private static int CountHeadingLevel(ReadOnlySpan<char> s)
    {
        int i = 0;
        while (i < s.Length && i < 6 && s[i] == '#') i++;
        return i > 0 && i < s.Length && s[i] == ' ' ? i : 0;
    }

    private static bool TryOrderedList(ReadOnlySpan<char> s, out ReadOnlySpan<char> prefix, out ReadOnlySpan<char> rest)
    {
        int i = 0;
        while (i < s.Length && char.IsDigit(s[i])) i++;
        if (i > 0 && i + 1 < s.Length && s[i] == '.' && s[i + 1] == ' ')
        {
            prefix = s[..(i + 1)];
            rest = s[(i + 2)..];
            return true;
        }
        prefix = default;
        rest = default;
        return false;
    }
}
