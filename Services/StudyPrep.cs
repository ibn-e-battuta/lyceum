using System.Collections.Concurrent;
using System.Threading.Channels;
using Lyceum.Data;
using Microsoft.EntityFrameworkCore;

namespace Lyceum.Services;

/// <summary>
/// Writes the summary, quiz and flashcards of every lesson of a course in the background, so they are ready
/// when someone opens the Study tab. Courses are queued when someone starts one (if the AI setting allows it)
/// or by an admin. One lesson at a time; it waits while anyone is asking the AI a question.
/// </summary>
public sealed class StudyPrep(
    AiService ai,
    AppSettingsService settings,
    CourseLibrary library,
    IDbContextFactory<ProgressDb> dbFactory,
    ILogger<StudyPrep> logger) : BackgroundService
{
    public sealed record Progress(int Done, int Total, bool Running);

    private readonly Channel<string> _queue = Channel.CreateUnbounded<string>();
    private readonly ConcurrentDictionary<string, Progress> _status = new();

    /// <summary>Raised when a course's progress changes (to refresh pages that show it).</summary>
    public event Action<string>? Changed;

    /// <summary>Queued or running preparation for this course, or null.</summary>
    public Progress? StatusOf(Course course) => _status.GetValueOrDefault(course.FolderName);

    /// <summary>Called when someone starts a course: prepares it if the AI setting asks for that.</summary>
    public async Task CourseStartedAsync(Course course)
    {
        var cfg = await settings.GetAsync<AiSettings>();
        if (cfg.Enabled && cfg.PrepareCourses) Enqueue(course);
    }

    public bool Enqueue(Course course)
    {
        // The real count (lessons with text) is known once it starts; reading every page here would slow the request down.
        if (!_status.TryAdd(course.FolderName, new Progress(0, course.LessonCount, false))) return false;
        _queue.Writer.TryWrite(course.FolderName);
        Changed?.Invoke(course.FolderName);
        return true;
    }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        // After a restart, carry on with courses started in the last two weeks (lessons already done are skipped quickly).
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromMinutes(2), stop);
                var cfg = await settings.GetAsync<AiSettings>();
                if (!cfg.Enabled || !cfg.PrepareCourses) return;
                await using var db = await dbFactory.CreateDbContextAsync(stop);
                var since = DateTime.UtcNow.AddDays(-14);
                var recent = await db.Activity.AsNoTracking().Where(a => a.Type == ActivityType.CourseStarted && a.CreatedAt > since)
                    .Select(a => a.CoursePath).Distinct().ToListAsync(stop);
                foreach (var path in recent)
                    if (library.GetCourseByFolder(path) is { } c) Enqueue(c);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { logger.LogWarning(ex, "Could not resume preparing courses"); }
        }, stop);

        await foreach (var path in _queue.Reader.ReadAllAsync(stop))
        {
            try { await PrepareAsync(path, stop); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (Exception ex) { logger.LogWarning(ex, "Preparing study tools for {Course} failed", path); }
            finally
            {
                _status.TryRemove(path, out _);
                Changed?.Invoke(path);
            }
        }
    }

    private async Task PrepareAsync(string path, CancellationToken stop)
    {
        if (library.GetCourseByFolder(path) is not { } course) return;
        var lessons = course.AllLessons.Where(ai.HasLessonText).ToList();
        var done = 0;
        var written = 0;
        void Report(bool running)
        {
            _status[path] = new Progress(done, lessons.Count, running);
            Changed?.Invoke(path);
        }
        Report(true);
        // Search by meaning first, so the course's first question is quick.
        await ai.IndexCourseAsync(course, stop);
        foreach (var lesson in lessons)
        {
            var cfg = await settings.GetAsync<AiSettings>();
            if (!cfg.Enabled) return;
            foreach (var kind in new[] { "summary", "quiz", "flashcards" })
            {
                // Someone is waiting for an answer: let them go first.
                while (ai.ActiveChats > 0) await Task.Delay(TimeSpan.FromSeconds(2), stop);
                try
                {
                    var cached = kind switch
                    {
                        "summary" => await ai.CachedSummaryAsync(lesson) is not null,
                        "quiz" => await ai.CachedQuizAsync(lesson) is { Count: > 0 },
                        _ => await ai.CachedFlashcardsAsync(lesson) is { Count: > 0 },
                    };
                    if (cached) continue;
                    switch (kind)
                    {
                        case "summary": await ai.SummaryAsync(lesson, stop); break;
                        case "quiz": await ai.QuizAsync(lesson, stop); break;
                        default: await ai.FlashcardsAsync(lesson, stop); break;
                    }
                    written++;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // A small model sometimes returns unusable JSON: skip it, someone can still ask for it by hand.
                    logger.LogInformation("Skipped the {Kind} of {Lesson}: {Error}", kind, lesson.Title, ex.Message);
                }
            }
            done++;
            Report(true);
        }
        if (written > 0) logger.LogInformation("Prepared {Count} study tools for {Course}", written, course.Title);
    }
}
