using System.Data.Common;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using NextTrain.Api.Controllers;
using NextTrain.Api.Data;
using NextTrain.Core.Domain;
using NextTrain.Core.Services;
using Xunit.Abstractions;

namespace NextTrain.Tests;

/// <summary>A SQL statement EF sent, and the transaction it ran in (null: on its own, committed by itself).</summary>
public record Statement(string Sql, DbTransaction? Transaction)
{
    public bool Writes => !Sql.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase);
}

/// <summary>Every SQL statement EF sends, so a test can count a request's database round trips and commits.</summary>
public class SqlLog : DbCommandInterceptor
{
    public List<Statement> Commands { get; } = new();

    private InterceptionResult<T> Log<T>(DbCommand command, InterceptionResult<T> result)
    {
        lock (Commands) Commands.Add(new Statement(command.CommandText, command.Transaction));
        return result;
    }

    // Commits: each write on its own, plus each transaction that wrote.
    public static int Commits(List<Statement> statements) =>
        statements.Count(s => s.Writes && s.Transaction is null) +
        statements.Where(s => s.Writes && s.Transaction is not null).Select(s => s.Transaction).Distinct().Count();

    public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand c, CommandEventData e, InterceptionResult<DbDataReader> r) => Log(c, r);
    public override InterceptionResult<int> NonQueryExecuting(DbCommand c, CommandEventData e, InterceptionResult<int> r) => Log(c, r);
    public override InterceptionResult<object> ScalarExecuting(DbCommand c, CommandEventData e, InterceptionResult<object> r) => Log(c, r);
    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand c, CommandEventData e, InterceptionResult<DbDataReader> r, CancellationToken t = default) => new(Log(c, r));
    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand c, CommandEventData e, InterceptionResult<int> r, CancellationToken t = default) => new(Log(c, r));
    public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand c, CommandEventData e, InterceptionResult<object> r, CancellationToken t = default) => new(Log(c, r));
}

/// <summary>
/// How many SQL statements the busiest requests send. The database is a file on a network share, where each round trip
/// and, above all, each commit (a journal written and flushed) is slow: these lock in the counts so a change can't
/// quietly add one.
/// </summary>
public class QueryCountTests : IDisposable
{
    private readonly WebApplicationFactory<Program> _factory;
    private readonly FakeMbtaClient _mbta = new();
    private readonly SqlLog _sql = new();
    private readonly ITestOutputHelper _output;

    public QueryCountTests(ITestOutputHelper output)
    {
        _output = output;
        using (var db = TestDb.CreateClean())
        {
            db.Stations.AddRange(
                new Station { MbtaStopId = "place-pktrm", Name = "Park Street", Latitude = 42.3564, Longitude = -71.0624, RouteId = "Green-B,Red" },
                new Station { MbtaStopId = "place-gover", Name = "Government Center", Latitude = 42.3597, Longitude = -71.0592, RouteId = "Blue,Green-B" });
            db.SaveChanges();
        }
        _factory = TestDb.Api(b => b.ConfigureTestServices(services =>
        {
            services.AddSingleton<IMbtaClient>(_mbta);
            services.ConfigureDbContext<NextTrainDbContext>(o => o.AddInterceptors(_sql));
        }));
    }

    public void Dispose() => _factory.Dispose();

    private HttpClient Alice()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-User-Id", "alice");
        return client;
    }

    // The statements one request sends.
    private async Task<List<Statement>> Measure(string name, Func<Task> request)
    {
        _sql.Commands.Clear();
        await request();
        var commands = _sql.Commands.ToList();
        _output.WriteLine($"{name}: {commands.Count} statements, {SqlLog.Commits(commands)} commits");
        foreach (var sql in commands.Select(c => c.Sql.ReplaceLineEndings(" "))) _output.WriteLine("    " + sql[..Math.Min(120, sql.Length)]);
        return commands;
    }

    private async Task<int> AddCommute(HttpClient client)
    {
        var created = await client.PostAsJsonAsync("/commutes", new CommuteRequest("place-pktrm", "Red", 0, new TimeOnly(7, 45), new TimeOnly(8, 15)));
        return (await created.Content.ReadFromJsonAsync<CommuteResponse>())!.Id;
    }

    [Fact]
    public async Task Reads_SendOneStatementOrNone()
    {
        using var alice = Alice();
        var id = await AddCommute(alice);

        Assert.Single(await Measure("GET /commutes", () => alice.GetStringAsync("/commutes")));
        Assert.Single(await Measure("GET /commutes/{id}", () => alice.GetStringAsync($"/commutes/{id}")));
        await alice.GetStringAsync("/stations/place-pktrm/predictions"); // puts the station in memory
        Assert.Empty(await Measure("GET /stations/{id}/predictions (station in memory)", () => alice.GetStringAsync("/stations/place-pktrm/predictions?route=Red&direction=0")));
        await Measure("GET /stations", () => alice.GetStringAsync("/stations"));
        await Measure("GET /stations?route=Red", () => alice.GetStringAsync("/stations?route=Red"));
        await Measure("GET /bus-stops", () => alice.GetStringAsync("/bus-stops"));
        Assert.Empty(await Measure("GET /connections", () => alice.GetStringAsync("/connections?from=place-pktrm&route=Red&direction=0&via=place-gover&toRoute=Blue&toDirection=0")));
        // Both ends loaded at once; no second query for the stops to change at, as there are none (a direct ride).
        Assert.Single(await Measure("GET /trips", () => alice.GetStringAsync("/trips?from=place-pktrm:3&to=place-gover:4")));
    }

    [Fact]
    public async Task Writes_CommitOnce()
    {
        using var alice = Alice();
        var id = 0;
        await Measure("POST /commutes", async () => id = await AddCommute(alice));
        await Measure("PUT /commutes/{id}", () => alice.PutAsJsonAsync($"/commutes/{id}", new CommuteRequest("place-pktrm", "Green-B", 0, new TimeOnly(7, 45), new TimeOnly(8, 15))));
        var token = new string('a', 64);
        await Measure("PUT /me/push-token (new)", () => alice.PutAsJsonAsync("/me/push-token", new { token }));
        await Measure("PUT /me/push-token (same again)", () => alice.PutAsJsonAsync("/me/push-token", new { token }));
        var endsAt = DateTimeOffset.UtcNow.AddMinutes(30).ToUnixTimeSeconds();
        Assert.Equal(1, SqlLog.Commits(await Measure("PUT /me/live-activity", () => alice.PutAsJsonAsync("/me/live-activity", new { commuteId = id, token = new string('b', 64), endsAt }))));
        Assert.Single(await Measure("DELETE /commutes/{id}", () => alice.DeleteAsync($"/commutes/{id}")));
        Assert.Equal(1, SqlLog.Commits(await Measure("DELETE /me", () => alice.DeleteAsync("/me"))));
    }
}
