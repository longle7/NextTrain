using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NextTrain.Api.Data;

// All tests in a run share one SQLite test database, so run them one at a time.
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace NextTrain.Tests;

/// <summary>
/// A SQLite test database file in the temp folder, like production's one file; override with NEXTTRAIN_TEST_DB.
/// </summary>
public static class TestDb
{
    // One file per checkout: every clone or worktree used to share temp/nexttrain-tests.db, so two test runs at once
    // wiped each other's rows mid-test. Named after the build folder, so a checkout keeps reusing its own file.
    // Temp, not bin/: SQLite next to a OneDrive-synced checkout gets locked by the sync client.
    public static readonly string ConnectionString =
        Environment.GetEnvironmentVariable("NEXTTRAIN_TEST_DB")
        ?? $"Data Source={Path.Combine(Path.GetTempPath(), $"nexttrain-tests-{CheckoutId()}.db")}";

    private static string CheckoutId() =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(AppContext.BaseDirectory)))[..8].ToLowerInvariant();

    /// <summary>The API on the test database, with the startup station import off; `more` adds a test's own setup.</summary>
    public static WebApplicationFactory<Program> Api(Action<IWebHostBuilder>? more = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("ConnectionStrings:Sqlite", ConnectionString).UseSetting("Stations:RefreshHours", "0");
            more?.Invoke(b);
        });

    public static NextTrainDbContext Open() =>
        new(new DbContextOptionsBuilder<NextTrainDbContext>().UseSqlite(ConnectionString).Options);

    /// <summary>Migrates the test database and deletes all stations and user data.</summary>
    public static NextTrainDbContext CreateClean()
    {
        var db = Open();
        db.Database.Migrate();
        db.UserCommutes.ExecuteDelete(); // FK to Stations, delete first
        db.PushDevices.ExecuteDelete();
        db.SentNotifications.ExecuteDelete();
        db.LiveActivityTokens.ExecuteDelete();
        db.Stations.ExecuteDelete();
        return db;
    }
}

/// <summary>A clock stopped at `now`, for the API's TimeProvider.</summary>
public class FixedClock(DateTimeOffset now) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => now.ToUniversalTime();
}

/// <summary>Collects what the API logs at Warning and above (production's level), to check what gets written.</summary>
public sealed class CapturingLogger(ConcurrentQueue<string> lines) : ILogger, ILoggerProvider
{
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        lines.Enqueue(formatter(state, exception));
    public ILogger CreateLogger(string categoryName) => this;
    public void Dispose() { }
}
