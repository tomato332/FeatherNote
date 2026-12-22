using System;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MiniNotion;

/// <summary>
/// Zero-copy ReadOnlySpan-based inline Markdown parser for WPF FlowDocument.
/// Supports bold, italic, bold+italic, strikethrough, highlight, inline code,
/// links, autolinks, images, and backslash escapes.
/// </summary>
public static class MarkdownInline
{
    public static SolidColorBrush TextBrush { get; private set; } = Freeze(new SolidColorBrush(Color.FromRgb(0xE6, 0xE6, 0xE6)));
    public static SolidColorBrush MutedBrush { get; private set; } = Freeze(new SolidColorBrush(Color.FromRgb(0x9A, 0x9A, 0x9A)));
    public static SolidColorBrush LinkBrush { get; private set; } = Freeze(new SolidColorBrush(Color.FromRgb(0x58, 0xA6, 0xFF)));
    public static SolidColorBrush WikiLinkBrush { get; private set; } = Freeze(new SolidColorBrush(Color.FromRgb(0xC6, 0x78, 0xDD)));
    public static SolidColorBrush CodeBgBrush { get; private set; } = Freeze(new SolidColorBrush(Color.FromRgb(0x2A, 0x2A, 0x2A)));
    public static SolidColorBrush HighlightBrush { get; private set; } = Freeze(new SolidColorBrush(Color.FromRgb(0x52, 0x48, 0x1E)));
    public static readonly FontFamily MonoFont = new("Cascadia Mono, Consolas, Courier New");

    private static readonly SolidColorBrush DarkText = Freeze(new SolidColorBrush(Color.FromRgb(0xE6, 0xE6, 0xE6)));
    private static readonly SolidColorBrush DarkMuted = Freeze(new SolidColorBrush(Color.FromRgb(0x9A, 0x9A, 0x9A)));
    private static readonly SolidColorBrush DarkCodeBg = Freeze(new SolidColorBrush(Color.FromRgb(0x2A, 0x2A, 0x2A)));
    private static readonly SolidColorBrush DarkHighlight = Freeze(new SolidColorBrush(Color.FromRgb(0x52, 0x48, 0x1E)));
    private static readonly SolidColorBrush LightText = Freeze(new SolidColorBrush(Color.FromRgb(0x1F, 0x23, 0x28)));
    private static readonly SolidColorBrush LightMuted = Freeze(new SolidColorBrush(Color.FromRgb(0x59, 0x63, 0x6E)));
    private static readonly SolidColorBrush LightCodeBg = Freeze(new SolidColorBrush(Color.FromRgb(0xEB, 0xEF, 0xF3)));
    private static readonly SolidColorBrush LightHighlight = Freeze(new SolidColorBrush(Color.FromRgb(0xFF, 0xEC, 0x99)));

    public static bool IsDark { get; private set; } = true;

    public static void SetTheme(bool isDark)
    {
        IsDark = isDark;
        TextBrush = isDark ? DarkText : LightText;
        MutedBrush = isDark ? DarkMuted : LightMuted;
        CodeBgBrush = isDark ? DarkCodeBg : LightCodeBg;
        HighlightBrush = isDark ? DarkHighlight : LightHighlight;
    }

    private static SolidColorBrush Freeze(SolidColorBrush b) { b.Freeze(); return b; }

    public static void Append(InlineCollection inlines, ReadOnlySpan<char> span, string? baseDir = null, Action<string>? onWikiLink = null)
    {
        int i = 0;
        int plainStart = 0;

        while (i < span.Length)
        {
            char c = span[i];

            if (c == '\\' && i + 1 < span.Length)
            {
                Flush(inlines, span[plainStart..i]);
                inlines.Add(new Run(span.Slice(i + 1, 1).ToString()));
                i += 2;
                plainStart = i;
                continue;
            }

            if (c == '`')
            {
                int end = span[(i + 1)..].IndexOf('`');
                if (end >= 0)
                {
                    Flush(inlines, span[plainStart..i]);
                    inlines.Add(new Run(span.Slice(i + 1, end).ToString())
                    {
                        FontFamily = MonoFont,
                        Background = CodeBgBrush
                    });
                    i += end + 2;
                    plainStart = i;
                    continue;
                }
            }

            if (c == '!' && i + 1 < span.Length && span[i + 1] == '[' && TryParseBracketLink(span[(i + 1)..], out var alt, out var imgPath, out int imgConsumed))
            {
                Flush(inlines, span[plainStart..i]);
                AddImage(inlines, alt, imgPath, baseDir);
                i += 1 + imgConsumed;
                plainStart = i;
                continue;
            }

            if (c == '[' && i + 1 < span.Length && span[i + 1] == '[')
            {
                int close = span[(i + 2)..].IndexOf("]]");
                if (close > 0)
                {
                    Flush(inlines, span[plainStart..i]);
                    string target = span.Slice(i + 2, close).ToString();
                    AddWikiLink(inlines, target, onWikiLink);
                    i += close + 4;
                    plainStart = i;
                    continue;
                }
            }

            if (c == '[' && TryParseBracketLink(span[i..], out var label, out var url, out int linkConsumed))
            {
                Flush(inlines, span[plainStart..i]);
                AddHyperlink(inlines, label.ToString(), url.ToString());
                i += linkConsumed;
                plainStart = i;
                continue;
            }

            if ((c == '*' || c == '_') && TryMatchDelim(span[i..], c == '*' ? "***" : "___", out var biText, out int biLen))
            {
                Flush(inlines, span[plainStart..i]);
                inlines.Add(new Bold(new Italic(new Run(biText.ToString()))));
                i += biLen;
                plainStart = i;
                continue;
            }

            if ((c == '*' || c == '_') && TryMatchDelim(span[i..], c == '*' ? "**" : "__", out var bText, out int bLen))
            {
                Flush(inlines, span[plainStart..i]);
                inlines.Add(new Bold(new Run(bText.ToString())));
                i += bLen;
                plainStart = i;
                continue;
            }

            if (c == '~' && TryMatchDelim(span[i..], "~~", out var sText, out int sLen))
            {
                Flush(inlines, span[plainStart..i]);
                inlines.Add(new Run(sText.ToString()) { TextDecorations = TextDecorations.Strikethrough });
                i += sLen;
                plainStart = i;
                continue;
            }

            if (c == '=' && TryMatchDelim(span[i..], "==", out var hText, out int hLen))
            {
                Flush(inlines, span[plainStart..i]);
                inlines.Add(new Run(hText.ToString()) { Background = HighlightBrush });
                i += hLen;
                plainStart = i;
                continue;
            }

            if ((c == '*' || c == '_') && TryMatchSingle(span[i..], c, out var iText, out int iLen))
            {
                Flush(inlines, span[plainStart..i]);
                inlines.Add(new Italic(new Run(iText.ToString())));
                i += iLen;
                plainStart = i;
                continue;
            }

            if (c == 'h' && (span[i..].StartsWith("https://") || span[i..].StartsWith("http://")))
            {
                int end = span[i..].IndexOfAny(" \t)>\"");
                int urlLen = end < 0 ? span.Length - i : end;
                string autoUrl = span.Slice(i, urlLen).ToString();
                Flush(inlines, span[plainStart..i]);
                AddHyperlink(inlines, autoUrl, autoUrl);
                i += urlLen;
                plainStart = i;
                continue;
            }

            i++;
        }

        Flush(inlines, span[plainStart..]);
    }

