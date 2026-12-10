using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NextTrain.Api.Data;
using NextTrain.Api.Services;
using NextTrain.Core.Domain;
using NextTrain.Core.Services;

namespace NextTrain.Tests;

public class StationRefreshServiceTests
{
    // Counts imports; throws when told to, like MBTA being down.
    private class FakeImporter : IStationImportService
    {
        public int Imports;
        public bool Fail { get; init; }

        public Task ImportStationsAsync()
        {
            Interlocked.Increment(ref Imports);
            return Fail ? Task.FromException(new HttpRequestException("MBTA down")) : Task.CompletedTask;
        }
    }

    private static readonly DateTimeOffset Now = new(2026, 10, 10, 12, 0, 0, TimeSpan.FromHours(-4));

    private static readonly string Marker = StationRefreshService.ImportedMarker(TestDb.Open());

    // With an empty Stations table, unless `withStations`; never imported, unless `importedAgo`.
    private static (StationRefreshService Service, FakeImporter Importer) Create(string refreshHours, bool fail = false,
        bool withStations = false, TimeSpan? importedAgo = null)
    {
        using (var db = TestDb.CreateClean())
        {
            if (withStations) db.Stations.Add(new Station { MbtaStopId = "place-alfcl", Name = "Alewife", RouteId = "Red" });
            db.SaveChanges();
        }
        File.Delete(Marker);
        if (importedAgo is { } ago)
        {
            File.WriteAllBytes(Marker, []);
            File.SetLastWriteTimeUtc(Marker, (Now - ago).UtcDateTime);
        }
        var importer = new FakeImporter { Fail = fail };
        var services = new ServiceCollection()
            .AddScoped<IStationImportService>(_ => importer)
            .AddDbContext<NextTrainDbContext>(options => options.UseSqlite(TestDb.ConnectionString))
            .BuildServiceProvider();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Stations:RefreshHours"] = refreshHours })
            .Build();
        return (new StationRefreshService(services.GetRequiredService<IServiceScopeFactory>(), new FixedClock(Now), configuration,
            NullLogger<StationRefreshService>.Instance), importer);
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        for (var i = 0; i < 50 && !condition(); i++) await Task.Delay(100);
    }

    [Fact]
    public async Task ImportsOnStartup_WhenTheDatabaseIsEmpty()
    {
        var (service, importer) = Create("24");

        await service.StartAsync(CancellationToken.None);
        await WaitFor(() => File.GetLastWriteTimeUtc(Marker) == Now.UtcDateTime);
        await service.StopAsync(CancellationToken.None);

        Assert.Equal(1, importer.Imports);
        Assert.Equal(Now.UtcDateTime, File.GetLastWriteTimeUtc(Marker)); // the next wake-up knows it's done
    }

    [Fact]
    public async Task ImportsOnStartup_WhenTheLastImportIsADayOld()
    {
        var (service, importer) = Create("24", withStations: true, importedAgo: TimeSpan.FromHours(25));

        await service.StartAsync(CancellationToken.None);
        await WaitFor(() => importer.Imports > 0);
        await service.StopAsync(CancellationToken.None);

        Assert.Equal(1, importer.Imports);
    }

    [Fact]
    public async Task ImportsOnStartup_WhenStationsExistButNoImportWasRecorded()
    {
        // The first start after this change: stations from before, no marker yet.
        var (service, importer) = Create("24", withStations: true);

        await service.StartAsync(CancellationToken.None);
        await WaitFor(() => importer.Imports > 0);
        await service.StopAsync(CancellationToken.None);

        Assert.Equal(1, importer.Imports);
    }

    [Fact]
    public async Task WithARecentImport_SkipsIt()
    {
        // A wake-up from scale-to-zero (a visitor, the uptime check) an hour after the last import costs no MBTA calls.
        var (service, importer) = Create("24", withStations: true, importedAgo: TimeSpan.FromHours(1));

        await service.StartAsync(CancellationToken.None);
        await Task.Delay(500);
        await service.StopAsync(CancellationToken.None);

        Assert.Equal(0, importer.Imports);
    }

    [Fact]
    public async Task WithARecentImport_StillFillsAnEmptyDatabase()
    {
        var (service, importer) = Create("24", importedAgo: TimeSpan.FromHours(1));

        await service.StartAsync(CancellationToken.None);
        await WaitFor(() => importer.Imports > 0);
        await service.StopAsync(CancellationToken.None);

        Assert.Equal(1, importer.Imports);
    }

    [Fact]
    public async Task AFailedImport_KeepsTheServiceRunning()
    {
        var (service, importer) = Create("24", fail: true);

        await service.StartAsync(CancellationToken.None);
        await WaitFor(() => importer.Imports > 0);

        Assert.False(service.ExecuteTask!.IsCompleted); // still waiting to retry, not crashed
        Assert.False(File.Exists(Marker)); // so the next start tries again
        await service.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task ZeroHours_TurnsItOff()
    {
        var (service, importer) = Create("0");

        await service.StartAsync(CancellationToken.None);
        await Task.Delay(300);
        await service.StopAsync(CancellationToken.None);

        Assert.Equal(0, importer.Imports);
    }
}
