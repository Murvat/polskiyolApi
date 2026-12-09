using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using PolskiYol.DTOs;
using Xunit;

public sealed class ApiTests(ApiFixture fixture) : IClassFixture<ApiFixture>
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MigrationsProduceTheCurrentConversationSchema(bool upgrade)
    {
        await using var database = fixture.CreateDatabase($"PolskiYolMigration_{Guid.NewGuid():N}");

        try
        {
            if (upgrade)
            {
                await database.Database.GetService<IMigrator>()
                    .MigrateAsync("20261116202501_AddAbsoluteSessionExpiration");
                Assert.True(await HasLegacyTeacherColumn(database));
            }

            await database.Database.MigrateAsync();

            Assert.Empty(await database.Database.GetPendingMigrationsAsync());
            Assert.False(await HasLegacyTeacherColumn(database));
        }
        finally
        {
            await database.Database.EnsureDeletedAsync();
        }
    }

    [Fact]
    public async Task LegacyMigrationPreservesProfilesAndPayments()
    {
        await using var database = fixture.CreateDatabase($"PolskiYolLegacy_{Guid.NewGuid():N}");

        try
        {
            await database.Database.GetService<IMigrator>().MigrateAsync("20261005162439_InitialCreate");
            await database.Database.ExecuteSqlRawAsync("""
                INSERT INTO Teachers (FirstName, LastName, PhoneNumber) VALUES ('Legacy', 'Teacher', '123');
                DECLARE @teacher int = SCOPE_IDENTITY();
                INSERT INTO Students (FirstName, LastName, PhoneNumber, TeacherId)
                    VALUES ('Legacy', 'Student', '456', @teacher), ('Other', 'Student', '789', @teacher);
                INSERT INTO Payments (TeacherId, StudentId, CreatedAt, [Year], [Month], ExpectedAmount, [Status])
                    SELECT @teacher, Id, '2024-02-01', 2024, 2, 100, 0 FROM Students;
                """);

            await database.Database.MigrateAsync();

            var teacher = await database.Teachers.Include(t => t.User).SingleAsync();
            var students = await database.Students.Include(s => s.User).ToListAsync();
            Assert.Equal(2, students.Count);
            Assert.Equal(3, students.Select(s => s.UserId).Append(teacher.UserId).Distinct().Count());
            Assert.Null(teacher.User.PasswordHash);
            Assert.All(students, student =>
            {
                Assert.Equal(teacher.Id, student.TeacherId);
                Assert.Null(student.User.PasswordHash);
            });
            var payments = await database.Payments.ToListAsync();
            Assert.Equal(2, payments.Count);
            Assert.All(payments, payment => Assert.Equal(new DateOnly(2024, 2, 29), payment.DueDate));
        }
        finally
        {
            await database.Database.EnsureDeletedAsync();
        }
    }

    [Fact]
    public async Task OnlyAdminsCanAssignAndOnlyCurrentParticipantsCanUseTheConversation()
    {
        using var admin = fixture.CreateClient();
        using var student = fixture.CreateClient();
        using var teacher = fixture.CreateClient();
        using var nextTeacher = fixture.CreateClient();

        await SignIn(admin, ApiFixture.AdminEmail);
        var studentEmail = await RegisterAndSignIn(student, "student");
        var teacherEmail = await RegisterAndSignIn(teacher, "teacher");
        var nextTeacherEmail = await RegisterAndSignIn(nextTeacher, "teacher");

        Assert.Null((await GetStudent(student)).TeacherId);
        Assert.Empty(await GetConversations(student));

        using var forbidden = await student.PutAsJsonAsync(
            "/api/students/teacher-assignment", new { studentEmail, teacherEmail });
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);

        await AssignTeacher(admin, studentEmail, teacherEmail);
        await AssignTeacher(admin, studentEmail, teacherEmail);
        var conversation = Assert.Single(await GetConversations(student));
        Assert.Equal(conversation.TeacherId, (await GetStudent(student)).TeacherId);
        Assert.Equal(conversation.Id, Assert.Single(await GetConversations(teacher)).Id);
        Assert.Empty(await GetConversations(nextTeacher));

        var messagesUrl = $"/api/conversations/{conversation.Id}/messages";
        using var sent = await student.PostAsJsonAsync(messagesUrl, new { content = "Hello" });
        Assert.Equal(HttpStatusCode.Created, sent.StatusCode);
        Assert.Single((await teacher.GetFromJsonAsync<MessageResponse[]>(messagesUrl))!);
        using var unrelatedRead = await nextTeacher.GetAsync(messagesUrl);
        Assert.Equal(HttpStatusCode.NotFound, unrelatedRead.StatusCode);

        await AssignTeacher(admin, studentEmail, nextTeacherEmail);

        Assert.Empty(await GetConversations(teacher));
        Assert.NotEqual(conversation.Id, Assert.Single(await GetConversations(student)).Id);
        Assert.Single(await GetConversations(nextTeacher));
        using var oldRead = await student.GetAsync(messagesUrl);
        using var oldWrite = await teacher.PostAsJsonAsync(messagesUrl, new { content = "Old conversation" });
        Assert.Equal(HttpStatusCode.NotFound, oldRead.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, oldWrite.StatusCode);

        await AssignTeacher(admin, studentEmail, teacherEmail);
        Assert.Equal(conversation.Id, Assert.Single(await GetConversations(student)).Id);
        Assert.Single((await student.GetFromJsonAsync<MessageResponse[]>(messagesUrl))!);
    }

    [Fact]
    public async Task ConcurrentMonthlyPaymentsReturnCreatedAndConflict()
    {
        using var admin = fixture.CreateClient();
        using var student = fixture.CreateClient();
        using var teacher = fixture.CreateClient();
        await SignIn(admin, ApiFixture.AdminEmail);
        var studentEmail = await RegisterAndSignIn(student, "student");
        var teacherEmail = await RegisterAndSignIn(teacher, "teacher");
        await AssignTeacher(admin, studentEmail, teacherEmail);
        var studentId = (await GetStudent(student)).Id;

        var payment = new
        {
            studentId,
            year = 2026,
            month = 11,
            expectedAmount = 100.25m,
            dueDate = new DateOnly(2026, 11, 30)
        };

        fixture.SynchronizeNextTwoPaymentInserts();
        var results = await Task.WhenAll(
            teacher.PostAsJsonAsync("/api/payments", payment),
            teacher.PostAsJsonAsync("/api/payments", payment));
        using var first = results[0];
        using var second = results[1];

        Assert.Contains(HttpStatusCode.Created, new[] { first.StatusCode, second.StatusCode });
        Assert.Contains(HttpStatusCode.Conflict, new[] { first.StatusCode, second.StatusCode });
        using var list = await teacher.GetAsync($"/api/payments?year=2026&month=11&studentId={studentId}");
        list.EnsureSuccessStatusCode();
        Assert.Single((await list.Content.ReadFromJsonAsync<PaymentResponse[]>())!);
    }

    [Fact]
    public async Task PaymentCreationKeepsTheAssignmentStableUntilCommit()
    {
        using var admin = fixture.CreateClient();
        using var student = fixture.CreateClient();
        using var teacher = fixture.CreateClient();
        using var nextTeacher = fixture.CreateClient();
        await SignIn(admin, ApiFixture.AdminEmail);
        var studentEmail = await RegisterAndSignIn(student, "student");
        var teacherEmail = await RegisterAndSignIn(teacher, "teacher");
        var nextTeacherEmail = await RegisterAndSignIn(nextTeacher, "teacher");
        await AssignTeacher(admin, studentEmail, teacherEmail);
        var studentId = (await GetStudent(student)).Id;

        var (reached, resume) = fixture.PauseNextPaymentInsert();
        var creation = teacher.PostAsJsonAsync("/api/payments", PaymentRequest(studentId, 11));
        try
        {
            await reached.WaitAsync(TimeSpan.FromSeconds(10));
            await using var database = fixture.OpenApiDatabase();
            await database.Database.OpenConnectionAsync();
            await database.Database.ExecuteSqlRawAsync("SET LOCK_TIMEOUT 500;");
            var error = await Assert.ThrowsAsync<SqlException>(() =>
                database.Students.Where(s => s.Id == studentId)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(s => s.TeacherId, (int?)null)));
            Assert.Equal(1222, error.Number);
        }
        finally
        {
            resume.TrySetResult();
        }

        using var created = await creation;
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var payment = (await created.Content.ReadFromJsonAsync<PaymentResponse>())!;
        await AssignTeacher(admin, studentEmail, nextTeacherEmail);

        using var denied = await teacher.PostAsJsonAsync("/api/payments", PaymentRequest(studentId, 12));
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        using var conflict = await nextTeacher.PostAsJsonAsync("/api/payments", PaymentRequest(studentId, 11));
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        const decimal maximumAmount = 999999999.99m;
        using var nextMonth = await nextTeacher.PostAsJsonAsync("/api/payments", PaymentRequest(studentId, 12, maximumAmount));
        Assert.Equal(HttpStatusCode.Created, nextMonth.StatusCode);
        var december = await student.GetFromJsonAsync<PaymentResponse[]>("/api/payments?year=2026&month=12");
        Assert.Equal(maximumAmount, Assert.Single(december!).ExpectedAmount);

        using var historical = await teacher.GetAsync($"/api/payments/{payment.Id}");
        using var incomingRead = await nextTeacher.GetAsync($"/api/payments/{payment.Id}");
        Assert.Equal(HttpStatusCode.OK, historical.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, incomingRead.StatusCode);
    }

    [Fact]
    public async Task ConcurrentPaymentCompletionPreservesTheFirstCommittedTimestamp()
    {
        using var admin = fixture.CreateClient();
        using var student = fixture.CreateClient();
        using var teacher = fixture.CreateClient();
        await SignIn(admin, ApiFixture.AdminEmail);
        var studentEmail = await RegisterAndSignIn(student, "student");
        var teacherEmail = await RegisterAndSignIn(teacher, "teacher");
        await AssignTeacher(admin, studentEmail, teacherEmail);

        using var created = await teacher.PostAsJsonAsync("/api/payments", PaymentRequest((await GetStudent(student)).Id, 11));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var payment = (await created.Content.ReadFromJsonAsync<PaymentResponse>())!;
        var resource = $"/api/payments/{payment.Id}";

        var (reached, resume) = fixture.PauseNextPaymentCompletion();
        var paused = teacher.PatchAsync(resource + "/paid", null);
        DateTime? firstTimestamp;
        try
        {
            await reached.WaitAsync(TimeSpan.FromSeconds(10));
            using var winner = await teacher.PatchAsync(resource + "/paid", null);
            Assert.Equal(HttpStatusCode.NoContent, winner.StatusCode);
            var first = (await teacher.GetFromJsonAsync<PaymentResponse>(resource))!;
            firstTimestamp = first.PaidAt;
            Assert.NotNull(firstTimestamp);
            Assert.Equal(DateTimeKind.Utc, firstTimestamp.Value.Kind);
        }
        finally
        {
            resume.TrySetResult();
        }

        using var loser = await paused;
        Assert.Equal(HttpStatusCode.NoContent, loser.StatusCode);
        using var retry = await teacher.PatchAsync(resource + "/paid", null);
        Assert.Equal(HttpStatusCode.NoContent, retry.StatusCode);
        Assert.Equal(firstTimestamp, (await teacher.GetFromJsonAsync<PaymentResponse>(resource))!.PaidAt);
    }

    private static object PaymentRequest(int studentId, int month, decimal expectedAmount = 100.25m) =>
        new { studentId, year = 2026, month, expectedAmount, dueDate = new DateOnly(2026, month, 20) };

    [Fact]
    public async Task RefreshRotatesTheCookieAndReuseRevokesTheReplacement()
    {
        using var client = fixture.CreateClient(handleCookies: false);
        var email = await Register(client, "student");
        using var login = await client.PostAsJsonAsync("/api/auth/login", new { email, password = ApiFixture.Password });
        login.EnsureSuccessStatusCode();

        var original = RefreshCookie(login);
        using var rotated = await Refresh(client, original);
        rotated.EnsureSuccessStatusCode();
        var replacement = RefreshCookie(rotated);
        Assert.NotEqual(original, replacement);

        using var replay = await Refresh(client, original);
        using var revoked = await Refresh(client, replacement);
        Assert.Equal(HttpStatusCode.Unauthorized, replay.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, revoked.StatusCode);
    }

    [Fact]
    public async Task FeedFiltersTranslateInSqlAndConcurrentDeletionReturnsNotFound()
    {
        using var admin = fixture.CreateClient();
        using var teacher = fixture.CreateClient();
        using var otherTeacher = fixture.CreateClient();
        using var student = fixture.CreateClient();
        var teacherEmail = await Register(teacher, "teacher");
        var otherTeacherEmail = await Register(otherTeacher, "teacher");
        var studentEmail = await Register(student, "student");
        await fixture.AuthenticateAsync(admin, ApiFixture.AdminEmail);
        await fixture.AuthenticateAsync(teacher, teacherEmail);
        await fixture.AuthenticateAsync(otherTeacher, otherTeacherEmail);
        await fixture.AuthenticateAsync(student, studentEmail);
        Assert.Empty((await student.GetFromJsonAsync<FeedPostResponse[]>("/api/feed-posts"))!);
        await AssignTeacher(admin, studentEmail, teacherEmail);

        using var first = await teacher.PostAsJsonAsync("/api/feed-posts", new { title = "Assigned", content = "Content" });
        using var second = await otherTeacher.PostAsJsonAsync("/api/feed-posts", new { title = "Other", content = "Content" });
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Created, second.StatusCode);
        var own = (await first.Content.ReadFromJsonAsync<FeedPostResponse>())!;
        var other = (await second.Content.ReadFromJsonAsync<FeedPostResponse>())!;
        var studentPosts = await student.GetFromJsonAsync<FeedPostResponse[]>("/api/feed-posts?limit=1");
        Assert.Equal(own.Id, Assert.Single(studentPosts!).Id);
        using var adminRead = await admin.GetAsync($"/api/feed-posts/{other.Id}");
        Assert.Equal(HttpStatusCode.OK, adminRead.StatusCode);
        var persistedPost = (await adminRead.Content.ReadFromJsonAsync<FeedPostResponse>())!;
        Assert.Equal(DateTimeKind.Utc, other.CreatedAt.Kind);
        Assert.Equal(DateTimeKind.Utc, persistedPost.CreatedAt.Kind);
        Assert.Equal(other.CreatedAt, persistedPost.CreatedAt);

        fixture.SynchronizeNextTwoFeedDeletes();
        var path = $"/api/feed-posts/{own.Id}";
        var deletes = await Task.WhenAll(teacher.DeleteAsync(path), teacher.DeleteAsync(path));
        using var firstDelete = deletes[0];
        using var secondDelete = deletes[1];
        var statuses = new[] { firstDelete.StatusCode, secondDelete.StatusCode };
        Assert.Contains(HttpStatusCode.NoContent, statuses);
        Assert.Contains(HttpStatusCode.NotFound, statuses);
    }

    private static Task<bool> HasLegacyTeacherColumn(AppDbContext database) =>
        database.Database.SqlQueryRaw<bool>(
            "SELECT CAST(CASE WHEN COL_LENGTH('Conversations', 'TeacherId1') IS NULL THEN 0 ELSE 1 END AS bit) AS [Value]")
            .SingleAsync();

    private static async Task<string> Register(HttpClient client, string role)
    {
        var email = $"{Guid.NewGuid():N}@example.test";
        using var response = await client.PostAsJsonAsync($"/api/auth/register/{role}", new
        {
            email,
            password = ApiFixture.Password,
            firstName = "Integration",
            lastName = "Test",
            phoneNumber = "5550100"
        });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return email;
    }

    private static async Task<string> RegisterAndSignIn(HttpClient client, string role)
    {
        var email = await Register(client, role);
        await SignIn(client, email);
        return email;
    }

    private static async Task SignIn(HttpClient client, string email)
    {
        using var response = await client.PostAsJsonAsync("/api/auth/login", new { email, password = ApiFixture.Password });
        response.EnsureSuccessStatusCode();
        var auth = await response.Content.ReadFromJsonAsync<AuthResponse>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth!.AccessToken);
    }

    private static async Task AssignTeacher(HttpClient admin, string studentEmail, string teacherEmail)
    {
        using var response = await admin.PutAsJsonAsync("/api/students/teacher-assignment", new { studentEmail, teacherEmail });
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    private static async Task<StudentResponse> GetStudent(HttpClient student) =>
        (await student.GetFromJsonAsync<StudentResponse>("/api/students/me"))!;

    private static async Task<ConversationResponse[]> GetConversations(HttpClient client) =>
        (await client.GetFromJsonAsync<ConversationResponse[]>("/api/conversations"))!;

    private static string RefreshCookie(HttpResponseMessage response) =>
        response.Headers.GetValues("Set-Cookie")
            .Single(value => value.StartsWith("refreshToken=", StringComparison.Ordinal))
            .Split(';', 2)[0];

    private static async Task<HttpResponseMessage> Refresh(HttpClient client, string cookie)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/refresh");
        request.Headers.Add("Cookie", cookie);
        return await client.SendAsync(request);
    }
}
