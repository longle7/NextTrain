using NextTrain.Api.Services;
using NextTrain.Core.Services;

namespace NextTrain.Tests;

/// <summary>
/// LegTimes: which of MBTA's predictions are trains still to catch, and when each reaches a later stop.
/// </summary>
public class LegTimesTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-10-10T12:00:00-04:00");
    private readonly FakeMbtaClient _mbta = new();

    private static MbtaPredictionDto P(string route, int direction, string? departure, string trip, string? arrival = null) =>
        FakeMbtaClient.Prediction(route, direction, departure is null ? null : $"2026-10-10T{departure}:00-04:00", trip,
            arrival is null ? null : $"2026-10-10T{arrival}:00-04:00");

    private static DateTimeOffset At(string time) => DateTimeOffset.Parse($"2026-10-10T{time}:00-04:00");

    [Fact]
    public async Task Departures_TheRouteOneWay_FromNowOn_SoonestFirst()
    {
        _mbta.PredictionsByStop["place-pktrm"] =
        [
            P("Red", 1, "12:07", "c"),
            P("Red", 1, "11:59", "gone"),     // MBTA still lists a train that just left
            P("Red", 1, "12:00", "now"),      // leaving this second: still catchable
            P("Red", 0, "12:02", "other-way"),
            P("Green-B", 1, "12:01", "other-line"),
            P("Red", 1, null, "last-stop"),   // nothing departs at the end of the line
            P("Red", 1, "12:03", "b"),
        ];

        var departures = await LegTimes.DeparturesAsync(_mbta, "place-pktrm", "Red", 1, Now);

        Assert.Equal(["now", "b", "c"], departures.Select(d => d.Relationships.Trip.Data.Id));
    }

    [Fact]
    public async Task Departures_NoPredictions_IsEmpty() =>
        Assert.Empty(await LegTimes.DeparturesAsync(_mbta, "place-pktrm", "Red", 1, Now));

    [Fact]
    public async Task Rides_DropTrainsThatSkipTheLaterStop_AndUseDepartureWhenThereIsNoArrival()
    {
        _mbta.PredictionsByStop["place-pktrm"] = [P("Red", 1, "12:02", "a"), P("Red", 1, "12:06", "skips"), P("Red", 1, "12:10", "c")];
        _mbta.PredictionsByStop["place-harsq"] =
        [
            P("Red", 1, "12:11", "a", arrival: "12:10"),
            P("Red", 1, null, "skips"),        // listed, but no time: doesn't stop there
            P("Red", 1, "12:18", "c"),         // no arrival time: its departure stands in
            P("Red", 1, "12:30", "not-ours", arrival: "12:29"),
        ];

        var rides = await LegTimes.RidesAsync(_mbta, "place-pktrm", "Red", 1, "place-harsq", Now);

        Assert.Equal([(At("12:02"), At("12:10")), (At("12:10"), At("12:18"))], rides);
    }

    [Fact]
    public async Task Rides_OnlyTheNextFew_AndNoneWhenNothingLeaves()
    {
        _mbta.PredictionsByStop["place-pktrm"] = [P("Red", 1, "12:02", "a"), P("Red", 1, "12:04", "b"), P("Red", 1, "12:06", "c")];
        _mbta.PredictionsByStop["place-harsq"] = [P("Red", 1, "12:10", "a"), P("Red", 1, "12:12", "b"), P("Red", 1, "12:14", "c")];

        Assert.Equal(2, (await LegTimes.RidesAsync(_mbta, "place-pktrm", "Red", 1, "place-harsq", Now, count: 2)).Count);

        // Nothing leaves this way. Whether the later stop is asked about too isn't pinned: LegTimes may ask for both
        // stops at once (one MBTA round trip instead of two on a cold leg).
        Assert.Empty(await LegTimes.RidesAsync(_mbta, "place-pktrm", "Red", 0, "place-harsq", Now));
    }

    [Fact]
    public async Task Rides_ATripListedTwiceAtTheLaterStop_ArrivesAtTheEarlierTime()
    {
        // A loop (or MBTA listing both platforms): the first time the train gets there counts.
        _mbta.PredictionsByStop["place-pktrm"] = [P("Red", 1, "12:02", "a")];
        _mbta.PredictionsByStop["place-harsq"] = [P("Red", 1, "12:20", "a", arrival: "12:19"), P("Red", 1, "12:10", "a", arrival: "12:09")];

        Assert.Equal((At("12:02"), At("12:09")), Assert.Single(await LegTimes.RidesAsync(_mbta, "place-pktrm", "Red", 1, "place-harsq", Now)));
    }
}
