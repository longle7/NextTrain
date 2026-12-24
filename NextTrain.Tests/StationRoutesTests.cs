using System.ComponentModel.DataAnnotations;
using NextTrain.Api.Services;
using NextTrain.Core.Domain;

namespace NextTrain.Tests;

/// <summary>
/// StationRoutes: reading a stop's lines and buses, and the patterns that keep IDs out of MBTA URLs unless they look
/// like MBTA's.
/// </summary>
public class StationRoutesTests
{
    // How the controllers use the patterns: [RegularExpression(...)] on each parameter.
    private static bool Valid(string pattern, string value) => new RegularExpressionAttribute(pattern).IsValid(value);

    [Theory]
    [InlineData("Green-B,Green-C,Red", new[] { "Green-B", "Green-C", "Red" })]
    [InlineData("Mattapan", new[] { "Mattapan" })]
    [InlineData("", new string[0])] // a bus-only stop
    public void SubwayRouteIds_SplitsTheLines(string routeId, string[] expected) =>
        Assert.Equal(expected, new Station { RouteId = routeId }.SubwayRouteIds());

    [Theory]
    [InlineData("1:0,1:1,741:1", new[] { "1", "741" })]
    [InlineData(null, new string[0])]
    [InlineData("", new string[0])]
    public void BusRouteIds_EachRouteOnce(string? busRoutes, string[] expected) =>
        Assert.Equal(expected, new Station { BusRoutes = busRoutes }.BusRouteIds());

    [Theory]
    [InlineData("1", null, true)]
    [InlineData("1", 1, true)]
    [InlineData("1", 0, false)]   // only the other side of the street
    [InlineData("10", null, false)] // "1:..." isn't route 10
    [InlineData("741", 1, true)]  // SL1 is 741, not "SL1"
    [InlineData("SL1", null, false)]
    public void ServesBus_MatchesWholeRouteIds_AndTheDirection(string routeId, int? direction, bool serves) =>
        Assert.Equal(serves, new Station { BusRoutes = "1:1,741:1" }.ServesBus(routeId, direction));

    [Fact]
    public void ServesBus_IsFalse_ForAStopWithoutBuses() =>
        Assert.False(new Station { RouteId = "Red" }.ServesBus("1"));

    [Theory]
    [InlineData("Red", true)]
    [InlineData("Green-B", true)]
    [InlineData("741", true)]
    [InlineData("Red&filter[x]=1", false)] // would add a filter to the MBTA URL
    [InlineData("Red,Orange", false)]
    [InlineData("ABCDEFGHIJKLMNOPQRSTU", false)] // 21 characters
    public void RouteIdPattern_AcceptsOnlyOneMbtaRouteId(string value, bool valid) =>
        Assert.Equal(valid, Valid(StationRoutes.RouteIdPattern, value));

    [Theory]
    [InlineData("Red,Orange,741", true)]
    [InlineData("Red,", false)]
    [InlineData("Red,,Orange", false)]
    public void RouteIdListPattern_AcceptsCommaSeparatedIds(string value, bool valid) =>
        Assert.Equal(valid, Valid(StationRoutes.RouteIdListPattern, value));

    [Theory]
    [InlineData("place-pktrm", true)]
    [InlineData("door-dwnxg-101arch", true)]
    [InlineData("70061", true)]
    [InlineData("place pktrm", false)]
    [InlineData("../stops", false)]
    [InlineData("place-pktrm\n", false)] // Regex.IsMatch would let it through; the attribute wants the whole string
    public void StopIdPattern_AcceptsOnlyMbtaStopIds(string value, bool valid) =>
        Assert.Equal(valid, Valid(StationRoutes.StopIdPattern, value));

    [Fact]
    public void Meters_IsAboutRightForAShortWalk()
    {
        // Park Street to Downtown Crossing: about 250 m apart.
        var meters = StationRoutes.Meters(42.35639, -71.0624, 42.355518, -71.060225);

        Assert.InRange(meters, 180, 250);
        Assert.Equal(0, StationRoutes.Meters(42.35, -71.06, 42.35, -71.06));
    }
}
