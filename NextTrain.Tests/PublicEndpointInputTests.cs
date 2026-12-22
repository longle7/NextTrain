using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using NextTrain.Api.Controllers;
using NextTrain.Core.Domain;
using NextTrain.Core.Services;

namespace NextTrain.Tests;

/// <summary>
/// What anyone can send to the public endpoints (stations, routes, alerts, vehicles, connections, trips): IDs at the
/// edges of the patterns that guard MBTA URLs, MBTA down everywhere at once, and the exact JSON older apps read.
/// </summary>
public class PublicEndpointInputTests : IDisposable
{
    private readonly WebApplicationFactory<Program> _factory;
    private readonly HttpClient _client;
    private readonly FakeMbtaClient _mbta = new();

    private static readonly DateTimeOffset Noon = DateTimeOffset.Parse("2026-10-10T12:00:00-04:00");

    public PublicEndpointInputTests()
    {
        using (var db = TestDb.CreateClean())
        {
            var created = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc); // fixed, so the JSON can be compared whole
            db.Stations.AddRange(
                new Station { MbtaStopId = "place-pktrm", Name = "Park Street", Latitude = 42.3564, Longitude = -71.0624, RouteId = "Green-B,Red", IsAccessible = true, AverageWeekdayBoardings = 41069, CreatedAtUtc = created },
                new Station { MbtaStopId = "place-gover", Name = "Government Center", Latitude = 42.3597, Longitude = -71.0592, RouteId = "Blue,Green-B", CreatedAtUtc = created },
                new Station { MbtaStopId = "1", Name = "Washington St opp Ruggles St", Latitude = 42.33, Longitude = -71.08, RouteId = "", BusRoutes = "1:0", CreatedAtUtc = created },
                new Station { MbtaStopId = "place-empty", Name = "Nowhere Yet", Latitude = 42.3, Longitude = -71.1, RouteId = "", CreatedAtUtc = created }); // no routes at all
            db.SaveChanges();
        }

        _factory = WithMbta(_mbta);
        _client = _factory.CreateClient();
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    private static WebApplicationFactory<Program> WithMbta(IMbtaClient mbta) =>
        TestDb.Api(b => b.ConfigureTestServices(services =>
            services.AddSingleton(mbta).AddSingleton<TimeProvider>(new FixedClock(Noon))));

    // ---- MBTA down -------------------------------------------------------------------------------------------------

    /// <summary>MBTA failing every call, as HttpClient does when it's down (or, with `timeout`, too slow).</summary>
    private class DownMbtaClient(bool timeout = false) : IMbtaClient
    {
        private Task<IReadOnlyList<T>> Fail<T>() =>
            Task.FromException<IReadOnlyList<T>>(timeout ? new TaskCanceledException("MBTA timed out") : new HttpRequestException("MBTA is down"));

        public Task<IReadOnlyList<MbtaStopDto>> GetStopDtosAsync(string routeId, int? directionId = null) => Fail<MbtaStopDto>();
        public Task<IReadOnlyList<MbtaPredictionDto>> GetPredictionsAsync(string mbtaStopId, string routeIds) => Fail<MbtaPredictionDto>();
        public Task<IReadOnlyList<MbtaScheduledDeparture>> GetSchedulesAsync(string mbtaStopId, string routeIds) => Fail<MbtaScheduledDeparture>();
        public Task<IReadOnlyList<MbtaRouteDto>> GetSubwayRoutesAsync() => Fail<MbtaRouteDto>();
        public Task<IReadOnlyList<MbtaRouteDto>> GetBusRoutesAsync() => Fail<MbtaRouteDto>();
        public Task<IReadOnlyList<MbtaVehicle>> GetSubwayVehiclesAsync() => Fail<MbtaVehicle>();
        public Task<IReadOnlyList<MbtaVehicle>> GetRouteVehiclesAsync(string routeIds) => Fail<MbtaVehicle>();
        public Task<IReadOnlyList<MbtaShape>> GetSubwayShapesAsync() => Fail<MbtaShape>();
        public Task<IReadOnlyList<MbtaShape>> GetRouteShapesAsync(string routeId) => Fail<MbtaShape>();
        public Task<IReadOnlyList<MbtaAlertDto>> GetSubwayAlertsAsync() => Fail<MbtaAlertDto>();
        public Task<IReadOnlyList<MbtaAlertDto>> GetRouteAlertsAsync(string routeIds) => Fail<MbtaAlertDto>();
        public Task<IReadOnlyList<MbtaAlertDto>> GetUpcomingAlertsAsync(string? routeIds) => Fail<MbtaAlertDto>();
        public Task<IReadOnlyList<MbtaAlertDto>> GetAccessAlertsAsync(string mbtaStopId) => Fail<MbtaAlertDto>();
    }

