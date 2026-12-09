using System.Net;
using System.Net.Http.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PolskiYol.Data;
using PolskiYol.Features.Realtime;
using PolskiYol.Tests.Infrastructure;
using Xunit;

namespace PolskiYol.Tests.Http;

public sealed partial class OfflineApiTests
{
    [Fact]
    public async Task MessagingPublishesOnlyToJoinedParticipantsAndRestRecoversMissedMessages()
    {
        await using var host = new MemoryApiHost();
        using var classroom = await Classroom.Create(host);
        var conversation = Assert.Single((await classroom.Student.GetFromJsonAsync<ConversationResponse[]>("/api/conversations"))!);
        var messages = $"/api/conversations/{conversation.Id}/messages";

        await using var student = ConnectHub(host, classroom.Student);
        await using var teacher = ConnectHub(host, classroom.Teacher);
        await using var outsider = ConnectHub(host, classroom.OtherTeacher);
        var studentEvents = Listen(student, "MessageCreated");
        var teacherEvents = Listen(teacher, "MessageCreated");
        var outsiderEvents = Listen(outsider, "MessageCreated");
        await Task.WhenAll(student.StartAsync(), teacher.StartAsync(), outsider.StartAsync());

        await Assert.ThrowsAsync<HubException>(() => outsider.InvokeAsync("JoinConversation", conversation.Id));
        await student.InvokeAsync("JoinConversation", conversation.Id);
        await teacher.InvokeAsync("JoinConversation", conversation.Id);

        using var first = await classroom.Student.PostAsJsonAsync(messages, new { content = "Live" });
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        await Next(studentEvents);
        await Next(teacherEvents);
        await ExpectNoEvent(outsiderEvents);

        await teacher.InvokeAsync("LeaveConversation", conversation.Id);
        await teacher.StopAsync();
        using var missed = await classroom.Student.PostAsJsonAsync(messages, new { content = "Missed" });
        Assert.Equal(HttpStatusCode.Created, missed.StatusCode);
        await teacher.StartAsync();
        await teacher.InvokeAsync("JoinConversation", conversation.Id);
        var history = await classroom.Teacher.GetFromJsonAsync<MessageResponse[]>(messages);
        Assert.Contains(history!, item => item.Content == "Missed");

        using var resumed = await classroom.Student.PostAsJsonAsync(messages, new { content = "Resumed" });
        Assert.Equal(HttpStatusCode.Created, resumed.StatusCode);
        await Next(teacherEvents);
        var latest = await classroom.Teacher.GetFromJsonAsync<MessageResponse[]>(messages + "?limit=1");
        Assert.Equal("Resumed", Assert.Single(latest!).Content);
    }

    [Fact]
    public async Task MaterialEventsFollowTheCurrentAssignmentOnAnOpenConnection()
    {
        await using var host = new MemoryApiHost();
        using var classroom = await Classroom.Create(host);
        await using var student = ConnectHub(host, classroom.Student);
        await using var outside = ConnectHub(host, classroom.OtherTeacher);
        var materials = Listen<ResourceChanged>(student, "MaterialCreated");
        var covers = Listen<ResourceChanged>(student, "MaterialCoverUpdated");
        var materialDeletes = Listen<ResourceChanged>(student, "MaterialDeleted");
        var assignment = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = student.On("TeacherAssignmentChanged", () => { assignment.TrySetResult(); });
        await Task.WhenAll(student.StartAsync(), outside.StartAsync());

        using var uploaded = await Upload(classroom.Teacher, "/api/materials", "lesson.pdf", "%PDF-1.5"u8.ToArray());
        Assert.Equal(HttpStatusCode.Created, uploaded.StatusCode);
        var material = await Read<MaterialResponse>(uploaded);
        Assert.Equal(material.Id, (await Next(materials)).Id);

        var materialPath = $"/api/materials/{material.Id}";
        using var cover = await Upload(classroom.Teacher, materialPath + "/cover", "cover.jpg", [0xff, 0xd8, 0xff]);
        Assert.Equal(HttpStatusCode.NoContent, cover.StatusCode);
        Assert.Equal(material.Id, (await Next(covers)).Id);
        using var deletedMaterial = await classroom.Teacher.DeleteAsync(materialPath);
        Assert.Equal(HttpStatusCode.NoContent, deletedMaterial.StatusCode);
        Assert.Equal(material.Id, (await Next(materialDeletes)).Id);

        await classroom.Assign(Classroom.OtherTeacherEmail);
        await assignment.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var otherMaterials = Listen<ResourceChanged>(outside, "MaterialCreated");
        using var oldClass = await Upload(classroom.Teacher, "/api/materials", "old.pdf", "%PDF-1.5"u8.ToArray());
        Assert.Equal(HttpStatusCode.Created, oldClass.StatusCode);
        await ExpectNoEvent(materials);
        await ExpectNoEvent(otherMaterials);

        using var newClass = await Upload(classroom.OtherTeacher, "/api/materials", "new.pdf", "%PDF-1.5"u8.ToArray());
        Assert.Equal(HttpStatusCode.Created, newClass.StatusCode);
        var current = await Read<MaterialResponse>(newClass);
        Assert.Equal(current.Id, (await Next(materials)).Id);
        Assert.Equal(current.Id, (await Next(otherMaterials)).Id);
    }

