using Microsoft.EntityFrameworkCore;
using NextTrain.Api.Data;
using NextTrain.Core.Domain;
using NextTrain.Core.Services;

namespace NextTrain.Api.Services
{
    /// <summary>
    /// Keeps Live Activities counting down with the app closed. Every minute, each registered Live Activity
    /// (PUT /me/live-activity) gets its commute's next three departures and worst alert through Apple's push service,
    /// the same ones the app would show. When the commute window is over, or the commute was deleted, it's ended and
    /// forgotten. Off until an APNs key is configured (see ApnsSender).
    /// ponytail: one push per activity per minute, in sequence; batch or run in parallel past a few hundred riders.
    /// </summary>
    public class LiveActivityUpdater : BackgroundService
    {
        // MBTA's alerts in severity order: 3 and up change how you travel (the app's MAJOR_SEVERITY).
        private const int MajorSeverity = 3;

        // Wake windows cover only riders with delay alerts on (WakeWindowsController). For anyone else, Container Apps
        // puts the API to sleep about 5 minutes after the app's last request. Their Live Activity would freeze, and its
        // token would be kept past the commute window, when the Privacy page says it's deleted. A request to our own
        // public address counts as traffic for the http scale rule, so the API stays up until the last one ends.
        // Container Apps sets both variables. Elsewhere (local runs, tests) there's nothing to keep awake.
        private static readonly string? KeepAwakeUrl =
            Environment.GetEnvironmentVariable("CONTAINER_APP_NAME") is { Length: > 0 } app &&
            Environment.GetEnvironmentVariable("CONTAINER_APP_ENV_DNS_SUFFIX") is { Length: > 0 } suffix
                ? $"https://{app}.{suffix}/health"
                : null;

        private readonly IServiceScopeFactory _scopes;
        private readonly IApnsSender _apns;
        private readonly ILogger<LiveActivityUpdater> _logger;
        private readonly IHttpClientFactory _http;

        public LiveActivityUpdater(IServiceScopeFactory scopes, IApnsSender apns, ILogger<LiveActivityUpdater> logger, IHttpClientFactory http)
        {
            _scopes = scopes;
            _apns = apns;
            _logger = logger;
            _http = http;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            if (!_apns.IsConfigured) return; // DelayNotifier already logs that push is off
            await Task.Delay(DelayNotifier.StartupDelay, stoppingToken); // until a deploy's old revision has stopped
            using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
            do
            {
                var running = 0;
                try
                {
                    running = await RunOnceAsync(DateTimeOffset.UtcNow, stoppingToken);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    _logger.LogWarning(e, "Live Activity updates: this round failed; trying again in a minute.");
                }
                // Not after a failed round. If rounds keep failing (MBTA or Apple down), the API can still sleep. A short
                // outage fits inside the 5-minute cooldown.
                if (running > 0) await KeepAwakeAsync(stoppingToken);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }

        // One request a minute is well inside the http rule's 5-minute cooldown.
        private async Task KeepAwakeAsync(CancellationToken stoppingToken)
        {
            if (KeepAwakeUrl is null) return;
            try
            {
                var client = _http.CreateClient();
                client.Timeout = TimeSpan.FromSeconds(10); // the next round is due in a minute
                using var response = await client.GetAsync(KeepAwakeUrl, stoppingToken);
            }
            catch (Exception e) when (!stoppingToken.IsCancellationRequested) // a timeout too, not only network errors
            {
                _logger.LogWarning(e, "Live Activities: couldn't reach our own address, so the API may sleep before they end.");
            }
        }

        /// <summary>One round: update every Live Activity, or end it. Returns how many are still on. Public for tests.</summary>
        public async Task<int> RunOnceAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<NextTrainDbContext>();
            var mbta = scope.ServiceProvider.GetRequiredService<IMbtaClient>();

            // Untracked: nothing here edits a token, and Remove below attaches the ones it deletes.
            var activities = await db.LiveActivityTokens.AsNoTracking().ToListAsync(cancellationToken);
            if (activities.Count == 0) return 0;

            // Their commutes, all in one query.
            var commuteIds = activities.Select(a => a.CommuteId).ToList();
            var commutes = await db.UserCommutes.AsNoTracking().Include(c => c.Station)
                .Where(c => commuteIds.Contains(c.Id))
                .ToDictionaryAsync(c => c.Id, cancellationToken);

            var running = activities.Count;
            foreach (var activity in activities)
            {
                var commute = commutes.GetValueOrDefault(activity.CommuteId) is { } found && found.UserId == activity.UserId ? found : null;
                var endsAt = new DateTimeOffset(activity.EndsAtUtc, TimeSpan.Zero);
                var end = commute is null || endsAt <= now;
                var content = end ? new LiveActivityContent([], null, endsAt, endsAt) : await ContentAsync(mbta, commute!, endsAt, now);
                var result = await _apns.UpdateLiveActivityAsync(activity.Token, content, end, cancellationToken);
                if (end || result == ApnsResult.Unregistered)
                {
                    db.LiveActivityTokens.Remove(activity);
                    running--;
                }
            }
            await db.SaveChangesAsync(cancellationToken);
            return running;
        }

        /// <summary>
        /// The commute's next three departures and its worst major alert, as the app's Home card shows them. It goes stale
        /// when the next train leaves: iOS then redraws it, and the countdown moves on to the train after, even before the
        /// next push arrives.
        /// </summary>
        public static async Task<LiveActivityContent> ContentAsync(IMbtaClient mbta, UserCommute commute, DateTimeOffset endsAt, DateTimeOffset now)
        {
            // The same MBTA call as the commute's card in the app (and anyone else watching the station), not one of its
            // own; just the route if the station no longer lists it (since the last import).
            var routeIds = commute.Station!.PredictionRouteIds(commute.RouteId);
            if (!routeIds.Split(',').Contains(commute.RouteId)) routeIds = commute.RouteId;
            var departures = (await mbta.GetPredictionsAsync(commute.Station.MbtaStopId, routeIds))
                .Where(p => p.Relationships.Route.Data.Id == commute.RouteId && p.Attributes.DirectionId == commute.DirectionId)
                .Select(p => p.Attributes.DepartureTime)
                .OfType<DateTimeOffset>()
                .Where(t => t >= now.AddSeconds(-15)) // the app counts a train as boarding until 15 s after it leaves
                .Order()
                .Take(3)
                .ToList();
            var next = departures.FirstOrDefault(t => t > now);
            var staleAt = next != default && next < endsAt ? next : endsAt;

            var subway = commute.Station.SubwayRouteIds().Contains(commute.RouteId);
            var alerts = subway ? await mbta.GetSubwayAlertsAsync() : await mbta.GetRouteAlertsAsync(commute.RouteId);
            var worst = alerts
                .Where(a => a.Attributes.Severity >= MajorSeverity && DelayNotifier.Covers(a, commute))
                .MaxBy(a => a.Attributes.Severity);
            var alert = worst is null ? null : string.IsNullOrWhiteSpace(worst.Attributes.ServiceEffect) ? worst.Attributes.Header : worst.Attributes.ServiceEffect;
            return new LiveActivityContent(departures.Select(t => t.ToUnixTimeSeconds()).ToList(), alert, staleAt, endsAt);
        }
    }
}
