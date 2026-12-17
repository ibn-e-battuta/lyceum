using Lyceum.Data;
using Microsoft.EntityFrameworkCore;

namespace Lyceum.Services;

/// <summary>What badges are judged on: everything someone has done in Lyceum so far.</summary>
public sealed record AchievementFacts(
    int LessonsCompleted, int CoursesCompleted, double StudySeconds, int LongestStreak, int ActiveDays,
    int Notes, int Highlights, int CardReviews, int Questions, int Reviews);

/// <summary>
/// One badge. <see cref="Title"/> and <see cref="Description"/> are English and translated where shown;
/// the description takes the target as {0}.
/// </summary>
public sealed record AchievementDef(string Key, string Group, string Title, string Description, string Icon, double Target, Func<AchievementFacts, double> Measure)
{
    /// <summary>How the target reads in the description: hours for study time, a plain count otherwise.</summary>
    public double ShownTarget => Group == "Study time" ? Target / 3600 : Target;
}

public sealed record AchievementStatus(AchievementDef Def, double Value, DateTime? UnlockedAt)
{
    public bool Unlocked => UnlockedAt is not null;
    public double Percent => Unlocked ? 100 : Math.Clamp(100 * Value / Def.Target, 0, 99);
}

/// <summary>
/// Badges for milestones: lessons and courses finished, study time, streaks, notes, flashcard reviews…
/// They're worked out from what Lyceum already records; the date each was first earned is stored.
/// </summary>
public sealed class AchievementService(
    IDbContextFactory<ProgressDb> dbFactory, CourseLibrary library, ProgressService progress, StatsService stats, ILogger<AchievementService> logger)
{
    private const double Hour = 3600;

    public static readonly IReadOnlyList<AchievementDef> All =
    [
        new("lessons-1", "Lessons", "First step", "Finish your first lesson.", "check", 1, f => f.LessonsCompleted),
        new("lessons-10", "Lessons", "Getting going", "Finish {0} lessons.", "play", 10, f => f.LessonsCompleted),
        new("lessons-50", "Lessons", "Regular", "Finish {0} lessons.", "play", 50, f => f.LessonsCompleted),
        new("lessons-100", "Lessons", "Centurion", "Finish {0} lessons.", "list-checks", 100, f => f.LessonsCompleted),
        new("lessons-500", "Lessons", "Unstoppable", "Finish {0} lessons.", "list-checks", 500, f => f.LessonsCompleted),
        new("courses-1", "Courses", "Graduate", "Finish a whole course.", "graduation-cap", 1, f => f.CoursesCompleted),
        new("courses-5", "Courses", "Collector", "Finish {0} courses.", "graduation-cap", 5, f => f.CoursesCompleted),
        new("courses-10", "Courses", "Scholar", "Finish {0} courses.", "trophy", 10, f => f.CoursesCompleted),
        new("hours-1", "Study time", "First hour", "Study for {0} hour.", "clock", 1 * Hour, f => f.StudySeconds),
        new("hours-10", "Study time", "Ten hours in", "Study for {0} hours.", "clock", 10 * Hour, f => f.StudySeconds),
        new("hours-50", "Study time", "Deep diver", "Study for {0} hours.", "hourglass", 50 * Hour, f => f.StudySeconds),
        new("hours-100", "Study time", "Hundred hours", "Study for {0} hours.", "trophy", 100 * Hour, f => f.StudySeconds),
        new("streak-3", "Streaks", "On a roll", "Study {0} days in a row.", "flame", 3, f => f.LongestStreak),
        new("streak-7", "Streaks", "Week streak", "Study {0} days in a row.", "flame", 7, f => f.LongestStreak),
        new("streak-30", "Streaks", "Month streak", "Study {0} days in a row.", "flame", 30, f => f.LongestStreak),
        new("streak-100", "Streaks", "Habit formed", "Study {0} days in a row.", "award", 100, f => f.LongestStreak),
        new("days-30", "Streaks", "Thirty days", "Study on {0} different days.", "calendar", 30, f => f.ActiveDays),
        new("notes-10", "Study habits", "Note taker", "Keep {0} notes or bookmarks.", "pencil", 10, f => f.Notes),
        new("notes-100", "Study habits", "Archivist", "Keep {0} notes or bookmarks.", "notebook-pen", 100, f => f.Notes),
        new("highlights-25", "Study habits", "Highlighter", "Highlight {0} passages.", "highlighter", 25, f => f.Highlights),
        new("cards-50", "Study habits", "Card shark", "Review {0} flashcards.", "layers", 50, f => f.CardReviews),
        new("cards-500", "Study habits", "Memory palace", "Review {0} flashcards.", "layers", 500, f => f.CardReviews),
        new("questions-10", "Study habits", "Curious", "Ask the AI {0} questions.", "sparkles", 10, f => f.Questions),
        new("reviews-3", "Household", "Critic", "Rate {0} courses.", "star", 3, f => f.Reviews),
    ];

    private readonly SemaphoreSlim _lock = new(1, 1);

    /// <summary>Raised when someone earns badges (user id, the new ones).</summary>
    public event Action<int, IReadOnlyList<AchievementDef>>? Unlocked;

    public async Task<AchievementFacts> FactsAsync(int userId)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var lessons = await db.Progress.CountAsync(p => p.UserId == userId && p.Completed);
        var courseStats = await progress.StatsAsync(userId, library.Courses);
        var courses = courseStats.Values.Count(s => s.Total > 0 && s.Completed == s.Total);
        var learning = await stats.GetAsync(userId);
        var notes = await db.Notes.CountAsync(n => n.UserId == userId && n.Kind != NoteKind.Highlight);
        var highlights = await db.Notes.CountAsync(n => n.UserId == userId && n.Kind == NoteKind.Highlight);
        // Every successful review adds a repetition and every forgotten card a lapse: together, about how many reviews were done.
        var cardReviews = await db.ReviewCards.Where(c => c.UserId == userId).SumAsync(c => (int?)(c.Repetitions + c.Lapses)) ?? 0;
        var questions = await db.Questions.CountAsync(q => q.UserId == userId);
        var reviews = await db.CourseReviews.CountAsync(r => r.UserId == userId);
        return new AchievementFacts(lessons, courses, learning.TotalSeconds, learning.LongestStreak, learning.ActiveDays,
            notes, highlights, cardReviews, questions, reviews);
    }

    /// <summary>Every badge with how far along this person is; records (and announces) any newly earned ones.</summary>
    public async Task<List<AchievementStatus>> EvaluateAsync(int userId)
    {
        var facts = await FactsAsync(userId);
        List<AchievementDef> fresh;
        Dictionary<string, DateTime> earned;
        await _lock.WaitAsync();
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync();
            earned = await db.Achievements.AsNoTracking().Where(a => a.UserId == userId).ToDictionaryAsync(a => a.Key, a => a.UnlockedAt);
            fresh = All.Where(d => !earned.ContainsKey(d.Key) && d.Measure(facts) >= d.Target).ToList();
            var now = DateTime.UtcNow;
            foreach (var d in fresh)
            {
                db.Achievements.Add(new UserAchievement { UserId = userId, Key = d.Key, UnlockedAt = now });
                earned[d.Key] = now;
            }
            if (fresh.Count > 0) await db.SaveChangesAsync();
        }
        finally
        {
            _lock.Release();
        }
        if (fresh.Count > 0) Unlocked?.Invoke(userId, fresh);
        return All.Select(d => new AchievementStatus(d, d.Measure(facts), earned.TryGetValue(d.Key, out var at) ? at : null)).ToList();
    }

    /// <summary>Badges earned since a moment, newest first, without working anything out again.</summary>
    public async Task<List<(AchievementDef Def, DateTime At)>> RecentAsync(int userId, DateTime sinceUtc)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var rows = await db.Achievements.AsNoTracking().Where(a => a.UserId == userId && a.UnlockedAt >= sinceUtc).OrderByDescending(a => a.UnlockedAt).ToListAsync();
        return rows.Select(r => (Def: All.FirstOrDefault(d => d.Key == r.Key), r.UnlockedAt)).Where(x => x.Def is not null).Select(x => (x.Def!, x.UnlockedAt)).ToList();
    }

    /// <summary>Checks in the background after a lesson is finished, so badges carry the day they were earned.</summary>
    public void CheckSoon(int userId) => _ = Task.Run(async () =>
    {
        try { await EvaluateAsync(userId); }
        catch (Exception ex) { logger.LogWarning(ex, "Couldn't check badges for user {User}", userId); }
    });
}
