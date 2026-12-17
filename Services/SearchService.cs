using Lyceum.Data;
using Microsoft.EntityFrameworkCore;

namespace Lyceum.Services;

/// <summary>What to search: any mix of these.</summary>
[Flags]
public enum SearchKinds
{
    None = 0,
    Courses = 1,
    Lessons = 2,
    Transcripts = 4,
    Reading = 8,
    Notes = 16,
    All = Courses | Lessons | Transcripts | Reading | Notes,
}

/// <summary>A search: the words, what to look in, and optionally only one course, library or tag.</summary>
public sealed record SearchQuery(string Text, SearchKinds Kinds = SearchKinds.All, string? CourseId = null, int? LibraryId = null, string? Tag = null, int Limit = 40);

public sealed record LessonHit(Course Course, Lesson Lesson);
/// <summary>A passage of a reading lesson (Markdown or HTML page) that matches.</summary>
public sealed record ReadingHit(Course Course, Lesson Lesson, string Snippet);
/// <summary>One of your own notes, bookmarks or highlights that matches.</summary>
public sealed record NoteHit(Course Course, Lesson Lesson, Note Note);

public sealed record SearchResults(
    IReadOnlyList<Course> Courses, IReadOnlyList<LessonHit> Lessons, IReadOnlyList<TranscriptHit> Transcripts,
    IReadOnlyList<ReadingHit> Reading, IReadOnlyList<NoteHit> Notes)
{
    public static readonly SearchResults Empty = new([], [], [], [], []);
    public int Total => Courses.Count + Lessons.Count + Transcripts.Count + Reading.Count + Notes.Count;
}

/// <summary>
/// Search across everything someone can open: course titles, authors, descriptions and tags; lesson titles;
/// what's said in videos; the text of reading lessons; and their own notes. Every word must match (in any order),
/// except in transcripts, which match the phrase.
/// </summary>
public sealed class SearchService(IDbContextFactory<ProgressDb> dbFactory, CourseLibrary library, TranscriptService transcripts, TagService tags)
{
    /// <summary>Shortest query that searches inside text (transcripts, pages, notes); titles match from the first letter.</summary>
    public const int MinTextLength = 3;

    public async Task<SearchResults> SearchAsync(int userId, AccessScope? access, SearchQuery q)
    {
        var text = q.Text.Trim();
        if (text.Length == 0) return SearchResults.Empty;
        var terms = text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        bool Matches(string? haystack) => haystack is not null && terms.All(t => haystack.Contains(t, StringComparison.OrdinalIgnoreCase));

        var tagsByCourse = await tags.TagsOfAsync(library.CoursesFor(access));
        var courses = library.CoursesFor(access)
            .Where(c => q.LibraryId is null || c.LibraryId == q.LibraryId)
            .Where(c => q.CourseId is null || c.Id == q.CourseId)
            .Where(c => q.Tag is null || tagsByCourse.GetValueOrDefault(c.Id)?.Contains(q.Tag, StringComparer.OrdinalIgnoreCase) == true)
            .ToList();
        var limit = Math.Clamp(q.Limit, 1, 200);
        var deep = text.Length >= MinTextLength;

        List<Course> courseHits = [];
        if (q.Kinds.HasFlag(SearchKinds.Courses))
        {
            courseHits = courses
                .Where(c => Matches($"{c.Title} {c.Author} {c.Description} {string.Join(' ', tagsByCourse.GetValueOrDefault(c.Id) ?? [])}"))
                // Title matches first: they're what people usually look for.
                .OrderByDescending(c => Matches(c.Title)).ThenBy(c => c.Title, StringComparer.OrdinalIgnoreCase)
                .Take(limit).ToList();
        }

        List<LessonHit> lessonHits = [];
        if (q.Kinds.HasFlag(SearchKinds.Lessons))
        {
            lessonHits = courses.SelectMany(c => c.AllLessons.Select(l => new LessonHit(c, l)))
                .Where(x => Matches(x.Lesson.Title)).Take(limit).ToList();
        }

        List<TranscriptHit> transcriptHits = [];
        if (deep && q.Kinds.HasFlag(SearchKinds.Transcripts))
        {
            // Only narrow by lesson when a filter is on: the full list of lessons can be long.
            var filtered = q.CourseId is not null || q.LibraryId is not null || q.Tag is not null;
            var paths = filtered ? courses.SelectMany(c => c.AllLessons).Where(l => l.Kind == LessonKind.Video).Select(l => l.RelativePath).ToList() : null;
            transcriptHits = paths is { Count: 0 } ? [] : await transcripts.SearchAsync(text, access, limit, paths);
        }

        List<ReadingHit> readingHits = [];
        if (deep && q.Kinds.HasFlag(SearchKinds.Reading))
        {
            foreach (var c in courses)
            {
                foreach (var l in c.AllLessons.Where(l => l.IsPage))
                {
                    if (LessonText.Of(l) is not { } body || !Matches(body)) continue;
                    readingHits.Add(new ReadingHit(c, l, Snippet(body, terms)));
                    if (readingHits.Count >= limit) break;
                }
                if (readingHits.Count >= limit) break;
            }
        }

        List<NoteHit> noteHits = [];
        if (deep && q.Kinds.HasFlag(SearchKinds.Notes))
        {
            await using var db = await dbFactory.CreateDbContextAsync();
            var coursePaths = courses.Select(c => c.FolderName).ToHashSet();
            // Narrow in the database by the first word, then check every word here.
            var first = "%" + terms[0].Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
            var rows = await db.Notes.AsNoTracking()
                .Where(n => n.UserId == userId && (EF.Functions.Like(n.Text, first, "\\") || EF.Functions.Like(n.Quote!, first, "\\")))
                .OrderByDescending(n => n.UpdatedAt).Take(limit * 5).ToListAsync();
            foreach (var n in rows)
            {
                if (!coursePaths.Contains(n.CoursePath) || !Matches($"{n.Text} {n.Quote}")) continue;
                if (library.FindByPath(n.LessonPath) is not { } x) continue;
                noteHits.Add(new NoteHit(x.Course, x.Lesson, n));
                if (noteHits.Count >= limit) break;
            }
        }

        return new SearchResults(courseHits, lessonHits, transcriptHits, readingHits, noteHits);
    }

    /// <summary>About 200 characters around the first matching word.</summary>
    public static string Snippet(string text, IReadOnlyList<string> terms, int around = 90)
    {
        var at = terms.Select(t => text.IndexOf(t, StringComparison.OrdinalIgnoreCase)).Where(i => i >= 0).DefaultIfEmpty(0).Min();
        var start = Math.Max(0, at - around);
        var end = Math.Min(text.Length, at + around * 2);
        // Start and end on word boundaries where possible.
        if (start > 0 && text.IndexOf(' ', start) is var s && s >= 0 && s < at) start = s + 1;
        if (end < text.Length && text.LastIndexOf(' ', end) is var e && e > at) end = e;
        var snippet = text[start..end].Replace('\n', ' ');
        return (start > 0 ? "…" : "") + snippet + (end < text.Length ? "…" : "");
    }

    /// <summary>Reads kinds from a comma-separated list ("courses,transcripts"); empty means everything.</summary>
    public static SearchKinds ParseKinds(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return SearchKinds.All;
        var kinds = SearchKinds.None;
        foreach (var part in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (Enum.TryParse<SearchKinds>(part, ignoreCase: true, out var k)) kinds |= k;
        return kinds == SearchKinds.None ? SearchKinds.All : kinds;
    }
}
