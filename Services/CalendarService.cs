using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Lyceum.Data;
using Microsoft.EntityFrameworkCore;

namespace Lyceum.Services;

/// <summary>
/// A personal calendar (iCal) feed that calendar apps subscribe to: a daily study session at the reminder time,
/// days with flashcards due, the estimated finish date of courses in progress, and when guest links expire.
/// The feed address carries a secret; only its hash is stored, and making a new one stops the old one.
/// </summary>
public sealed class CalendarService(IDbContextFactory<ProgressDb> dbFactory, UserService users, StatsService stats, CourseLibrary library)
{
    public const string TokenPrefix = "cal_";
    /// <summary>How many days ahead flashcard reviews are listed.</summary>
    private const int ReviewDays = 14;

    private static string Hash(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    public async Task<bool> HasFeedAsync(int userId)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        return await db.Users.AnyAsync(u => u.Id == userId && u.CalendarTokenHash != null);
    }

    /// <summary>Makes a new feed secret (the old address stops working) and returns it. It's only available now.</summary>
    public async Task<string> CreateTokenAsync(int userId)
    {
        var token = TokenPrefix + Convert.ToBase64String(RandomNumberGenerator.GetBytes(24)).Replace('+', '-').Replace('/', '_').TrimEnd('=');
        await using var db = await dbFactory.CreateDbContextAsync();
        await db.Users.Where(u => u.Id == userId).ExecuteUpdateAsync(x => x.SetProperty(u => u.CalendarTokenHash, Hash(token)));
        return token;
    }

