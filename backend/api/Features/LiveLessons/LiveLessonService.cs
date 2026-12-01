using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace PolskiYol.Features.LiveLessons;

public sealed record LiveLessonStatus(string State, string Role, string Title, bool CanPreview, bool CanStart, bool CanJoin, bool CanEnd)
{
    public static LiveLessonStatus For(Lesson lesson, LiveLessonRoom? room, bool teacher, bool enabled, DateTimeOffset now)
    {
        var start = new DateTimeOffset(DateTime.SpecifyKind(lesson.StartsAt, DateTimeKind.Utc));
        var state = (enabled && lesson.LiveEnabled, room?.State) switch
        {
            (false, _) => "unavailable",
            (_, LiveRoomState.Closing) => "ending",
            (_, LiveRoomState.Starting) when room!.ClosesAt > now => "starting",
            (_, LiveRoomState.Live) when room!.ClosesAt > now => "live",
            (_, null) when now < start.AddMinutes(-10) => "scheduled",
            (_, null) when now < start.AddMinutes(lesson.DurationMinutes) => "waiting",
            _ => "ended",
        };

        return new(state, teacher ? "tutor" : "student", lesson.Topic,
            state is "waiting" or "starting" or "live", teacher && state == "waiting",
            state == "live" || teacher && state == "starting", teacher && (state is "starting" or "live"));
    }
}

