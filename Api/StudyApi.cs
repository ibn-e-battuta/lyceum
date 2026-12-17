using System.Security.Claims;
using Lyceum.Data;
using Lyceum.Services;

namespace Lyceum.Api;

// ---------- response and request shapes ----------

public sealed record TagCountDto(string Tag, int Courses);
public sealed record TagsUpdate(IReadOnlyList<string> Tags);
public sealed record CollectionDto(int Id, string Name, string? Description, bool Shared, bool Mine, string Owner, IReadOnlyList<string> CourseIds);
public sealed record CollectionCreate(string Name, string? Description, bool? Shared);
public sealed record CollectionUpdate(string? Name, string? Description, bool? Shared);
public sealed record ReviewDto(string User, int Stars, string? Text, DateTime UpdatedAt, bool Mine);
public sealed record CourseReviewsDto(double? Average, int Count, IReadOnlyList<ReviewDto> Reviews);
public sealed record ReviewUpdate(int Stars, string? Text);
public sealed record QueueItemDto(int Position, string CourseId, string CourseTitle, LessonDto Lesson, DateTime AddedAt);
public sealed record QueueAdd(string? LessonId, string? CourseId);
public sealed record QueueOrder(IReadOnlyList<string> LessonIds);
public sealed record AchievementDto(string Key, string Group, string Title, string Description, string Icon, double Value, double Target, bool Unlocked, DateTime? UnlockedAt);
public sealed record PathDto(int Id, string Name, IReadOnlyList<string> CourseIds, string? NextCourseId, double Percent);
public sealed record CardDto(int Id, string CourseId, string? LessonId, string Front, string Back, DateTime Due, int Repetitions);
public sealed record CardGrade(string Grade);
public sealed record CueDto(double Start, double End, string Text);
public sealed record StudyDto(string? Summary, IReadOnlyList<QuizQuestion>? Quiz, IReadOnlyList<Flashcard>? Flashcards);
public sealed record NoteUpdate(string Text);
public sealed record DayDto(DateOnly Day, double Seconds);
public sealed record ForecastDto(string CourseId, string Title, double Percent, double RemainingSeconds, DateOnly? EstimatedFinish);
public sealed record CalendarFeedDto(string Url);

