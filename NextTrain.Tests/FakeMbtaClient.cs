using NextTrain.Core.Services;

namespace NextTrain.Tests;

/// <summary>
/// In-memory IMbtaClient: returns whatever the test puts in the dictionaries.
/// </summary>
public class FakeMbtaClient : IMbtaClient
{
    public Dictionary<string, List<MbtaStopDto>> StopsByRoute { get; } = new();

    // A route's stops one way (bus routes are imported per direction).
    public Dictionary<(string RouteId, int DirectionId), List<MbtaStopDto>> StopsByRouteDirection { get; } = new();

    // Keyed by MBTA stop ID. Set PredictionsError to simulate MBTA being down.
    public Dictionary<string, List<MbtaPredictionDto>> PredictionsByStop { get; } = new();
    public Exception? PredictionsError { get; set; }

    // The routes each predictions request asked MBTA about, e.g. "Red" or "Red,741".
    public List<string> PredictionRouteRequests { get; } = new();

    // Keyed by MBTA stop ID: the timetable, soonest first.
    public Dictionary<string, List<MbtaScheduledDeparture>> SchedulesByStop { get; } = new();

    public Task<IReadOnlyList<MbtaScheduledDeparture>> GetSchedulesAsync(string mbtaStopId, string routeIds) =>
        Task.FromResult<IReadOnlyList<MbtaScheduledDeparture>>(
            (SchedulesByStop.GetValueOrDefault(mbtaStopId) ?? new()).Where(s => routeIds.Split(',').Contains(s.RouteId)).ToList());

    // Keyed by MBTA stop ID: the timetable as MBTA sends it (build entries with Prediction(...)).
    public Dictionary<string, List<MbtaPredictionDto>> ScheduleDtosByStop { get; } = new();

    public Task<IReadOnlyList<MbtaPredictionDto>> GetScheduleDtosAsync(string mbtaStopId, string routeIds) =>
        Task.FromResult<IReadOnlyList<MbtaPredictionDto>>(ScheduleDtosByStop.GetValueOrDefault(mbtaStopId) ?? new());

    public List<MbtaRouteDto> Routes { get; } = new();
    public List<MbtaRouteDto> BusRoutes { get; } = new();

    public Task<IReadOnlyList<MbtaStopDto>> GetStopDtosAsync(string routeId, int? directionId = null) =>
        Task.FromResult<IReadOnlyList<MbtaStopDto>>(
            (directionId is null ? StopsByRoute.GetValueOrDefault(routeId) : StopsByRouteDirection.GetValueOrDefault((routeId, directionId.Value))) ?? new());

    public Task<IReadOnlyList<MbtaPredictionDto>> GetPredictionsAsync(string mbtaStopId, string routeIds)
    {
        PredictionRouteRequests.Add(routeIds);
        return PredictionsError is not null
            ? Task.FromException<IReadOnlyList<MbtaPredictionDto>>(PredictionsError)
            : Task.FromResult<IReadOnlyList<MbtaPredictionDto>>(PredictionsByStop.GetValueOrDefault(mbtaStopId) ?? new());
    }

    public Task<IReadOnlyList<MbtaRouteDto>> GetSubwayRoutesAsync() =>
        Task.FromResult<IReadOnlyList<MbtaRouteDto>>(Routes);

    public Task<IReadOnlyList<MbtaRouteDto>> GetBusRoutesAsync() =>
        Task.FromResult<IReadOnlyList<MbtaRouteDto>>(BusRoutes);

    // Set VehiclesError to simulate MBTA being down.
    public List<MbtaVehicle> Vehicles { get; } = new();
    public Exception? VehiclesError { get; set; }

    // Keyed by the route IDs asked for, e.g. "741".
    public Dictionary<string, List<MbtaVehicle>> RouteVehicles { get; } = new();

    public List<MbtaShape> Shapes { get; } = new();
    public Dictionary<string, List<MbtaShape>> RouteShapes { get; } = new();

    public Task<IReadOnlyList<MbtaVehicle>> GetSubwayVehiclesAsync() =>
        VehiclesError is not null
            ? Task.FromException<IReadOnlyList<MbtaVehicle>>(VehiclesError)
            : Task.FromResult<IReadOnlyList<MbtaVehicle>>(Vehicles);

    public Task<IReadOnlyList<MbtaVehicle>> GetRouteVehiclesAsync(string routeIds) =>
        Task.FromResult<IReadOnlyList<MbtaVehicle>>(RouteVehicles.GetValueOrDefault(routeIds) ?? new());

    public Task<IReadOnlyList<MbtaShape>> GetSubwayShapesAsync() =>
        Task.FromResult<IReadOnlyList<MbtaShape>>(Shapes);

    public Task<IReadOnlyList<MbtaShape>> GetRouteShapesAsync(string routeId) =>
        Task.FromResult<IReadOnlyList<MbtaShape>>(RouteShapes.GetValueOrDefault(routeId) ?? new());

    public List<MbtaAlertDto> Alerts { get; } = new();

    // Keyed by the route IDs asked for, e.g. "1,741".
    public Dictionary<string, List<MbtaAlertDto>> RouteAlerts { get; } = new();

    public Task<IReadOnlyList<MbtaAlertDto>> GetSubwayAlertsAsync() => Task.FromResult<IReadOnlyList<MbtaAlertDto>>(Alerts);

    public Task<IReadOnlyList<MbtaAlertDto>> GetRouteAlertsAsync(string routeIds) =>
        Task.FromResult<IReadOnlyList<MbtaAlertDto>>(RouteAlerts.GetValueOrDefault(routeIds) ?? new());

    // Keyed by the route IDs asked for; "" is the subway's (no routes given).
    public Dictionary<string, List<MbtaAlertDto>> UpcomingAlerts { get; } = new();

    // Keyed by MBTA stop ID.
    public Dictionary<string, List<MbtaAlertDto>> AccessAlerts { get; } = new();

    public Task<IReadOnlyList<MbtaAlertDto>> GetUpcomingAlertsAsync(string? routeIds) =>
        Task.FromResult<IReadOnlyList<MbtaAlertDto>>(UpcomingAlerts.GetValueOrDefault(routeIds ?? "") ?? new());

    public Task<IReadOnlyList<MbtaAlertDto>> GetAccessAlertsAsync(string mbtaStopId) =>
        Task.FromResult<IReadOnlyList<MbtaAlertDto>>(AccessAlerts.GetValueOrDefault(mbtaStopId) ?? new());

    // A prediction (or schedule entry) as MBTA sends it; times are ISO 8601 strings.
    public static MbtaPredictionDto Prediction(string route, int direction, string? departure, string? trip = null, string? arrival = null) => new()
    {
        Attributes = new()
        {
            DirectionId = direction,
            DepartureTime = departure is null ? null : DateTimeOffset.Parse(departure),
            ArrivalTime = arrival is null ? null : DateTimeOffset.Parse(arrival),
        },
        Relationships = new() { Route = new() { Data = new() { Id = route } }, Trip = new() { Data = new() { Id = trip ?? "" } } },
    };
}
