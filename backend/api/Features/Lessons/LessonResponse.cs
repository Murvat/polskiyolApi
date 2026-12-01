public class LessonResponse
{
    public int Id { get; set; }

    public string Topic { get; set; } = string.Empty;
    public int DurationMinutes { get; set; }
    public DateTime StartsAt { get; set; }
    public bool LiveEnabled { get; set; }
    public int TeacherId { get; set; }

    public static LessonResponse FromLesson(Lesson lesson)
    {
        return new LessonResponse
        {
            Id = lesson.Id,
            Topic = lesson.Topic,
            StartsAt = lesson.LiveEnabled ? DateTime.SpecifyKind(lesson.StartsAt, DateTimeKind.Utc) : lesson.StartsAt,
            LiveEnabled = lesson.LiveEnabled,
            TeacherId = lesson.TeacherId,
            DurationMinutes = lesson.DurationMinutes
        };
    }
}