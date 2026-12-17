using System.Text.RegularExpressions;
using Lyceum.Data;
using Microsoft.EntityFrameworkCore;

namespace Lyceum.Services;

public sealed record TagCount(string Tag, int Courses);

/// <summary>
/// Tags (categories) on courses: the ones in a course's course.json plus the ones admins add in Lyceum.
/// Tags belong to the household, not to one person. They're few, so they're kept in memory.
/// </summary>
public sealed partial class TagService(IDbContextFactory<ProgressDb> dbFactory)
{
    public const int MaxLength = 40;
    public const int MaxPerCourse = 20;

    private Dictionary<string, List<string>>? _byCourse;
    private readonly SemaphoreSlim _lock = new(1, 1);

    /// <summary>Raised after tags change, so lists can refresh.</summary>
    public event Action? Changed;

    /// <summary>Trimmed, single-spaced, at most <see cref="MaxLength"/> characters, without duplicates (ignoring case).</summary>
    public static List<string> Clean(IEnumerable<string?> tags) => tags
        .Select(t => Spaces().Replace(t ?? "", " ").Trim().TrimStart('#'))
        .Where(t => t.Length > 0)
        .Select(t => t.Length > MaxLength ? t[..MaxLength].TrimEnd() : t)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .Take(MaxPerCourse)
        .ToList();

    /// <summary>Splits "rust, beginner; systems" into tags.</summary>
    public static List<string> Parse(string? text) => Clean((text ?? "").Split([',', ';', '\n']));

    private async Task<Dictionary<string, List<string>>> LoadAsync()
    {
        if (_byCourse is { } cached) return cached;
        await _lock.WaitAsync();
        try
        {
            if (_byCourse is { } again) return again;
            await using var db = await dbFactory.CreateDbContextAsync();
            var rows = await db.Tags.AsNoTracking().OrderBy(t => t.Tag).ToListAsync();
            return _byCourse = rows.GroupBy(t => t.CoursePath).ToDictionary(g => g.Key, g => g.Select(t => t.Tag).ToList());
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Tags admins added in Lyceum (not the ones from course.json).</summary>
    public async Task<IReadOnlyList<string>> AddedTagsAsync(Course course) =>
        (await LoadAsync()).GetValueOrDefault(course.FolderName) ?? [];

    /// <summary>Every tag of a course: course.json first, then the ones added in Lyceum.</summary>
    public async Task<IReadOnlyList<string>> TagsOfAsync(Course course) =>
        Clean(course.ManifestTags.Concat((await LoadAsync()).GetValueOrDefault(course.FolderName) ?? []));

    /// <summary>Tags of many courses at once, keyed by course id.</summary>
    public async Task<Dictionary<string, IReadOnlyList<string>>> TagsOfAsync(IEnumerable<Course> courses)
    {
        var added = await LoadAsync();
        return courses.ToDictionary(c => c.Id, c => (IReadOnlyList<string>)Clean(c.ManifestTags.Concat(added.GetValueOrDefault(c.FolderName) ?? [])));
    }

    /// <summary>Each tag used by these courses and how many of them have it, most used first.</summary>
    public async Task<List<TagCount>> CountsAsync(IEnumerable<Course> courses) =>
        (await TagsOfAsync(courses)).Values.SelectMany(t => t)
            .GroupBy(t => t, StringComparer.OrdinalIgnoreCase)
            .Select(g => new TagCount(g.First(), g.Count()))
            .OrderByDescending(t => t.Courses).ThenBy(t => t.Tag, StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>Replaces the tags added in Lyceum for a course. Tags from course.json stay (edit the file to change them).</summary>
    public async Task SetAsync(Course course, IEnumerable<string> tags)
    {
        var wanted = Clean(tags).Where(t => !course.ManifestTags.Contains(t, StringComparer.OrdinalIgnoreCase)).ToList();
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            await db.Tags.Where(t => t.CoursePath == course.FolderName).ExecuteDeleteAsync();
            var now = DateTime.UtcNow;
            db.Tags.AddRange(wanted.Select(t => new CourseTag { CoursePath = course.FolderName, Tag = t, CreatedAt = now }));
            await db.SaveChangesAsync();
        }
        _byCourse = null;
        Changed?.Invoke();
    }

    /// <summary>Renames a tag on every course (or merges it into an existing one).</summary>
    public async Task RenameAsync(string from, string to)
    {
        var clean = Clean([to]).FirstOrDefault();
        if (clean is null) return;
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var rows = await db.Tags.Where(t => t.Tag == from).ToListAsync();
            foreach (var row in rows)
            {
                if (await db.Tags.AnyAsync(t => t.CoursePath == row.CoursePath && t.Tag == clean && t.Id != row.Id)) db.Tags.Remove(row);
                else row.Tag = clean;
            }
            await db.SaveChangesAsync();
        }
        _byCourse = null;
        Changed?.Invoke();
    }

    [GeneratedRegex(@"\s+")] private static partial Regex Spaces();
}
