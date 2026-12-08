using PolskiYol.Data;
using PolskiYol.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Authorization;
using System.Security.Claims;

[Authorize(Roles = "Teacher,Student")]
[ApiController]
[Route("api/lessons")]
public class LessonsController : ControllerBase
{
    private readonly IApiData _data;

    public LessonsController(IApiData data)
    {
        _data = data;
    }

    [HttpGet]
    public async Task<ActionResult<List<LessonResponse>>> GetLessons(
        CancellationToken cancellationToken, [FromQuery] bool all = false)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);

        if (!Guid.TryParse(userId, out Guid currentUserId))
            return Unauthorized();

        var query = GetAccessibleLessons(currentUserId);
        if (!all)
        {
            var (utcStart, utcEnd) = LessonService.GetWarsawWeekUtc(DateTime.UtcNow);
            query = query.Where(l => l.StartsAt >= utcStart && l.StartsAt < utcEnd);
        }

        var lessons = await query
            .Include(l => l.Students)
            .OrderBy(l => l.StartsAt)
            .ToListAsync(cancellationToken);

        var response = lessons
            .Select(lesson => LessonResponse.FromLesson(lesson, User.IsInRole("Teacher")))
            .ToList();

        return Ok(response);
    }

    [HttpGet("{id:int}")]
    public async Task<ActionResult<LessonResponse>> GetLesson(
        int id, CancellationToken cancellationToken)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);

        if (!Guid.TryParse(userId, out Guid currentUserId))
            return Unauthorized();

        var lesson = await GetAccessibleLessons(currentUserId)
            .Include(l => l.Students)
            .SingleOrDefaultAsync(l => l.Id == id, cancellationToken);

        if (lesson is null)
            return NotFound();

        return Ok(LessonResponse.FromLesson(lesson, User.IsInRole("Teacher")));
    }

    [Authorize(Roles = "Teacher")]
    [HttpPost]
    public async Task<ActionResult<LessonResponse>> CreateLesson(
        [FromBody] LessonAddRequest lesson,
        CancellationToken cancellationToken)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);

        if (!Guid.TryParse(userId, out Guid currentUserId))
            return Unauthorized();

        var teacher = await _data.Query<Teacher>()
            .SingleOrDefaultAsync(t => t.UserId == currentUserId,
                cancellationToken);

        if (teacher is null)
            return Forbid();

        if (lesson.StudentIds.Any(id => id <= 0))
            return BadRequest("Student IDs must be positive.");

        var studentIds = lesson.StudentIds.Distinct().ToList();

        if (lesson.LiveEnabled && (studentIds.Count > 5 || lesson.StartsAt?.Kind != DateTimeKind.Utc))
            return BadRequest("Live lessons require one to five students and a UTC start time ending in Z.");

        var students = await LessonService.EligibleStudents(_data.Query<Student>(track: true), studentIds, teacher.Id)
            .ToListAsync(cancellationToken);

        if (students.Count != studentIds.Count)
            return BadRequest(
                "One or more selected students are invalid or not assigned to you.");

        var newLesson = lesson.ToLesson(teacher.Id);

        newLesson.Students = students;

        _data.Add(newLesson);
        await _data.SaveChangesAsync(cancellationToken);

        return CreatedAtAction(
            nameof(GetLesson),
            new { id = newLesson.Id },
            LessonResponse.FromLesson(newLesson, includeRoster: true));
    }

    private IQueryable<Lesson> GetAccessibleLessons(Guid currentUserId) =>
        LessonService.GetAccessibleLessons(currentUserId, User, _data.Query<Lesson>());
}