    private static bool TryMatchDelim(ReadOnlySpan<char> s, string delim, out ReadOnlySpan<char> inner, out int consumed)
    {
        if (s.StartsWith(delim))
        {
            int end = s[delim.Length..].IndexOf(delim);
            if (end > 0)
            {
                inner = s.Slice(delim.Length, end);
                consumed = delim.Length * 2 + end;
                return true;
            }
        }
        inner = default;
        consumed = 0;
        return false;
    }

    private static bool TryMatchSingle(ReadOnlySpan<char> s, char ch, out ReadOnlySpan<char> inner, out int consumed)
    {
        if (s.Length >= 3 && s[0] == ch && s[1] != ch && !char.IsWhiteSpace(s[1]))
        {
            int end = s[1..].IndexOf(ch);
            if (end > 0)
            {
                inner = s.Slice(1, end);
                consumed = end + 2;
                return true;
            }
        }
        inner = default;
        consumed = 0;
        return false;
    }

    private static bool TryParseBracketLink(ReadOnlySpan<char> s, out ReadOnlySpan<char> label, out ReadOnlySpan<char> url, out int consumed)
    {
        int closeBracket = s.IndexOf(']');
        if (closeBracket > 0 && closeBracket + 2 < s.Length && s[closeBracket + 1] == '(')
        {
            int closeParen = s[(closeBracket + 2)..].IndexOf(')');
            if (closeParen >= 0)
            {
                label = s.Slice(1, closeBracket - 1);
                url = s.Slice(closeBracket + 2, closeParen);
                consumed = closeBracket + 2 + closeParen + 1;
                return true;
            }
        }
        label = default;
        url = default;
        consumed = 0;
        return false;
    }

    private static void AddWikiLink(InlineCollection inlines, string target, Action<string>? onWikiLink)
    {
        var link = new Hyperlink(new Run(target)) { Foreground = WikiLinkBrush, ToolTip = $"페이지 열기/생성: {target}" };
        if (onWikiLink is not null)
        {
            link.Click += (_, _) => onWikiLink(target);
        }
        inlines.Add(link);
    }

    private static void AddHyperlink(InlineCollection inlines, string label, string url)
    {
        var link = new Hyperlink(new Run(label)) { Foreground = LinkBrush, ToolTip = url };
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            link.NavigateUri = uri;
            link.RequestNavigate += (_, e) =>
            {
                Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
                e.Handled = true;
            };
        }
        inlines.Add(link);
    }

    private static void AddImage(InlineCollection inlines, ReadOnlySpan<char> alt, ReadOnlySpan<char> pathSpan, string? baseDir)
    {
        string path = pathSpan.ToString();
        if (!Path.IsPathRooted(path) && !string.IsNullOrEmpty(baseDir))
            path = Path.Combine(baseDir, path.Replace('/', Path.DirectorySeparatorChar));
        if (File.Exists(path))
        {
            try
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.UriSource = new Uri(Path.GetFullPath(path), UriKind.Absolute);
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.EndInit();
                bmp.Freeze();
                inlines.Add(new InlineUIContainer(new Image { Source = bmp, MaxHeight = 320, Stretch = Stretch.Uniform }));
                return;
            }
            catch { /* fall through to text badge */ }
        }
        inlines.Add(new Run($"[이미지: {alt.ToString()}]") { Foreground = MutedBrush });
    }

    private static void Flush(InlineCollection inlines, ReadOnlySpan<char> text)
    {
        if (!text.IsEmpty)
            inlines.Add(new Run(text.ToString()));
    }
}
