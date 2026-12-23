using System.Net;
using System.Text;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using NextTrain.Api.Services;
using NextTrain.Core.Services;

namespace NextTrain.Tests;

public class MbtaClientTests
{
    // Returns a canned JSON body and counts requests.
    private class StubHandler(string json) : HttpMessageHandler
    {
        public List<string> Urls { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Urls.Add(request.RequestUri!.ToString());
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        }
    }

    [Fact]
    public async Task GetPredictionsAsync_ParsesSnakeCase_AndCachesByStopAndRoutes()
    {
        const string json = """
            {"data":[{"attributes":{"arrival_time":"2026-09-29T07:59:30-04:00","departure_time":"2026-09-29T08:00:00-04:00",
              "direction_id":1,"status":"Approaching"},
              "relationships":{"route":{"data":{"id":"Red","type":"route"}}}}]}
            """;
        var handler = new StubHandler(json);
        var client = new MbtaClient(new HttpClient(handler), new ConfigurationBuilder().Build(),
            new MemoryCache(new MemoryCacheOptions()));

        var first = await client.GetPredictionsAsync("place-pktrm", "Green-B,Red");
        await client.GetPredictionsAsync("place-pktrm", "Green-B,Red"); // cached
        await client.GetPredictionsAsync("place-alfcl", "Red");         // different key

        var p = Assert.Single(first);
        Assert.Equal(DateTimeOffset.Parse("2026-09-29T12:00:00Z"), p.Attributes.DepartureTime);
        Assert.Equal(1, p.Attributes.DirectionId);
        Assert.Equal("Red", p.Relationships.Route.Data.Id);

        Assert.Equal(2, handler.Urls.Count);
        Assert.Contains("filter[stop]=place-pktrm&filter[route]=Green-B,Red&fields[prediction]=arrival_time,departure_time,direction_id",
            Uri.UnescapeDataString(handler.Urls[0]));
    }