/// <summary>
/// The rest of the REST API: tags, collections, ratings, the watch-later queue, badges, learning paths,
/// flashcard reviews, transcripts, study tools, notes, stats over time and the calendar feed.
/// </summary>
public static class StudyApi
{
    public static void MapStudyApi(this RouteGroupBuilder api)
    {
        // ---------- tags ----------

        api.MapGet("/tags", async (ClaimsPrincipal p, UserService users, CourseLibrary lib, TagService tags) =>
        {
            var courses = lib.CoursesFor(await users.ScopeAsync(p.GetUserId()!.Value));
            return (await tags.CountsAsync(courses)).Select(t => new TagCountDto(t.Tag, t.Courses));
        });

        api.MapGet("/courses/{id}/tags", async (string id, ClaimsPrincipal p, UserService users, CourseLibrary lib, TagService tags) =>
            await CourseFor(id, p, users, lib) is { } c ? Results.Ok(await tags.TagsOfAsync(c)) : Results.NotFound());

        api.MapPut("/courses/{id}/tags", async (string id, TagsUpdate body, ClaimsPrincipal p, UserService users, CourseLibrary lib, TagService tags) =>
        {
            if (await CourseFor(id, p, users, lib) is not { } c) return Results.NotFound();
            await tags.SetAsync(c, body.Tags);
            return Results.Ok(await tags.TagsOfAsync(c));
        }).RequireAuthorization("Admin");

        // ---------- collections ----------

        api.MapGet("/collections", async (ClaimsPrincipal p, UserService users, CourseLibrary lib, CollectionService collections) =>
        {
            var userId = p.GetUserId()!.Value;
            var scope = await users.ScopeAsync(userId);
            return (await collections.ListAsync(userId)).Select(c => Collection(c, lib, scope));
        });

        api.MapGet("/collections/{id:int}", async (int id, ClaimsPrincipal p, UserService users, CourseLibrary lib, CollectionService collections) =>
        {
            var userId = p.GetUserId()!.Value;
            return await collections.GetAsync(userId, id) is { } c ? Results.Ok(Collection(c, lib, await users.ScopeAsync(userId))) : Results.NotFound();
        });

        api.MapPost("/collections", async (CollectionCreate body, ClaimsPrincipal p, UserService users, CourseLibrary lib, CollectionService collections) =>
        {
            var userId = p.GetUserId()!.Value;
            if (await collections.CreateAsync(userId, body.Name, body.Description, body.Shared ?? false) is not { } id)
                return Results.BadRequest(new { error = "Collections need a name." });
            var c = await collections.GetAsync(userId, id);
            return Results.Created(AppPaths.Url($"/api/v1/collections/{id}"), Collection(c!, lib, await users.ScopeAsync(userId)));
        });

        api.MapPatch("/collections/{id:int}", async (int id, CollectionUpdate body, ClaimsPrincipal p, CollectionService collections) =>
            await collections.UpdateAsync(p.GetUserId()!.Value, id, body.Name, body.Description, body.Shared) ? Results.NoContent() : Results.NotFound());

        api.MapDelete("/collections/{id:int}", async (int id, ClaimsPrincipal p, CollectionService collections) =>
            await collections.DeleteAsync(p.GetUserId()!.Value, id) ? Results.NoContent() : Results.NotFound());

        api.MapPut("/collections/{id:int}/courses/{courseId}", (int id, string courseId, ClaimsPrincipal p, UserService users, CourseLibrary lib, CollectionService collections) =>
            SetInCollection(id, courseId, true, p, users, lib, collections));

        api.MapDelete("/collections/{id:int}/courses/{courseId}", (int id, string courseId, ClaimsPrincipal p, UserService users, CourseLibrary lib, CollectionService collections) =>
            SetInCollection(id, courseId, false, p, users, lib, collections));

        // ---------- ratings & reviews ----------

        api.MapGet("/courses/{id}/reviews", async (string id, ClaimsPrincipal p, UserService users, CourseLibrary lib, CourseReviewService reviews) =>
        {
            if (await CourseFor(id, p, users, lib) is not { } c) return Results.NotFound();
            var userId = p.GetUserId()!.Value;
            var list = await reviews.ForCourseAsync(c);
            return Results.Ok(new CourseReviewsDto(list.Count == 0 ? null : Math.Round(list.Average(r => r.Stars), 1), list.Count,
                list.Select(r => new ReviewDto(r.Author, r.Stars, r.Text, r.UpdatedAt, r.UserId == userId)).ToList()));
        });

        api.MapPut("/courses/{id}/review", async (string id, ReviewUpdate body, ClaimsPrincipal p, UserService users, CourseLibrary lib, CourseReviewService reviews) =>
        {
            if (await CourseFor(id, p, users, lib) is not { } c) return Results.NotFound();
            if (body.Stars is < 1 or > 5) return Results.BadRequest(new { error = "Stars must be 1 to 5." });
            await reviews.SaveAsync(p.GetUserId()!.Value, c, body.Stars, body.Text);
            return Results.NoContent();
        });

        api.MapDelete("/courses/{id}/review", async (string id, ClaimsPrincipal p, UserService users, CourseLibrary lib, CourseReviewService reviews) =>
        {
            if (await CourseFor(id, p, users, lib) is not { } c) return Results.NotFound();
            await reviews.DeleteAsync(p.GetUserId()!.Value, c);
            return Results.NoContent();
        });

        // ---------- watch-later queue ----------

        api.MapGet("/queue", async (ClaimsPrincipal p, UserService users, QueueService queue, ProgressService progress) =>
        {
            var userId = p.GetUserId()!.Value;
            return await QueueDtos(userId, await users.ScopeAsync(userId), queue, progress);
        });

        api.MapPost("/queue", async (QueueAdd body, ClaimsPrincipal p, UserService users, CourseLibrary lib, QueueService queue, ProgressService progress) =>
        {
            var userId = p.GetUserId()!.Value;
            var scope = await users.ScopeAsync(userId);
            if (body.LessonId is { } lessonId)
            {
                if (lib.GetLesson(lessonId) is not { } lesson || lib.CourseOf(lesson) is not { } course || !CourseLibrary.CanAccess(course, scope)) return Results.NotFound();
                await queue.AddAsync(userId, course, lesson);
            }
            else if (body.CourseId is { } courseId)
            {
                // A whole course: the lessons not finished yet, in order.
                if (lib.GetCourse(courseId) is not { } course || !CourseLibrary.CanAccess(course, scope)) return Results.NotFound();
                var prog = await progress.ForCourseAsync(userId, course);
                await queue.AddAsync(userId, course, course.AllLessons.Where(l => prog.GetValueOrDefault(l.RelativePath)?.Completed != true));
            }
            else return Results.BadRequest(new { error = "Send lessonId or courseId." });
            return Results.Ok(await QueueDtos(userId, scope, queue, progress));
        });

        api.MapPut("/queue", async (QueueOrder body, ClaimsPrincipal p, UserService users, CourseLibrary lib, QueueService queue, ProgressService progress) =>
        {
            var userId = p.GetUserId()!.Value;
            var paths = body.LessonIds.Select(lib.GetLesson).OfType<Lesson>().Select(l => l.RelativePath).ToList();
            await queue.ReorderAsync(userId, paths);
            return Results.Ok(await QueueDtos(userId, await users.ScopeAsync(userId), queue, progress));
        });

        api.MapDelete("/queue/{lessonId}", async (string lessonId, ClaimsPrincipal p, CourseLibrary lib, QueueService queue) =>
        {
            if (lib.GetLesson(lessonId) is not { } lesson) return Results.NotFound();
            await queue.RemoveAsync(p.GetUserId()!.Value, lesson.RelativePath);
            return Results.NoContent();
        });

        api.MapDelete("/queue", async (ClaimsPrincipal p, QueueService queue) =>
        {
            await queue.ClearAsync(p.GetUserId()!.Value);
            return Results.NoContent();
        });

        // ---------- badges ----------

        api.MapGet("/achievements", async (ClaimsPrincipal p, AchievementService achievements) =>
            (await achievements.EvaluateAsync(p.GetUserId()!.Value)).Select(a => new AchievementDto(
                a.Def.Key, a.Def.Group, a.Def.Title, string.Format(a.Def.Description, a.Def.ShownTarget), a.Def.Icon,
                Math.Round(a.Value, 1), a.Def.Target, a.Unlocked, a.UnlockedAt)));

        // ---------- learning paths ----------

        api.MapGet("/paths", async (ClaimsPrincipal p, UserService users, CourseLibrary lib, UserDataService data, ProgressService progress) =>
        {
            var userId = p.GetUserId()!.Value;
            var scope = await users.ScopeAsync(userId);
            var stats = await progress.StatsAsync(userId, lib.CoursesFor(scope).ToList());
            return (await data.PathsAsync(userId)).Select(path =>
            {
                var courses = path.Items.OrderBy(i => i.Order).Select(i => lib.GetCourseByFolder(i.CoursePath)).OfType<Course>().Where(c => stats.ContainsKey(c.Id)).ToList();
                var done = courses.Sum(c => stats[c.Id].Completed);
                var total = courses.Sum(c => stats[c.Id].Total);
                var next = courses.FirstOrDefault(c => stats[c.Id].Completed < stats[c.Id].Total);
                return new PathDto(path.Id, path.Name, courses.Select(c => c.Id).ToList(), next?.Id, total == 0 ? 0 : Math.Round(100.0 * done / total));
            });
        });

        // ---------- flashcard reviews ----------

        api.MapGet("/review/counts", async (ClaimsPrincipal p, UserService users, ReviewService reviews) =>
        {
            var userId = p.GetUserId()!.Value;
            return await reviews.CountsAsync(userId, await users.ScopeAsync(userId));
        });

        api.MapGet("/review/due", async (string? course, int? limit, ClaimsPrincipal p, UserService users, CourseLibrary lib, ReviewService reviews) =>
        {
            var userId = p.GetUserId()!.Value;
            var coursePath = course is null ? null : lib.GetCourse(course)?.FolderName;
            var cards = await reviews.DueAsync(userId, await users.ScopeAsync(userId), coursePath, Math.Clamp(limit ?? 50, 1, 200));
            return cards.Select(c => Card(c, lib));
        });

        api.MapPost("/review/{cardId:int}", async (int cardId, CardGrade body, ClaimsPrincipal p, ReviewService reviews) =>
        {
            if (!Enum.TryParse<ReviewGrade>(body.Grade, ignoreCase: true, out var grade) || !Enum.IsDefined(grade))
                return Results.BadRequest(new { error = "Grade is again, hard, good or easy." });
            await reviews.GradeAsync(p.GetUserId()!.Value, cardId, grade);
            return Results.NoContent();
        });

        // ---------- lesson content ----------

        api.MapGet("/lessons/{id}/transcript", async (string id, string? lang, ClaimsPrincipal p, UserService users, CourseLibrary lib, TranscriptService transcripts) =>
        {
            if (await LessonFor(id, p, users, lib) is not { } x) return Results.NotFound();
            return Results.Ok(transcripts.GetCues(x.Lesson, lang).Select(c => new CueDto(c.Start, c.End, c.Text)));
        });

        api.MapGet("/lessons/{id}/study", async (string id, ClaimsPrincipal p, UserService users, CourseLibrary lib, AiService ai) =>
        {
            // Only what an admin already had the AI write: reading it never starts the AI.
            if (await LessonFor(id, p, users, lib) is not { } x) return Results.NotFound();
            return Results.Ok(new StudyDto(await ai.CachedSummaryAsync(x.Lesson), await ai.CachedQuizAsync(x.Lesson), await ai.CachedFlashcardsAsync(x.Lesson)));
        });

        // ---------- notes ----------

        api.MapGet("/notes", async (ClaimsPrincipal p, UserService users, CourseLibrary lib, UserDataService data) =>
        {
            var userId = p.GetUserId()!.Value;
            var scope = await users.ScopeAsync(userId);
            return (await data.AllNotesAsync(userId))
                .Where(n => lib.GetCourseByFolder(n.CoursePath) is { } c && CourseLibrary.CanAccess(c, scope))
                .Select(n => new NoteDto(n.Id, lib.FindByPath(n.LessonPath)?.Lesson.Id ?? "",
                    n.Kind switch { NoteKind.Bookmark => "bookmark", NoteKind.Highlight => "highlight", _ => "note" }, n.Seconds, n.Text, n.UpdatedAt));
        });

        api.MapPut("/notes/{id:int}", async (int id, NoteUpdate body, ClaimsPrincipal p, UserDataService data) =>
        {
            await data.UpdateNoteAsync(p.GetUserId()!.Value, id, body.Text ?? "");
            return Results.NoContent();
        });

        // ---------- stats over time ----------

        api.MapGet("/stats/days", async (ClaimsPrincipal p, UserService users, StatsService stats) =>
        {
            var userId = p.GetUserId()!.Value;
            return (await stats.GetAsync(userId, await users.ScopeAsync(userId))).Last30Days.Select(d => new DayDto(d.Day, d.Seconds));
        });

        api.MapGet("/stats/forecast", async (ClaimsPrincipal p, UserService users, StatsService stats) =>
        {
            var userId = p.GetUserId()!.Value;
            return (await stats.GetAsync(userId, await users.ScopeAsync(userId))).Courses
                .Where(f => f.Stats.Started && f.Stats.Completed < f.Stats.Total)
                .Select(f => new ForecastDto(f.Course.Id, f.Course.Title, f.Stats.Percent, Math.Round(f.RemainingSeconds), f.EstimatedFinish));
        });

        // ---------- calendar feed ----------

        api.MapPost("/calendar", async (ClaimsPrincipal p, HttpContext ctx, CalendarService calendar) =>
        {
            var token = await calendar.CreateTokenAsync(p.GetUserId()!.Value);
            return new CalendarFeedDto($"{ctx.Request.Scheme}://{ctx.Request.Host}{AppPaths.Base}/calendar/{token}.ics");
        });

        api.MapDelete("/calendar", async (ClaimsPrincipal p, CalendarService calendar) =>
        {
            await calendar.RevokeAsync(p.GetUserId()!.Value);
            return Results.NoContent();
        });
    }

