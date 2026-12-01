using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;

namespace PolskiYol.Features.LiveLessons;

public sealed class LiveLessonOptions
{
    public bool Enabled { get; set; }
    public string Provider { get; set; } = "zoom";
    public ZoomOptions Zoom { get; set; } = new();
}

public sealed class ZoomOptions
{
    public string SdkKey { get; set; } = "";
    public string SdkSecret { get; set; } = "";
    public string ApiKey { get; set; } = "";
    public string WebhookSecret { get; set; } = "";
}

public sealed record VideoEvent(Guid RoomKey, string SessionId, bool Started);
public sealed record VideoNotification(int Status, VideoEvent? Event = null, object? Body = null);

public interface ILiveVideoProvider
{
    string Id { get; }
    bool IsConfigured { get; }
    object IssueCredentials(Guid roomKey, Guid userId, string displayName, bool isTeacher);
    VideoNotification VerifyNotification(IHeaderDictionary headers, string body);
    Task EndAsync(string sessionId, CancellationToken ct);
}

public sealed class ZoomVideoProvider(IOptions<LiveLessonOptions> options, IHttpClientFactory factory, TimeProvider time) : ILiveVideoProvider
{
    private ZoomOptions Settings => options.Value.Zoom;
    public string Id => "zoom";
    public bool IsConfigured => new[] { Settings.SdkKey, Settings.SdkSecret, Settings.ApiKey, Settings.WebhookSecret }
        .All(value => !string.IsNullOrWhiteSpace(value));

    public object IssueCredentials(Guid roomKey, Guid userId, string displayName, bool isTeacher)
    {
        var topic = roomKey.ToString("N");
        var issuedAt = time.GetUtcNow().ToUnixTimeSeconds() - 30;
        var expires = issuedAt + 1800;
        var payload = new
        {
            app_key = Settings.SdkKey, tpc = topic, role_type = isTeacher ? 1 : 0,
            version = 1, iat = issuedAt, exp = expires, session_key = topic,
            user_key = Convert.ToHexString(Sign(Settings.SdkSecret, $"user:{topic}:{userId}"))[..32],
            cloud_recording_option = 0, cloud_recording_election = 0,
        };
        var unsigned = WebEncoders.Base64UrlEncode("{\"alg\":\"HS256\",\"typ\":\"JWT\"}"u8.ToArray())
            + "." + WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(payload));
        return new
        {
            roomKey = topic, token = unsigned + "." + WebEncoders.Base64UrlEncode(Sign(Settings.SdkSecret, unsigned)),
            displayName = displayName[..Math.Min(200, displayName.Length)],
            passcode = Convert.ToHexString(Sign(Settings.SdkSecret, "passcode:" + topic))[..10],
            expiresAt = DateTimeOffset.FromUnixTimeSeconds(expires),
        };
    }

    public VideoNotification VerifyNotification(IHeaderDictionary headers, string body)
    {
        var timestamp = headers["x-zm-request-timestamp"].ToString();
        var signature = headers["x-zm-signature"].ToString();
        var now = time.GetUtcNow().ToUnixTimeSeconds();
        if (timestamp.Length != 10 || !long.TryParse(timestamp, out var sent)
            || Math.Abs(now - sent) > 300 || signature.Length != 67
            || !signature.StartsWith("v0=", StringComparison.Ordinal))
            return new(401);
        byte[] received;
        try { received = Convert.FromHexString(signature[3..]); }
        catch (FormatException) { return new(401); }
        if (!CryptographicOperations.FixedTimeEquals(received, Sign(Settings.WebhookSecret, $"v0:{timestamp}:{body}")))
            return new(401);

        try
        {
            using var json = JsonDocument.Parse(body);
            var type = ReadString(json.RootElement, "event");
            if (type is not ("session.started" or "session.ended" or "endpoint.url_validation"))
                return new(204);
            if (!json.RootElement.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object)
                return new(400);
            if (type == "endpoint.url_validation")
            {
                var plainToken = ReadString(payload, "plainToken");
                return string.IsNullOrWhiteSpace(plainToken) ? new(400) : new(200, Body: new
                {
                    plainToken, encryptedToken = Convert.ToHexStringLower(Sign(Settings.WebhookSecret, plainToken)),
                });
            }
            if (!payload.TryGetProperty("object", out var data) || data.ValueKind != JsonValueKind.Object)
                return new(400);
            var sessionId = ReadString(data, "session_id") ?? ReadString(data, "id");
            var topic = ReadString(data, "session_key") ?? ReadString(data, "session_name");
            return Guid.TryParseExact(topic, "N", out var roomKey) && sessionId is { Length: > 0 and <= 255 }
                ? new(200, new(roomKey, sessionId, type == "session.started"))
                : new(400);
        }
        catch (JsonException) { return new(400); }
    }

    public async Task EndAsync(string sessionId, CancellationToken ct)
    {
        var escaped = Uri.EscapeDataString(sessionId);
        if (sessionId.StartsWith('/') || sessionId.Contains("//", StringComparison.Ordinal))
            escaped = Uri.EscapeDataString(escaped);
        using var request = new HttpRequestMessage(HttpMethod.Put, $"https://api.zoom.us/v2/videosdk/sessions/{escaped}/status")
        {
            Content = JsonContent.Create(new { action = "end" }),
        };
        request.Headers.Add("x-api-key", Settings.ApiKey);
        using var response = await factory.CreateClient("ZoomVideo").SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            using var error = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            if (error.RootElement.TryGetProperty("code", out var code) && code.ToString() == "3001")
                return;
        }
        response.EnsureSuccessStatusCode();
    }

    private static string? ReadString(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value)
        && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static byte[] Sign(string secret, string value) =>
        HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(value));
}
