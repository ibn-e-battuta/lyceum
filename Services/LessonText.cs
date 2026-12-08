using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Markdig;

namespace Lyceum.Services;

/// <summary>
/// The plain text of a reading lesson (Markdown or HTML page), for the AI study tools.
/// Read once per file version and kept in memory.
/// </summary>
public static partial class LessonText
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder().UseAdvancedExtensions().DisableHtml().Build();
    private static readonly ConcurrentDictionary<string, (DateTime Modified, string Text)> Cache = new();

    /// <summary>The lesson's text, or null when it isn't a page or can't be read.</summary>
    public static string? Of(Lesson lesson)
    {
        if (!lesson.IsPage) return null;
        try
        {
            var modified = File.GetLastWriteTimeUtc(lesson.FullPath);
            if (Cache.TryGetValue(lesson.FullPath, out var hit) && hit.Modified == modified) return hit.Text;
            var raw = File.ReadAllText(lesson.FullPath);
            var text = lesson.IsMarkdown ? FromMarkdown(raw) : FromHtml(raw);
            Cache[lesson.FullPath] = (modified, text);
            return text;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    public static bool Has(Lesson lesson) => !string.IsNullOrWhiteSpace(Of(lesson));

    /// <summary>The text cut into passages of about <paramref name="size"/> characters, on paragraph boundaries.</summary>
    public static List<string> Passages(string text, int size = 900)
    {
        var passages = new List<string>();
        var sb = new StringBuilder();
        foreach (var para in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (sb.Length > 0 && sb.Length + para.Length > size) { passages.Add(sb.ToString()); sb.Clear(); }
            if (sb.Length > 0) sb.Append('\n');
            sb.Append(para);
        }
        if (sb.Length > 0) passages.Add(sb.ToString());
        return passages;
    }

    public static string FromMarkdown(string markdown)
    {
        markdown = Comment().Replace(markdown, "");
        return Tidy(Markdig.Markdown.ToPlainText(markdown, Pipeline));
    }

    public static string FromHtml(string html)
    {
        html = Comment().Replace(html, "");
        html = Hidden().Replace(html, "");
        // A page's main content, when it marks it.
        if (MainPart().Match(html) is { Success: true } m && m.Groups[1].Length > 200) html = m.Groups[1].Value;
        html = Breaks().Replace(html, "\n");
        html = Tags().Replace(html, "");
        return Tidy(WebUtility.HtmlDecode(html));
    }

    private static string Tidy(string text)
    {
        var lines = text.Replace("\r", "").Split('\n').Select(l => Spaces().Replace(l, " ").Trim());
        return string.Join('\n', lines.Where(l => l.Length > 0));
    }

    [GeneratedRegex(@"<!--[\s\S]*?-->")] private static partial Regex Comment();
    [GeneratedRegex(@"<(script|style|noscript|template|svg|nav|header|footer|head)\b[\s\S]*?</\1\s*>", RegexOptions.IgnoreCase)] private static partial Regex Hidden();
    [GeneratedRegex(@"<(?:main|article)\b[^>]*>([\s\S]*)</(?:main|article)\s*>", RegexOptions.IgnoreCase)] private static partial Regex MainPart();
    [GeneratedRegex(@"<(?:br|/p|/div|/li|/h[1-6]|/tr|/pre|/blockquote|/figcaption|/dt|/dd|/section|/table|hr)\b[^>]*>", RegexOptions.IgnoreCase)] private static partial Regex Breaks();
    [GeneratedRegex(@"<[^>]+>")] private static partial Regex Tags();
    [GeneratedRegex(@"[ \t ]+")] private static partial Regex Spaces();
}
