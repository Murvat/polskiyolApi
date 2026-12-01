using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;
using PolskiYol.Features.LiveLessons;
using Xunit;

namespace PolskiYol.Tests.Unit;

public sealed class LiveLessonTests
{
    private static readonly DateTimeOffset StartTime = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid RoomKey = Guid.NewGuid();
    private const string Secret = "local-test-secret";

    [Fact]
    public void OnlyTheTeacherCanStartAndStudentsWaitForTheProvider()
    {
        var lesson = new Lesson { Topic = "Polish", StartsAt = StartTime.UtcDateTime, DurationMinutes = 60, LiveEnabled = true };
        var room = new LiveLessonRoom
        {
            LessonId = 1, Provider = "zoom", RoomKey = RoomKey,
            State = LiveRoomState.Starting, ClosesAt = StartTime.AddMinutes(75),
        };
        LiveLessonStatus State(bool teacher, LiveLessonRoom? current, DateTimeOffset now) =>
            LiveLessonStatus.For(lesson, current, teacher, true, now);

        Assert.False(State(true, null, StartTime.AddMinutes(-11)).CanStart);
        Assert.True(State(true, null, StartTime.AddMinutes(-10)).CanStart);
        Assert.False(State(false, null, StartTime).CanStart);
        Assert.True(State(true, room, StartTime).CanJoin);
        Assert.False(State(false, room, StartTime).CanJoin);
        room.State = LiveRoomState.Live;
        Assert.True(State(false, room, StartTime).CanJoin);
        Assert.False(State(false, room, StartTime).CanEnd);
        Assert.False(State(false, room, room.ClosesAt).CanJoin);
        room.State = LiveRoomState.Closing;
        Assert.False(State(true, room, StartTime).CanJoin);
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public void IssuesSignedCredentialsWithServerRoleAndScopedTopic(bool teacher, int expectedRole)
    {
        var credentials = JsonSerializer.SerializeToElement(Provider().IssueCredentials(RoomKey, Guid.NewGuid(), "Name", teacher));
        var parts = credentials.GetProperty("token").GetString()!.Split('.');
        using var data = JsonDocument.Parse(WebEncoders.Base64UrlDecode(parts[1]));
        var claims = data.RootElement;
        Assert.Equal(expectedRole, claims.GetProperty("role_type").GetInt32());
        Assert.Equal(RoomKey.ToString("N"), claims.GetProperty("tpc").GetString());
        Assert.Equal(1800, claims.GetProperty("exp").GetInt64() - claims.GetProperty("iat").GetInt64());
        Assert.Equal(Sign(parts[0] + "." + parts[1]), WebEncoders.Base64UrlDecode(parts[2]));
    }

    [Fact]
    public void WebhookRejectsTamperingAndOldSignatures()
    {
        var body = JsonSerializer.Serialize(new
        {
            @event = "session.started",
            payload = new { @object = new { session_key = RoomKey.ToString("N"), session_id = "opaque-instance" } },
        });
        IHeaderDictionary Headers(DateTimeOffset time)
        {
            var timestamp = time.ToUnixTimeSeconds().ToString();
            return new HeaderDictionary
            {
                ["x-zm-request-timestamp"] = timestamp,
                ["x-zm-signature"] = "v0=" + Convert.ToHexString(Sign($"v0:{timestamp}:{body}")),
            };
        }

        var provider = Provider();
        Assert.Equal(new VideoEvent(RoomKey, "opaque-instance", true), provider.VerifyNotification(Headers(StartTime), body).Event);
        Assert.Equal(401, provider.VerifyNotification(Headers(StartTime), body + " ").Status);
        Assert.Equal(401, provider.VerifyNotification(Headers(StartTime.AddMinutes(-6)), body).Status);
    }

    private static ZoomVideoProvider Provider() => new(
        Options.Create(new LiveLessonOptions { Zoom = new() { SdkKey = "test-key", SdkSecret = Secret, WebhookSecret = Secret } }),
        null!, new FixedTime());

    private sealed class FixedTime : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => StartTime;
    }

    private static byte[] Sign(string message) =>
        HMACSHA256.HashData(Encoding.UTF8.GetBytes(Secret), Encoding.UTF8.GetBytes(message));
}
