using Lyceum.Data;
using Microsoft.EntityFrameworkCore;

namespace Lyceum.Services;

/// <summary>A collection as someone sees it: theirs, or one another member of the household shared.</summary>
public sealed record CollectionView(int Id, string Name, string? Description, bool Shared, bool Mine, string Owner, DateTime CreatedAt, IReadOnlyList<string> CoursePaths);

/// <summary>
/// Collections: named sets of courses ("Weekend projects", "For the kids"), unordered, unlike learning paths.
/// Private to their owner unless shared with the household; others can browse a shared one but not change it.
/// </summary>
public sealed class CollectionService(IDbContextFactory<ProgressDb> dbFactory)
{
    public const int MaxName = 80;
    public const int MaxDescription = 500;

    /// <summary>This person's collections, then the ones others shared, by name.</summary>
    public async Task<List<CollectionView>> ListAsync(int userId)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var names = await db.Users.AsNoTracking().ToDictionaryAsync(u => u.Id, u => string.IsNullOrWhiteSpace(u.DisplayName) ? u.Username : u.DisplayName!);
        var rows = await db.Collections.AsNoTracking().Include(c => c.Items)
            .Where(c => c.UserId == userId || c.Shared).ToListAsync();
        return rows
            .OrderByDescending(c => c.UserId == userId).ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .Select(c => View(c, userId, names.GetValueOrDefault(c.UserId, "?")))
            .ToList();
    }

    public async Task<CollectionView?> GetAsync(int userId, int id) => (await ListAsync(userId)).FirstOrDefault(c => c.Id == id);

    private static CollectionView View(CourseCollection c, int userId, string owner) =>
        new(c.Id, c.Name, c.Description, c.Shared, c.UserId == userId, owner, c.CreatedAt,
            c.Items.OrderBy(i => i.AddedAt).Select(i => i.CoursePath).ToList());

    private static string CleanName(string name) => name.Trim() is { Length: > MaxName } n ? n[..MaxName] : name.Trim();
    private static string? CleanDescription(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim() is { Length: > MaxDescription } t ? t[..MaxDescription] : text.Trim();

    public async Task<int?> CreateAsync(int userId, string name, string? description = null, bool shared = false)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        await using var db = await dbFactory.CreateDbContextAsync();
        var c = new CourseCollection { UserId = userId, Name = CleanName(name), Description = CleanDescription(description), Shared = shared, CreatedAt = DateTime.UtcNow };
        db.Collections.Add(c);
        await db.SaveChangesAsync();
        return c.Id;
    }

    /// <summary>Changes a collection's name, description or sharing. Only its owner can.</summary>
    public async Task<bool> UpdateAsync(int userId, int id, string? name = null, string? description = null, bool? shared = null)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var c = await db.Collections.FirstOrDefaultAsync(x => x.Id == id && x.UserId == userId);
        if (c is null) return false;
        if (!string.IsNullOrWhiteSpace(name)) c.Name = CleanName(name);
        if (description is not null) c.Description = CleanDescription(description);
        if (shared is { } s) c.Shared = s;
        await db.SaveChangesAsync();
        return true;
    }

    public async Task<bool> DeleteAsync(int userId, int id)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        return await db.Collections.Where(c => c.Id == id && c.UserId == userId).ExecuteDeleteAsync() > 0;
    }

    /// <summary>Adds or removes a course; returns whether it's in the collection afterwards, or null when the collection isn't yours.</summary>
    public async Task<bool?> SetCourseAsync(int userId, int id, Course course, bool include)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        if (!await db.Collections.AnyAsync(c => c.Id == id && c.UserId == userId)) return null;
        var existing = await db.CollectionItems.FirstOrDefaultAsync(i => i.CollectionId == id && i.CoursePath == course.FolderName);
        if (include && existing is null) db.CollectionItems.Add(new CourseCollectionItem { CollectionId = id, CoursePath = course.FolderName, AddedAt = DateTime.UtcNow });
        if (!include && existing is not null) db.CollectionItems.Remove(existing);
        await db.SaveChangesAsync();
        return include;
    }
}