    // Answers once told to: with `json`, or a 503 when it's null. Counts requests.
    private class GateHandler(string? json) : HttpMessageHandler
    {
        public TaskCompletionSource Open { get; } = new();
        public int Requests;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Requests);
            await Open.Task;
            return json is null
                ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }

    // The cache's clock, moved by hand.
    private class TestClock : Microsoft.Extensions.Internal.ISystemClock
    {
        public DateTimeOffset UtcNow { get; set; } = DateTimeOffset.UtcNow;
    }

    [Fact]
    public async Task RequestsWhileAFetchIsUnderWay_ShareIt()
    {
        var handler = new GateHandler("{\"data\":[]}");
        var client = new MbtaClient(new HttpClient(handler), new ConfigurationBuilder().Build(), new MemoryCache(new MemoryCacheOptions()));

        var asked = Enumerable.Range(0, 3).Select(_ => client.GetPredictionsAsync("place-pktrm", "Red")).ToList();
        handler.Open.SetResult();
        await Task.WhenAll(asked);

        Assert.Equal(1, handler.Requests);
    }

    [Fact]
    public async Task AFailure_IsKeptFiveSeconds_NotAsLongAsAnAnswer()
    {
        var handler = new GateHandler(null);
        handler.Open.SetResult();
        var clock = new TestClock();
        var client = new MbtaClient(new HttpClient(handler), new ConfigurationBuilder().Build(),
            new MemoryCache(new MemoryCacheOptions { Clock = clock }));

        await Assert.ThrowsAsync<HttpRequestException>(client.GetSubwayRoutesAsync);
        await Assert.ThrowsAsync<HttpRequestException>(client.GetSubwayRoutesAsync); // MBTA isn't asked again at once
        Assert.Equal(1, handler.Requests);

        clock.UtcNow += MbtaClient.FailureCacheDuration + TimeSpan.FromSeconds(1); // well short of the routes' hour
        await Assert.ThrowsAsync<HttpRequestException>(client.GetSubwayRoutesAsync);
        Assert.Equal(2, handler.Requests);
    }

    [Fact]
    public async Task GetAccessAlertsAsync_NamesTheElevatorOrEscalator()
    {
        const string json = """
            {"data":[{"id":"1","attributes":{"effect":"ESCALATOR_CLOSURE","severity":3,"header":"Alewife Escalator 351 is unavailable.",
              "service_effect":"Alewife escalator unavailable","informed_entity":[{"stop":"place-alfcl","facility":"351"}]}}],
             "included":[{"id":"351","type":"facility","attributes":{"short_name":"Main concourse to platform","type":"ESCALATOR"}}]}
            """;
        var handler = new StubHandler(json);
        var cache = new MemoryCache(new MemoryCacheOptions());
        var client = new MbtaClient(new HttpClient(handler), new ConfigurationBuilder().Build(), cache);

        var alert = Assert.Single(await client.GetAccessAlertsAsync("place-alfcl"));

        Assert.Equal("Escalator 351: Main concourse to platform", alert.Attributes.ServiceEffect);
        // The cached answer, shared by every request, is left as MBTA sent it.
        var cached = await cache.Get<Task<MbtaAlertsResponseDto>>(handler.Urls[0])!;
        Assert.Equal("Alewife escalator unavailable", Assert.Single(cached.Data).Attributes.ServiceEffect);
    }

    [Fact]
    public async Task RequestsArrivingTogether_OnManyThreads_StartOneFetch()
    {
        var handler = new GateHandler("{\"data\":[]}");
        handler.Open.SetResult();
        var cache = new MemoryCache(new MemoryCacheOptions());
        var http = new HttpClient(handler);

        // A client per request, as the API creates them, all sharing one cache, released at the same moment.
        var threads = Math.Clamp(Environment.ProcessorCount, 2, 8);
        using var start = new Barrier(threads);
        var asked = Enumerable.Range(0, threads).Select(_ => Task.Run(() =>
        {
            var client = new MbtaClient(http, new ConfigurationBuilder().Build(), cache);
            start.SignalAndWait();
            return client.GetPredictionsAsync("place-pktrm", "Red");
        })).ToList();
        await Task.WhenAll(asked);

        Assert.Equal(1, handler.Requests);
    }

    [Fact]
    public async Task GetSubwayRoutesAsync_ParsesSnakeCase_SortedBySortOrder()
    {
        const string json = """
            {"data":[
              {"id":"Blue","attributes":{"long_name":"Blue Line","color":"003DA5","text_color":"FFFFFF","sort_order":10040,
                "direction_names":["West","East"],"direction_destinations":["Bowdoin","Wonderland"]}},
              {"id":"Red","attributes":{"long_name":"Red Line","color":"DA291C","text_color":"FFFFFF","sort_order":10010,
                "direction_names":["South","North"],"direction_destinations":["Ashmont/Braintree","Alewife"]}}]}
            """;
        var client = new MbtaClient(new HttpClient(new StubHandler(json)), new ConfigurationBuilder().Build(),
            new MemoryCache(new MemoryCacheOptions()));

        var routes = await client.GetSubwayRoutesAsync();

        Assert.Equal(new[] { "Red", "Blue" }, routes.Select(r => r.Id));
        Assert.Equal("Red Line", routes[0].Attributes.LongName);
        Assert.Equal(new[] { "Ashmont/Braintree", "Alewife" }, routes[0].Attributes.DirectionDestinations);
    }

    [Fact]
    public async Task GetSubwayVehiclesAsync_JoinsStopNames_SkipsTrainsWithoutLocation()
    {
        const string json = """
            {"data":[
              {"id":"R-1","attributes":{"latitude":42.3,"longitude":-71.06,"bearing":85,"direction_id":1,"current_status":"IN_TRANSIT_TO",
                "carriages":[{"label":"1500","occupancy_status":"FEW_SEATS_AVAILABLE","occupancy_percentage":34},
                             {"label":"1501","occupancy_status":"NO_DATA_AVAILABLE","occupancy_percentage":null}]},
               "relationships":{"route":{"data":{"id":"Red"}},"stop":{"data":{"id":"70088"}}}},
              {"id":"R-2","attributes":{"latitude":42.4,"longitude":-71.1,"bearing":null,"direction_id":0,"current_status":"STOPPED_AT"},
               "relationships":{"route":{"data":{"id":"Red"}},"stop":{"data":null}}},
              {"id":"R-3","attributes":{"latitude":null,"longitude":null,"direction_id":0},
               "relationships":{"route":{"data":{"id":"Red"}}}}],
             "included":[{"id":"70088","type":"stop","attributes":{"name":"Savin Hill"},
               "relationships":{"parent_station":{"data":{"id":"place-shmnl","type":"stop"}}}}]}
            """;
        var client = new MbtaClient(new HttpClient(new StubHandler(json)), new ConfigurationBuilder().Build(),
            new MemoryCache(new MemoryCacheOptions()));

        var vehicles = await client.GetSubwayVehiclesAsync();

        Assert.Equal(new[] { "R-1", "R-2" }, vehicles.Select(v => v.Id));
        Assert.Equal(new MbtaVehicle("R-1", "Red", 1, 42.3, -71.06, 85, "IN_TRANSIT_TO", "Savin Hill", "place-shmnl", vehicles[0].Cars), vehicles[0]);
        // Each car's crowding, front to back; a car without data is null, not a guess.
        Assert.Equal(new[] { new MbtaCar("FEW_SEATS_AVAILABLE", 34), new MbtaCar(null, null) }, vehicles[0].Cars);
        Assert.Empty(vehicles[1].Cars); // no carriages reported
        Assert.Null(vehicles[1].StopName);
        Assert.Null(vehicles[1].StationId);
        Assert.Null(vehicles[1].Bearing);
    }

    [Fact]
    public async Task GetSubwayAlertsAsync_ParsesSnakeCase_ForSubwayAlertsInEffectNow()
    {
        const string json = """
            {"data":[{"id":"1033333","attributes":{"effect":"SUSPENSION","severity":7,
              "header":"Green Line: No trains between North Station & Kenmore.","description":"Use shuttle buses.",
              "service_effect":"Suspension of service on Green Line","timeframe":"through Sunday","url":null,
              "informed_entity":[{"route":"Green-B","stop":"place-pktrm","direction_id":null,"activities":["BOARD"]}]}}]}
            """;
        var handler = new StubHandler(json);
        var client = new MbtaClient(new HttpClient(handler), new ConfigurationBuilder().Build(),
            new MemoryCache(new MemoryCacheOptions()));

        var alert = Assert.Single(await client.GetSubwayAlertsAsync());

        Assert.Equal("SUSPENSION", alert.Attributes.Effect);
        Assert.Equal(7, alert.Attributes.Severity);
        Assert.Equal("Suspension of service on Green Line", alert.Attributes.ServiceEffect);
        Assert.Equal("through Sunday", alert.Attributes.Timeframe);
        var entity = Assert.Single(alert.Attributes.InformedEntity);
        Assert.Equal(("Green-B", "place-pktrm", (int?)null), (entity.Route, entity.Stop, entity.DirectionId));
        Assert.Contains("filter[route_type]=0,1&filter[datetime]=NOW", Uri.UnescapeDataString(handler.Urls[0]));
    }

    [Fact]
    public async Task GetSubwayShapesAsync_JoinsTripsToShapes_ForAllSubwayRoutes()
    {
        // Served for both the /routes and /route_patterns calls: each parse reads only the fields it needs.
        const string json = """
            {"data":[{"id":"Red","attributes":{"sort_order":1}}],
             "included":[
               {"id":"canonical-Red-C1-0","type":"trip","relationships":{"route":{"data":{"id":"Red"}},"shape":{"data":{"id":"s1"}}}},
               {"id":"s1","type":"shape","attributes":{"polyline":"_p~iF~ps|U"}}]}
            """;
        var handler = new StubHandler(json);
        var client = new MbtaClient(new HttpClient(handler), new ConfigurationBuilder().Build(),
            new MemoryCache(new MemoryCacheOptions()));

        var shape = Assert.Single(await client.GetSubwayShapesAsync());

        Assert.Equal(new MbtaShape("Red", "_p~iF~ps|U"), shape);
        Assert.Contains("filter[route]=Red&filter[canonical]=true", Uri.UnescapeDataString(handler.Urls[1]));
    }

    private static MbtaClient Client(HttpMessageHandler handler, MemoryCache? cache = null, string? apiKey = null) =>
        new(new HttpClient(handler),
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Mbta:ApiKey"] = apiKey }).Build(),
            cache ?? new MemoryCache(new MemoryCacheOptions()));

    // Throws what HttpClient throws on its 10-second timeout.
    private class TimeoutHandler : HttpMessageHandler
    {
        public int Requests;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Requests);
            throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout of 10 seconds elapsing.");
        }
    }

    // Records the headers of each request.
    private class HeaderHandler : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"data\":[]}", Encoding.UTF8, "application/json") });
        }
    }

    [Theory]
    [InlineData("secret-key", true)]
    [InlineData("  ", false)]
    [InlineData(null, false)]
    public async Task TheApiKey_IsSentOnlyWhenConfigured(string? apiKey, bool sent)
    {
        var handler = new HeaderHandler();

        await Client(handler, apiKey: apiKey).GetSubwayRoutesAsync();

        Assert.Equal(sent, Assert.Single(handler.Requests).Headers.Contains("x-api-key"));
    }

    [Fact]
    public async Task ATimeout_IsKeptFiveSeconds_LikeAnyFailure()
    {
        var handler = new TimeoutHandler();
        var clock = new TestClock();
        var client = Client(handler, new MemoryCache(new MemoryCacheOptions { Clock = clock }));

        await Assert.ThrowsAnyAsync<TaskCanceledException>(() => client.GetPredictionsAsync("place-pktrm", "Red"));
        await Assert.ThrowsAnyAsync<TaskCanceledException>(() => client.GetPredictionsAsync("place-pktrm", "Red"));
        Assert.Equal(1, handler.Requests);

        clock.UtcNow += MbtaClient.FailureCacheDuration + TimeSpan.FromSeconds(1);
        await Assert.ThrowsAnyAsync<TaskCanceledException>(() => client.GetPredictionsAsync("place-pktrm", "Red"));
        Assert.Equal(2, handler.Requests);
    }

    [Fact]
    public async Task AnAnswer_IsKeptForItsCacheTime_ThenAskedForAgain()
    {
        var handler = new StubHandler("{\"data\":[]}");
        var clock = new TestClock();
        var client = Client(handler, new MemoryCache(new MemoryCacheOptions { Clock = clock }));

        await client.GetPredictionsAsync("place-pktrm", "Red");
        clock.UtcNow += MbtaClient.PredictionCacheDuration - TimeSpan.FromSeconds(1);
        await client.GetPredictionsAsync("place-pktrm", "Red");
        Assert.Single(handler.Urls);

        clock.UtcNow += TimeSpan.FromSeconds(2);
        await client.GetPredictionsAsync("place-pktrm", "Red");
        Assert.Equal(2, handler.Urls.Count);
    }

    [Fact]
    public async Task ANullBody_IsAnEmptyAnswer()
    {
        Assert.Empty(await Client(new StubHandler("null")).GetSubwayAlertsAsync());
    }

    [Fact]
    public async Task ANonJsonBody_Throws_InsteadOfAnsweringWithNothing()
    {
        // A proxy's HTML error page with a 200: the caller fails rather than telling riders there are no trains.
        var client = Client(new StubHandler("<html><body>Service Temporarily Unavailable</body></html>"));

        await Assert.ThrowsAnyAsync<System.Text.Json.JsonException>(() => client.GetPredictionsAsync("place-pktrm", "Red"));
    }

    [Fact]
    public async Task UnknownFieldsAndRouteTypes_AreIgnored()
    {
        // MBTA adds fields over time, and a type the app doesn't know (4, ferry) must not break parsing.
        const string json = """
            {"jsonapi":{"version":"1.0"},"links":{},"data":[
              {"id":"Boat-F1","type":"route","attributes":{"long_name":"Hingham/Hull Ferry","type":4,"sort_order":30001,"fare_class":"Ferry","new_field":{"x":1}},
               "relationships":{"line":{"data":{"id":"line-Ferry"}}}}]}
            """;

        var route = Assert.Single(await Client(new StubHandler(json)).GetBusRoutesAsync());

        Assert.Equal(("Boat-F1", 4, ""), (route.Id, route.Attributes.Type, route.Attributes.ShortName));
        Assert.Empty(route.Attributes.DirectionNames);
    }

    [Fact]
    public async Task GetStopDtosAsync_ParsesStops_OneDirection_AndKeepsMissingCoordinatesNull()
    {
        const string json = """
            {"data":[
              {"id":"110","attributes":{"name":"Massachusetts Ave @ Holyoke St","latitude":42.373,"longitude":-71.118,"wheelchair_boarding":1}},
              {"id":"no-place","attributes":{"name":"Somewhere","latitude":null}}]}
            """;
        var handler = new StubHandler(json);

        var stops = await Client(handler).GetStopDtosAsync("1", 0);

        Assert.Equal(new[] { "110", "no-place" }, stops.Select(s => s.Id));
        Assert.Equal((42.373, -71.118, 1), (stops[0].Attributes.Latitude!.Value, stops[0].Attributes.Longitude!.Value, stops[0].Attributes.WheelchairBoarding!.Value));
        Assert.Null(stops[1].Attributes.Latitude);
        Assert.Null(stops[1].Attributes.Longitude);
        Assert.Null(stops[1].Attributes.WheelchairBoarding);
        Assert.Contains("filter[route]=1&filter[direction_id]=0", Uri.UnescapeDataString(handler.Urls[0]));
    }

    [Fact]
    public async Task GetStopDtosAsync_WithoutADirection_AsksForBoth()
    {
        var handler = new StubHandler("{\"data\":[]}");

        await Client(handler).GetStopDtosAsync("Red");

        Assert.DoesNotContain("direction_id", handler.Urls[0]);
    }

    [Fact]
    public async Task GetSchedulesAsync_KeepsOnlyTripsStillToCome_ThatTakePassengers()
    {
        // MBTA's window starts up to 10 minutes back; times here are relative to the real clock, which the client reads.
        var now = DateTimeOffset.UtcNow;
        var json = """
            {"data":[
              {"attributes":{"departure_time":"MINUS5","direction_id":0},"relationships":{"route":{"data":{"id":"Red"}}}},
              {"attributes":{"departure_time":"PLUS5","direction_id":1},"relationships":{"route":{"data":{"id":"Red"}}}},
              {"attributes":{"departure_time":"PLUS6","direction_id":0,"pickup_type":1},"relationships":{"route":{"data":{"id":"Red"}}}},
              {"attributes":{"departure_time":null,"direction_id":0},"relationships":{"route":{"data":{"id":"Red"}}}},
              {"attributes":{"departure_time":"PLUS9","direction_id":0,"pickup_type":0},"relationships":{"route":{"data":{"id":"Mattapan"}},"added_routes":{"data":[]}}}]}
            """
            .Replace("MINUS5", now.AddMinutes(-5).ToString("O")).Replace("PLUS5", now.AddMinutes(5).ToString("O"))
            .Replace("PLUS6", now.AddMinutes(6).ToString("O")).Replace("PLUS9", now.AddMinutes(9).ToString("O"));

        var departures = await Client(new StubHandler(json)).GetSchedulesAsync("place-asmnl", "Mattapan,Red");

        Assert.Equal(new[] { ("Red", 1), ("Mattapan", 0) }, departures.Select(d => (d.RouteId, d.DirectionId)));
    }

    [Fact]
    public async Task GetRouteShapesAsync_KeepsTypicalPatterns_EachShapeOnce()
    {
        const string json = """
            {"data":[
              {"id":"1-_-0","attributes":{"typicality":1},"relationships":{"representative_trip":{"data":{"id":"t0"}}}},
              {"id":"1-_-1","attributes":{"typicality":1},"relationships":{"representative_trip":{"data":{"id":"t1"}}}},
              {"id":"1-3-0","attributes":{"typicality":1},"relationships":{"representative_trip":{"data":{"id":"t0b"}}}},
              {"id":"1-detour","attributes":{"typicality":3},"relationships":{"representative_trip":{"data":{"id":"t9"}}}}],
             "included":[
               {"id":"t0","type":"trip","relationships":{"route":{"data":{"id":"1"}},"shape":{"data":{"id":"s0"}}}},
               {"id":"t0b","type":"trip","relationships":{"route":{"data":{"id":"1"}},"shape":{"data":{"id":"s0"}}}},
               {"id":"t1","type":"trip","relationships":{"shape":{"data":{"id":"s1"}}}},
               {"id":"t9","type":"trip","relationships":{"route":{"data":{"id":"1"}},"shape":{"data":{"id":"s9"}}}},
               {"id":"s0","type":"shape","attributes":{"polyline":"out"}},
               {"id":"s1","type":"shape","attributes":{"polyline":"back"}},
               {"id":"s9","type":"shape","attributes":{"polyline":"detour"}}]}
            """;
        var handler = new StubHandler(json);

        var shapes = await Client(handler).GetRouteShapesAsync("1");

        // t1 has no route relationship: it's the route asked for.
        Assert.Equal(new[] { new MbtaShape("1", "out"), new MbtaShape("1", "back") }, shapes);
        Assert.DoesNotContain("filter[typicality]", Uri.UnescapeDataString(handler.Urls[0])); // MBTA rejects it
    }

    [Fact]
    public async Task GetRouteShapesAsync_WithNoTypicalPattern_KeepsThemAll_ButNotShapelessTrips()
    {
        const string json = """
            {"data":[{"id":"p","attributes":{"typicality":2},"relationships":{"representative_trip":{"data":{"id":"t"}}}}],
             "included":[
               {"id":"t","type":"trip","relationships":{"route":{"data":{"id":"708"}},"shape":{"data":{"id":"s"}}}},
               {"id":"u","type":"trip","relationships":{"route":{"data":{"id":"708"}},"shape":{"data":null}}},
               {"id":"s","type":"shape","attributes":{"polyline":"ct3"}}]}
            """;

        Assert.Equal(new MbtaShape("708", "ct3"), Assert.Single(await Client(new StubHandler(json)).GetRouteShapesAsync("708")));
    }

    [Fact]
    public async Task GetRouteVehiclesAsync_GivesABusOneCar_ForItsWholeCrowding()
    {
        const string json = """
            {"data":[
              {"id":"y1234","attributes":{"latitude":42.34,"longitude":-71.05,"direction_id":0,"occupancy_status":"MANY_SEATS_AVAILABLE","occupancy_percentage":10},
               "relationships":{"route":{"data":{"id":"741"}},"stop":{"data":{"id":"74611"}}}},
              {"id":"y5678","attributes":{"latitude":42.35,"longitude":-71.06,"direction_id":1,"carriages":[]},
               "relationships":{"route":null}}]}
            """;
        var handler = new StubHandler(json);

        var buses = await Client(handler).GetRouteVehiclesAsync("741,742");

        Assert.Equal(new[] { new MbtaCar("MANY_SEATS_AVAILABLE", 10) }, buses[0].Cars);
        // A stop missing from "included" isn't guessed at.
        Assert.Equal(((string?)null, (string?)null), (buses[0].StopName, buses[0].StationId));
        Assert.Equal(("", (string?)null), (buses[1].RouteId, buses[1].StationId));
        Assert.Empty(buses[1].Cars);
        Assert.Contains("filter[route]=741,742&include=stop", Uri.UnescapeDataString(handler.Urls[0]));
    }

    [Theory]
    [InlineData("Red", "filter[route]=Red&filter[lifecycle]=UPCOMING,ONGOING_UPCOMING")]
    [InlineData(null, "filter[route_type]=0,1&filter[lifecycle]=UPCOMING,ONGOING_UPCOMING")]
    public async Task GetUpcomingAlertsAsync_IsTheRoutesOrTheWholeSubways(string? routeIds, string expected)
    {
        var handler = new StubHandler("{\"data\":[]}");

        await Client(handler).GetUpcomingAlertsAsync(routeIds);

        Assert.Contains(expected, Uri.UnescapeDataString(handler.Urls[0]));
    }

    [Fact]
    public async Task GetRouteAlertsAsync_ParsesAlertsWithoutOptionalFields()
    {
        const string json = """
            {"data":[{"id":"9","attributes":{"effect":"DETOUR","severity":3,"header":"Route 1 detoured.","active_period":[{"start":"2026-10-12T05:00:00-04:00","end":null}],
              "informed_entity":[{"route":"1","route_type":3}]}}]}
            """;
        var handler = new StubHandler(json);

        var alert = Assert.Single(await Client(handler).GetRouteAlertsAsync("1"));

        Assert.Null(alert.Attributes.ServiceEffect);
        Assert.Null(alert.Attributes.Description);
        Assert.Null(Assert.Single(alert.Attributes.ActivePeriod).End);
        var entity = Assert.Single(alert.Attributes.InformedEntity);
        Assert.Equal(("1", (string?)null, (int?)null), (entity.Route, entity.Stop, entity.DirectionId));
        Assert.Contains("filter[route]=1&filter[datetime]=NOW", Uri.UnescapeDataString(handler.Urls[0]));
    }

    [Fact]
    public async Task GetAccessAlertsAsync_LeavesTheSummary_WhenTheFacilityIsMissingOrUnnamed()
    {
        const string json = """
            {"data":[
              {"id":"1","attributes":{"effect":"ELEVATOR_CLOSURE","severity":3,"header":"h","service_effect":"Harvard elevator unavailable",
                "informed_entity":[{"stop":"place-harsq","facility":"999"}]}},
              {"id":"2","attributes":{"effect":"ELEVATOR_CLOSURE","severity":3,"header":"h","service_effect":"Harvard elevator unavailable",
                "informed_entity":[{"stop":"place-harsq","facility":"808"}]}},
              {"id":"3","attributes":{"effect":"ACCESS_ISSUE","severity":3,"header":"h","service_effect":"Harvard lift unavailable",
                "informed_entity":[{"stop":"place-harsq"},{"stop":"place-harsq","facility":"707"}]}}],
             "included":[
               {"id":"808","type":"facility","attributes":{"short_name":null,"type":"ELEVATOR"}},
               {"id":"707","type":"facility","attributes":{"short_name":"Lobby to platform","type":"PORTABLE_BOARDING_LIFT"}}]}
            """;

        var alerts = await Client(new StubHandler(json)).GetAccessAlertsAsync("place-harsq");

        Assert.Equal(
            new[] { "Harvard elevator unavailable", "Harvard elevator unavailable", "Portable boarding lift 707: Lobby to platform" },
            alerts.Select(a => a.Attributes.ServiceEffect));
    }
}
