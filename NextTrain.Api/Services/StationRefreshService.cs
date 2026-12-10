using Microsoft.EntityFrameworkCore;
using NextTrain.Api.Data;
using NextTrain.Core.Services;

namespace NextTrain.Api.Services
{
    /// <summary>
    /// Imports stations from MBTA every Stations:RefreshHours (default 24), so new or renamed stations show up on their
    /// own. 0 turns it off (the tests do). An empty database (a fresh deployment) is filled when the API starts. Otherwise
    /// a start imports only if the last import is older than the interval: the API scales to zero and wakes many times a
    /// day, and each import is ~350 MBTA calls.
    /// </summary>
    public class StationRefreshService : BackgroundService
    {
        // After a failed import (MBTA down or rate-limited), try again sooner than the regular refresh.
        public static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(5);

        private readonly IServiceScopeFactory _scopes;
        private readonly TimeProvider _time;
        private readonly TimeSpan _interval;
        private readonly ILogger<StationRefreshService> _log;

        public StationRefreshService(IServiceScopeFactory scopes, TimeProvider time, IConfiguration configuration, ILogger<StationRefreshService> log)
        {
            _scopes = scopes;
            _time = time;
            _interval = TimeSpan.FromHours(configuration.GetValue("Stations:RefreshHours", 24.0));
            _log = log;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            if (_interval <= TimeSpan.Zero) return;

            while (!stoppingToken.IsCancellationRequested)
            {
                var wait = _interval;
                try
                {
                    // The importer and its DbContext are scoped; a background service needs its own scope.
                    using var scope = _scopes.CreateScope();
                    var db = scope.ServiceProvider.GetRequiredService<NextTrainDbContext>();
                    var marker = ImportedMarker(db);
                    var age = _time.GetUtcNow().UtcDateTime - File.GetLastWriteTimeUtc(marker); // no file: year 1601, so stale
                    if (age < _interval && await db.Stations.AnyAsync(stoppingToken))
                    {
                        wait = _interval - age;
                    }
                    else
                    {
                        await scope.ServiceProvider.GetRequiredService<IStationImportService>().ImportStationsAsync();
                        File.WriteAllBytes(marker, []);
                        File.SetLastWriteTimeUtc(marker, _time.GetUtcNow().UtcDateTime);
                        _log.LogInformation("Stations imported from MBTA; next refresh in {Interval}.", _interval);
                    }
                }
                catch (Exception e)
                {
                    // Never let a failed import escape: an exception here would stop the whole API.
                    _log.LogWarning(e, "Station import failed; retrying in {Delay}.", RetryDelay);
                    wait = RetryDelay;
                }
                await Task.Delay(wait, stoppingToken);
            }
        }

        /// <summary>
        /// An empty file next to the SQLite file (/data/nexttrain.db.stations-imported) whose modified time is the last
        /// successful import. Not a Station column: UpdatedAtUtc changes only when a station does, so it can't tell
        /// "imported, nothing new" from "never imported"; and a marker needs no migration. It lives on the same share as
        /// the database, so it survives restarts and goes with it.
        /// </summary>
        public static string ImportedMarker(NextTrainDbContext db) => db.Database.GetDbConnection().DataSource + ".stations-imported";
    }
}
