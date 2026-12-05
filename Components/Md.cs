using System.Text.RegularExpressions;
using Markdig;
using Microsoft.AspNetCore.Components;

namespace Lyceum.Components;

/// <summary>
/// Renders Markdown from AI output or course files. Raw HTML is disabled and only http(s), mailto and relative
/// links are kept, so neither can inject markup or script. Web links open in a new tab, leaving the lesson playing.
/// </summary>
public static partial class Md
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .DisableHtml()
        .UseEmphasisExtras()
        .UsePipeTables()
        .UseTaskLists()
        .UseAutoLinks()
        .Build();

    /// <param name="citation">Maps a citation number like [2] to a link, or null to leave it as text.</param>
    public static MarkupString Render(string markdown, Func<int, string?>? citation = null)
    {
        var html = Markdown.ToHtml(markdown ?? "", Pipeline);
        html = UnsafeLink().Replace(html, "$1\"#\"");
        html = WebLink().Replace(html, "<a target=\"_blank\" rel=\"noopener noreferrer\" href=\"http");
        if (citation is not null)
        {
            html = Cite().Replace(html, m =>
            {
                var n = int.Parse(m.Groups[1].Value);
                return citation(n) is { } href ? $"<a class=\"cite\" href=\"{href}\">[{n}]</a>" : m.Value;
            });
        }
        return new MarkupString(html);
    }

    [GeneratedRegex(@"\[(\d{1,2})\]")] private static partial Regex Cite();
    // An href or src whose scheme isn't http(s) or mailto (javascript:, data:, vbscript:…).
    [GeneratedRegex(@"((?:href|src)=)""\s*(?!https?:|mailto:)[a-zA-Z][a-zA-Z0-9+.\-]*:[^""]*""")] private static partial Regex UnsafeLink();
    [GeneratedRegex(@"<a href=""http")] private static partial Regex WebLink();
}
