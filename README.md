# NextTrain

[![CI](https://github.com/longle7/NextTrain/actions/workflows/ci.yml/badge.svg)](https://github.com/longle7/NextTrain/actions/workflows/ci.yml)

Real-time subway and bus times for Boston's MBTA: browse lines and stations, see live departures, plan trips, and save commutes.

Built with .NET 10, ASP.NET Core, EF Core, and SQLite, with a React + TypeScript + Tailwind web app, using the [MBTA V3 API](https://api-v3.mbta.com).

## Web app

Mobile-first, with a bottom tab bar like an iPhone app:

- **Home**: your saved commutes (the one happening now shows live next-train times, and any service alert on it), station search, and the stations nearest you with walking distance.
- **Lines**: each line's status ("Normal service", "Delays", "Suspension", ...), and its stations in line order, A-Z, or by ridership, with its alerts on top.
- **Map**: every line, station, and live train with its direction of travel.
- **Station**: service alerts that affect it, live departures by line and direction, and a button to save it as a commute.
- **Buses**: every MBTA bus route, Silver Line included, on Lines, the Map (Bus switch) and each stop's page.
- **Trip** (`/trip`): trips between two places, from the stops near each end, earliest arrival first.
- **iPhone app**: delay alerts for your commutes, a Live Activity while one is on, and a Home Screen widget.
- **Settings** (gear icon): **Delete my data**, the analytics choice (website only), the Privacy Policy, Terms of Use, and Cookie Policy, report a problem, and version.
- **Legal and consent**: `/privacy`, `/terms`, `/cookies`. Google Analytics runs only on the website, only when `GA_MEASUREMENT_ID` is set, and only after the visitor chooses Allow in the cookie notice; Global Privacy Control and Do Not Track mean no. See [docs/legal.md](docs/legal.md).

Commutes belong to an anonymous ID stored on the device (sent as `X-User-Id`) until sign-in exists. On an iPhone, Safari's **Share → Add to Home Screen** installs it full screen with its own icon.

## Endpoints

Every endpoint, with its parameters, caching, rate limits, who calls it, and what older app versions depend on: **[docs/endpoints.md](docs/endpoints.md)**. In short:

- Public data, no header needed: `/routes`, `/routes/shapes`, `/routes/{routeId}/shapes`, `/vehicles`, `/alerts`, `/alerts/upcoming`, `/stations`, `/stations/{mbtaStopId}` (with `/access` and `/predictions`), `/bus-stops`, `/connections`, `/trips`, `/mapkit/token`, `/health`.
- Your data: `/commutes` and `/me`.
- Without the newer query parameters, each endpoint answers as it did for version 1.0 (subway only), because App Store versions call the production API.

Route IDs are MBTA's: `Red`, `Mattapan`, `Orange`, `Blue`, `Green-B` to `Green-E`, and bus routes by MBTA ID (`1`, or `741` for SL1). Direction is `0` or `1`.

Commute and `/me` endpoints require an `X-User-Id` header (placeholder until authentication is added). Example body:

```json
{ "mbtaStopId": "place-pktrm", "routeId": "Red", "directionId": 0,
  "windowStart": "07:45", "windowEnd": "08:15", "activeDays": "Mon,Tue,Wed,Thu,Fri" }
```

## Run with Docker

```
docker compose up --build
```

Web app at http://localhost:5173, API at http://localhost:5080, Swagger at http://localhost:5080/swagger.

## Run locally

Requires the .NET 10 SDK and Node 24. The database is a SQLite file, `NextTrain.Api/nexttrain.db`, made on first run.

```
dotnet run --project NextTrain.Api        # API at http://localhost:5112, database created on startup
cd NextTrain.Web && npm install && npm run dev   # web app at http://localhost:5173
```

Stations and bus stops import from MBTA when the API starts (if the last import is over a day old), then daily. The web dev server forwards `/api/*` to the API.

## MBTA API key

Optional. Without a key MBTA allows 20 requests per minute; with one, 1000. Get a free key at https://api-v3.mbta.com.

```
dotnet user-secrets set "Mbta:ApiKey" "<key>" --project NextTrain.Api   # local
$env:MBTA_API_KEY = "<key>"; docker compose up                           # Docker (PowerShell)
```

## Tests

```
dotnet test
cd NextTrain.Web && npm run lint && npm test && npm run build
```

API tests run against a real SQLite database file (`nexttrain-tests-<checkout>.db` in the temp folder, one per clone or worktree so parallel runs don't collide; override with the `NEXTTRAIN_TEST_DB` connection string). MBTA calls are faked. Web tests (Vitest) cover countdowns, departure grouping, commute timing, station search, distance, and polyline decoding. CI runs all of it on every pull request.

## Project layout

New to the code? Start with **[docs/backend.md](docs/backend.md)**: how requests flow, where data comes from, caching, errors, and how to add an endpoint.

- `NextTrain.Core`: domain entities, service interfaces, MBTA DTOs
- `NextTrain.Api`: controllers, EF Core DbContext and migrations, MBTA client, station import and lookup
- `NextTrain.Tests`: xUnit unit, integration, and HTTP endpoint tests
- `NextTrain.Web`: React web app (Vite, Tailwind, React Router); served by nginx in Docker, which proxies `/api` to the API

## Design notes

How the API works (station import, caching, errors, adding an endpoint) is in [docs/backend.md](docs/backend.md). Beyond that:

- Ridership is average weekday boardings per station from MassDOT's Fall 2024 counts (embedded snapshot, applied on import). Mattapan stops are not in the dataset.
- `/alerts` returns every subway alert with the routes, stations, and directions it covers; the app decides what each line, station, and commute shows. A line's status counts alerts of severity 3 and up (MBTA uses 1-2 for things like a closed staircase, which still show on that station's page).
- Delay notifications: `DelayNotifier`, a background job in the API, checks every minute for major alerts (suspensions, shuttles, closures, detours, or anything of severity 5 and up) on the line, station, and direction of each commute that's on or starts within 30 minutes, and sends each rider each alert once through Apple's push service (`ApnsSender`). Phones register with `PUT /me/push-token`. It's off until the APNs key is set (`Apns:KeyId`, `Apns:PrivateKey`; the team ID is `Apns:TeamId`, or `MapKit:TeamId` when that's unset).
- Live Activities: the app registers each one's push token with `PUT /me/live-activity`, and `LiveActivityUpdater` pushes its commute's next three departures and worst alert every minute (priority 5, so it doesn't use up Apple's budget for urgent updates) until the window ends, then ends it.
- The live map (`/map`) is Apple Maps (MapKit JS), loaded only when the map opens. `mapkit.ts` pins Apple's script to one version with a Subresource Integrity hash, and MapKit gets its 30-minute tokens from `GET /mapkit/token`, so the signing key stays on the server. Trains are drawn on their own line, pointing the way they're going (`snap.ts`).

## Hosting (Azure)

Merging to `main` deploys automatically once CI passes (`.github/workflows/deploy.yml`, newest commit only). The details, including how wake windows are turned on, are in [docs/hosting.md](docs/hosting.md).

| Piece | Azure service | Cost |
|---|---|---|
| Web app | Static Web Apps (Free) | $0 |
| API | Container Apps (Consumption, 0.25 vCPU / 0.5 GiB, 0-1 replicas: awake during riders' commute windows or when used; at most 1, since the delay notifier assumes one copy) running the root `Dockerfile`, image on ghcr.io | about $3.90/month under the old all-day rule; the commute windows aim to stay inside the free monthly grant |
| Database | SQLite file `/data/nexttrain.db` on an Azure Files share (storage account `nexttrainstore`, share `data`) mounted into the API | about $0.59/month (file transactions) |

A $5/month budget on the resource group emails the subscription owner at 50%, 80%, and 100% of actual spend and at 100% forecast. Azure has no hard cap on pay-as-you-go spending, so the limits above (one replica, smallest size, a database that is just a file) are what keep the bill small.

Production settings live in Azure, never in the repo: the MBTA key, MapKit private key, and APNs (push notification) private key are Container App secrets, and `Cors__AllowedOrigins__2` adds the web app's address to the allowed origins. GitHub signs in to Azure with OIDC (no stored password) using the `AZURE_CLIENT_ID`, `AZURE_TENANT_ID`, and `AZURE_SUBSCRIPTION_ID` repository variables; `API_URL` is the address the web app calls, and the `SWA_DEPLOY_TOKEN` secret uploads the web app. The optional `GA_MEASUREMENT_ID` repository variable (e.g. `G-ABC123`) turns on consent-gated Google Analytics for the website build; the iPhone app never has analytics.

Database volume (set in Azure, not by the deploy): the share is mounted at `/data` with the `nobrl` mount option, because SQLite's file locks don't work over SMB otherwise; that is safe only because the API runs as one replica, and only with SQLite's rollback journal: WAL's shared memory doesn't work over SMB, so startup switches the file to `journal_mode = DELETE` (#154). A deploy runs the old and new revisions side by side for about a minute, so startup writes nothing unless a migration is pending, and the background jobs wait two minutes before touching the file (#160). Back it up by downloading `nexttrain.db` from the share (Azure portal → storage account → File shares → `data`); stations re-import from MBTA by themselves, the rest is riders' commutes, push tokens and Live Activity tokens.

Scaling: min 0 and max 1 replicas with the `http` rule, so any request wakes the API in a few seconds (longer when Azure is short on capacity; the ReadyToRun build and Development-only Swagger keep that start short). Every night at 08:00 UTC, `.github/workflows/wake-windows.yml` asks the API for riders' commute windows (`GET /ops/wake-windows`, with the `OPS_TOKEN` repository secret, which must match the Container App's `Ops__Token` setting) and replaces the cron scale rules with them, from 30 minutes before each commute to its end, so delay notifications and Live Activity updates still reach riders whose app is closed. Without the token it changes nothing, and the old all-day `service-hours` rule (4:30 AM to 2:00 AM Eastern) stays. The uptime check (`.github/workflows/uptime.yml`) loads the website every 15 minutes and checks the API once a day at 12:00 UTC, since each call to a sleeping API keeps it awake, and billed, for minutes.

Protection: the API limits each client IP to `RateLimit:PerMinute` requests (600 by default; the app uses about 20), answering 429 with `Retry-After` beyond that, so one runaway client can't run up the bill or use up the MBTA key. The website sends security headers from `NextTrain.Web/public/staticwebapp.config.json`: a Content-Security-Policy, no framing by other sites, and location allowed only for NextTrain itself. **If the API address (`API_URL`) or a third-party service changes, update the policy's `connect-src`/`script-src`**, or the site can't reach it.

Cloudflare sits in front of both `nexttrain.longledev.com` and `api.nexttrain.longledev.com` (proxied DNS records). It provides attack rules, bot blocking, and an edge rate limit; there are no country blocks. The API's ingress accepts only Cloudflare's IP ranges, so nothing can skip it, and `Proxy__Hops=2` tells the API that the visitor's IP is the second-to-last X-Forwarded-For entry (Cloudflare appends the visitor, then Azure appends Cloudflare). **If Cloudflare is ever removed from in front of the API, set `Proxy__Hops` back to 1 and remove the ingress IP restrictions**, or every request is refused or counted as Cloudflare's IP. The API serves a Cloudflare Origin CA certificate (valid to 2041), so its certificate never has to renew through the proxy.

Production logs: the Container Apps environment sends logs to the Log Analytics workspace `nexttrain-logs` (30-day retention, 0.1 GB/day cap, inside Azure's free 5 GB a month). `appsettings.Production.json` keeps warnings and errors only (plus start-up lines), never IP addresses, user IDs or request bodies, as the Privacy Policy says. Each 404 logs one warning with only the route template and method (`404 from stations/{mbtaStopId}/predictions (GET)`), never the IDs in the path or the query (#157). To read them: Azure portal → `nexttrain-logs` → Logs → `ContainerAppConsoleLogs_CL | where TimeGenerated > ago(1d) | project TimeGenerated, Log_s` (app output) or `ContainerAppSystemLogs_CL` (restarts, scaling, probes).

## Road to the App Store

The iPhone app wraps the web app with [Capacitor](https://capacitorjs.com); its Xcode project is `NextTrain.Web/ios` (bundle ID `com.longledev.nexttrain`). **[docs/app-store](docs/app-store/README.md)** has everything for the listing (screenshots, text, App Privacy answers, review notes) and the submission checklist.

**No Mac needed:** the **TestFlight** workflow (`.github/workflows/testflight.yml`, run by hand from the Actions tab) builds the app on a GitHub Mac, uploads it to TestFlight, and sends it to every tester group, submitting it for Apple's beta review when external testers are included: `gh workflow run testflight.yml -f notes="What's new"`. It's signed automatically with an App Store Connect API key stored as the `ASC_KEY_ID`, `ASC_ISSUER_ID`, and `ASC_PRIVATE_KEY` secrets. On a Mac instead:

```
cd NextTrain.Web && VITE_API_URL=https://api.nexttrain.longledev.com npm run ios && npx cap open ios
```

Ideas for later: Sign in with Apple (commutes across devices), and "leave now" reminders ("your train leaves in 5 min"). Delay alerts, Live Activities and the widget already give the app native value beyond the website (App Review guideline 4.2).
