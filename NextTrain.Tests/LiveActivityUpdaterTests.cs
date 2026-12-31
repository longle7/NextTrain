using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NextTrain.Api.Data;
using NextTrain.Api.Services;
using NextTrain.Core.Domain;
using NextTrain.Core.Services;

namespace NextTrain.Tests;

/// <summary>
/// LiveActivityUpdater: each round, every registered Live Activity gets its commute's next departures and worst
/// alert, or is ended when its window is over. Real SQLite; MBTA and Apple faked.
/// </summary>
public class LiveActivityUpdaterTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-10-12T08:00:00-04:00");
    private static readonly string Token = new('a', 160);
    private readonly FakeMbtaClient _mbta = new();
    private readonly FakeApns _apns = new();

    // Alice's Red Line commute from Park Street, northbound, with its Live Activity registered until `endsAt`.
    private (LiveActivityUpdater Updater, int CommuteId) Seed(DateTimeOffset endsAt)
    {
        int commuteId;
        using (var db = TestDb.CreateClean())
        {
            var commute = new UserCommute
            {
                UserId = "alice", RouteId = "Red", DirectionId = 1, ActiveDays = "Mon,Tue,Wed,Thu,Fri",
                WindowStartLocal = new TimeSpan(7, 45, 0), WindowEndLocal = new TimeSpan(8, 30, 0),
                Station = new Station { MbtaStopId = "place-pktrm", Name = "Park Street", RouteId = "Green-B,Red" },
            };
            db.UserCommutes.Add(commute);
            db.SaveChanges();
            commuteId = commute.Id;
            db.LiveActivityTokens.Add(new LiveActivityToken { UserId = "alice", CommuteId = commuteId, Token = Token, EndsAtUtc = endsAt.UtcDateTime });
            db.SaveChanges();
        }
        var services = new ServiceCollection()
            .AddDbContext<NextTrainDbContext>(options => options.UseSqlite(TestDb.ConnectionString))
            .AddSingleton<IMbtaClient>(_mbta)
            .AddHttpClient() // the keep-awake request's; never sent here, as only Container Apps sets its address
            .BuildServiceProvider();
        return (new LiveActivityUpdater(services.GetRequiredService<IServiceScopeFactory>(), _apns, NullLogger<LiveActivityUpdater>.Instance,
            services.GetRequiredService<IHttpClientFactory>()), commuteId);
    }

    private static int Tokens()
    {
        using var db = TestDb.Open();
        return db.LiveActivityTokens.Count();
    }

    [Fact]
    public async Task DuringTheWindow_SendsTheNextThreeDeparturesTheWayYouGo_AndTheWorstMajorAlert()
    {
        var (updater, _) = Seed(Now.AddMinutes(30));
        _mbta.PredictionsByStop["place-pktrm"] =
        [
            FakeMbtaClient.Prediction("Red", 1, "2026-10-12T07:58:00-04:00"), // left two minutes ago
            FakeMbtaClient.Prediction("Red", 1, "2026-10-12T08:09:00-04:00"),
            FakeMbtaClient.Prediction("Red", 1, "2026-10-12T08:03:00-04:00"),
            FakeMbtaClient.Prediction("Red", 0, "2026-10-12T08:01:00-04:00"), // the other way
            FakeMbtaClient.Prediction("Green-B", 1, "2026-10-12T08:02:00-04:00"), // another line
            FakeMbtaClient.Prediction("Red", 1, "2026-10-12T08:15:00-04:00"),
            FakeMbtaClient.Prediction("Red", 1, "2026-10-12T08:21:00-04:00"),
        ];
        _mbta.Alerts.AddRange(
        [
            new MbtaAlertDto { Id = "1", Attributes = new() { Effect = "DELAY", Severity = 4, ServiceEffect = "Red Line delay", InformedEntity = [new() { Route = "Red" }] } },
            new MbtaAlertDto { Id = "2", Attributes = new() { Effect = "STATION_ISSUE", Severity = 1, ServiceEffect = "Escalator", InformedEntity = [new() { Route = "Red" }] } },
            new MbtaAlertDto { Id = "3", Attributes = new() { Effect = "SUSPENSION", Severity = 7, ServiceEffect = "Orange Line suspension", InformedEntity = [new() { Route = "Orange" }] } },
        ]);

        Assert.Equal(1, await updater.RunOnceAsync(Now)); // still on, so the API keeps itself awake for it

        var (token, content, end) = Assert.Single(_apns.LiveActivityUpdates);
        Assert.Equal(Token, token);
        Assert.False(end);
        Assert.Equal(
            new[] { "08:03", "08:09", "08:15" },
            content.Departures.Select(t => DateTimeOffset.FromUnixTimeSeconds(t).ToOffset(TimeSpan.FromHours(-4)).ToString("HH:mm")));
        Assert.Equal("Red Line delay", content.Alert);
        Assert.Equal(DateTimeOffset.Parse("2026-10-12T08:03:00-04:00"), content.StaleAt); // redrawn when the 8:03 leaves
        Assert.Equal(Now.AddMinutes(30), content.EndsAt);
        Assert.Equal(1, Tokens()); // kept for the next minute
    }

    [Fact]
    public async Task Departures_ShareTheStationPagesMbtaCall()
    {
        var (updater, _) = Seed(Now.AddMinutes(30));

        await updater.RunOnceAsync(Now);

        // What GET /stations/place-pktrm/predictions?route=Red asks MBTA, so the app's card and this share one cached call.
        Assert.Equal(["Green-B,Red"], _mbta.PredictionRouteRequests);
    }

    [Fact]
    public async Task WhenTheWindowEndsBeforeTheNextTrain_ItGoesStaleThen()
    {
        var (updater, _) = Seed(Now.AddMinutes(2));
        _mbta.PredictionsByStop["place-pktrm"] = [FakeMbtaClient.Prediction("Red", 1, "2026-10-12T08:09:00-04:00")];

        await updater.RunOnceAsync(Now);

        Assert.Equal(Now.AddMinutes(2), Assert.Single(_apns.LiveActivityUpdates).Content.StaleAt);
    }

    [Fact]
    public async Task AfterTheWindow_EndsIt_AndForgetsTheToken()
    {
        var (updater, _) = Seed(Now.AddMinutes(-1));

        Assert.Equal(0, await updater.RunOnceAsync(Now)); // nothing left on: the API may sleep

        Assert.True(Assert.Single(_apns.LiveActivityUpdates).End);
        Assert.Equal(0, Tokens());
    }

    [Fact]
    public async Task ADeletedCommute_EndsItsLiveActivity()
    {
        var (updater, commuteId) = Seed(Now.AddMinutes(30));
        using (var db = TestDb.Open()) db.UserCommutes.Where(c => c.Id == commuteId).ExecuteDelete();

        await updater.RunOnceAsync(Now);

        Assert.True(Assert.Single(_apns.LiveActivityUpdates).End);
        Assert.Equal(0, Tokens());
    }

    [Fact]
    public async Task ATokenAppleNoLongerTakes_IsForgotten()
    {
        var (updater, _) = Seed(Now.AddMinutes(30));
        _apns.Gone.Add(Token);

        await updater.RunOnceAsync(Now);

        Assert.Equal(0, Tokens());
    }

    [Fact]
    public async Task ATokenForSomeoneElsesCommute_IsEnded_WithoutTheirTimes()
    {
        var (updater, commuteId) = Seed(Now.AddMinutes(30));
        using (var db = TestDb.Open())
        {
            db.LiveActivityTokens.Add(new LiveActivityToken { UserId = "mallory", CommuteId = commuteId, Token = new('m', 160), EndsAtUtc = Now.AddMinutes(30).UtcDateTime });
            db.SaveChanges();
        }
        _mbta.PredictionsByStop["place-pktrm"] = [FakeMbtaClient.Prediction("Red", 1, "2026-10-12T08:09:00-04:00")];

        Assert.Equal(1, await updater.RunOnceAsync(Now)); // Alice's: the one ended this round doesn't count

        var mallory = Assert.Single(_apns.LiveActivityUpdates, u => u.Token == new string('m', 160));
        Assert.True(mallory.End);
        Assert.Empty(mallory.Content.Departures);
        Assert.Equal(1, Tokens()); // only Alice's is kept
    }

    private static UserCommute ContentCommute(string route = "Red", Station? station = null) => new()
    {
        UserId = "alice", RouteId = route, DirectionId = 1,
        Station = station ?? new Station { MbtaStopId = "place-pktrm", Name = "Park Street", RouteId = "Green-B,Red" },
    };

    [Fact]
    public async Task Content_WithNoPredictions_IsEmpty_AndStaleWhenTheWindowEnds()
    {
        var content = await LiveActivityUpdater.ContentAsync(_mbta, ContentCommute(), Now.AddMinutes(20), Now);

        Assert.Empty(content.Departures);
        Assert.Null(content.Alert);
        Assert.Equal(Now.AddMinutes(20), content.StaleAt);
    }

    [Fact]
    public async Task Content_KeepsATrainBoardingForFifteenSeconds_ButGoesStaleOnTheNextOne()
    {
        _mbta.PredictionsByStop["place-pktrm"] =
        [
            FakeMbtaClient.Prediction("Red", 1, "2026-10-12T07:59:50-04:00"), // left 10 s ago: still shown as boarding
            FakeMbtaClient.Prediction("Red", 1, "2026-10-12T07:59:40-04:00"), // left 20 s ago: gone
            FakeMbtaClient.Prediction("Red", 1, "2026-10-12T08:00:00-04:00"), // leaving now
            FakeMbtaClient.Prediction("Red", 1, null),                        // no departure time
            FakeMbtaClient.Prediction("Red", 1, "2026-10-12T08:06:00-04:00"),
        ];

        var content = await LiveActivityUpdater.ContentAsync(_mbta, ContentCommute(), Now.AddMinutes(20), Now);

        Assert.Equal([Now.AddSeconds(-10).ToUnixTimeSeconds(), Now.ToUnixTimeSeconds(), Now.AddMinutes(6).ToUnixTimeSeconds()], content.Departures);
        Assert.Equal(Now.AddMinutes(6), content.StaleAt); // the first one after now
    }

    [Fact]
    public async Task Content_ForABusAtASubwayStation_UsesTheBusAlerts_AndTheHeaderWithoutASummary()
    {
        // SL1 (route 741) at South Station: the station's subway alerts aren't the bus's.
        var southStation = new Station { MbtaStopId = "place-sstat", Name = "South Station", RouteId = "Red", BusRoutes = "741:1" };
        _mbta.Alerts.Add(new MbtaAlertDto { Id = "red", Attributes = new() { Severity = 7, ServiceEffect = "Red Line suspension", InformedEntity = [new()] } });
        _mbta.RouteAlerts["741"] =
        [
            new MbtaAlertDto { Id = "minor", Attributes = new() { Severity = 2, ServiceEffect = "Minor", InformedEntity = [new() { Route = "741" }] } },
            new MbtaAlertDto { Id = "detour", Attributes = new() { Severity = 3, ServiceEffect = " ", Header = "SL1 detoured at South Station.", InformedEntity = [new() { Route = "741" }] } },
        ];

        var content = await LiveActivityUpdater.ContentAsync(_mbta, ContentCommute("741", southStation), Now.AddMinutes(20), Now);

        Assert.Equal("SL1 detoured at South Station.", content.Alert);
    }

    [Fact]
    public async Task Content_ForMattapan_UsesTheSubwayAlerts()
    {
        var ashmont = new Station { MbtaStopId = "place-asmnl", Name = "Ashmont", RouteId = "Mattapan,Red" };
        _mbta.Alerts.Add(new MbtaAlertDto { Id = "m", Attributes = new() { Severity = 5, ServiceEffect = "Mattapan shuttle", InformedEntity = [new() { Route = "Mattapan" }] } });

        var content = await LiveActivityUpdater.ContentAsync(_mbta, ContentCommute("Mattapan", ashmont), Now.AddMinutes(20), Now);

        Assert.Equal("Mattapan shuttle", content.Alert);
    }
}
