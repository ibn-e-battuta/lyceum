using Lyceum.Data;
using Microsoft.EntityFrameworkCore;

namespace Lyceum.Services;

public sealed record QueueEntry(int Id, Course Course, Lesson Lesson, DateTime AddedAt);

/// <summary>
/// Watch later: a personal queue of lessons from any course, played in order.
/// A lesson leaves the queue once it's finished.
/// </summary>
public sealed class QueueService(IDbContextFactory<ProgressDb> dbFactory, CourseLibrary library)
{
    public const int MaxItems = 500;

    /// <summary>Raised after someone's queue changes (user id).</summary>
    public event Action<int>? Changed;

    /// <summary>The queue in order, leaving out lessons that are gone or that this person can no longer open.</summary>
    public async Task<List<QueueEntry>> ListAsync(int userId, AccessScope? access)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var rows = await db.Queue.AsNoTracking().Where(q => q.UserId == userId).OrderBy(q => q.Order).ThenBy(q => q.Id).ToListAsync();
        var list = new List<QueueEntry>();
        foreach (var r in rows)
            if (library.FindByPath(r.LessonPath) is { } x && CourseLibrary.CanAccess(x.Course, access))
                list.Add(new QueueEntry(r.Id, x.Course, x.Lesson, r.AddedAt));
        return list;
    }

    /// <summary>Paths of the lessons in the queue, to mark them in lists.</summary>
    public async Task<HashSet<string>> LessonPathsAsync(int userId)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        return (await db.Queue.AsNoTracking().Where(q => q.UserId == userId).Select(q => q.LessonPath).ToListAsync()).ToHashSet();
    }

    /// <summary>Adds lessons at the end of the queue, skipping ones already in it. Returns how many were added.</summary>
    public async Task<int> AddAsync(int userId, Course course, IEnumerable<Lesson> lessons)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var have = (await db.Queue.Where(q => q.UserId == userId).Select(q => q.LessonPath).ToListAsync()).ToHashSet();
        var order = await db.Queue.Where(q => q.UserId == userId).MaxAsync(q => (int?)q.Order) ?? 0;
        var added = 0;
        foreach (var l in lessons)
        {
            if (have.Count >= MaxItems || !have.Add(l.RelativePath)) continue;
            db.Queue.Add(new QueueItem { UserId = userId, CoursePath = course.FolderName, LessonPath = l.RelativePath, Order = ++order, AddedAt = DateTime.UtcNow });
            added++;
        }
        await db.SaveChangesAsync();
        if (added > 0) Changed?.Invoke(userId);
        return added;
    }

    public Task<int> AddAsync(int userId, Course course, Lesson lesson) => AddAsync(userId, course, [lesson]);

    public async Task RemoveAsync(int userId, string lessonPath)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        if (await db.Queue.Where(q => q.UserId == userId && q.LessonPath == lessonPath).ExecuteDeleteAsync() > 0) Changed?.Invoke(userId);
    }

    /// <summary>Adds the lesson, or removes it when it's already queued. Returns whether it's queued afterwards.</summary>
    public async Task<bool> ToggleAsync(int userId, Course course, Lesson lesson)
    {
        if ((await LessonPathsAsync(userId)).Contains(lesson.RelativePath))
        {
            await RemoveAsync(userId, lesson.RelativePath);
            return false;
        }
        await AddAsync(userId, course, lesson);
        return true;
    }

    public async Task ClearAsync(int userId)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        await db.Queue.Where(q => q.UserId == userId).ExecuteDeleteAsync();
        Changed?.Invoke(userId);
    }

    /// <summary>Puts the queue in this order (lesson paths); ones not listed keep their place after them.</summary>
    public async Task ReorderAsync(int userId, IReadOnlyList<string> lessonPaths)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var rows = await db.Queue.Where(q => q.UserId == userId).OrderBy(q => q.Order).ThenBy(q => q.Id).ToListAsync();
        var ordered = lessonPaths.Select(p => rows.FirstOrDefault(r => r.LessonPath == p)).OfType<QueueItem>()
            .Concat(rows.Where(r => !lessonPaths.Contains(r.LessonPath))).Distinct().ToList();
        for (var i = 0; i < ordered.Count; i++) ordered[i].Order = i + 1;
        await db.SaveChangesAsync();
        Changed?.Invoke(userId);
    }

    /// <summary>Moves one lesson up (-1) or down (+1).</summary>
    public async Task MoveAsync(int userId, string lessonPath, int delta)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var paths = await db.Queue.Where(q => q.UserId == userId).OrderBy(q => q.Order).ThenBy(q => q.Id).Select(q => q.LessonPath).ToListAsync();
        var i = paths.IndexOf(lessonPath);
        var j = i + delta;
        if (i < 0 || j < 0 || j >= paths.Count) return;
        (paths[i], paths[j]) = (paths[j], paths[i]);
        await ReorderAsync(userId, paths);
    }

    /// <summary>What to play after this lesson when playing from the queue: the next queued lesson, or the first one when this isn't queued.</summary>
    public async Task<QueueEntry?> NextAfterAsync(int userId, string lessonPath, AccessScope? access)
    {
        var list = await ListAsync(userId, access);
        var i = list.FindIndex(e => e.Lesson.RelativePath == lessonPath);
        return i < 0 ? list.FirstOrDefault() : list.Skip(i + 1).FirstOrDefault();
    }
}
