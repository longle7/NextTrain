using System.Net;
using System.Net.Http.Json;
using System.Text;
using Microsoft.AspNetCore.Mvc.Testing;
using NextTrain.Api.Controllers;
using NextTrain.Core.Domain;

namespace NextTrain.Tests;

/// <summary>
/// What clients can send to /commutes and /me, edge by edge: the X-User-Id header, malformed bodies, and the exact
/// JSON the App Store versions read. Anyone can call these, so every bad input must be a 400 (never a 500) and must
/// leave stored data alone.
/// </summary>
public class CommuteInputTests : IDisposable
{
    private readonly WebApplicationFactory<Program> _factory;

    public CommuteInputTests()
    {
        using (var db = TestDb.CreateClean())
        {
            db.Stations.Add(new Station { MbtaStopId = "place-pktrm", Name = "Park Street", Latitude = 42.3564, Longitude = -71.0624, RouteId = "Green-B,Red" });
            db.SaveChanges();
        }

        _factory = TestDb.Api();
    }

    public void Dispose() => _factory.Dispose();

    private HttpClient ClientFor(string? userId)
    {
        var client = _factory.CreateClient();
        if (userId is not null) client.DefaultRequestHeaders.TryAddWithoutValidation("X-User-Id", userId);
        return client;
    }

    private static CommuteRequest Request(string start = "07:45", string end = "08:15", string days = "Mon,Tue,Wed,Thu,Fri") =>
        new("place-pktrm", "Red", 0, TimeOnly.Parse(start), TimeOnly.Parse(end), days);

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    private static async Task<int> CreateAsync(HttpClient client) =>
        (await (await client.PostAsJsonAsync("/commutes", Request())).Content.ReadFromJsonAsync<CommuteResponse>())!.Id;

    private static int StoredCommutes()
    {
        using var db = TestDb.Open();
        return db.UserCommutes.Count();
    }

    // ---- X-User-Id -------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(null)]   // no header
    [InlineData("")]     // empty
    public async Task UserId_MissingOrEmpty_Returns400OnEveryUserEndpoint(string? userId)
    {
        using var client = ClientFor(userId);

        foreach (var response in new[]
        {
            await client.GetAsync("/commutes"),
            await client.GetAsync("/commutes/1"),
            await client.PostAsJsonAsync("/commutes", Request()),
            await client.PutAsJsonAsync("/commutes/1", Request()),
            await client.DeleteAsync("/commutes/1"),
            await client.DeleteAsync("/me"),
            await client.PutAsJsonAsync("/me/push-token", new PushTokenRequest(new string('a', 64))),
            await client.DeleteAsync("/me/push-token"),
            await client.PutAsJsonAsync("/me/live-activity", new LiveActivityRequest(1, new string('a', 64), 0)),
            await client.DeleteAsync("/me/live-activity"),
        })
        {
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        }
        Assert.Equal(0, StoredCommutes());
    }

