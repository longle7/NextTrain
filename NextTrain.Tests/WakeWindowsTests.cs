using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using NextTrain.Api.Controllers;
using NextTrain.Core.Domain;

namespace NextTrain.Tests;

/// <summary>
/// GET /ops/wake-windows: the commutes of riders with delay alerts on become the cron scale rules that keep the API
/// awake only when riders need pushes.
/// </summary>
public class WakeWindowsTests : IDisposable
{
    private readonly WebApplicationFactory<Program> _factory;

    public WakeWindowsTests()
    {
        using (var db = TestDb.CreateClean())
        {
            var park = new Station { MbtaStopId = "place-pktrm", Name = "Park Street", Latitude = 42.3564, Longitude = -71.0624, RouteId = "Green-B,Red" };
            db.Stations.Add(park);
            db.UserCommutes.Add(new UserCommute { UserId = "rider-1", Station = park, RouteId = "Red", WindowStartLocal = new(7, 45, 0), WindowEndLocal = new(8, 15, 0), ActiveDays = "Mon,Tue,Wed,Thu,Fri" });
            db.PushDevices.Add(new PushDevice { UserId = "rider-1", Token = new string('a', 64) });
            // No delay alerts, so the API needn't be up before this rider opens the app.
            db.UserCommutes.Add(new UserCommute { UserId = "rider-2", Station = park, RouteId = "Red", WindowStartLocal = new(17, 0, 0), WindowEndLocal = new(18, 0, 0), ActiveDays = "Mon,Tue,Wed,Thu,Fri" });
            db.SaveChanges();
        }
        _factory = TestDb.Api(b => b.UseSetting("Ops:Token", "secret"));
    }

    public void Dispose() => _factory.Dispose();

    [Fact]
    public void From_WidensToHalfHoursWithTheLeadAndGroupsDays()
    {
        var windows = WakeWindowsController.From([
            new("Mon,Tue,Wed,Thu,Fri", new(7, 45, 0), new(8, 15, 0)), // 07:15 with the lead → 07:00-08:30
            new("Mon,Tue,Wed,Thu,Fri", new(8, 0, 0), new(9, 0, 0)),   // overlaps: one stretch, 07:00-09:00
            new("Fri", new(17, 10, 0), new(18, 0, 0)),               // 16:40 → 16:30-18:00
            new("Sun", new(0, 10, 0), new(0, 40, 0)),                // lead before midnight starts at 00:00
        ]);

        Assert.Equal(
            [
                new WakeRule("commutes-0000-0100", "0 0 * * 0", "0 1 * * 0"),
                new WakeRule("commutes-0700-0900", "0 7 * * 1,2,3,4,5", "0 9 * * 1,2,3,4,5"),
                new WakeRule("commutes-1630-1800", "30 16 * * 5", "0 18 * * 5"),
            ],
            windows.Rules);
        Assert.Equal(1 + 5 * 2 + 1.5, windows.WeeklyHours);
    }

    [Fact]
    public void From_ALateCommuteEndsAt2359()
    {
        var rule = Assert.Single(WakeWindowsController.From([new("Sat", new(23, 0, 0), new(23, 50, 0))]).Rules);
        Assert.Equal(new WakeRule("commutes-2230-2359", "30 22 * * 6", "59 23 * * 6"), rule);
    }

    [Fact]
    public void From_AnAllDayCommuteKeepsTheApiUpOnlyUntilAnHourAfterItStarts()
    {
        var rule = Assert.Single(WakeWindowsController.From([new("Sat,Sun", new(6, 0, 0), new(23, 0, 0))]).Rules);
        Assert.Equal(new WakeRule("commutes-0530-0700", "30 5 * * 0,6", "0 7 * * 0,6"), rule);
    }

    [Fact]
    public void From_NoCommutesKeepsTheApiAsleep()
    {
        var windows = WakeWindowsController.From([]);
        Assert.Empty(windows.Rules);
        Assert.Equal(0, windows.WeeklyHours);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("wrong")]
    public async Task Get_WithoutTheTokenIsNotFound(string? token)
    {
        using var client = _factory.CreateClient();
        if (token is not null) client.DefaultRequestHeaders.Add("X-Ops-Token", token);

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/ops/wake-windows")).StatusCode);
    }

    [Fact]
    public async Task Get_WithTheTokenAnswersTheRulesOfRidersWithAlertsOn()
    {
        using var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Ops-Token", "secret");

        var windows = await client.GetFromJsonAsync<WakeWindows>("/ops/wake-windows");

        Assert.Equal([new WakeRule("commutes-0700-0830", "0 7 * * 1,2,3,4,5", "30 8 * * 1,2,3,4,5")], windows!.Rules);
        Assert.Equal(7.5, windows.WeeklyHours);
    }

    [Fact]
    public async Task Get_IsNotFoundWhenNoTokenIsConfigured()
    {
        using var factory = TestDb.Api();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Ops-Token", "");

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/ops/wake-windows")).StatusCode);
    }
}