    [Theory]
    [InlineData("/routes")]
    [InlineData("/routes?type=bus")]
    [InlineData("/routes?type=all")]
    [InlineData("/routes/shapes")]
    [InlineData("/routes/1/shapes")]
    [InlineData("/alerts")]
    [InlineData("/alerts?routes=1,741")]
    [InlineData("/alerts/upcoming")]
    [InlineData("/alerts/upcoming?routes=1")]
    [InlineData("/vehicles")]
    [InlineData("/vehicles?route=1")]
    [InlineData("/stations?route=Red&sort=line")]
    [InlineData("/stations/place-pktrm/predictions")]
    [InlineData("/stations/place-pktrm/predictions?schedules=true")]
    [InlineData("/stations/1/predictions")]
    [InlineData("/stations/place-pktrm/access")]
    [InlineData("/connections?from=place-pktrm&route=Green-B&direction=1&via=place-gover&toRoute=Blue&toDirection=1")]
    [InlineData("/trips?from=place-pktrm:3&to=place-gover:3")]
    public async Task MbtaDown_EveryLiveEndpoint_Returns503ProblemJson_NeverKept(string url)
    {
        foreach (var timeout in new[] { false, true })
        {
            using var factory = WithMbta(new DownMbtaClient(timeout));
            using var client = factory.CreateClient();

            var response = await client.GetAsync(url);

            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
            Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
            using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal(503, problem.RootElement.GetProperty("status").GetInt32());
            Assert.Equal("MBTA live data is temporarily unavailable. Please try again in a moment.", problem.RootElement.GetProperty("detail").GetString());
        }
    }

