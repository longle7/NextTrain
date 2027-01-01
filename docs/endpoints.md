# API endpoints

Every route the API answers, as of 2026-12-31. File and line references drift: trust the code.

How to read it:

- Routes are attribute routes with no prefix. The website and the iPhone app call `VITE_API_URL` + path (production: the `API_URL` repository variable). `npm run dev` calls `/api/*`, which Vite forwards to `:5112` without the `/api` (`vite.config.ts:23-26`).
- **User:** `[FromHeader(Name = "X-User-Id"), Required, MaxLength(100)]`. Without it the API answers 400. The web app adds the header only for `/commutes` and `/me` paths (`api.ts:184-191`).
- **Cache-Control:** what browsers may keep. `[ResponseCache(Duration = n)]` sends `public,max-age=n`. The server keeps its own in-memory caches (see `timing.md`). A 503 for "MBTA is down" is always `no-store` (`MbtaUnavailableFilter.cs:50-51`).
- **Limit:** every path except `/health` goes through the global per-IP limiter: `RateLimit:PerMinute` requests a minute (default 600), with a fixed one-minute window (`Program.cs:126-133`). Two named policies add a cap of 10 a minute per IP on top. A 429 is problem JSON with `Retry-After` (`Program.cs:143-149`).
- Errors are problem JSON: 400 validation (the app shows the first message), 404, 503 when MBTA fails, and 500 for bugs. Responses are Brotli or gzip compressed (`Program.cs:102-104`).
- CORS: allowed origins come from `Cors:AllowedOrigins` (`capacitor://localhost`, `https://localhost`, plus the website's origin set in Azure). Any header and method is allowed, and preflights are cached for 10 minutes (`Program.cs:85-89`).

## Public data (no user)

| Endpoint | Parameters (validation) | User | Cache-Control | Limit | Called by |
|---|---|---|---|---|---|
| `GET /routes` | `type`: `subway` (default), `bus`, or `all` (enum `RouteKind`). Answers in MBTA display order, subway first. | no | 3600 s (class attribute, `RoutesController.cs:16`) | global | Web: `getRoutes` = `/routes?type=all` (`api.ts:273-274`) on Home, Lines, Line, Map, Station, Commute and Trip, through `usePolling(…, STATIC_REFRESH_MS)` (24 h, remembered), plus the Live Activity preview in Settings (`SettingsPage.tsx:164`). `uptime.yml:31-36` checks `?type=all` daily and expects more than 100 routes. **Without `type`, only older app versions call it** (the subway-only answer is locked by `BusEndpointTests.cs:66-72`). |
| `GET /routes/shapes` | none. Each subway line's canonical track, direction 0, as encoded polylines. | no | 3600 s | global | Map, subway mode: `getSubwayShapes`, fetched once per session (`api.ts:277`, `MapPage.tsx:95-96`). Older apps. |
| `GET /routes/{routeId}/shapes` | `routeId`: `RouteIdPattern` `^[A-Za-z0-9-]{1,20}$`. Typical patterns (typicality 1), both directions. | no | 3600 s | global | Map, bus mode (`MapPage.tsx:95-96`), with `STATIC_REFRESH_MS`. |
| `GET /vehicles` | `route`: `RouteIdListPattern` (1-20 comma-separated route IDs). Without it: every subway train. | no | 10 s (`VehiclesController.cs:20`) | global | Map: subway every 10 s, a bus route (`?route=`) every 20 s, not remembered (`MapPage.tsx:97-102`). Line page's line-order strip: 10 s for subway, `?route=` 20 s for a bus (`LinePage.tsx:42-48`). Older apps. |
| `GET /alerts` | `routes`: `RouteIdListPattern`. Without it: every subway alert in effect now, most severe first. With it: those routes' alerts. | no | 60 s | global | `getAlerts` (`api.ts:264`), key `'alerts'`, every 2 min: Lines (`LinesPage.tsx:10`), Line for subway (`LinePage.tsx:35-36`), Station except bus-only stops (`StationPage.tsx:36`), and Home once commutes or Near you need them (`HomePage.tsx:26-27`). `?routes=` every 2 min: Home for bus commutes (`HomePage.tsx:412-414`), Line for a bus (`LinePage.tsx:35-36`), and Station for its bus routes (`StationPage.tsx:39-40`). Older apps. |
| `GET /alerts/upcoming` | `routes`: `RouteIdListPattern`. Planned changes that start within 14 days (`AlertsController.cs:31`), soonest first, with optional `start` and `end`. | no | 60 s | global | Every 10 min: Home for the subway once there are commutes, plus the bus commutes' routes (`HomePage.tsx:421-424`), and the Line page (`LinePage.tsx:37-38`). |
| `GET /stations` | `route`: `RouteIdPattern`. `direction`: 0-1. `sort`: `name` (default), `line` (needs `route`, otherwise 400), or `ridership`. Without `route`: subway stations only. | no | 3600 s (`StationsController.cs:34`) | global | `getStations` = `/stations` (`api.ts:275`), key `'stations'`, 24 h: Home, Commute and Trip. Map in subway mode loads it once per visit (`MapPage.tsx:93-94`). Loaded once per visit: Line page `?route=&sort=`, or `?route=&direction=&sort=line` for a bus (`LinePage.tsx:32-33`); Map in bus mode `?route=` (`MapPage.tsx:93-94`); the commute form's transfer stops `?route=&direction=&sort=line` (`CommutePage.tsx:76-79`). Older apps. |
| `GET /stations/{mbtaStopId}` | No pattern: the ID is only looked up in the database. 404 if unknown. | no | 600 s | global | Station page, only when the station isn't already in the link's state or in the remembered `'stations'` list. Loaded once (`StationPage.tsx:19-28`). Older apps. |
| `GET /stations/{mbtaStopId}/access` | 404 if unknown. A bus-only stop answers `[]` without asking MBTA. Elevator and escalator outages, elevators first. | no | 60 s | global | Station page, subway stations, every 5 min (`StationPage.tsx:14, 43-44`). |
| `GET /stations/{mbtaStopId}/predictions` | `route`: `RouteIdPattern`. `direction`: 0-1. `bus`: bool, default false. `schedules`: bool, default false (adds the next 3 timetable trips per route and direction that has no live prediction, marked `scheduled`). 404 if the station is unknown. Without `bus`, a station gets only its subway lines, unless it's a bus-only stop or `route` is one of its buses. | no | 15 s | global | Every 30 s (`PREDICTIONS_REFRESH_MS`): Station page `?bus=true&schedules=true` (`StationPage.tsx:31-32`); Home's Near you `?schedules=true` (`HomePage.tsx:361-362`); Home commute cards `?route=&direction=&schedules=true`, only while the commute is on or starts within the hour (`HomePage.tsx:508, 560, 623-624`); Map station card `?schedules=true[&bus=true]` (`MapPage.tsx:911-913`). Once each: Live Activity preview `?route=&direction=` (`SettingsPage.tsx:167`). **Widget**: `?route=&direction=`, no user ID, every 5 min while a commute is on (`NextCommuteWidget.swift:112-127`). Older apps. `LiveActivityUpdater` calls MBTA directly with the same cached URL, not this endpoint. |
| `GET /bus-stops` | none. Every bus-only stop (about 6,600), compact: `mbtaStopId`, `name`, coordinates to 5 decimals, `busRoutes`, `isAccessible`, and `landmark` (omitted when null). | no | `public, max-age=3600`, set by hand (`BusStopsController.cs:30`) | global | `getBusStops`, once per session, not remembered (`api.ts:282-284`): Home after the first search or once Near you finds you (`HomePage.tsx:33, 280`), the commute form (`CommutePage.tsx:37`), and Trip (`TripPage.tsx:21`). |
| `GET /connections` | `from`, `via`: `StopIdPattern` `^[A-Za-z0-9._-]{1,50}$`, required. `route`, `toRoute`: `RouteIdPattern`, required. `direction`, `toDirection`: 0-1 (missing means 0). `minutes`: 1-10, default 3. `off`: `StopIdPattern`, optional (where the first ride is left when the change is a walk to `via`). | no | none | global | Home commute card with a transfer, every 20 s, not remembered (`api.ts:144-149`, `HomePage.tsx:626-629`). |
| `GET /trips` | `from`, `to`: `StopWalkListPattern`, required: 1-8 `stopId:minutes` pairs, 0-15 minutes each, e.g. `1308:4,place-cool:7`. Up to 3 options, earliest arrival first. | no | none | **`trips`: 10/min per IP** + global | Trip page through `getTrips` (no headers, so no preflight), every 30 s, not remembered (`api.ts:199`, `TripPage.tsx:11, 52-55`). |
| `GET /mapkit/token` | none. A 30-minute MapKit JWT as `text/plain`, locked to the caller's `Origin`. The Origin must be in `Cors:AllowedOrigins` (no Origin is accepted only in Development), otherwise 403. 404 until `MapKit:TeamId`, `KeyId` and `PrivateKey` are set. | no | `no-store` | global | `getMapKitToken` (`api.ts:215-219`) through `loadMapKit` (`mapkit.ts:19-52`): when the Map opens, on the first Home or Trip address search (`places.ts:24`), and for a bus stop's street view (`lookAround.ts:20`). MapKit asks again whenever the token runs out. |
| `GET /health` | none. 200 `Healthy` when SQLite opens, 503 when not (`DatabaseHealthCheck.cs`). | no | none | **exempt** | `uptime.yml:27-29`, daily at 12:00 UTC and on manual runs. A Container Apps probe only if one is configured in Azure (not in the repo). |
| `POST /client-errors` | Body: `message` (required, ≤500), `stack` ≤4000, `page` ≤200 matching `^/[^?#]*$`, `version` ≤40, `platform` ≤20. Request body at most 16,384 bytes. Answers 204 and logs one Warning line. | no | n/a | **`client-errors`: 10/min per IP** + global | `errors.ts:12-36`: production builds only, at most 5 a session, raw `fetch` with `keepalive`, from `startErrorReports` (`main.tsx:19`) and the error boundary. |

## Your data (`/commutes`, `/me`)

None of these send a Cache-Control header. All of them go through the global limit only.

| Endpoint | Parameters (validation) | User | Called by |
|---|---|---|---|
| `GET /commutes` | none. Sorted by start time in memory (SQLite can't sort `TimeSpan`). | **yes** | Home, key `'commutes'`, 24 h and remembered. The commute form rewrites that remembered copy after each save (`HomePage.tsx:410`, `CommutePage.tsx:145-152`). Live Activity preview (`SettingsPage.tsx:164`). Older apps. |
| `GET /commutes/{id:int}` | Another user's commute is 404. | **yes** | Commute form when the commute wasn't handed over in navigation state. Loaded once, not remembered (`CommutePage.tsx:20-22`). |
| `POST /commutes` | `CommuteRequest`: `mbtaStopId` (required, ≤50, must exist); `routeId` (required, `RouteIdPattern`, must serve the stop, and for a bus in that direction); `directionId` 0-1; `windowStart` < `windowEnd` (`TimeOnly`); `activeDays` (≤100, comma list of Mon-Sun, default Mon-Fri). Optional transfer, all or none: `transferStopId` ≤50, `transferRouteId` (`RouteIdPattern`, a different route), `transferDirectionId` 0-1, `transferMinutes` 1-10 (default 3), and `transferFromStopId` ≤50 (at most 400 m from the transfer stop, and later on the first route than the boarding stop). At most 20 commutes per user. 201 with `Location`. | **yes** | Commute form, Save (`CommutePage.tsx:133-136`). Older apps. |
| `PUT /commutes/{id:int}` | Same body. 404 for another user's commute. | **yes** | Commute form, Save on an existing commute. |
| `DELETE /commutes/{id:int}` | One `DELETE` statement. 204 or 404. | **yes** | Commute form, Delete, through `deleteCommute` (`api.ts`), which counts a 404 as already deleted (#158). |
| `DELETE /me` | Deletes commutes, push devices, sent notifications and Live Activity tokens in one transaction (`MeController.cs:27-37`). | **yes** | Settings → Delete my data (`SettingsPage.tsx:31`). |
| `PUT /me/push-token` | `{token}`: hex, 64-200 characters. One phone per user; the token moves off any earlier user ID; a token already stored causes no write. | **yes** | iPhone app: `notifications.ts:25-28`, on each iOS registration. That happens when alerts are turned on (Home prompt `HomePage.tsx:185`, Settings switch) and at every launch while they're on (`refreshNotifications`, `main.tsx:25`). |
| `DELETE /me/push-token` | none | **yes** | Settings: delay alerts switched off (`notifications.ts:41-44`). |
| `PUT /me/live-activity` | `{commuteId, token, endsAt}`: `token` is hex, 64-400 characters; `endsAt` is Unix seconds, after now and at most 24 h ahead. 404 if the commute isn't this user's. Replaces the user's earlier token. | **yes** | iPhone app: `LiveActivityPlugin.swift:89-100` passes each Live Activity push token to `liveActivity.ts:82-90` (`main.tsx:26`), which sends it. |
| `DELETE /me/live-activity` | none | **yes** | `endLiveActivities` (`liveActivity.ts:69-76`), at most once per launch unless a token was sent since: Home when no commute is live (`HomePage.tsx:431`), and Delete my data (`SettingsPage.tsx:38`). |

## Operations and development

| Endpoint | Parameters | Called by |
|---|---|---|
| `GET /ops/wake-windows` | Header `X-Ops-Token`, compared in constant time with `Ops:Token`. It answers 404 when that setting is unset or the token is wrong (`WakeWindowsController.cs:36-46`). Returns `{rules: [{name, start, end}], weeklyHours}`: cron expressions in Boston time, one rule per distinct daily stretch, covering each commute whose rider has delay alerts on (a push token) from 30 minutes before its start to its end or an hour after its start, whichever comes first, widened to half-hours. Global limit, no Cache-Control. | `wake-windows.yml:37-50`, nightly at 08:00 UTC (GitHub starts it hours late), only once the `OPS_TOKEN` secret exists. |
| `POST /admin/import-stations` | none. Imports subway stations, then bus stops. **Development only**: not mapped in any other environment (`Program.cs:204-216`). | `NextTrain.Api.http:3`, by hand. |
| `GET /swagger` | Swagger UI and `swagger/v1/swagger.json`. **Development only** (`Program.cs:154-158, 205-208`). | Developers. |

Any other path gets a 404 as problem JSON (`HostingTests.cs:59-68`). It is logged as `404 from no route: /<first segment>`: only letters, digits and `.-_`, at most 40 characters (`Program.cs:172-183, 226-228`). A 404 from a real route logs the route template, never the IDs in the path.

## What older app versions depend on

The 1.0 app knows nothing about buses and calls the production API, so these default answers must not change (`BusEndpointTests.cs`, "What the 1.0 app gets"):

- `/routes` with no `type`: subway only.
- `/stations` with no `route`: subway stations only.
- `/stations/{id}/predictions` with no `bus`: subway lines only.
- `/alerts` with no `routes`: the subway's alerts.
- `/vehicles` with no `route`: subway trains.
- `Station.routeId`: subway lines only (buses are in `busRoutes`).

Of these, only `/routes` with no `type` has no caller left in today's web and iOS code.