    [Fact]
    public async Task UserId_Over100Characters_Returns400_And100IsFine()
    {
        using var tooLong = ClientFor(new string('u', 101));
        using var longest = ClientFor(new string('u', 100));

        Assert.Equal(HttpStatusCode.BadRequest, (await tooLong.PostAsJsonAsync("/commutes", Request())).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await tooLong.DeleteAsync("/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await longest.PostAsJsonAsync("/commutes", Request())).StatusCode);
    }

    [Fact]
    public async Task UserId_IsCaseSensitive_SoAliceAndALICEAreDifferentUsers()
    {
        using var alice = ClientFor("alice");
        using var upper = ClientFor("ALICE");
        var id = await CreateAsync(alice);

        Assert.Equal(HttpStatusCode.NotFound, (await upper.GetAsync($"/commutes/{id}")).StatusCode);
        Assert.Empty((await upper.GetFromJsonAsync<List<CommuteResponse>>("/commutes"))!);
    }

    // ---- Routes and IDs --------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("/commutes/abc")]
    [InlineData("/commutes/1.5")]
    [InlineData("/commutes/99999999999")] // bigger than an int
    public async Task CommuteId_NotAnInt_Returns404(string url)
    {
        using var alice = ClientFor("alice");

        Assert.Equal(HttpStatusCode.NotFound, (await alice.GetAsync(url)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await alice.DeleteAsync(url)).StatusCode);
    }

    [Fact]
    public async Task UnknownCommute_Returns404()
    {
        using var alice = ClientFor("alice");

        Assert.Equal(HttpStatusCode.NotFound, (await alice.GetAsync("/commutes/0")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await alice.PutAsJsonAsync("/commutes/-1", Request())).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await alice.DeleteAsync("/commutes/2147483647")).StatusCode);
    }

    // ---- Bodies ----------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("")]                      // empty body
    [InlineData("not json")]
    [InlineData("[]")]                    // an array, not an object
    [InlineData("""{"mbtaStopId":"place-pktrm","windowStart":"07:45","windowEnd":"08:15"}""")] // no route
    [InlineData("""{"routeId":"Red","windowStart":"07:45","windowEnd":"08:15"}""")]           // no station
    [InlineData("""{"mbtaStopId":"place-pktrm","routeId":"Red","windowStart":"25:00","windowEnd":"26:00"}""")]
    [InlineData("""{"mbtaStopId":"place-pktrm","routeId":"Red","windowStart":"7:45am","windowEnd":"08:15"}""")]
    [InlineData("""{"mbtaStopId":"place-pktrm","routeId":"Red","directionId":"zero","windowStart":"07:45","windowEnd":"08:15"}""")]
    [InlineData("""{"mbtaStopId":"place-pktrm","routeId":"Red","directionId":2,"windowStart":"07:45","windowEnd":"08:15"}""")]
    [InlineData("""{"mbtaStopId":"place-pktrm","routeId":"Red","directionId":-1,"windowStart":"07:45","windowEnd":"08:15"}""")]
    [InlineData("""{"mbtaStopId":"place-pktrm","routeId":"Red","windowStart":"07:45","windowEnd":"08:15","activeDays":null}""")]
    [InlineData("""{"mbtaStopId":"place-pktrm","routeId":"Red","windowStart":"07:45","windowEnd":"08:15","activeDays":5}""")]
    [InlineData("""{"mbtaStopId":null,"routeId":"Red","windowStart":"07:45","windowEnd":"08:15"}""")]
    public async Task Create_MalformedBody_Returns400_AndStoresNothing(string body)
    {
        using var alice = ClientFor("alice");

        var response = await alice.PostAsync("/commutes", Json(body));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, StoredCommutes());
    }

