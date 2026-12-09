using System.Net.Http.Headers;
using PolskiYol.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

[assembly: WebApplicationFactoryContentRoot(
    "api, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null",
    "../../../../api", "Program.cs", "0")]

public sealed class ApiFixture : IAsyncLifetime
{
    public const string Password = "Integration_2026!";
    public const string AdminEmail = "admin@example.test";

    private readonly SaveGate<Payment> _paymentGate = new(EntityState.Added);
    private readonly SaveGate<Payment> _completionGate = new(EntityState.Modified);
    private readonly SaveGate<FeedPost> _feedDeleteGate = new(EntityState.Deleted);
    private readonly string _connectionString =
        Environment.GetEnvironmentVariable("ConnectionStrings__DefaultConnection")
        ?? throw new InvalidOperationException("Configure ConnectionStrings__DefaultConnection for integration tests.");

    private readonly string _apiDatabaseName = $"PolskiYolApi_{Guid.NewGuid():N}";
    private WebApplicationFactory<Program>? _factory;

    public async Task InitializeAsync()
    {
        await using (var database = CreateDatabase(_apiDatabaseName))
        {
            await database.Database.MigrateAsync();
            Environment.SetEnvironmentVariable(
                "ConnectionStrings__DefaultConnection", database.Database.GetConnectionString());
        }

        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("IntegrationTests");
            builder.ConfigureServices(services =>
                services.AddDbContext<AppDbContext>(options => options.AddInterceptors(_paymentGate, _completionGate, _feedDeleteGate)));
        });

        using var scope = _factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var admin = new ApplicationUser { UserName = AdminEmail, Email = AdminEmail };

        Assert.True((await users.CreateAsync(admin, Password)).Succeeded);
        Assert.True((await users.AddToRoleAsync(admin, "Admin")).Succeeded);
    }

    public HttpClient CreateClient(bool handleCookies = true) =>
        _factory!.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false,
            HandleCookies = handleCookies
        });

    public async Task AuthenticateAsync(HttpClient client, string email)
    {
        using var scope = _factory!.Services.CreateScope();
        var services = scope.ServiceProvider;
        var users = services.GetRequiredService<UserManager<ApplicationUser>>();
        var user = (await users.FindByEmailAsync(email))!;
        var roles = await users.GetRolesAsync(user);
        var token = services.GetRequiredService<IJwtService>()
            .GenerateAccessToken(user, roles, DateTime.UtcNow.AddMinutes(5))!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
    }

    public AppDbContext CreateDatabase(string? temporaryName = null)
    {
        var connection = new SqlConnectionStringBuilder(_connectionString);
        if (temporaryName is not null)
            connection.InitialCatalog = temporaryName;

        return new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer(connection.ConnectionString)
            .Options);
    }

    public AppDbContext OpenApiDatabase() => CreateDatabase(_apiDatabaseName);
    public (Task Reached, TaskCompletionSource Resume) PauseNextPaymentInsert() => _paymentGate.PauseNext();
    public (Task Reached, TaskCompletionSource Resume) PauseNextPaymentCompletion() => _completionGate.PauseNext();

    public void SynchronizeNextTwoPaymentInserts() => _paymentGate.Arm();
    public void SynchronizeNextTwoFeedDeletes() => _feedDeleteGate.Arm();

    public async Task DisposeAsync()
    {
        Environment.SetEnvironmentVariable("ConnectionStrings__DefaultConnection", _connectionString);
        if (_factory is not null)
            await _factory.DisposeAsync();

        await using var database = CreateDatabase(_apiDatabaseName);
        await database.Database.EnsureDeletedAsync();
    }

    private sealed class SaveGate<TEntity>(EntityState state) : SaveChangesInterceptor where TEntity : class
    {
        private TaskCompletionSource? _ready;
        private int _arrivals;
        private TaskCompletionSource? _paused;
        private TaskCompletionSource? _resume;

        public (Task Reached, TaskCompletionSource Resume) PauseNext()
        {
            var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _resume = resume;
            _paused = paused;
            return (paused.Task, resume);
        }

        public void Arm()
        {
            _arrivals = 0;
            _ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if ((_ready is null && _paused is null) || eventData.Context is null ||
                !eventData.Context.ChangeTracker.Entries<TEntity>().Any(e => e.State == state))
                return result;

            var paused = Interlocked.Exchange(ref _paused, null);
            if (paused is not null)
            {
                paused.SetResult();
                await _resume!.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
                return result;
            }

            var ready = _ready;
            if (ready is null)
                return result;

            if (Interlocked.Increment(ref _arrivals) == 2)
            {
                _ready = null;
                ready.SetResult();
            }

            await ready.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
            return result;
        }
    }
}
