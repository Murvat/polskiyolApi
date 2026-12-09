using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using PolskiYol.Data;

namespace PolskiYol.Features.Realtime;

public sealed class RealtimeNotifications(
    IApiData data, IHubContext<MessagingHub, IRealtimeClient> hub, ILogger<RealtimeNotifications> logger)
{
    public Task MessageCreatedAsync(int conversationId) => PublishAsync(nameof(IRealtimeClient.MessageCreated), conversationId, async ct =>
    {
        var audience = await data.Query<Conversation>()
            .Where(c => c.Id == conversationId && c.Student.TeacherId == c.TeacherId)
            .Select(c => new { Student = c.Student.UserId, Teacher = c.Teacher.UserId })
            .SingleOrDefaultAsync(ct);

        if (audience is null)
            return;

        await hub.Clients.Groups([
            MessagingHub.ConversationGroup(conversationId, audience.Student),
            MessagingHub.ConversationGroup(conversationId, audience.Teacher)
        ]).MessageCreated();
    });

    public Task MaterialCreatedAsync(int teacherId, int materialId) =>
        NotifyClassroomAsync(teacherId, materialId, nameof(IRealtimeClient.MaterialCreated), (clients, change) => clients.MaterialCreated(change));

    public Task MaterialCoverUpdatedAsync(int teacherId, int materialId) =>
        NotifyClassroomAsync(teacherId, materialId, nameof(IRealtimeClient.MaterialCoverUpdated), (clients, change) => clients.MaterialCoverUpdated(change));

    public Task MaterialDeletedAsync(int teacherId, int materialId) =>
        NotifyClassroomAsync(teacherId, materialId, nameof(IRealtimeClient.MaterialDeleted), (clients, change) => clients.MaterialDeleted(change));

    public Task TeacherAssignmentChangedAsync(int studentId) => PublishAsync(nameof(IRealtimeClient.TeacherAssignmentChanged), studentId, async ct =>
    {
        var userId = await data.Query<Student>().Where(student => student.Id == studentId)
            .Select(student => (Guid?)student.UserId).SingleOrDefaultAsync(ct);
        if (userId.HasValue)
            await hub.Clients.User(userId.Value.ToString("D")).TeacherAssignmentChanged();
    });

    private Task NotifyClassroomAsync(
        int teacherId, int id, string eventName, Func<IRealtimeClient, ResourceChanged, Task> send) =>
        PublishAsync(eventName, id, async ct =>
        {
            var audience = await data.Query<Teacher>().Where(teacher => teacher.Id == teacherId).Select(teacher => teacher.UserId)
                .Concat(data.Query<Student>().Where(student => student.TeacherId == teacherId).Select(student => student.UserId))
                .Distinct().ToListAsync(ct);

            if (audience.Count > 0)
                await send(hub.Clients.Users(audience.Select(userId => userId.ToString("D")).ToArray()), new ResourceChanged(id));
        });

    private async Task PublishAsync(string eventName, int resourceId, Func<CancellationToken, Task> publish)
    {
        try
        {
            // These best-effort reads follow a committed write and have their own budget.
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await publish(timeout.Token);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Could not publish {RealtimeEvent} for resource {ResourceId}.", eventName, resourceId);
        }
    }
}
