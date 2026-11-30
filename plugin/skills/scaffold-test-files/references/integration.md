# Integration Test Rules — Clean DI with In-Memory Infrastructure

## Principle
Integration tests verify that real services work together through the DI container. Use in-memory replacements for infrastructure (database, message bus) but real implementations for application services.

**IMPORTANT:** Adapt lifecycle patterns to the detected test framework. Do NOT mix frameworks.

## DI Setup
- Build a real `ServiceCollection` matching the application's DI composition root
- Register real application services (the same `AddXxx()` extensions used in `Program.cs` or `Startup.cs`)
- Replace infrastructure with in-memory implementations:
  - **EF Core DbContext** → SQLite in-memory: open a `SqliteConnection("DataSource=:memory:")`, `UseSqlite(connection)`, then `EnsureCreated()`. Not `UseInMemoryDatabase`: it ignores constraints, foreign keys and transactions, so tests pass that fail against a real database
  - **HTTP clients** → mock `HttpMessageHandler` or use `WebApplicationFactory`
  - **External APIs** → mock the interface
- Build the `ServiceProvider`, create a scope, and resolve the class under test **by the type it is registered as** (`IExampleService`, not `ExampleService`, when registered as `AddScoped<IExampleService, ExampleService>()`)

Packages: `Microsoft.EntityFrameworkCore.Sqlite` (and `Microsoft.AspNetCore.Mvc.Testing` for `WebApplicationFactory`).

## In-Memory Database Pattern

### NUnit
```csharp
[TestFixture]
public class ExampleServiceIntegrationTests
{
    private SqliteConnection _connection;
    private ServiceProvider _serviceProvider;
    private IServiceScope _scope;
    private IExampleService _sut;

    [SetUp]
    public void SetUp()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open(); // the database lives as long as this connection is open

        var services = new ServiceCollection();
        services.AddScoped<IExampleService, ExampleService>();
        services.AddScoped<IRepository, Repository>();
        services.AddDbContext<AppDbContext>(options => options.UseSqlite(_connection));

        var externalApiMock = new Mock<IExternalApiClient>();
        services.AddSingleton(externalApiMock.Object);

        _serviceProvider = services.BuildServiceProvider();
        _scope = _serviceProvider.CreateScope();
        _scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.EnsureCreated();
        _sut = _scope.ServiceProvider.GetRequiredService<IExampleService>();
    }

    [TearDown]
    public void TearDown()
    {
        _scope?.Dispose();
        _serviceProvider?.Dispose();
        _connection?.Dispose();
    }
}
```

### xUnit
```csharp
public class ExampleServiceIntegrationTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly ServiceProvider _serviceProvider;
    private readonly IServiceScope _scope;
    private readonly IExampleService _sut;

    public ExampleServiceIntegrationTests()
    {
        _connection.Open(); // the database lives as long as this connection is open

        var services = new ServiceCollection();
        services.AddScoped<IExampleService, ExampleService>();
        services.AddScoped<IRepository, Repository>();
        services.AddDbContext<AppDbContext>(options => options.UseSqlite(_connection));

        var externalApiMock = new Mock<IExternalApiClient>();
        services.AddSingleton(externalApiMock.Object);

        _serviceProvider = services.BuildServiceProvider();
        _scope = _serviceProvider.CreateScope();
        _scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.EnsureCreated();
        _sut = _scope.ServiceProvider.GetRequiredService<IExampleService>();
    }

    public void Dispose()
    {
        _scope.Dispose();
        _serviceProvider.Dispose();
        _connection.Dispose();
    }
}
```

### MSTest
```csharp
[TestClass]
public class ExampleServiceIntegrationTests
{
    private SqliteConnection _connection;
    private ServiceProvider _serviceProvider;
    private IServiceScope _scope;
    private IExampleService _sut;

    [TestInitialize]
    public void SetUp()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open(); // the database lives as long as this connection is open

        var services = new ServiceCollection();
        services.AddScoped<IExampleService, ExampleService>();
        services.AddScoped<IRepository, Repository>();
        services.AddDbContext<AppDbContext>(options => options.UseSqlite(_connection));

        var externalApiMock = new Mock<IExternalApiClient>();
        services.AddSingleton(externalApiMock.Object);

        _serviceProvider = services.BuildServiceProvider();
        _scope = _serviceProvider.CreateScope();
        _scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.EnsureCreated();
        _sut = _scope.ServiceProvider.GetRequiredService<IExampleService>();
    }

    [TestCleanup]
    public void TearDown()
    {
        _scope?.Dispose();
        _serviceProvider?.Dispose();
        _connection?.Dispose();
    }
}
```

## WebApplicationFactory Pattern (for API/controller-level tests)

Replace the app's database provider in `ConfigureTestServices`, which runs after the app's own registrations. Removing only `DbContextOptions<AppDbContext>` is not enough on EF Core 9 and later: the app's provider is also kept in `IDbContextOptionsConfiguration<AppDbContext>`, and the first query fails with "Services for database providers ... have been registered". On EF Core 8, drop that line.

### NUnit
```csharp
[TestFixture]
public class ExampleControllerIntegrationTests
{
    private SqliteConnection _connection;
    private WebApplicationFactory<Program> _factory;
    private HttpClient _client;

    [SetUp]
    public void SetUp()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<DbContextOptions<AppDbContext>>();
                services.RemoveAll<IDbContextOptionsConfiguration<AppDbContext>>(); // EF Core 9+
                services.AddDbContext<AppDbContext>(options => options.UseSqlite(_connection));
            }));
        using (var scope = _factory.Services.CreateScope())
            scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.EnsureCreated();
        _client = _factory.CreateClient();
    }

    [TearDown]
    public void TearDown()
    {
        _client?.Dispose();
        _factory?.Dispose();
        _connection?.Dispose();
    }
}
```

### xUnit
```csharp
public class ExampleControllerIntegrationTests : IClassFixture<WebApplicationFactory<Program>>, IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly WebApplicationFactory<Program> _factory;
    private readonly HttpClient _client;

    public ExampleControllerIntegrationTests(WebApplicationFactory<Program> factory)
    {
        _connection.Open();
        _factory = factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<DbContextOptions<AppDbContext>>();
                services.RemoveAll<IDbContextOptionsConfiguration<AppDbContext>>(); // EF Core 9+
                services.AddDbContext<AppDbContext>(options => options.UseSqlite(_connection));
            }));
        using (var scope = _factory.Services.CreateScope())
            scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.EnsureCreated();
        _client = _factory.CreateClient();
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
        _connection.Dispose();
    }
}
```

## Rules
- Open a new SQLite in-memory connection per test, so each test gets an empty database
- Seed test data in setup or at the start of each test — never rely on shared state
- Only mock what is truly external (third-party APIs, email, SMS)
- Let real services, repositories, and validators run through the DI pipeline
- Dispose the scope, `ServiceProvider` (or factory) and connection in teardown/cleanup to prevent leaks
- Test names: `MethodName_Scenario_ExpectedOutcome`
- Assert on observable outcomes (return values, database state) not internal behavior
- If no EF Core / database dependency, just use `ServiceCollection` with real registrations
- Use the framework's lifecycle attributes — do NOT mix `[SetUp]` (NUnit) with `[TestInitialize]` (MSTest)
