using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using NextTrain.Api.Services;
using NextTrain.Core.Domain;

namespace NextTrain.Api.Controllers
{
    /// <summary>
    /// Every bus stop, at once and compactly (about 7,000), so the app can search them and find the ones near you
    /// on the device: your location never leaves the phone, so the app can't ask the server what's nearby.
    /// Subway stations, including the ones buses stop at, come from /stations.
    /// </summary>
    [ApiController]
    [Route("bus-stops")]
    public class BusStopsController : ControllerBase
    {
        // GET /bus-stops. Stops change at most daily: kept in memory for 10 minutes here, and an hour in the app.
        // Kept as the finished JSON (~213 KB), written as MVC writes it, so each request is a copy of bytes rather than
        // serializing 7,000 stops again. MVC's writer leaves characters like ' and é unescaped when no encoder is set, so
        // the same is done here: older apps get the exact bytes they got before.
        [HttpGet]
        [ProducesResponseType<IReadOnlyList<BusStopResponse>>(StatusCodes.Status200OK)]
        public async Task<IActionResult> GetAll(
            [FromServices] StationLookupService lookup, [FromServices] IMemoryCache cache, [FromServices] IOptions<JsonOptions> json)
        {
            Response.Headers.CacheControl = "public, max-age=3600";
            var bytes = await cache.GetOrCreateAsync("bus-stops", async entry =>
            {
                entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(10);
                var stops = (await lookup.GetBusStopsAsync()).Select(BusStopResponse.From).ToList();
                var options = json.Value.JsonSerializerOptions;
                return JsonSerializer.SerializeToUtf8Bytes(stops,
                    new JsonSerializerOptions(options) { Encoder = options.Encoder ?? JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
            });
            return File(bytes!, "application/json; charset=utf-8");
        }
    }

    // BusRoutes: "route:direction" pairs, e.g. "1:0,741:1". Coordinates to 5 decimals (about a meter). Landmark: the
    // nearest big, recognizable place ("Taco Bell"), left out where there's none.
    public record BusStopResponse(
        string MbtaStopId, string Name, double Latitude, double Longitude, string BusRoutes, bool? IsAccessible,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Landmark)
    {
        public static BusStopResponse From(Station s) =>
            new(s.MbtaStopId, s.Name, Math.Round(s.Latitude, 5), Math.Round(s.Longitude, 5), s.BusRoutes ?? "", s.IsAccessible, s.Landmark);
    }
}
