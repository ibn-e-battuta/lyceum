using System.Collections.Concurrent;
using System.Threading.Channels;

namespace Lyceum.Services;

/// <summary>
/// Writes the summaries, quizzes and flashcards of one lesson or a whole course in the background, when an admin
/// asks for it and only for as long as they chose: the AI keeps the GPU (and the fans) at full power, so nothing
/// starts on its own. One job at a time, one lesson at a time; it waits while anyone is asking the AI a question.
/// Something the model can't finish in a few minutes is skipped, not the whole job.
/// </summary>
public sealed class StudyPrep(AiService ai, CourseLibrary library, ILogger<StudyPrep> logger) : BackgroundService
{
    /// <param name="Lesson">Title of the one lesson being prepared, or null for the whole course.</param>
    /// <param name="Until">When it stops (server time); null while it waits for another job.</param>
    public sealed record Progress(int Done, int Total, bool Running, string? Lesson, DateTime? Until);

    /// <summary>How long a job may run, for the drop-down.</summary>
    public static readonly TimeSpan[] Durations =
        [TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(30), TimeSpan.FromHours(1), TimeSpan.FromHours(2), TimeSpan.FromHours(4)];

    /// <summary>The longest one summary, quiz or flashcard set may take before it is skipped.</summary>
    private static readonly TimeSpan ItemLimit = TimeSpan.FromMinutes(5);
    private static readonly string[] Kinds = ["summary", "quiz", "flashcards"];

    private sealed record Job(string CoursePath, string? LessonPath, TimeSpan Duration, CancellationTokenSource Stop);

    private readonly Channel<Job> _queue = Channel.CreateUnbounded<Job>();
    private readonly ConcurrentDictionary<string, Job> _jobs = new();         // by course: queued or running
    private readonly ConcurrentDictionary<string, Progress> _status = new();
    private readonly ConcurrentDictionary<string, byte> _skipped = new();     // lesson|kind the model couldn't do; retried after a restart

    /// <summary>Raised when a course's progress changes (to refresh pages that show it).</summary>
    public event Action<string>? Changed;

    /// <summary>Queued or running preparation in this course, or null.</summary>
    public Progress? StatusOf(Course course) => _status.GetValueOrDefault(course.FolderName);

    /// <summary>Prepares one lesson (or, with no lesson, the whole course) for at most <paramref name="duration"/>.</summary>
    /// <returns>False when something in this course is already queued or running.</returns>
    public bool Start(Course course, Lesson? lesson, TimeSpan duration)
    {
        var job = new Job(course.FolderName, lesson?.RelativePath, duration, new CancellationTokenSource());
        if (!_jobs.TryAdd(course.FolderName, job)) return false;
        _status[course.FolderName] = new Progress(0, lesson is null ? course.LessonCount : 1, false, lesson?.Title, null);
        _queue.Writer.TryWrite(job);
        Changed?.Invoke(course.FolderName);
        return true;
    }

    /// <summary>Stops the course's job: the lesson being written is dropped, finished ones are kept.</summary>
    public void Stop(Course course)
    {
        if (!_jobs.TryGetValue(course.FolderName, out var job)) return;
        try { job.Stop.Cancel(); } catch (ObjectDisposedException) { /* it just finished */ }
    }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        await foreach (var job in _queue.Reader.ReadAllAsync(stop))
        {
            try
            {
                if (!job.Stop.IsCancellationRequested) await RunAsync(job, stop);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (Exception ex) { logger.LogWarning(ex, "Preparing study tools in {Course} failed", job.CoursePath); }
            finally
            {
                _jobs.TryRemove(job.CoursePath, out _);
                _status.TryRemove(job.CoursePath, out _);
                job.Stop.Dispose();
                Changed?.Invoke(job.CoursePath);
            }
        }
    }

    private async Task RunAsync(Job job, CancellationToken appStop)
    {
        if (library.GetCourseByFolder(job.CoursePath) is not { } course) return;
        var lessons = (job.LessonPath is null ? course.AllLessons : course.AllLessons.Where(l => l.RelativePath == job.LessonPath))
            .Where(ai.HasLessonText).ToList();
        var until = DateTime.Now + job.Duration;
        using var run = CancellationTokenSource.CreateLinkedTokenSource(appStop, job.Stop.Token);
        run.CancelAfter(job.Duration);
        var done = 0;
        var written = 0;
        var skipped = 0;
        var lessonTitle = job.LessonPath is null ? null : lessons.FirstOrDefault()?.Title;
        void Report()
        {
            _status[job.CoursePath] = new Progress(done, lessons.Count, true, lessonTitle, until);
            Changed?.Invoke(job.CoursePath);
        }
        Report();
        try
        {
            // Search by meaning first, so the course's first question is quick.
            if (job.LessonPath is null) await ai.IndexCourseAsync(course, run.Token);
            foreach (var lesson in lessons)
            {
                if (!await ai.IsEnabledAsync()) return;
                foreach (var kind in Kinds)
                {
                    if (_skipped.ContainsKey(lesson.RelativePath + "|" + kind)) continue;
                    // Someone is waiting for an answer: let them go first.
                    while (ai.ActiveChats > 0) await Task.Delay(TimeSpan.FromSeconds(2), run.Token);
                    using var item = CancellationTokenSource.CreateLinkedTokenSource(run.Token);
                    item.CancelAfter(ItemLimit);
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
                            case "summary": await ai.SummaryAsync(lesson, item.Token); break;
                            case "quiz": await ai.QuizAsync(lesson, item.Token); break;
                            default: await ai.FlashcardsAsync(lesson, item.Token); break;
                        }
                        written++;
                    }
                    catch (HttpRequestException ex) when (!run.IsCancellationRequested)
                    {
                        // The AI server can't be reached: stop instead of failing every lesson.
                        logger.LogWarning("Stopped preparing {Course}: the AI server can't be reached ({Error})", course.Title, ex.Message);
                        return;
                    }
                    catch (Exception ex) when (!run.IsCancellationRequested)
                    {
                        // Too slow, or unusable JSON from a small model: skip this one; it can still be asked for by hand.
                        _skipped[lesson.RelativePath + "|" + kind] = 0;
                        skipped++;
                        var why = ex is OperationCanceledException ? $"took longer than {ItemLimit.TotalMinutes:0} minutes" : ex.Message;
                        logger.LogInformation("Skipped the {Kind} of {Lesson}: {Error}", kind, lesson.Title, why);
                    }
                }
                done++;
                Report();
            }
        }
        catch (OperationCanceledException) when (!appStop.IsCancellationRequested)
        {
            logger.LogInformation("Stopped preparing {Course}: {Why}", course.Title, job.Stop.IsCancellationRequested ? "stopped by hand" : "time is up");
        }
        finally
        {
            if (written + skipped > 0)
                logger.LogInformation("Prepared {Count} study tools in {Course} ({Done} of {Total} lessons, {Skipped} skipped)",
                    written, course.Title, done, lessons.Count, skipped);
        }
    }
}
