using System.Collections.Concurrent;
using System.Text.Json;

namespace Lyceum.Services;

/// <summary>
/// How long a Markdown or HTML lesson takes to read, at an average 230 words a minute. Counting words means
/// reading every page, so it is done once in the background and kept in storage/reading-times.json; the library
/// scan only looks the numbers up.
/// </summary>
public sealed class ReadingTimes(MediaTools tools, ILogger<ReadingTimes> logger)
{
    public const double WordsPerMinute = 230;

    private readonly Lazy<ConcurrentDictionary<string, double>> _cache = new(() => Load(tools, logger));
    private int _running;

    private string FilePath => Path.Combine(tools.DataDir, "reading-times.json");

    public static string Key(FileInfo f) => $"{f.FullName}|{f.Length}|{f.LastWriteTimeUtc.Ticks}";

    /// <summary>Seconds to read the page, null while it hasn't been measured (or has no words).</summary>
    public double? Get(string key) => _cache.Value.TryGetValue(key, out var s) && s > 0 ? s : null;

    public bool Known(string key) => _cache.Value.ContainsKey(key);

    /// <summary>
    /// Given every page in the library, measures the new ones in the background (and forgets pages that are gone),
    /// then calls <paramref name="done"/>.
    /// </summary>
    public void Measure(IReadOnlyCollection<(string Key, string Path)> pages, Action done)
    {
        if (pages.All(p => _cache.Value.ContainsKey(p.Key)) || Interlocked.Exchange(ref _running, 1) == 1) return;
        _ = Task.Run(() =>
        {
            try
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var cache = _cache.Value;
                var keep = new HashSet<string>(pages.Select(p => p.Key));
                var missing = pages.Where(p => !cache.ContainsKey(p.Key)).ToList();
                Parallel.ForEach(missing, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) }, p =>
                {
                    cache[p.Key] = Estimate(p.Path) ?? 0;
                });
                foreach (var gone in cache.Keys.Where(k => !keep.Contains(k)).ToList()) cache.TryRemove(gone, out _);
                Save(cache);
                logger.LogInformation("Measured reading time of {Count} pages in {Ms} ms", missing.Count, sw.ElapsedMilliseconds);
                done();
            }
            catch (Exception ex) { logger.LogWarning(ex, "Could not measure reading times"); }
            finally { Interlocked.Exchange(ref _running, 0); }
        });
    }

    /// <summary>Seconds to read a page, rounded to the half minute; null if it can't be read or has no words.</summary>
    public static double? Estimate(string path)
    {
        try
        {
            var ext = Path.GetExtension(path).ToLowerInvariant();
            var text = File.ReadAllText(path);
            var words = ext is ".md" or ".markdown" ? CountMarkdownWords(text) : CountHtmlWords(text);
            if (words == 0) return null;
            var seconds = words / WordsPerMinute * 60;
            return Math.Max(30, Math.Round(seconds / 30) * 30);
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    /// <summary>Words outside tags, skipping scripts, styles, SVG and the head. One pass, no regular expressions: pages can be megabytes.</summary>
    public static int CountHtmlWords(string html)
    {
        var words = 0;
        var inWord = false;
        var i = 0;
        var n = html.Length;
        while (i < n)
        {
            var c = html[i];
            if (c == '<')
            {
                inWord = false;
                if (i + 3 < n && html[i + 1] == '!' && html[i + 2] == '-' && html[i + 3] == '-')
                {
                    var end = html.IndexOf("-->", i + 4, StringComparison.Ordinal);
                    i = end < 0 ? n : end + 3;
                    continue;
                }
                var close = html.IndexOf('>', i + 1);
                if (close < 0) break;
                var name = TagName(html, i + 1, close);
                i = close + 1;
                if (name is "script" or "style" or "svg" or "head" or "noscript" or "template")
                {
                    var end = html.IndexOf("</" + name, i, StringComparison.OrdinalIgnoreCase);
                    i = end < 0 ? n : end;
                }
                continue;
            }
            if (char.IsWhiteSpace(c)) inWord = false;
            else if (!inWord) { inWord = true; words++; }
            i++;
        }
        return words;
    }

    private static string TagName(string html, int start, int end)
    {
        var j = start;
        while (j < end && char.IsLetterOrDigit(html[j])) j++;
        return j == start ? "" : html[start..j].ToLowerInvariant();
    }

    /// <summary>Words in Markdown prose; code blocks are skimmed, not read, so they don't count.</summary>
    public static int CountMarkdownWords(string md)
    {
        var words = 0;
        var inCode = false;
        foreach (var line in md.Split('\n'))
        {
            if (line.TrimStart().StartsWith("```") || line.TrimStart().StartsWith("~~~")) { inCode = !inCode; continue; }
            if (inCode) continue;
            words += line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Count(w => w.Any(char.IsLetterOrDigit));
        }
        return words;
    }

    private static ConcurrentDictionary<string, double> Load(MediaTools tools, ILogger logger)
    {
        var path = Path.Combine(tools.DataDir, "reading-times.json");
        try
        {
            if (File.Exists(path))
                return new ConcurrentDictionary<string, double>(JsonSerializer.Deserialize<Dictionary<string, double>>(File.ReadAllText(path)) ?? []);
        }
        catch (Exception ex) { logger.LogWarning(ex, "Ignoring unreadable {Path}", path); }
        return new();
    }

    private void Save(ConcurrentDictionary<string, double> cache)
    {
        Directory.CreateDirectory(tools.DataDir);
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(cache));
        File.Move(tmp, FilePath, overwrite: true);
    }
}
