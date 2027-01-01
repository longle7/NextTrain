using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NextTrain.Api.Data;
using NextTrain.Api.Services;

namespace NextTrain.Api.Controllers
{
    /// <summary>
    /// When the API must be awake for riders' commutes, as Container Apps cron scale rules. The nightly
    /// wake-windows workflow reads this and replaces the all-day service-hours rule with it, so the API sleeps (and
    /// costs nothing) outside commute windows while DelayNotifier still runs during them. Only riders with delay alerts
    /// on count: nothing else needs the API up before anyone asks. Counting every commute kept it up around the clock
    /// on weekdays. Live Activities keep it up by themselves (LiveActivityUpdater).
    /// Aggregate only: no user IDs, stations, or counts. Still, a commute's times are a rider's, so it answers only
    /// to the workflow's shared token (Ops:Token), and is a 404 where none is configured.
    /// </summary>
    [ApiController]
    [Route("ops/wake-windows")]
    public class WakeWindowsController : ControllerBase
    {
        // Windows are widened to whole half-hours: fewer scale rules, and the replica is up before the first push.
        private static readonly TimeSpan Slot = TimeSpan.FromMinutes(30);
        private const int SlotsPerDay = 48;

        // How long after a commute starts it keeps the API awake. Nothing limits how long a window is, and one all-day
        // commute with alerts kept the API up 5 AM to 11 PM every day (544 h a month against ~150 free). The alert that
        // matters comes before you leave, and a commute rarely runs past an hour. Later in a longer window, an alert
        // arrives the next time the API is awake: someone opens the app, or another commute's window starts.
        public static readonly TimeSpan AwakeAfterStart = TimeSpan.FromHours(1);

        // ActiveDays' names, in cron's day-of-week order (0 is Sunday).
        private static readonly string[] Days = ["Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat"];

        // GET /ops/wake-windows (X-Ops-Token): {rules: [{name, start, end}], weeklyHours}, Boston time.
        [HttpGet]
        public async Task<ActionResult<WakeWindows>> Get(
            [FromServices] NextTrainDbContext db,
            [FromServices] IConfiguration configuration,
            [FromHeader(Name = "X-Ops-Token")] string? token)
        {
            var expected = configuration["Ops:Token"];
            if (string.IsNullOrEmpty(expected) || token is null ||
                !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(token), Encoding.UTF8.GetBytes(expected)))
                return NotFound();

            // The commutes DelayNotifier sends alerts for: riders with notifications on.
            var commutes = await db.UserCommutes.AsNoTracking()
                .Where(c => db.PushDevices.Any(d => d.UserId == c.UserId))
                .Select(c => new CommuteTimes(c.ActiveDays, c.WindowStartLocal, c.WindowEndLocal))
                .ToListAsync();
            return From(commutes);
        }

        /// <summary>
        /// The union of every commute's [start - DelayNotifier.Lead, min(end, start + AwakeAfterStart)) per weekday, in
        /// half-hour slots, as one cron
        /// rule per distinct awake stretch (the days that share it listed together). Public for tests.
        /// </summary>
        public static WakeWindows From(IEnumerable<CommuteTimes> commutes)
        {
            var awake = new bool[7, SlotsPerDay];
            foreach (var c in commutes)
            {
                // Commutes never cross midnight (the API checks start < end); a lead before midnight starts at 00:00.
                // ponytail: a 00:15 commute's alerts start at 00:00, not 23:45 the day before; a rule across midnight if anyone rides then.
                var from = Math.Max(0, (int)((c.Start - DelayNotifier.Lead) / Slot));
                var end = c.End < c.Start + AwakeAfterStart ? c.End : c.Start + AwakeAfterStart;
                var to = Math.Min(SlotsPerDay, (int)Math.Ceiling(end / Slot));
                foreach (var day in c.ActiveDays.Split(','))
                {
                    var d = Array.IndexOf(Days, day);
                    if (d < 0) continue;
                    for (var s = from; s < to; s++) awake[d, s] = true;
                }
            }

            var stretches = new List<(int Day, int From, int To)>();
            for (var d = 0; d < 7; d++)
                for (var s = 0; s < SlotsPerDay; s++)
                {
                    if (!awake[d, s]) continue;
                    var start = s;
                    while (s < SlotsPerDay && awake[d, s]) s++;
                    stretches.Add((d, start, s));
                }

            var rules = stretches
                .GroupBy(x => (x.From, x.To), x => x.Day)
                .OrderBy(g => g.Key)
                .Select(g =>
                {
                    var days = string.Join(",", g);
                    return new WakeRule($"commutes-{Hhmm(g.Key.From)}-{Hhmm(g.Key.To)}", Cron(g.Key.From, days), Cron(g.Key.To, days));
                })
                .ToList();
            return new WakeWindows(rules, stretches.Sum(x => x.To - x.From) * Slot.TotalHours);
        }

        // "0730"; the end of the day is 23:59, as cron has no 24:00.
        private static string Hhmm(int slot) => slot >= SlotsPerDay ? "2359" : $"{slot / 2:00}{slot % 2 * 30:00}";

        private static string Cron(int slot, string days) =>
            slot >= SlotsPerDay ? $"59 23 * * {days}" : $"{slot % 2 * 30} {slot / 2} * * {days}";
    }

    public record CommuteTimes(string ActiveDays, TimeSpan Start, TimeSpan End);

    // Start and end are cron expressions for KEDA's cron scaler, in America/New_York.
    public record WakeRule(string Name, string Start, string End);

    public record WakeWindows(IReadOnlyList<WakeRule> Rules, double WeeklyHours);
}