    // ---------- helpers ----------

    private static async Task<Course?> CourseFor(string id, ClaimsPrincipal p, UserService users, CourseLibrary lib)
    {
        var course = lib.GetCourse(id);
        return course is not null && CourseLibrary.CanAccess(course, await users.ScopeAsync(p.GetUserId()!.Value)) ? course : null;
    }

    private static async Task<(Course Course, Lesson Lesson)?> LessonFor(string id, ClaimsPrincipal p, UserService users, CourseLibrary lib)
    {
        if (lib.GetLesson(id) is not { } lesson || lib.CourseOf(lesson) is not { } course) return null;
        return CourseLibrary.CanAccess(course, await users.ScopeAsync(p.GetUserId()!.Value)) ? (course, lesson) : null;
    }

    private static CollectionDto Collection(CollectionView c, CourseLibrary lib, AccessScope? scope) =>
        new(c.Id, c.Name, c.Description, c.Shared, c.Mine, c.Owner,
            c.CoursePaths.Select(lib.GetCourseByFolder).OfType<Course>().Where(x => CourseLibrary.CanAccess(x, scope)).Select(x => x.Id).ToList());

    private static async Task<IResult> SetInCollection(int id, string courseId, bool include, ClaimsPrincipal p, UserService users, CourseLibrary lib, CollectionService collections)
    {
        if (await CourseFor(courseId, p, users, lib) is not { } course) return Results.NotFound();
        return await collections.SetCourseAsync(p.GetUserId()!.Value, id, course, include) is null ? Results.NotFound() : Results.NoContent();
    }

    private static async Task<List<QueueItemDto>> QueueDtos(int userId, AccessScope? scope, QueueService queue, ProgressService progress)
    {
        var items = await queue.ListAsync(userId, scope);
        var prog = new Dictionary<string, LessonProgress>();
        foreach (var c in items.Select(i => i.Course).DistinctBy(c => c.Id))
            foreach (var kv in await progress.ForCourseAsync(userId, c)) prog[kv.Key] = kv.Value;
        return items.Select((e, i) => new QueueItemDto(i + 1, e.Course.Id, e.Course.Title, ApiEndpoints.LessonDtoOf(e.Lesson, prog), e.AddedAt)).ToList();
    }

    private static CardDto Card(ReviewCard c, CourseLibrary lib) =>
        new(c.Id, lib.GetCourseByFolder(c.CoursePath)?.Id ?? "", c.LessonPath is null ? null : lib.FindByPath(c.LessonPath)?.Lesson.Id, c.Front, c.Back, c.Due, c.Repetitions);
}
