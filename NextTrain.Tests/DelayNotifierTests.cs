using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NextTrain.Api.Data;
using NextTrain.Api.Services;
using NextTrain.Core.Domain;
using NextTrain.Core.Services;

namespace NextTrain.Tests;

/// <summary>
/// DelayNotifier: which commutes are due, which alerts are worth a notification, and whole rounds against the real
/// SQL Server test database, with MBTA and Apple's push service replaced by fakes.
/// </summary>
public class DelayNotifierTests
{
    private static readonly Station ParkStreet = new() { MbtaStopId = "place-pktrm", Name = "Park Street", RouteId = "Green-B,Red" };
    private static readonly string AliceToken = new('a', 64), CarolToken = new('c', 64);

    // Monday 7:45 AM in Boston (EDT): 15 minutes before the 8:00-8:30 commutes below.
    private static readonly DateTimeOffset MondayMorning = new(2026, 10, 12, 7, 45, 0, TimeSpan.FromHours(-4));

    private readonly FakeMbtaClient _mbta = new();
    private readonly FakeApns _apns = new();

    private static UserCommute Commute(string userId = "alice", string route = "Red", int direction = 0, Station? station = null) => new()
    {
        UserId = userId,
        Station = station ?? ParkStreet,
        RouteId = route,
        DirectionId = direction,
        WindowStartLocal = new TimeSpan(8, 0, 0),
        WindowEndLocal = new TimeSpan(8, 30, 0),
        ActiveDays = "Mon,Tue,Wed,Thu,Fri",
    };

    private static MbtaAlertDto Alert(string id, string effect, int severity, string? route = "Red", string? stop = null, int? direction = null) => new()
    {
        Id = id,
        Attributes = new()
        {
            Effect = effect,
            Severity = severity,
            ServiceEffect = $"{id} summary",
            Header = $"{id} header",
            InformedEntity = [new() { Route = route, Stop = stop, DirectionId = direction }],
        },
    };

    [Theory]
    [InlineData("2026-10-12 07:30", true)]  // Monday, half an hour before
    [InlineData("2026-10-12 07:29", false)]
    [InlineData("2026-10-12 08:29", true)]  // during
    [InlineData("2026-10-12 08:30", false)] // over
    [InlineData("2026-10-10 08:00", false)] // Saturday
    public void IsDue_FromHalfAnHourBefore_ToTheEnd_OnItsDays(string bostonNow, bool due) =>
        Assert.Equal(due, DelayNotifier.IsDue(Commute(), DateTime.Parse(bostonNow, CultureInfo.InvariantCulture)));

    [Fact]
    public void Matches_MajorAlerts_OnTheCommutesLineStationAndDirection()
    {
        MbtaAlertDto[] alerts =
        [
            Alert("whole-line", "DELAY", 6),
            Alert("this-station", "STATION_CLOSURE", 3, stop: "place-pktrm"),
            Alert("this-way", "SUSPENSION", 7, direction: 0),
            Alert("other-station", "STATION_CLOSURE", 7, stop: "place-alfcl"),
            Alert("other-way", "SUSPENSION", 7, direction: 1),
            Alert("other-line", "SUSPENSION", 7, route: "Orange"),
            Alert("short-delay", "DELAY", 4),
            Alert("minor-issue", "STATION_ISSUE", 3),
        ];

        var matched = DelayNotifier.Matches([Commute()], alerts).Select(m => m.Alert.Id);

        Assert.Equal(["whole-line", "this-station", "this-way"], matched);
    }

    [Fact]
    public void Matches_EachAlertOncePerRider_EvenWhenTwoOfTheirCommutesMatch()
    {
        var matched = DelayNotifier.Matches([Commute(), Commute(direction: 1), Commute(userId: "bob")], [Alert("red", "SUSPENSION", 7)]);

        Assert.Equal(["alice", "bob"], matched.Select(m => m.UserId));
    }

    // Alice rides the Red Line and Carol the 1 bus, both with notifications on; Bob rides the Red Line with them off.
    private DelayNotifier Seed()
    {
        using (var db = TestDb.CreateClean())
        {
            var parkStreet = new Station { MbtaStopId = "place-pktrm", Name = "Park Street", RouteId = "Green-B,Red" };
            var busStop = new Station { MbtaStopId = "110", Name = "Massachusetts Ave @ Holyoke St", BusRoutes = "1:0" };
            db.UserCommutes.AddRange(
                Commute(station: parkStreet),
                Commute(userId: "bob", station: parkStreet),
                Commute(userId: "carol", route: "1", station: busStop));
            db.PushDevices.AddRange(new PushDevice { UserId = "alice", Token = AliceToken }, new PushDevice { UserId = "carol", Token = CarolToken });
            db.SaveChanges();
        }
        var services = new ServiceCollection()
            .AddDbContext<NextTrainDbContext>(options => options.UseSqlite(TestDb.ConnectionString))
            .AddSingleton<IMbtaClient>(_mbta)
            .BuildServiceProvider();
        return new DelayNotifier(services.GetRequiredService<IServiceScopeFactory>(), _apns, NullLogger<DelayNotifier>.Instance);
    }