    [Fact]
    public async Task FailedWritesDoNotPublishAndTheHubRequiresAuthentication()
    {
        await using var host = new MemoryApiHost();
        using var classroom = await Classroom.Create(host);
        using var anonymous = host.Connect();
        using var negotiate = await anonymous.PostAsync("/hubs/messages/negotiate?negotiateVersion=1", null);
        Assert.Equal(HttpStatusCode.Unauthorized, negotiate.StatusCode);

        await using var student = ConnectHub(host, classroom.Student);
        var events = Listen(student, "MessageCreated");
        await student.StartAsync();
        var conversation = Assert.Single((await classroom.Student.GetFromJsonAsync<ConversationResponse[]>("/api/conversations"))!);
        await student.InvokeAsync("JoinConversation", conversation.Id);

        var data = Assert.IsType<MemoryApiData>(host.Services.GetRequiredService<IApiData>());
        data.FailNextSave = true;
        using var failed = await classroom.Student.PostAsJsonAsync($"/api/conversations/{conversation.Id}/messages", new { content = "Failed" });
        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        await ExpectNoEvent(events);
    }

    [Fact]
    public async Task ReassignmentDuringPublishCannotExposeMessageContent()
    {
        await using var host = new MemoryApiHost(services =>
            services.AddSingleton<HubLifetimeManager<MessagingHub>, PausedMessageDelivery>());
        using var classroom = await Classroom.Create(host);
        var conversation = Assert.Single((await classroom.Student.GetFromJsonAsync<ConversationResponse[]>("/api/conversations"))!);
        var messages = $"/api/conversations/{conversation.Id}/messages";
        var delivery = Assert.IsType<PausedMessageDelivery>(host.Services.GetRequiredService<HubLifetimeManager<MessagingHub>>());

        await using var teacher = ConnectHub(host, classroom.Teacher);
        await teacher.StartAsync();
        await teacher.InvokeAsync("JoinConversation", conversation.Id);
        var events = Listen(teacher, "MessageCreated");

        var send = classroom.Student.PostAsJsonAsync(messages, new { content = "Confidential" });
        try
        {
            var payload = await delivery.Publishing.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await classroom.Assign(Classroom.OtherTeacherEmail);
            Assert.Empty(payload);
            using var denied = await classroom.Teacher.GetAsync(messages);
            Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
            await Assert.ThrowsAsync<HubException>(() => teacher.InvokeAsync("JoinConversation", conversation.Id));
        }
        finally
        {
            delivery.Resume.TrySetResult();
        }

        using var sent = await send;
        Assert.Equal(HttpStatusCode.Created, sent.StatusCode);
        await Next(events);
        var message = await Read<MessageResponse>(sent);
        using var deniedById = await classroom.Teacher.GetAsync($"{messages}/{message.Id}");
        Assert.Equal(HttpStatusCode.NotFound, deniedById.StatusCode);
    }

    private sealed class PausedMessageDelivery(ILogger<DefaultHubLifetimeManager<MessagingHub>> logger)
        : DefaultHubLifetimeManager<MessagingHub>(logger)
    {
        public TaskCompletionSource<object?[]> Publishing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task SendGroupsAsync(IReadOnlyList<string> groupNames, string methodName,
            object?[] args, CancellationToken cancellationToken = default)
        {
            if (methodName == "MessageCreated")
            {
                Publishing.TrySetResult(args);
                await Resume.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            }

            await base.SendGroupsAsync(groupNames, methodName, args, cancellationToken);
        }
    }

    private static ChannelReader<bool> Listen(HubConnection connection, string eventName)
    {
        var events = Channel.CreateUnbounded<bool>();
        connection.On(eventName, () => { events.Writer.TryWrite(true); });
        return events.Reader;
    }

    private static HubConnection ConnectHub(MemoryApiHost host, HttpClient authenticated)
    {
        var token = authenticated.DefaultRequestHeaders.Authorization?.Parameter;
        return new HubConnectionBuilder()
            .WithUrl(new Uri("https://localhost" + MessagingHub.Route), options =>
            {
                options.Transports = HttpTransportType.LongPolling;
                options.HttpMessageHandlerFactory = _ => host.Server.CreateHandler();
                options.AccessTokenProvider = () => Task.FromResult(token);
            })
            .Build();
    }

    private static ChannelReader<T> Listen<T>(HubConnection connection, string eventName)
    {
        var events = Channel.CreateUnbounded<T>();
        connection.On<T>(eventName, value => { events.Writer.TryWrite(value); });
        return events.Reader;
    }

    private static async Task<T> Next<T>(ChannelReader<T> events)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        return await events.ReadAsync(timeout.Token);
    }

    private static async Task ExpectNoEvent<T>(ChannelReader<T> events)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => { await events.ReadAsync(timeout.Token); });
    }

}