public sealed class LiveLessonService(
    AppDbContext db, IEnumerable<ILiveVideoProvider> providers, IOptions<LiveLessonOptions> options,
    TimeProvider time, ILogger<LiveLessonService> logger)
{
    private DbSet<LiveLessonRoom> Rooms => db.Set<LiveLessonRoom>();
    private DbSet<LiveLessonCleanup> Cleanup => db.Set<LiveLessonCleanup>();
    public ILiveVideoProvider? Provider(string id) => providers.SingleOrDefault(p => p.Id == id && p.IsConfigured);
    public ILiveVideoProvider? Selected => options.Value.Enabled ? Provider(options.Value.Provider) : null;

    public Task<LiveLessonRoom?> GetRoomAsync(int lessonId, CancellationToken ct) =>
        Rooms.AsNoTracking().SingleOrDefaultAsync(r => r.LessonId == lessonId, ct);

    public async Task<LiveLessonRoom> StartAsync(Lesson lesson, ILiveVideoProvider provider, CancellationToken ct)
    {
        var start = new DateTimeOffset(DateTime.SpecifyKind(lesson.StartsAt, DateTimeKind.Utc));
        var room = new LiveLessonRoom
        {
            LessonId = lesson.Id, Provider = provider.Id, RoomKey = Guid.NewGuid(),
            State = LiveRoomState.Starting, ClosesAt = start.AddMinutes(lesson.DurationMinutes + 15),
        };
        Rooms.Add(room);
        try
        {
            await db.SaveChangesAsync(ct);
            return room;
        }
        catch (DbUpdateException)
        {
            db.Entry(room).State = EntityState.Detached;
            var existing = await GetRoomAsync(lesson.Id, ct);
            if (existing is null) throw;
            return existing;
        }
    }

    public async Task CloseAsync(int lessonId, CancellationToken ct)
    {
        await Rooms.Where(r => r.LessonId == lessonId && (r.State == LiveRoomState.Starting || r.State == LiveRoomState.Live))
            .ExecuteUpdateAsync(setters => setters.SetProperty(r => r.State, LiveRoomState.Closing), ct);
        await FinalizeRoomAsync(lessonId, ct);
    }

    private async Task FinalizeRoomAsync(int lessonId, CancellationToken ct)
    {
        var room = await GetRoomAsync(lessonId, ct);
        if (room?.State != LiveRoomState.Closing) return;
        if (room.SessionId is { } sessionId)
            await QueueAsync(room.LessonId, sessionId, ct);
        else
            await MarkEndedAsync(room.LessonId, null, ct);
    }

    public async Task HandleEventAsync(string provider, VideoEvent notification, CancellationToken ct)
    {
        var room = await Rooms.AsNoTracking()
            .SingleOrDefaultAsync(r => r.RoomKey == notification.RoomKey && r.Provider == provider, ct);
        if (room is null) return;
        var sessionId = notification.SessionId;
        if (!notification.Started)
        {
            await Rooms.Where(r => r.LessonId == room.LessonId &&
                (r.SessionId == sessionId || (r.State == LiveRoomState.Starting && r.SessionId == null)))
                .ExecuteUpdateAsync(setters => setters.SetProperty(r => r.State, LiveRoomState.Ended)
                    .SetProperty(r => r.SessionId, sessionId), ct);
            await Cleanup.Where(c => c.SessionId == sessionId && c.LessonId == room.LessonId).ExecuteDeleteAsync(ct);
            return;
        }

        var now = time.GetUtcNow();
        var opened = await Rooms.Where(r => r.LessonId == room.LessonId && r.State == LiveRoomState.Starting && r.ClosesAt > now)
            .ExecuteUpdateAsync(setters => setters.SetProperty(r => r.State, LiveRoomState.Live)
                .SetProperty(r => r.SessionId, sessionId), ct);
        if (opened != 0) return;
        var latest = await GetRoomAsync(room.LessonId, ct);
        if (latest?.State != LiveRoomState.Live || latest.SessionId != sessionId)
            await QueueAsync(room.LessonId, sessionId, ct);
    }

    private async Task QueueAsync(int lessonId, string sessionId, CancellationToken ct)
    {
        if (await Cleanup.AnyAsync(c => c.SessionId == sessionId, ct)) return;
        var job = new LiveLessonCleanup { LessonId = lessonId, SessionId = sessionId, RetryAt = time.GetUtcNow() };
        Cleanup.Add(job);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException)
        {
            db.Entry(job).State = EntityState.Detached;
            if (!await Cleanup.AnyAsync(c => c.SessionId == sessionId, ct)) throw;
        }
    }

    private Task<int> MarkEndedAsync(int lessonId, string? sessionId, CancellationToken ct) =>
        Rooms.Where(r => r.LessonId == lessonId && r.State == LiveRoomState.Closing && r.SessionId == sessionId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(r => r.State, LiveRoomState.Ended), ct);

    public async Task SweepAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        await Rooms.Where(r => r.ClosesAt <= now && (r.State == LiveRoomState.Starting || r.State == LiveRoomState.Live))
            .ExecuteUpdateAsync(setters => setters.SetProperty(r => r.State, LiveRoomState.Closing), ct);
        var closing = await Rooms.Where(r => r.State == LiveRoomState.Closing).Select(r => r.LessonId).ToListAsync(ct);
        foreach (var lessonId in closing)
            await FinalizeRoomAsync(lessonId, ct);
        await ProcessCleanupAsync(ct);
    }

    public async Task ProcessCleanupAsync(CancellationToken ct, int? lessonId = null)
    {
        var now = time.GetUtcNow();
        var jobs = await Cleanup.AsNoTracking().Where(c => c.RetryAt <= now && (lessonId == null || c.LessonId == lessonId))
            .OrderBy(c => c.RetryAt).Take(30).ToListAsync(ct);
        foreach (var job in jobs)
        {
            var room = await GetRoomAsync(job.LessonId, ct);
            if (room is null || Provider(room.Provider) is not { } provider) continue;
            var retryAt = now.AddMinutes(Math.Min(30, Math.Pow(2, job.Attempts)));
            var claimed = await Cleanup.Where(c => c.SessionId == job.SessionId && c.RetryAt == job.RetryAt)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.RetryAt, retryAt).SetProperty(c => c.Attempts, c => c.Attempts + 1), ct);
            if (claimed == 0) continue;
            try
            {
                await provider.EndAsync(job.SessionId, ct);
                await MarkEndedAsync(job.LessonId, job.SessionId, ct);
                await Cleanup.Where(c => c.SessionId == job.SessionId).ExecuteDeleteAsync(ct);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning("Live session provider cleanup will retry. Provider {Provider}, attempt {Attempt}.", provider.Id, job.Attempts + 1);
            }
        }
    }
}

public sealed class LiveLessonCleanupWorker(IServiceScopeFactory scopes, TimeProvider time, IEnumerable<ILiveVideoProvider> providers, ILogger<LiveLessonCleanupWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!providers.Any(provider => provider.IsConfigured)) return;
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1), time);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                using var scope = scopes.CreateScope();
                await scope.ServiceProvider.GetRequiredService<LiveLessonService>().SweepAsync(stoppingToken);
            }
            catch (Exception) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError("Live classroom cleanup sweep failed and will retry.");
            }
        }
    }
}