    [Fact]
    public async Task ARound_NotifiesRidersWithNotificationsOn_OncePerAlert()
    {
        var notifier = Seed();
        _mbta.Alerts.Add(Alert("red", "SUSPENSION", 7));
        _mbta.RouteAlerts["1"] = [Alert("detour", "DETOUR", 3, route: "1")];

        await notifier.RunOnceAsync(MondayMorning);
        await notifier.RunOnceAsync(MondayMorning.AddMinutes(1));

        Assert.Equal([(AliceToken, "red summary", "red header"), (CarolToken, "detour summary", "detour header")], _apns.Sent.Order());
        using var db = TestDb.Open();
        Assert.Equal(["alice:red", "carol:detour"], db.SentNotifications.OrderBy(n => n.UserId).Select(n => n.UserId + ":" + n.AlertId));
    }

    [Fact]
    public async Task ARound_OutsideTheCommutes_SendsNothing()
    {
        var notifier = Seed();
        _mbta.Alerts.Add(Alert("red", "SUSPENSION", 7));

        await notifier.RunOnceAsync(MondayMorning.AddHours(2));
        await notifier.RunOnceAsync(new DateTimeOffset(2026, 10, 12, 23, 45, 0, TimeSpan.FromHours(-4))); // half an hour on is past midnight

        Assert.Empty(_apns.Sent);
    }

    [Fact]
    public async Task ATokenAppleNoLongerTakes_IsRemoved()
    {
        var notifier = Seed();
        _mbta.Alerts.Add(Alert("red", "SUSPENSION", 7));
        _apns.Gone.Add(AliceToken);

        await notifier.RunOnceAsync(MondayMorning);

        using var db = TestDb.Open();
        Assert.Equal(["carol"], db.PushDevices.Select(d => d.UserId));
    }

    [Fact]
    public async Task ANotificationAppleFailedToTake_IsTriedAgainNextRound()
    {
        var notifier = Seed();
        _mbta.Alerts.Add(Alert("red", "SUSPENSION", 7));
        _apns.Down.Add(AliceToken);

        await notifier.RunOnceAsync(MondayMorning);
        _apns.Down.Clear();
        await notifier.RunOnceAsync(MondayMorning.AddMinutes(1));

        Assert.Equal(2, _apns.Sent.Count(s => s.Token == AliceToken));
        using var db = TestDb.Open();
        Assert.Equal(["alice:red"], db.SentNotifications.Where(n => n.UserId == "alice").Select(n => n.UserId + ":" + n.AlertId));
    }

    [Fact]
    public async Task SentNotifications_AreForgottenAfterAWeek_OnTheHour()
    {
        var notifier = Seed();
        using (var db = TestDb.Open())
        {
            db.SentNotifications.AddRange(
                new SentNotification { UserId = "alice", AlertId = "old", SentAtUtc = MondayMorning.UtcDateTime.AddDays(-8) },
                new SentNotification { UserId = "alice", AlertId = "recent", SentAtUtc = MondayMorning.UtcDateTime.AddDays(-6) });
            db.SaveChanges();
        }

        await notifier.RunOnceAsync(MondayMorning); // 7:45
        using (var before = TestDb.Open()) Assert.Equal(2, before.SentNotifications.Count());
        await notifier.RunOnceAsync(MondayMorning.AddMinutes(15)); // 8:00

        using var after = TestDb.Open();
        Assert.Equal(["recent"], after.SentNotifications.Select(n => n.AlertId));
    }

    [Theory]
    [InlineData("2026-03-09T11:45:00Z")] // the Monday after clocks spring forward: 7:45 EDT
    [InlineData("2026-11-02T12:45:00Z")] // the Monday after they fall back: 7:45 EST
    public async Task ARound_UsesBostonsClock_EitherSideOfDaylightSaving(string utc)
    {
        var notifier = Seed();
        _mbta.Alerts.Add(Alert("red", "SUSPENSION", 7));

        await notifier.RunOnceAsync(DateTimeOffset.Parse(utc, CultureInfo.InvariantCulture));

        Assert.Equal([AliceToken], _apns.Sent.Select(s => s.Token));
    }