    [Theory]
    [InlineData("07:45", "07:45", "Mon")]           // a window with no length
    [InlineData("22:00", "01:00", "Mon")]           // past midnight: not supported, the end must come later the same day
    [InlineData("07:45", "08:15", "mon")]           // day names are case-sensitive
    [InlineData("07:45", "08:15", "Monday")]
    [InlineData("07:45", "08:15", "Mon;Tue")]
    [InlineData("07:45", "08:15", " , ,")]          // only separators
    [InlineData("07:45", "08:15", "Mon,Lun")]       // one bad day spoils the list
    [InlineData("07:45", "08:15", "Ｍon")]          // a full-width letter that looks like M
    public async Task Create_BadWindowOrDays_Returns400(string start, string end, string days)
    {
        using var alice = ClientFor("alice");

        var response = await alice.PostAsJsonAsync("/commutes", Request(start, end, days));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, StoredCommutes());
    }

    [Theory]
    [InlineData("Mon,Mon,Mon", "Mon")]                                      // duplicates collapse
    [InlineData("Sun,Sat,Fri,Thu,Wed,Tue,Mon", "Mon,Tue,Wed,Thu,Fri,Sat,Sun")] // Mon..Sun order
    [InlineData(" Tue ,, Wed ", "Tue,Wed")]                                 // spaces and empty entries ignored
    public async Task Create_ActiveDays_AreNormalized(string days, string stored)
    {
        using var alice = ClientFor("alice");

        var commute = (await (await alice.PostAsJsonAsync("/commutes", Request(days: days))).Content.ReadFromJsonAsync<CommuteResponse>())!;

        Assert.Equal(stored, commute.ActiveDays);
    }

    [Fact]
    public async Task Create_WithoutActiveDays_DefaultsToWeekdays()
    {
        using var alice = ClientFor("alice");

        var response = await alice.PostAsync("/commutes",
            Json("""{"mbtaStopId":"place-pktrm","routeId":"Red","windowStart":"07:45","windowEnd":"08:15"}"""));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal("Mon,Tue,Wed,Thu,Fri", (await response.Content.ReadFromJsonAsync<CommuteResponse>())!.ActiveDays);
    }

    [Theory]
    [InlineData("place-pktrm' OR '1'='1")]
    [InlineData("PLACE-PKTRM")]                     // station IDs are case-sensitive
    [InlineData("pärk-street")]
    public async Task Create_StationIdThatIsntOneOfOurs_Returns400(string stopId)
    {
        using var alice = ClientFor("alice");

        var response = await alice.PostAsJsonAsync("/commutes", Request() with { MbtaStopId = stopId });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, StoredCommutes());
    }

    [Theory]
    [InlineData("red")]             // route IDs are case-sensitive
    [InlineData("Red,Green-B")]     // one route per commute
    [InlineData("")]
    public async Task Create_RouteThatIsntExactlyOneOfTheStations_Returns400(string route)
    {
        using var alice = ClientFor("alice");

        var response = await alice.PostAsJsonAsync("/commutes", Request() with { RouteId = route });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Create_Invalid_ListsEveryProblemAtOnce()
    {
        using var alice = ClientFor("alice");

        var response = await alice.PostAsJsonAsync("/commutes", Request("09:00", "08:00", "Funday") with { RouteId = "Blue" });
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("\"RouteId\"", body);
        Assert.Contains("\"WindowEnd\"", body);
        Assert.Contains("\"ActiveDays\"", body);
    }

    [Theory]
    [InlineData("""{"transferStopId":"place-gover"}""")]                         // a station but no route
    [InlineData("""{"transferRouteId":"Blue","transferDirectionId":1}""")]      // a route but no station
    [InlineData("""{"transferStopId":"place-gover","transferRouteId":"a/b","transferDirectionId":1}""")]
    [InlineData("""{"transferStopId":"place-gover","transferRouteId":"Blue","transferDirectionId":2}""")]
    [InlineData("""{"transferStopId":"place-gover","transferRouteId":"Blue","transferDirectionId":1,"transferMinutes":0}""")]
    [InlineData("""{"transferStopId":"xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx","transferRouteId":"Blue","transferDirectionId":1}""")] // 51 characters
    [InlineData("""{"transferStopId":"place-gover","transferRouteId":"Blue","transferDirectionId":1,"transferFromStopId":"xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx"}""")]
    public async Task Create_BadTransferFields_Returns400(string transfer)
    {
        using var alice = ClientFor("alice");
        var body = """{"mbtaStopId":"place-pktrm","routeId":"Red","windowStart":"07:45","windowEnd":"08:15",""" + transfer.TrimStart('{');

        Assert.Equal(HttpStatusCode.BadRequest, (await alice.PostAsync("/commutes", Json(body))).StatusCode);
        Assert.Equal(0, StoredCommutes());
    }

    [Fact]
    public async Task Create_WhereYouGetOff_WithoutATransfer_IsIgnored()
    {
        using var alice = ClientFor("alice");

        var response = await alice.PostAsJsonAsync("/commutes", Request() with { TransferFromStopId = "place-gover", TransferMinutes = 5 });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.DoesNotContain("transfer", await response.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Update_Invalid_Returns400_AndLeavesTheCommuteAsItWas()
    {
        using var alice = ClientFor("alice");
        var id = await CreateAsync(alice);
        var before = await alice.GetStringAsync($"/commutes/{id}");

        Assert.Equal(HttpStatusCode.BadRequest, (await alice.PutAsJsonAsync($"/commutes/{id}", Request("09:00", "08:00"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await alice.PutAsync($"/commutes/{id}", Json("not json"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await alice.PutAsJsonAsync($"/commutes/{id}", Request() with { MbtaStopId = "place-nope" })).StatusCode);

        Assert.Equal(before, await alice.GetStringAsync($"/commutes/{id}"));
    }

    [Fact]
    public async Task Update_AtTheLimit_StillWorks()
    {
        using var alice = ClientFor("alice");
        var id = await CreateAsync(alice);
        for (var i = 1; i < CommutesController.MaxCommutesPerUser; i++) await CreateAsync(alice);

        Assert.Equal(HttpStatusCode.OK, (await alice.PutAsJsonAsync($"/commutes/{id}", Request("17:00", "17:30"))).StatusCode);
    }

    [Fact]
    public async Task Delete_Twice_IsNotFoundTheSecondTime()
    {
        using var alice = ClientFor("alice");
        var id = await CreateAsync(alice);

        Assert.Equal(HttpStatusCode.NoContent, (await alice.DeleteAsync($"/commutes/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await alice.DeleteAsync($"/commutes/{id}")).StatusCode);
    }

    // ---- The JSON every app version reads --------------------------------------------------------------------------

    [Fact]
    public async Task Commute_WithoutATransfer_IsExactlyTheJsonThe10AppReads()
    {
        using var alice = ClientFor("alice");

        var created = await alice.PostAsJsonAsync("/commutes", Request());
        var id = (await created.Content.ReadFromJsonAsync<CommuteResponse>())!.Id;

        var expected = $$"""{"id":{{id}},"mbtaStopId":"place-pktrm","stationName":"Park Street","routeId":"Red","directionId":0,"windowStart":"07:45:00","windowEnd":"08:15:00","activeDays":"Mon,Tue,Wed,Thu,Fri"}""";
        Assert.Equal($"/commutes/{id}", created.Headers.Location?.AbsolutePath);
        JsonAssert.Same(expected, await alice.GetStringAsync($"/commutes/{id}"));
        JsonAssert.Same($"[{expected}]", await alice.GetStringAsync("/commutes"));
    }

    [Fact]
    public async Task Commutes_None_IsAnEmptyArray()
    {
        using var nobody = ClientFor("nobody");

        Assert.Equal("[]", await nobody.GetStringAsync("/commutes"));
    }

    // ---- /me -------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task DeleteMe_WithNothingStored_Returns204()
    {
        using var nobody = ClientFor("nobody");

        Assert.Equal(HttpStatusCode.NoContent, (await nobody.DeleteAsync("/me")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await nobody.DeleteAsync("/me/push-token")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await nobody.DeleteAsync("/me/live-activity")).StatusCode);
    }

    // DELETE /me must clear every table that stores a user's data. A new table with a UserId fails here until it's
    // added to MeController.Delete and to the list below.
    [Fact]
    public async Task DeleteMe_ClearsEveryTableWithAUserId_AndNobodyElsesRows()
    {
        using (var db = TestDb.Open())
        {
            var withUserId = db.Model.GetEntityTypes().Where(t => t.FindProperty("UserId") is not null).Select(t => t.ClrType.Name).Order();
            Assert.Equal(["LiveActivityToken", "PushDevice", "SentNotification", "UserCommute"], withUserId);
        }

        using var alice = ClientFor("alice");
        using var bob = ClientFor("bob");
        foreach (var (client, hex) in new[] { (alice, 'a'), (bob, 'b') })
        {
            var id = await CreateAsync(client);
            await client.PutAsJsonAsync("/me/push-token", new PushTokenRequest(new string(hex, 64)));
            await client.PutAsJsonAsync("/me/live-activity", new LiveActivityRequest(id, new string(hex, 160), DateTimeOffset.UtcNow.AddMinutes(30).ToUnixTimeSeconds()));
        }
        using (var db = TestDb.Open())
        {
            db.SentNotifications.AddRange(new SentNotification { UserId = "alice", AlertId = "1" }, new SentNotification { UserId = "bob", AlertId = "1" });
            db.SaveChanges();
        }

        Assert.Equal(HttpStatusCode.NoContent, (await alice.DeleteAsync("/me")).StatusCode);

        using var after = TestDb.Open();
        Assert.Equal(["bob"], after.UserCommutes.Select(c => c.UserId));
        Assert.Equal(["bob"], after.PushDevices.Select(d => d.UserId));
        Assert.Equal(["bob"], after.SentNotifications.Select(n => n.UserId));
        Assert.Equal(["bob"], after.LiveActivityTokens.Select(t => t.UserId));
    }

    [Theory]
    [InlineData(64, 'A', HttpStatusCode.NoContent)]   // upper-case hex is hex
    [InlineData(200, 'f', HttpStatusCode.NoContent)]  // the longest allowed
    [InlineData(63, 'a', HttpStatusCode.BadRequest)]  // too short
    [InlineData(64, 'g', HttpStatusCode.BadRequest)]
    public async Task PushToken_LengthAndHexEdges(int length, char hex, HttpStatusCode expected)
    {
        using var alice = ClientFor("alice");

        Assert.Equal(expected, (await alice.PutAsJsonAsync("/me/push-token", new PushTokenRequest(new string(hex, length)))).StatusCode);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"token":null}""")]
    [InlineData("""{"token":" aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"}""")] // a leading space
    [InlineData("""{"token":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\n"}""")]  // a trailing newline
    public async Task PushToken_MalformedBody_Returns400_AndStoresNothing(string body)
    {
        using var alice = ClientFor("alice");

        Assert.Equal(HttpStatusCode.BadRequest, (await alice.PutAsync("/me/push-token", Json(body))).StatusCode);
        using var db = TestDb.Open();
        Assert.Empty(db.PushDevices);
    }

    [Theory]
    [InlineData(63, HttpStatusCode.BadRequest)]
    [InlineData(64, HttpStatusCode.NoContent)]
    [InlineData(400, HttpStatusCode.NoContent)]
    [InlineData(401, HttpStatusCode.BadRequest)]
    public async Task LiveActivity_TokenLengthEdges(int length, HttpStatusCode expected)
    {
        using var alice = ClientFor("alice");
        var id = await CreateAsync(alice);

        var response = await alice.PutAsJsonAsync("/me/live-activity",
            new LiveActivityRequest(id, new string('a', length), DateTimeOffset.UtcNow.AddMinutes(30).ToUnixTimeSeconds()));

        Assert.Equal(expected, response.StatusCode);
    }

    // Already over, just past a day (seconds from now, worked out when the test runs, not when xunit lists the cases),
    // and Unix times DateTimeOffset can't represent at all.
    [Theory]
    [InlineData(-1L, true)]
    [InlineData(24L * 3600 + 300, true)]
    [InlineData(0L, false)]
    [InlineData(-1L, false)]
    [InlineData(long.MaxValue, false)]
    [InlineData(long.MinValue, false)]
    [InlineData(253402300800L, false)] // one second after the year 9999
    public async Task LiveActivity_EndsAtOutsideTheNextDay_Returns400(long value, bool fromNow)
    {
        var endsAt = fromNow ? DateTimeOffset.UtcNow.ToUnixTimeSeconds() + value : value;
        using var alice = ClientFor("alice");
        var id = await CreateAsync(alice);

        var response = await alice.PutAsJsonAsync("/me/live-activity", new LiveActivityRequest(id, new string('a', 64), endsAt));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var db = TestDb.Open();
        Assert.Empty(db.LiveActivityTokens);
    }

    [Fact]
    public async Task LiveActivity_UnknownCommute_Returns404()
    {
        using var alice = ClientFor("alice");

        var response = await alice.PutAsJsonAsync("/me/live-activity",
            new LiveActivityRequest(12345, new string('a', 64), DateTimeOffset.UtcNow.AddMinutes(30).ToUnixTimeSeconds()));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task LiveActivity_ATokenMovesToTheLatestUser()
    {
        using var alice = ClientFor("alice");
        using var bob = ClientFor("bob");
        var inHalfAnHour = DateTimeOffset.UtcNow.AddMinutes(30).ToUnixTimeSeconds();

        await alice.PutAsJsonAsync("/me/live-activity", new LiveActivityRequest(await CreateAsync(alice), new string('a', 64), inHalfAnHour));
        await bob.PutAsJsonAsync("/me/live-activity", new LiveActivityRequest(await CreateAsync(bob), new string('a', 64), inHalfAnHour));

        using var db = TestDb.Open();
        Assert.Equal("bob", Assert.Single(db.LiveActivityTokens).UserId);
    }
}
