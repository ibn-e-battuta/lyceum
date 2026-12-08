using System.Text.Json;
using Lyceum.Data;
using Microsoft.EntityFrameworkCore;

namespace Lyceum.Services;

/// <summary>A saved question with the household member who asked it (for shared ones).</summary>
public sealed record SharedQuestion(AskEntry Entry, string Author);

/// <summary>
/// Questions people asked the AI about a course, with the answers. Each person's are private;
/// they can share single ones with the household, like notes.
/// </summary>
public sealed class QuestionService(IDbContextFactory<ProgressDb> dbFactory, CourseLibrary library)
{
    private sealed record SavedSource(int N, string Path, double Start);

    public async Task<List<AskEntry>> ForCourseAsync(int userId, Course course)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        return await db.Questions.AsNoTracking().Where(q => q.UserId == userId && q.CoursePath == course.FolderName)
            .OrderBy(q => q.CreatedAt).ToListAsync();
    }

    public async Task<List<AskEntry>> AllAsync(int userId)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        return await db.Questions.AsNoTracking().Where(q => q.UserId == userId).OrderByDescending(q => q.CreatedAt).ToListAsync();
    }

    /// <summary>Questions others in the household shared about this course.</summary>
    public async Task<List<SharedQuestion>> SharedForCourseAsync(Course course, int exceptUserId)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var names = await db.Users.AsNoTracking()
            .ToDictionaryAsync(u => u.Id, u => string.IsNullOrWhiteSpace(u.DisplayName) ? u.Username : u.DisplayName!);
        return (await db.Questions.AsNoTracking()
                .Where(q => q.CoursePath == course.FolderName && q.Shared && q.UserId != exceptUserId)
                .OrderByDescending(q => q.CreatedAt).Take(50).ToListAsync())
            .Select(q => new SharedQuestion(q, names.GetValueOrDefault(q.UserId, "?"))).ToList();
    }

    public async Task<AskEntry> AddAsync(int userId, Course course, Lesson? lesson, string conversation, string question,
        string? quote, string answer, IEnumerable<AiSource> sources)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var entry = new AskEntry
        {
            UserId = userId, CoursePath = course.FolderName, LessonPath = lesson?.RelativePath, Conversation = conversation,
            Question = question, Quote = quote, Answer = answer,
            Sources = JsonSerializer.Serialize(sources.Select(s => new SavedSource(s.Number, s.Lesson.RelativePath, s.Start))),
            CreatedAt = DateTime.UtcNow,
        };
        db.Questions.Add(entry);
        await db.SaveChangesAsync();
        return entry;
    }

    public async Task SetSharedAsync(int userId, int id, bool shared)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        await db.Questions.Where(q => q.Id == id && q.UserId == userId).ExecuteUpdateAsync(s => s.SetProperty(q => q.Shared, shared));
    }

    public async Task DeleteAsync(int userId, int id)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        await db.Questions.Where(q => q.Id == id && q.UserId == userId).ExecuteDeleteAsync();
    }

    /// <summary>The sources an answer cites, found again in the library (lessons that were removed are left out).</summary>
    public List<AiSource> Sources(AskEntry entry)
    {
        List<SavedSource>? saved;
        try { saved = JsonSerializer.Deserialize<List<SavedSource>>(entry.Sources); }
        catch (JsonException) { return []; }
        var list = new List<AiSource>();
        foreach (var s in saved ?? [])
        {
            if (library.FindByPath(s.Path) is { } f) list.Add(new AiSource(s.N, f.Course, f.Lesson, s.Start, ""));
        }
        return list;
    }
}
