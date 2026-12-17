using System.Collections.Concurrent;
using System.Net;
using System.Text.RegularExpressions;
using Lyceum.Services;
using Microsoft.AspNetCore.Components;

namespace Lyceum.Components.Player;

/// <summary>
/// Text files that came with the course, shown in the lesson instead of only as downloads:
/// "9. Create A Template.md" (the lesson's notes) and "9. Create A Template - Comments.md" (comments saved from the course website).
/// </summary>
public static partial class CourseText
{
    private static readonly ConcurrentDictionary<string, (DateTime Modified, MarkupString Html)> Cache = new();

    /// <summary>The Markdown file named like a video lesson, shown in its Overview.</summary>
    public static Attachment? LessonNotes(Lesson lesson) => lesson.Kind != LessonKind.Video ? null
        : lesson.Attachments.FirstOrDefault(a => a.Extension == "md"
            && Path.GetFileNameWithoutExtension(a.Name).Equals(Path.GetFileNameWithoutExtension(lesson.FullPath), StringComparison.OrdinalIgnoreCase));

    /// <summary>"… - Comments.md", shown under the household discussion.</summary>
    public static Attachment? SiteComments(Lesson lesson) => lesson.Attachments.FirstOrDefault(a => a.Extension == "md"
        && Path.GetFileNameWithoutExtension(a.Name).EndsWith(" - Comments", StringComparison.OrdinalIgnoreCase));

    public static MarkupString Render(Attachment a, Course course)
    {
        DateTime modified;
        try { modified = File.GetLastWriteTimeUtc(a.FullPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { modified = default; }
        var key = $"{course.Id}|{a.Id}";
        if (Cache.TryGetValue(key, out var hit) && hit.Modified == modified) return hit.Html;

        string text;
        try { text = a.SizeBytes > 512 * 1024 ? "" : File.ReadAllText(a.FullPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { text = ""; }
        // Hidden notes such as "<!-- source URL -->" stay hidden (raw HTML is off, so they'd show as text).
        text = HtmlComment().Replace(text, "");
        string rendered = Md.Render(text).Value;
        // Links to other files of the course ("../Guides/Part 9.md") open that lesson or file in Lyceum.
        var dir = Path.GetDirectoryName(a.FullPath)!;
        rendered = RelativeLink().Replace(rendered, m =>
        {
            string full;
            try { full = Path.GetFullPath(Path.Combine(dir, Uri.UnescapeDataString(WebUtility.HtmlDecode(m.Groups[1].Value)).Split('#')[0])); }
            catch (Exception ex) when (ex is ArgumentException or UriFormatException) { return m.Value; }
            if (course.AllLessons.FirstOrDefault(l => l.FullPath == full) is { } target) return $"href=\"course/{course.Id}/{target.Id}\"";
            var file = course.AllLessons.SelectMany(l => l.Attachments).Concat(course.Sections.SelectMany(s => s.Files)).FirstOrDefault(f => f.FullPath == full);
            return file is null ? "href=\"#\"" : $"href=\"{file.Url}\" target=\"_blank\"";
        });
        var html = new MarkupString(rendered);
        Cache[key] = (modified, html);
        return html;
    }

    [GeneratedRegex(@"<!--.*?-->", RegexOptions.Singleline)] private static partial Regex HtmlComment();
    [GeneratedRegex(@"href=""(?!https?:|mailto:|#)([^""]+)""")] private static partial Regex RelativeLink();
}
