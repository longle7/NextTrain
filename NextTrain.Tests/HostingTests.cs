using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NextTrain.Api.Data;

namespace NextTrain.Tests;

/// <summary>
/// What a host and the iPhone app need from the API: a health probe, and CORS for the app's origin.
/// </summary>
public class HostingTests : IDisposable
{
    private readonly WebApplicationFactory<Program> _factory = TestDb.Api();

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task Health_IsHealthy_WhenTheDatabaseIsReachable()
    {
        using var client = _factory.CreateClient();

        var response = await client.GetAsync("/health");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Healthy", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public void Startup_SwitchesAWalDatabaseToTheRollbackJournal()
    {
        // Production's file was created by EF in WAL mode, which two replicas can't share over the Azure Files share.
        Assert.Equal("wal", JournalMode("PRAGMA journal_mode = WAL;"));

        using var client = _factory.CreateClient(); // starts the API

        Assert.Equal("delete", JournalMode("PRAGMA journal_mode;"));
    }

    [Fact]
    public void Startup_IsNotHeldUp_ByAMigrationLockLeftBehindByAKilledStart()
    {
        // EF's migration lock on SQLite is a row that only Migrate deletes, and EF waits for it forever. In its own file,
        // so a failure can't leave the shared test database locked for every test after it.
        var file = Path.Combine(Path.GetTempPath(), $"nexttrain-lock-{Guid.NewGuid():N}.db");
        var connectionString = $"Data Source={file};Pooling=False";
        using (var db = new NextTrainDbContext(new DbContextOptionsBuilder<NextTrainDbContext>().UseSqlite(connectionString).Options))
        {
            db.Database.Migrate(); // creates the lock table, and leaves it empty
            db.Database.ExecuteSqlRaw("""INSERT INTO "__EFMigrationsLock" VALUES (1, '2026-12-24 07:00:00+00:00');""");
        }

        bool started;
        using (var factory = TestDb.Api(b => b.UseSetting("ConnectionStrings:Sqlite", connectionString)))
            started = Task.Run(() => factory.CreateClient().Dispose()).Wait(TimeSpan.FromSeconds(30));

        Assert.True(started, "The API was still waiting for the migration lock after 30 seconds.");
        File.Delete(file); // left behind when the test fails: the stuck start still has it open
    }

    private static string JournalMode(string pragma)
    {
        using var connection = new SqliteConnection(TestDb.ConnectionString + ";Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = pragma;
        return (string)command.ExecuteScalar()!;
    }

    [Fact]
    public async Task Responses_AreCompressed_WhenTheClientAcceptsIt()
    {
        using var client = _factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/health");
        request.Headers.Add("Accept-Encoding", "br, gzip");

        var response = await client.SendAsync(request);

        Assert.Equal("br", Assert.Single(response.Content.Headers.ContentEncoding));
    }

    [Fact]
    public async Task UnknownPath_Returns404ProblemJson()
    {
        using var client = _factory.CreateClient();

        var response = await client.GetAsync("/nope");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    [Theory]
    [InlineData("capacitor://localhost", true)] // the iPhone app
    [InlineData("https://evil.example", false)]
    public async Task Cors_AllowsOnlyConfiguredOrigins_IncludingTheUserIdHeader(string origin, bool allowed)
    {
        using var client = _factory.CreateClient();
        using var preflight = new HttpRequestMessage(HttpMethod.Options, "/commutes");
        preflight.Headers.Add("Origin", origin);
        preflight.Headers.Add("Access-Control-Request-Method", "POST");
        preflight.Headers.Add("Access-Control-Request-Headers", "content-type,x-user-id");

        var response = await client.SendAsync(preflight);

        Assert.Equal(allowed, response.Headers.TryGetValues("Access-Control-Allow-Origin", out var values) && values.Single() == origin);
        // The browser keeps the answer 10 minutes (Safari's longest) instead of 5 seconds, less than a poll apart.
        if (allowed) Assert.Equal("600", response.Headers.GetValues("Access-Control-Max-Age").Single());
    }
}
