using System.Text.Json.Serialization;

namespace NextTrain.Core.Domain
{
    /// <summary>
    /// Represents an MBTA stop/station cached locally in SQL Server.
    /// </summary>
    public class Station
    {
        // Database ID (primary key).
        public int Id { get; set; }

        // MBTA's stop ID (e.g., "place-alwh" for Alewife).
        public string MbtaStopId { get; set; } = string.Empty;

        // Human-readable station name (e.g., "Alewife").
        public string Name { get; set; } = string.Empty;

        // Where the station is, for the map and "Near you".
        public double Latitude { get; set; }
        public double Longitude { get; set; }

        // The subway lines serving the station, comma-separated (e.g., "Orange,Red"). Empty for a bus-only stop.
        // Subway only on purpose: older app versions read this and know nothing about buses.
        public string RouteId { get; set; } = string.Empty;

        // The bus routes serving the stop, as "route:direction" pairs (e.g., "1:0,741:1"): a bus stop usually
        // serves one direction, since each side of the street is its own stop. Route IDs aren't the numbers riders
        // see (SL1 is "741"); RouteResponse.ShortName has those. Null when no bus stops here.
        public string? BusRoutes { get; set; }

        // Step-free access for wheelchairs, from MBTA. Null when MBTA has no information.
        public bool? IsAccessible { get; set; }

        // Average weekday boardings (all lines), from MBTA's published ridership counts. Null if unknown.
        public int? AverageWeekdayBoardings { get; set; }

        // A bus stop's nearest big, recognizable place ("Taco Bell"), so riders can tell same-named stops on each side
        // of a street apart: "Harvard St @ Beacon St (near Taco Bell)". From OpenStreetMap. Null for subway stations
        // and stops with nothing nearby.
        public string? Landmark { get; set; }

        // MBTA no longer lists this bus stop (it moved or closed), but a saved commute still uses it, so the import
        // kept it. Cleared if MBTA lists it again. Left out of /stations JSON while false, so older apps see no change.
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool Retired { get; set; }

        // Timestamps for auditing/cache freshness.
        public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
        public DateTime? UpdatedAtUtc { get; set; }
    }
}