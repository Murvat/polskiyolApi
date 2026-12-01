using System.ComponentModel.DataAnnotations;

namespace PolskiYol.Features.LiveLessons;

public enum LiveRoomState { Starting, Live, Closing, Ended }

public sealed class LiveLessonRoom
{
    [Key]
    public int LessonId { get; init; }
    [MaxLength(30)]
    public required string Provider { get; init; }
    public Guid RoomKey { get; init; }
    public LiveRoomState State { get; set; }
    public DateTimeOffset ClosesAt { get; init; }
    [MaxLength(255)]
    public string? SessionId { get; set; }
}

public sealed class LiveLessonCleanup
{
    [Key]
    [MaxLength(255)]
    public required string SessionId { get; init; }
    public int LessonId { get; init; }
    public DateTimeOffset RetryAt { get; set; }
    public int Attempts { get; set; }
}
