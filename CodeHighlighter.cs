using System;
using System.Collections.Generic;
using System.Windows.Documents;
using System.Windows.Media;

namespace MiniNotion;

/// <summary>
/// Zero-dependency, ReadOnlySpan-based syntax highlighter for fenced code blocks.
/// Frozen brushes are reused across all renders (~0 MB overhead).
/// </summary>
public static class CodeHighlighter
{
    private static readonly SolidColorBrush DarkKeyword = Freeze(Color.FromRgb(0xC6, 0x78, 0xDD));
    private static readonly SolidColorBrush DarkString = Freeze(Color.FromRgb(0x98, 0xC3, 0x79));
    private static readonly SolidColorBrush DarkComment = Freeze(Color.FromRgb(0x7F, 0x84, 0x8E));
    private static readonly SolidColorBrush DarkNumber = Freeze(Color.FromRgb(0xD1, 0x9A, 0x66));

    private static readonly SolidColorBrush LightKeyword = Freeze(Color.FromRgb(0xCF, 0x22, 0x2E));
    private static readonly SolidColorBrush LightString = Freeze(Color.FromRgb(0x0A, 0x30, 0x69));
    private static readonly SolidColorBrush LightComment = Freeze(Color.FromRgb(0x6E, 0x77, 0x81));
    private static readonly SolidColorBrush LightNumber = Freeze(Color.FromRgb(0x05, 0x50, 0xAE));

    private static readonly HashSet<string> Keywords = new(StringComparer.Ordinal)
    {
        "if", "else", "for", "foreach", "while", "do", "switch", "case", "break", "continue", "return",
        "class", "struct", "interface", "enum", "record", "namespace", "using", "import", "from", "export",
        "public", "private", "protected", "internal", "static", "readonly", "const", "var", "let", "fn", "def",
        "async", "await", "new", "null", "true", "false", "void", "int", "string", "bool", "float", "double",
        "try", "catch", "finally", "throw", "function", "this", "self", "in", "out", "ref", "is", "as", "not"
    };

    private static SolidColorBrush Freeze(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

    public static void AppendLine(InlineCollection inlines, ReadOnlySpan<char> line, bool isDark)
    {
        var kwBrush = isDark ? DarkKeyword : LightKeyword;
        var strBrush = isDark ? DarkString : LightString;
        var cmtBrush = isDark ? DarkComment : LightComment;
        var numBrush = isDark ? DarkNumber : LightNumber;

        int i = 0;
        while (i < line.Length)
        {
            // Line comment (// or #)
            if ((line[i] == '/' && i + 1 < line.Length && line[i + 1] == '/') ||
                (line[i] == '#' && (i == 0 || char.IsWhiteSpace(line[i - 1]))))
            {
                inlines.Add(new Run(line[i..].ToString()) { Foreground = cmtBrush });
                return;
            }

            // String literal
            if (line[i] == '"' || line[i] == '\'')
            {
                char quote = line[i];
                int end = i + 1;
                while (end < line.Length)
                {
                    if (line[end] == '\\') { end += 2; continue; }
                    if (line[end] == quote) { end++; break; }
                    end++;
                }
                inlines.Add(new Run(line[i..Math.Min(end, line.Length)].ToString()) { Foreground = strBrush });
                i = end;
                continue;
            }

            // Number
            if (char.IsDigit(line[i]) && (i == 0 || !char.IsLetterOrDigit(line[i - 1])))
            {
                int end = i + 1;
                while (end < line.Length && (char.IsDigit(line[end]) || line[end] == '.')) end++;
                inlines.Add(new Run(line[i..end].ToString()) { Foreground = numBrush });
                i = end;
                continue;
            }

            // Identifier / keyword
            if (char.IsLetter(line[i]) || line[i] == '_')
            {
                int end = i + 1;
                while (end < line.Length && (char.IsLetterOrDigit(line[end]) || line[end] == '_')) end++;
                ReadOnlySpan<char> word = line[i..end];
                string text = word.ToString();
                inlines.Add(Keywords.Contains(text)
                    ? new Run(text) { Foreground = kwBrush }
                    : new Run(text) { Foreground = MarkdownInline.TextBrush });
                i = end;
                continue;
            }

            int plainStart = i;
            while (i < line.Length && !char.IsLetterOrDigit(line[i]) && line[i] != '_' && line[i] != '"' && line[i] != '\'' && line[i] != '/' && line[i] != '#')
                i++;
            if (i == plainStart) i++;
            inlines.Add(new Run(line[plainStart..i].ToString()) { Foreground = MarkdownInline.TextBrush });
        }
    }
}