    // These come from our database, not MBTA, so an MBTA outage doesn't take them down. A bus stop has no
    // elevators, and a stop with no routes has no departures: both answer without asking MBTA.
    [Theory]
    [InlineData("/stations")]
    [InlineData("/stations?route=Red")]
    [InlineData("/stations?sort=ridership")]
    [InlineData("/stations/place-pktrm")]
    [InlineData("/bus-stops")]
    [InlineData("/stations/1/access")]
    [InlineData("/stations/place-empty/predictions")]
    [InlineData("/health")]
    public async Task MbtaDown_DatabaseAnswers_StillWork(string url)
    {
        using var factory = WithMbta(new DownMbtaClient());
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(url)).StatusCode);
    }

    [Fact]
    public async Task BusStopAccess_AndAStopWithNoRoutes_AreEmptyArrays()
    {
        Assert.Equal("[]", await _client.GetStringAsync("/stations/1/access"));
        Assert.Equal("[]", await _client.GetStringAsync("/stations/place-empty/predictions?bus=true&schedules=true"));
        Assert.Empty(_mbta.PredictionRouteRequests);
    }

    // ---- IDs and query values --------------------------------------------------------------------------------------

    [Theory]
    [InlineData("/stations?route=12345678901234567890", HttpStatusCode.OK)]          // 20 characters: the longest route ID
    [InlineData("/stations?route=123456789012345678901", HttpStatusCode.BadRequest)] // 21
    [InlineData("/stations?route=R%C3%A9d", HttpStatusCode.BadRequest)]              // "Réd"
    [InlineData("/stations?route=Red%00", HttpStatusCode.BadRequest)]
    [InlineData("/stations?route=Red%0A", HttpStatusCode.BadRequest)]                // a trailing newline ($ mustn't let it through)
    [InlineData("/stations?route=Red_Line", HttpStatusCode.BadRequest)]
    [InlineData("/stations?route=1&direction=-1", HttpStatusCode.BadRequest)]
    [InlineData("/stations?route=1&direction=one", HttpStatusCode.BadRequest)]
    [InlineData("/stations?route=Red&sort=LINE", HttpStatusCode.OK)]                 // enum values ignore case
    [InlineData("/stations?sort=Ridership", HttpStatusCode.OK)]
    [InlineData("/stations?sort=5", HttpStatusCode.BadRequest)]
    [InlineData("/stations/place-pktrm/predictions?direction=-1", HttpStatusCode.BadRequest)]
    [InlineData("/stations/place-pktrm/predictions?bus=maybe", HttpStatusCode.BadRequest)]
    [InlineData("/stations/place-pktrm/predictions?schedules=yes", HttpStatusCode.BadRequest)]
    [InlineData("/stations/place-pktrm/predictions?route=Red%0A", HttpStatusCode.BadRequest)]
    [InlineData("/stations/place-pktrm/predictions?route=123456789012345678901", HttpStatusCode.BadRequest)]
    [InlineData("/routes?type=bogus", HttpStatusCode.BadRequest)]
    [InlineData("/routes?type=BUS", HttpStatusCode.OK)]
    [InlineData("/routes/123456789012345678901/shapes", HttpStatusCode.BadRequest)]
    [InlineData("/routes/R%C3%A9d/shapes", HttpStatusCode.BadRequest)]
    [InlineData("/routes/Green-B/shapes", HttpStatusCode.OK)]
    [InlineData("/alerts?routes=1,2,3,4,5,6,7,8,9,10,11,12,13,14,15,16,17,18,19,20", HttpStatusCode.OK)]           // 20 routes
    [InlineData("/alerts?routes=1,2,3,4,5,6,7,8,9,10,11,12,13,14,15,16,17,18,19,20,21", HttpStatusCode.BadRequest)] // 21
    [InlineData("/alerts?routes=1,", HttpStatusCode.BadRequest)]
    [InlineData("/alerts?routes=,1", HttpStatusCode.BadRequest)]
    [InlineData("/alerts?routes=1%2C741%0A", HttpStatusCode.BadRequest)]
    [InlineData("/alerts/upcoming?routes=1;741", HttpStatusCode.BadRequest)]
    [InlineData("/alerts/upcoming?routes=1 741", HttpStatusCode.BadRequest)]
    [InlineData("/vehicles?route=1,2,3,4,5,6,7,8,9,10,11,12,13,14,15,16,17,18,19,20,21", HttpStatusCode.BadRequest)]
    [InlineData("/vehicles?route=%2E%2E%2Fstops", HttpStatusCode.BadRequest)]         // "../stops"
    public async Task QueryAndRouteValues_AtThePatternEdges(string url, HttpStatusCode expected)
    {
        var response = await _client.GetAsync(url);

        Assert.Equal(expected, response.StatusCode);
        if (expected == HttpStatusCode.BadRequest) Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    // An empty value is the same as leaving it out: every subway station, all subway alerts.
    [Theory]
    [InlineData("/stations?route=", "/stations")]
    [InlineData("/alerts?routes=", "/alerts")]
    [InlineData("/vehicles?route=", "/vehicles")]
    public async Task EmptyFilter_AnswersLikeNoFilter(string url, string same)
    {
        _mbta.Alerts.Add(new MbtaAlertDto { Id = "red", Attributes = new() { Effect = "DELAY", Header = "Red Line delay" } });
        _mbta.Vehicles.Add(new MbtaVehicle("R-1", "Red", 0, 42.35, -71.06, 90, "STOPPED_AT", "Park Street", "place-pktrm", []));

        Assert.Equal(await _client.GetStringAsync(same), await _client.GetStringAsync(url));
    }

    // Station IDs in the path aren't pattern-checked: they're looked up in our database, and only a station found
    // there (with its own stored ID) reaches MBTA. Anything else is a 404 that never asks MBTA.
    [Theory]
    [InlineData("PLACE-PKTRM")]         // IDs are case-sensitive
    [InlineData("place-pktrm%20")]
    [InlineData("place-pktrm%0A")]
    [InlineData("p%C3%A4rk")]
    [InlineData("..%2Fplace-pktrm")]
    [InlineData("place-pktrm'%20OR%20'1'%3D'1")]
    public async Task StationPath_NotAStationWeHave_Returns404_WithoutAskingMbta(string id)
    {
        foreach (var url in new[] { $"/stations/{id}", $"/stations/{id}/predictions", $"/stations/{id}/access" })
        {
            var response = await _client.GetAsync(url);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        }
        Assert.Empty(_mbta.PredictionRouteRequests);
    }

    [Fact]
    public async Task StationPath_VeryLong_Returns404()
    {
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync("/stations/" + new string('x', 2000))).StatusCode);
    }

    private const string Connection = "from=place-pktrm&route=Green-B&direction=1&via=place-gover&toRoute=Blue&toDirection=1";

    [Theory]
    [InlineData(Connection + "&off=place-gover%0A")]
    [InlineData(Connection + "&off=" + "xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx")] // 51 characters
    [InlineData(Connection + "&minutes=11")]
    [InlineData(Connection + "&minutes=three")]
    [InlineData("from=place-pktrm&route=Green-B&direction=1&via=place-gover&toRoute=Blue&toDirection=2")]
    [InlineData("from=place-pktrm&route=Green-B&direction=1&toRoute=Blue&toDirection=1")]                    // no via
    [InlineData("from=place-pktrm&direction=1&via=place-gover&toRoute=Blue&toDirection=1")]                  // no route
    [InlineData("from=place-pktrm&route=Green-B&direction=1&via=place-gover&toDirection=1")]                 // no toRoute
    [InlineData("from=place-pktrm&route=Green_B&direction=1&via=place-gover&toRoute=Blue&toDirection=1")]
    [InlineData("from=place-pktrm&route=Green-B&direction=1&via=place%2Fgover&toRoute=Blue&toDirection=1")]
    public async Task Connections_BadInput_Returns400_WithoutAskingMbta(string query)
    {
        var response = await _client.GetAsync("/connections?" + query);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(_mbta.PredictionRouteRequests);
    }

    [Fact]
    public async Task Connections_NothingPredicted_IsAnEmptyPlan()
    {
        var response = await _client.GetAsync("/connections?" + Connection);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        // Both legs, in either order: ConnectionsController may ask for them at once.
        Assert.Equal(["Blue", "Green-B"], _mbta.PredictionRouteRequests.Distinct().Order());
    }

    [Theory]
    [InlineData("from=place-pktrm:15&to=place-gover:0")]                                  // 0 and 15 minutes: the edges
    [InlineData("from=a:1,b:1,c:1,d:1,e:1,f:1,g:1,h:1&to=place-gover:3")]                 // 8 stops: the most
    [InlineData("from=place-pktrm:3,place-pktrm:9&to=place-gover:3")]                     // a stop twice counts once
    [InlineData("from=door-pktrm-1.a_b:3&to=place-gover:3")]                              // dots and underscores are in MBTA's IDs
    public async Task Trips_InputAtTheEdges_IsAccepted(string query)
    {
        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync("/trips?" + query)).StatusCode);
    }

    [Theory]
    [InlineData("from=place-pktrm:3&to=place-gover:3,")]   // trailing comma
    [InlineData("from=place-pktrm:-1&to=place-gover:3")]
    [InlineData("from=place-pktrm:03&to=place-gover:3")]   // leading zero
    [InlineData("from=place-pktrm:3:4&to=place-gover:3")]
    [InlineData("from=p%C3%A4rk:3&to=place-gover:3")]
    [InlineData("from=place-pktrm:3%0A&to=place-gover:3")]
    [InlineData("from=&to=place-gover:3")]
    public async Task Trips_BadInput_Returns400(string query)
    {
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.GetAsync("/trips?" + query)).StatusCode);
    }

    // ---- The JSON every app version reads --------------------------------------------------------------------------

    private const string ParkStreetJson =
        """{"id":ID,"mbtaStopId":"place-pktrm","name":"Park Street","latitude":42.3564,"longitude":-71.0624,"routeId":"Green-B,Red","busRoutes":null,"isAccessible":true,"averageWeekdayBoardings":41069,"landmark":null,"createdAtUtc":"2026-01-01T00:00:00","updatedAtUtc":null}""";

    private static int StationId(string mbtaStopId)
    {
        using var db = TestDb.Open();
        return db.Stations.Single(s => s.MbtaStopId == mbtaStopId).Id;
    }

    [Fact]
    public async Task Station_IsExactlyTheJsonOlderAppsRead()
    {
        var expected = ParkStreetJson.Replace("ID", StationId("place-pktrm").ToString());

        JsonAssert.Same(expected, await _client.GetStringAsync("/stations/place-pktrm"));
        JsonAssert.Same($"[{expected}]", await _client.GetStringAsync("/stations?route=Red"));
    }

    [Fact]
    public async Task Stations_WithoutARoute_AreTheSubwayStations_AToZ()
    {
        var stations = (await _client.GetFromJsonAsync<List<Station>>("/stations"))!;

        Assert.Equal(["Government Center", "Park Street"], stations.Select(s => s.Name));
    }

    [Fact]
    public async Task Predictions_AreExactlyTheJsonOlderAppsRead()
    {
        _mbta.PredictionsByStop["place-pktrm"] = new()
        {
            FakeMbtaClient.Prediction("Red", 0, "2026-10-10T12:05:00-04:00"),
            FakeMbtaClient.Prediction("Red", 1, null, arrival: "2026-10-10T12:03:00-04:00"), // ends here: nothing to board
            FakeMbtaClient.Prediction("Green-B", 1, "2026-10-10T12:02:00-04:00"),
        };

        var json = await _client.GetStringAsync("/stations/place-pktrm/predictions");

        JsonAssert.Same(
            """[{"routeId":"Green-B","directionId":1,"departureTime":"2026-10-10T12:02:00-04:00"},{"routeId":"Red","directionId":0,"departureTime":"2026-10-10T12:05:00-04:00"}]""",
            json);
    }

    [Fact]
    public async Task Routes_AreExactlyTheJsonOlderAppsRead()
    {
        _mbta.Routes.Add(new MbtaRouteDto
        {
            Id = "Red",
            Attributes = new() { LongName = "Red Line", Color = "DA291C", TextColor = "FFFFFF", Type = 1,
                DirectionNames = ["South", "North"], DirectionDestinations = ["Ashmont/Braintree", "Alewife"] },
        });

        JsonAssert.Same(
            """[{"id":"Red","name":"Red Line","color":"#DA291C","textColor":"#FFFFFF","directionNames":["South","North"],"directionDestinations":["Ashmont/Braintree","Alewife"],"type":"subway","shortName":""}]""",
            await _client.GetStringAsync("/routes"));
    }

    [Fact]
    public async Task Alerts_AreExactlyTheJsonOlderAppsRead()
    {
        _mbta.Alerts.Add(new MbtaAlertDto
        {
            Id = "613",
            Attributes = new()
            {
                Effect = "SHUTTLE", Severity = 7, ServiceEffect = "Red Line shuttle", Header = "Shuttle buses replace Red Line trains",
                InformedEntity = [new() { Route = "Red", Stop = "place-pktrm", DirectionId = 0 }, new() { Route = "Red", Stop = "place-pktrm", DirectionId = 0 }],
            },
        });

        JsonAssert.Same(
            """[{"id":"613","effect":"SHUTTLE","severity":7,"summary":"Red Line shuttle","header":"Shuttle buses replace Red Line trains","description":null,"timeframe":null,"url":null,"entities":[{"routeId":"Red","stopId":"place-pktrm","directionId":0}]}]""",
            await _client.GetStringAsync("/alerts"));
    }

    [Fact]
    public async Task Vehicles_AreExactlyTheJsonOlderAppsRead()
    {
        _mbta.Vehicles.Add(new MbtaVehicle("R-1", "Red", 0, 42.35, -71.06, 90, "STOPPED_AT", "Park Street", "place-pktrm", []));

        JsonAssert.Same(
            """[{"id":"R-1","routeId":"Red","directionId":0,"latitude":42.35,"longitude":-71.06,"bearing":90,"currentStatus":"STOPPED_AT","stopName":"Park Street","stationId":"place-pktrm","cars":[]}]""",
            await _client.GetStringAsync("/vehicles"));
    }
}

/// <summary>
/// Same JSON as older apps read: every field, value, null and array order, but not the order of an object's
/// properties, which apps never rely on (a reordered record shouldn't fail these tests).
/// </summary>
internal static class JsonAssert
{
    public static void Same(string expected, string actual) =>
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), JsonNode.Parse(actual)), $"Expected {expected}\nActual   {actual}");
}
