using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PolskiYol.Data;
using PolskiYol.Features;
using PolskiYol.Features.LiveLessons;

[ApiController]
[Authorize(Roles = "Teacher,Student")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[Route("api/lessons")]
public sealed class LiveLessonsController(IApiData data, LiveLessonService live, TimeProvider time) : ControllerBase
{
    [HttpGet("{id:int:min(1)}/live")]
    public Task<IActionResult> Status(int id, CancellationToken ct) => HandleAsync(id, Operation.Status, ct);

    [Authorize(Roles = "Teacher")]
    [HttpPost("{id:int:min(1)}/live/start")]
    public Task<IActionResult> Start(int id, CancellationToken ct) => HandleAsync(id, Operation.Start, ct);

    [HttpPost("{id:int:min(1)}/live/join")]
    public Task<IActionResult> Join(int id, CancellationToken ct) => HandleAsync(id, Operation.Join, ct);

    [Authorize(Roles = "Teacher")]
    [HttpPost("{id:int:min(1)}/live/end")]
    public Task<IActionResult> End(int id, CancellationToken ct) => HandleAsync(id, Operation.End, ct);

    [AllowAnonymous]
    [HttpPost("live/events/{provider}")]
    [RequestSizeLimit(65536)]
    public async Task<IActionResult> Event(string provider, CancellationToken ct)
    {
        if (live.Provider(provider) is not { } adapter) return NotFound();
        using var reader = new StreamReader(Request.Body, new UTF8Encoding(false, true), false);
        string body;
        try { body = await reader.ReadToEndAsync(ct); }
        catch (DecoderFallbackException) { return BadRequest(); }
        var notification = adapter.VerifyNotification(Request.Headers, body);
        if (notification.Event is { } evt)
        {
            await live.HandleEventAsync(provider, evt, ct);
            return Ok();
        }
        return StatusCode(notification.Status, notification.Body);
    }

    private enum Operation { Status, Start, Join, End }

    private IQueryable<Lesson> Accessible(Guid userId) =>
        LessonService.GetAccessibleLessons(userId, User, data.Query<Lesson>());

    private async Task<IActionResult> HandleAsync(int id, Operation operation, CancellationToken ct)
    {
        if (!Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId)) return Unauthorized();
        var lesson = await Accessible(userId).SingleOrDefaultAsync(l => l.Id == id, ct);
        if (lesson is null) return NotFound();
        var room = await live.GetRoomAsync(id, ct);
        var selected = live.Selected;
        var teacher = User.IsInRole("Teacher");
        LiveLessonStatus State() => LiveLessonStatus.For(lesson, room, teacher, selected is not null, time.GetUtcNow());
        var state = State();

        if (operation == Operation.Status) return Ok(state);
        if (operation == Operation.End)
        {
            if (room is null) return Conflict(new { error = "The lesson has not started." });
            await live.CloseAsync(id, ct);
            await live.ProcessCleanupAsync(ct, id);
            room = await live.GetRoomAsync(id, ct);
            return Ok(LiveLessonStatus.For(lesson, room, teacher, enabled: true, time.GetUtcNow()));
        }
        if (selected is null || !lesson.LiveEnabled)
            return StatusCode(503, new { error = "Live lessons are unavailable." });
        if (operation == Operation.Start)
        {
            if (state.CanEnd) return Ok(state);
            if (!state.CanStart) return Conflict(new { error = "The lesson cannot start now." });
            room = await live.StartAsync(lesson, selected, ct);
            return Ok(State());
        }

        if (!state.CanJoin || room is null)
            return Conflict(new { error = "The lesson is not accepting joins." });
        if (live.Provider(room.Provider) is not { } provider)
            return StatusCode(503, new { error = "The video provider is unavailable." });
        var displayName = teacher
            ? await data.Query<Teacher>().Where(t => t.UserId == userId).Select(t => t.FirstName + " " + t.LastName).SingleOrDefaultAsync(ct)
            : await data.Query<Student>().Where(s => s.UserId == userId).Select(s => s.FirstName + " " + s.LastName).SingleOrDefaultAsync(ct);
        var credentials = provider.IssueCredentials(room.RoomKey, userId, displayName ?? state.Role, teacher);
        room = await live.GetRoomAsync(id, ct);
        if (!State().CanJoin || !await Accessible(userId).AnyAsync(l => l.Id == id, ct))
            return Conflict(new { error = "The lesson is no longer accepting joins." });
        return Ok(new { provider = provider.Id, credentials });
    }
}
