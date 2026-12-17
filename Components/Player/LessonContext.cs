using Lyceum.Services;

namespace Lyceum.Components.Player;

/// <summary>
/// What the lesson page shares with its parts (tabs, outline, player panels): the open course and lesson,
/// who is watching, and a few things only the page can do because it owns the player (seek, read the time, toast).
/// The page cascades a new one whenever the lesson changes.
/// </summary>
public sealed class LessonContext
{
    public required Course Course { get; init; }
    public required Lesson Lesson { get; init; }
    /// <summary>Every lesson of the course in order.</summary>
    public required IReadOnlyList<Lesson> Lessons { get; init; }

    public required int UserId { get; init; }
    public required bool IsAdmin { get; init; }
    public required bool IsGuest { get; init; }
    public required bool IsKid { get; init; }
    public required bool AiEnabled { get; init; }

    /// <summary>Moves the video to a moment.</summary>
    public required Func<double, Task> Seek { get; init; }
    /// <summary>Where the video is now; 0 for reading lessons or before it plays.</summary>
    public required Func<Task<double>> CurrentTime { get; init; }
    /// <summary>Pauses the video, if one is playing.</summary>
    public required Func<Task> Pause { get; init; }
    /// <summary>Shows a short message over the player.</summary>
    public required Func<string, Task> Toast { get; init; }
    /// <summary>Opens a course folder in VS Code, Rider or Finder (only on the Mac running Lyceum); returns an error or null.</summary>
    public required Func<string, ResourceFolder, Task<string?>> OpenWith { get; init; }

    public bool IsVideo => Lesson.Kind == LessonKind.Video;
    public Section? CurrentSection => Course.Sections.FirstOrDefault(s => s.Lessons.Contains(Lesson));
}

/// <summary>A note being written in the Notes tab: where it is (video seconds, or 0–1 down a page) and the passage it is about.</summary>
public sealed class NoteDraft
{
    public double At { get; set; }
    public string? Quote { get; set; }
    public string Text { get; set; } = "";
}