    [Theory]
    [InlineData("2026-03-09T12:45:00Z")] // 8:45 EDT: an hour off would still call it 7:45
    [InlineData("2026-11-02T11:45:00Z")] // 6:45 EST
    public async Task ARound_OutsideTheCommute_EitherSideOfDaylightSaving_SendsNothing(string utc)
    {
        var notifier = Seed();
        _mbta.Alerts.Add(Alert("red", "SUSPENSION", 7));

        await notifier.RunOnceAsync(DateTimeOffset.Parse(utc, CultureInfo.InvariantCulture));

        Assert.Empty(_apns.Sent);
    }

    [Fact]
    public void IsDue_UsesTheLocalDay_NotUtcs()
    {
        // Sunday 9 PM in Boston is already Monday in UTC: a weekday commute isn't due.
        var commute = Commute();
        commute.WindowStartLocal = new TimeSpan(21, 0, 0);
        commute.WindowEndLocal = new TimeSpan(22, 0, 0);

        Assert.False(DelayNotifier.IsDue(commute, new DateTime(2026, 10, 11, 21, 0, 0)));
        Assert.True(DelayNotifier.IsDue(commute, new DateTime(2026, 10, 12, 21, 0, 0)));
    }

    [Theory]
    [InlineData("SUSPENSION", 3, true)]
    [InlineData("SHUTTLE", 3, true)]
    [InlineData("NO_SERVICE", 3, true)]
    [InlineData("STATION_CLOSURE", 3, true)]
    [InlineData("STOP_CLOSURE", 3, true)]
    [InlineData("DETOUR", 3, true)]
    [InlineData("STOP_MOVE", 3, true)]
    [InlineData("STOP_MOVED", 3, true)]
    [InlineData("SUSPENSION", 2, false)] // even a disruption needs severity 3
    [InlineData("DELAY", 5, true)]      // anything else at 5 and up
    [InlineData("DELAY", 4, false)]
    [InlineData("ELEVATOR_CLOSURE", 4, false)]
    [InlineData("SOMETHING_NEW", 5, true)] // an effect MBTA adds later still counts by severity
    public void Matches_DisruptionsFromSeverityThree_OthersFromFive(string effect, int severity, bool matched) =>
        Assert.Equal(matched, DelayNotifier.Matches([Commute()], [Alert("a", effect, severity)]).Any());

    [Fact]
    public void Covers_AnEntityWithNothingSet_IsTheWholeSystem() =>
        Assert.True(DelayNotifier.Covers(Alert("all", "SUSPENSION", 7, route: null), Commute(route: "1")));

    [Fact]
    public void Covers_AnyOfTheAlertsEntities_ButNotAnAlertWithNone()
    {
        var alert = Alert("two", "SUSPENSION", 7, route: "Orange");
        alert.Attributes.InformedEntity.Add(new() { Route = "Red", Stop = "place-pktrm", DirectionId = 0 });

        Assert.True(DelayNotifier.Covers(alert, Commute()));
        Assert.False(DelayNotifier.Covers(alert, Commute(direction: 1)));

        alert.Attributes.InformedEntity.Clear();
        Assert.False(DelayNotifier.Covers(alert, Commute()));
    }

    [Fact]
    public async Task ARound_WithoutASummary_TitlesItAlertOnYourCommute()
    {
        var notifier = Seed();
        var alert = Alert("red", "SUSPENSION", 7);
        alert.Attributes.ServiceEffect = null;
        _mbta.Alerts.Add(alert);

        await notifier.RunOnceAsync(MondayMorning);

        Assert.Equal([(AliceToken, "Alert on your commute", "red header")], _apns.Sent);
    }

    [Fact]
    public async Task ARound_WithNoCommutesDue_DoesNotAskMbta()
    {
        var notifier = Seed();
        var mbta = new ThrowingAlerts();
        var services = new ServiceCollection()
            .AddDbContext<NextTrainDbContext>(options => options.UseSqlite(TestDb.ConnectionString))
            .AddSingleton<IMbtaClient>(mbta)
            .BuildServiceProvider();
        notifier = new DelayNotifier(services.GetRequiredService<IServiceScopeFactory>(), _apns, NullLogger<DelayNotifier>.Instance);

        await notifier.RunOnceAsync(MondayMorning.AddHours(4)); // would throw if it asked for alerts

        Assert.Empty(_apns.Sent);
    }

    // Alerts that fail as MBTA does when it's down.
    private class ThrowingAlerts : FakeMbtaClient, IMbtaClient
    {
        Task<IReadOnlyList<MbtaAlertDto>> IMbtaClient.GetSubwayAlertsAsync() => throw new HttpRequestException("MBTA is down");
    }
}
