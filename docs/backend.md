# How the backend works

A guide for developers new to the NextTrain API. Read this first, then `NextTrain.Api/Program.cs`.

## The big picture

The API sits between the app (web and iPhone) and the MBTA's public API. It does three jobs:

1. **Serves live data** (departures, train positions, alerts) by asking MBTA and caching the answer for a few seconds, so thousands of phones cost the MBTA only a handful of requests.
2. **Stores stations** in SQLite (one file), because we need to search them, sort them, and join them to commutes. MBTA is the source; we copy from it.
3. **Stores each user's commutes**, keyed by an anonymous ID the app creates on the device.

```
 App (React)                 NextTrain API                             Outside
 ───────────                 ─────────────                             ───────
 fetch /api/...  ──HTTP──▶  Controller ──▶ IMbtaClient ──(cache miss)──▶ MBTA V3 API
                                   │            └─ IMemoryCache (seconds to an hour)
                                   └──▶ StationLookupService / DbContext ──▶ SQLite file
```

## Projects

| Project | What's in it |
|---|---|
| `NextTrain.Core` | Plain C# with no web or database code: domain entities (`Domain/`), the service interfaces, and the DTO classes that mirror MBTA's JSON (`Services/`). |
| `NextTrain.Api` | The ASP.NET app: `Program.cs` (startup), `Controllers/` (endpoints), `Services/` (the MBTA client, station import, lookup, background refresh, delay notifications, Live Activity updates, trip planning and transfer advice), `Data/` (EF Core `DbContext`), and `Migrations/` (generated schema changes; don't edit them by hand). |
| `NextTrain.Tests` | xUnit tests. Endpoint tests run the real API in memory against a real SQLite test database, with MBTA replaced by `FakeMbtaClient`. |

## Four flows to know

**1. Live data: `GET /stations/place-pktrm/predictions`**

1. `StationsController.GetPredictions` looks up the station (via `StationLookupService`, which keeps stations in memory for 10 minutes) and returns 404 if it's unknown.
2. It asks `IMbtaClient.GetPredictionsAsync`. `MbtaClient` checks `IMemoryCache` first, and only calls MBTA over HTTP when the cached copy is older than 15 seconds.
3. The controller reshapes MBTA's JSON into a small `PredictionResponse` list, filters it, and sorts it.
4. If MBTA fails, `HttpClient` throws. `MbtaUnavailableFilter` catches that for every endpoint and answers **503**, and the app shows "MBTA live data is temporarily unavailable".

Vehicles, alerts, routes, and shapes work the same way. Each is a thin controller over one `IMbtaClient` method.

**2. Stations: getting them into the database**

- `StationRefreshService` is a background job. When the API starts, if the last import is more than a day old (a marker file next to the database records it), and every 24 hours after, it calls `StationImportService.ImportStationsAsync`.
- The import asks MBTA for each subway route's stops, merges transfer stations (Park Street is on Red and Green), adds ridership and wheelchair accessibility, and inserts or updates rows; then it imports bus stops route by route. It deletes only bus stops MBTA no longer lists, never one a commute uses, and changes nothing when MBTA's answer is empty or under half the usual size.
- If MBTA is down, the job logs a warning and retries in 5 minutes. It never crashes the API.

**3. Commutes: per-user data**

- The app sends an `X-User-Id` header (a random ID it created and stored on the device). `CommutesController` only ever reads or writes rows with that user's ID, and another user's commute is a 404.
- `TryApplyAsync` validates a commute against the database (the station must exist and serve the line, and the time window and days must make sense) before saving.
- `DELETE /me` (`MeController`) deletes everything stored for that ID. It's the app's "Delete my data".

**4. Delay notifications**

- The app registers its Apple push token with `PUT /me/push-token` (one phone per user ID); `DELETE /me/push-token` and `DELETE /me` remove it.
- `DelayNotifier` is a background job. Every minute it finds the commutes that are on or start within 30 minutes (Boston time) of riders with a token, picks the major alerts on each one's line, station, and direction (the ones its Home card shows), and sends each rider each alert once through `ApnsSender`. `SentNotifications` remembers what went out for a week, so a restart doesn't repeat it.
- It's off until `Apns:KeyId` and `Apns:PrivateKey` are set. A token Apple says is no longer valid (the app was deleted) is removed.
- The API sleeps when nobody uses it. A nightly workflow keeps one instance running during riders' commute windows, from 30 minutes before each one to its end, so `DelayNotifier` and `LiveActivityUpdater` run whenever they have something to send ([hosting.md](hosting.md)). After each start they wait two minutes before their first round, so a deploy's old and new revisions aren't on the database file at once.

## Caching at a glance

All caching happens in `MbtaClient.GetCachedAsync`, keyed by MBTA URL.

| Data | Cached for | Why |
|---|---|---|
| Predictions | 15 seconds | Everyone watching a stop shares one MBTA call (the app polls every 30 seconds, the widget every 5 minutes) |
| Vehicles | 10 seconds | Trains move on every map refresh |
| Alerts | 1 minute | They change over minutes |
| Schedules | 10 minutes | The window starts at the last 10-minute mark; departures already gone are dropped |
| Routes, line order, shapes | 1 hour | Almost never change |

Requests that arrive while a fetch is running share it. A failure is kept for 5 seconds, so during an MBTA outage
each URL is tried at most every 5 seconds. Stations looked up by ID (`StationLookupService`) stay in memory for
10 minutes. `/routes`, `/stations` and `/bus-stops` send `Cache-Control` for an hour ([endpoints.md](endpoints.md) lists every endpoint's), and CORS preflights are cached
for 10 minutes (`Access-Control-Max-Age`).

## Errors

- Validation problems return **400** with a message per field (the app shows the first one).
- Unknown IDs and paths return **404**.
- MBTA down or slow returns **503** (`MbtaUnavailableFilter`).
- A bug returns **500**, without internals outside Development.
- Every error body is RFC 9457 "problem JSON".

## Adding an endpoint

1. Add a method to a controller in `Controllers/` (or a new `[ApiController]` class). Take services as constructor or `[FromServices]` parameters.
2. If it needs MBTA data, add a method to `IMbtaClient` and `MbtaClient` using `GetCachedAsync` with a sensible cache time, and add it to `FakeMbtaClient` for tests. Don't add a try/catch: the filter handles MBTA failures.
3. Add a test in `NextTrain.Tests`: an endpoint test for the HTTP behavior, and an `MbtaClientTests` case if you parse new MBTA JSON.
4. Add it to the README's endpoint table.

## Running it

```
dotnet run --project NextTrain.Api     # http://localhost:5112, Swagger at /swagger; stations import themselves
dotnet test                            # SQLite test database in the temp folder; nothing to install
```