    public async Task RevokeAsync(int userId)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        await db.Users.Where(u => u.Id == userId).ExecuteUpdateAsync(x => x.SetProperty(u => u.CalendarTokenHash, (string?)null));
    }

    /// <summary>The user a feed secret belongs to, or null.</summary>
    public async Task<int?> UserForTokenAsync(string token)
    {
        if (!token.StartsWith(TokenPrefix) || token.Length < 20) return null;
        var hash = Hash(token);
        await using var db = await dbFactory.CreateDbContextAsync();
        var id = await db.Users.Where(u => u.CalendarTokenHash == hash && !u.IsGuest).Select(u => (int?)u.Id).FirstOrDefaultAsync();
        return id;
    }

    /// <summary>The feed, as an iCalendar (RFC 5545) document.</summary>
    public async Task<string> BuildAsync(int userId, string baseUrl)
    {
        var user = await users.GetAsync(userId) ?? throw new InvalidOperationException("Unknown user");
        var scope = await users.ScopeAsync(userId);
        var ics = new IcsWriter();
        ics.Line("BEGIN:VCALENDAR");
        ics.Line("VERSION:2.0");
        ics.Line("PRODID:-//Lyceum//Study calendar//EN");
        ics.Line("CALSCALE:GREGORIAN");
        ics.Line("METHOD:PUBLISH");
        ics.Text("X-WR-CALNAME", $"Lyceum · {user.Name}");
        ics.Line("X-PUBLISHED-TTL:PT1H");
        ics.Line("REFRESH-INTERVAL;VALUE=DURATION:PT1H");
        var stamp = DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var today = DateOnly.FromDateTime(DateTime.Now);
        var host = new Uri(baseUrl).Host;

        // A daily study session: the goal's length, at the reminder time (or early evening).
        if (user.DailyGoalMinutes is int goal and > 0)
        {
            var at = TimeOnly.TryParseExact(user.ReminderTime ?? "", "HH:mm", out var t) ? t : new TimeOnly(19, 0);
            var start = today.ToDateTime(at);
            ics.Line("BEGIN:VEVENT");
            ics.Line($"UID:study-{userId}@{host}");
            ics.Line($"DTSTAMP:{stamp}");
            // Floating local time: the session is at this time wherever the calendar is.
            ics.Line($"DTSTART:{start:yyyyMMdd'T'HHmmss}");
            ics.Line($"DURATION:PT{goal}M");
            ics.Line("RRULE:FREQ=DAILY");
            ics.Text("SUMMARY", $"Study · {goal} min");
            ics.Text("DESCRIPTION", $"Your daily goal in Lyceum: {goal} minutes.");
            ics.Line($"URL:{baseUrl}");
            ics.Line("TRANSP:TRANSPARENT");
            ics.Line("END:VEVENT");
        }

        // Flashcards: one all-day event per day with cards due (overdue cards count towards today).
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var horizon = DateTime.Now.Date.AddDays(ReviewDays).ToUniversalTime();
            var due = await db.ReviewCards.AsNoTracking().Where(c => c.UserId == userId && c.Due < horizon).Select(c => new { c.Due, c.CoursePath }).ToListAsync();
            var visible = due.Where(c => library.GetCourseByFolder(c.CoursePath) is { } course && CourseLibrary.CanAccess(course, scope));
            foreach (var day in visible.GroupBy(c => Max(DateOnly.FromDateTime(c.Due.ToLocalTime()), today)).OrderBy(g => g.Key))
            {
                ics.AllDay($"review-{userId}-{day.Key:yyyyMMdd}@{host}", stamp, day.Key,
                    day.Count() == 1 ? "1 flashcard to review" : $"{day.Count()} flashcards to review", baseUrl.TrimEnd('/') + "/review");
            }

            // Guest links you made: the day they stop working.
            var links = await db.GuestLinks.AsNoTracking().Where(g => g.CreatedByUserId == userId && g.ExpiresAt > DateTime.UtcNow).ToListAsync();
            foreach (var g in links)
            {
                var course = library.GetCourseByFolder(g.CoursePath);
                ics.AllDay($"guest-{g.Id}@{host}", stamp, DateOnly.FromDateTime(g.ExpiresAt.ToLocalTime()),
                    $"Guest link ends: {g.Label} · {course?.Title ?? g.CoursePath}", course is null ? baseUrl : $"{baseUrl.TrimEnd('/')}/course/{course.Id}");
            }
        }

        // Courses in progress: when you'd finish at your current pace.
        var learning = await stats.GetAsync(userId, scope);
        foreach (var f in learning.Courses.Where(f => f.EstimatedFinish is not null))
        {
            ics.AllDay($"finish-{f.Course.Id}-{userId}@{host}", stamp, f.EstimatedFinish!.Value,
                $"Finish “{f.Course.Title}” (estimate)", $"{baseUrl.TrimEnd('/')}/course/{f.Course.Id}",
                $"At your pace of the last two weeks, {Components.Format.Long(f.RemainingSeconds)} to go.");
        }

        ics.Line("END:VCALENDAR");
        return ics.ToString();
    }

    private static DateOnly Max(DateOnly a, DateOnly b) => a > b ? a : b;

    /// <summary>Writes iCalendar lines: escaped text, CRLF endings, long lines folded at 75 octets.</summary>
    private sealed class IcsWriter
    {
        private readonly StringBuilder _sb = new();

        public void Line(string line)
        {
            var bytes = Encoding.UTF8.GetBytes(line);
            if (bytes.Length <= 75) { _sb.Append(line).Append("\r\n"); return; }
            // Fold without splitting a UTF-8 character: each continuation line starts with a space.
            var current = new StringBuilder();
            var size = 0;
            var limit = 75;
            foreach (var rune in line.EnumerateRunes())
            {
                var n = rune.Utf8SequenceLength;
                if (size + n > limit)
                {
                    _sb.Append(current).Append("\r\n ");
                    current.Clear();
                    size = 0;
                    limit = 74;
                }
                current.Append(rune.ToString());
                size += n;
            }
            _sb.Append(current).Append("\r\n");
        }

        public void Text(string name, string value) =>
            Line($"{name}:{value.Replace("\\", "\\\\").Replace(";", "\\;").Replace(",", "\\,").Replace("\r", "").Replace("\n", "\\n")}");

        public void AllDay(string uid, string stamp, DateOnly day, string summary, string url, string? description = null)
        {
            Line("BEGIN:VEVENT");
            Line($"UID:{uid}");
            Line($"DTSTAMP:{stamp}");
            Line($"DTSTART;VALUE=DATE:{day:yyyyMMdd}");
            Line($"DTEND;VALUE=DATE:{day.AddDays(1):yyyyMMdd}");
            Text("SUMMARY", summary);
            if (description is not null) Text("DESCRIPTION", description);
            Line($"URL:{url}");
            Line("TRANSP:TRANSPARENT");
            Line("END:VEVENT");
        }

        public override string ToString() => _sb.ToString();
    }
}
