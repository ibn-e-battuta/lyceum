using Lyceum.Data;
using Microsoft.EntityFrameworkCore;

namespace Lyceum.Services;

public sealed record CourseRating(double Average, int Count);
public sealed record CourseReviewView(int UserId, string Author, int Stars, string? Text, DateTime UpdatedAt);

/// <summary>
/// Star ratings (1–5) and short reviews of courses. Everyone who can open a course sees its reviews,
/// which helps a household pick what to take next.
/// </summary>
public sealed class CourseReviewService(IDbContextFactory<ProgressDb> dbFactory)
{
    public const int MaxText = 4000;

    /// <summary>Raised after a rating changes (course path).</summary>
    public event Action<string>? Changed;

    public async Task<List<CourseReviewView>> ForCourseAsync(Course course)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var names = await db.Users.AsNoTracking().ToDictionaryAsync(u => u.Id, u => string.IsNullOrWhiteSpace(u.DisplayName) ? u.Username : u.DisplayName!);
        return (await db.CourseReviews.AsNoTracking().Where(r => r.CoursePath == course.FolderName).OrderByDescending(r => r.UpdatedAt).ToListAsync())
            .Select(r => new CourseReviewView(r.UserId, names.GetValueOrDefault(r.UserId, "?"), r.Stars, r.Text, r.UpdatedAt)).ToList();
    }

    /// <summary>Average rating and number of ratings per course path, for course cards and sorting.</summary>
    public async Task<Dictionary<string, CourseRating>> RatingsAsync()
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        return await db.CourseReviews.AsNoTracking().GroupBy(r => r.CoursePath)
            .Select(g => new { g.Key, Average = g.Average(r => (double)r.Stars), Count = g.Count() })
            .ToDictionaryAsync(x => x.Key, x => new CourseRating(Math.Round(x.Average, 1), x.Count));
    }

    /// <summary>Saves (or replaces) this person's rating of a course.</summary>
    public async Task<CourseReview?> SaveAsync(int userId, Course course, int stars, string? text)
    {
        if (stars is < 1 or > 5) return null;
        text = string.IsNullOrWhiteSpace(text) ? null : text.Trim() is { Length: > MaxText } t ? t[..MaxText] : text.Trim();
        await using var db = await dbFactory.CreateDbContextAsync();
        var row = await db.CourseReviews.FindAsync(userId, course.FolderName);
        var now = DateTime.UtcNow;
        if (row is null) db.CourseReviews.Add(row = new CourseReview { UserId = userId, CoursePath = course.FolderName, CreatedAt = now });
        row.Stars = stars;
        row.Text = text;
        row.UpdatedAt = now;
        await db.SaveChangesAsync();
        Changed?.Invoke(course.FolderName);
        return row;
    }

    /// <summary>Removes a rating: your own, or (admins) anyone's.</summary>
    public async Task DeleteAsync(int userId, Course course, int? ofUser = null, bool isAdmin = false)
    {
        var target = ofUser is { } other && isAdmin ? other : userId;
        await using var db = await dbFactory.CreateDbContextAsync();
        await db.CourseReviews.Where(r => r.UserId == target && r.CoursePath == course.FolderName).ExecuteDeleteAsync();
        Changed?.Invoke(course.FolderName);
    }

    public async Task<int> CountByUserAsync(int userId)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        return await db.CourseReviews.CountAsync(r => r.UserId == userId);
    }
}
