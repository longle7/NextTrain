# Hosting and scaling

How NextTrain runs in production, as of 2026-12-31. File and line references drift: trust the code.

## The pieces

| Piece | Service | Defined where |
|---|---|---|
| Website | Azure Static Web Apps (Free). Headers and CSP come from `NextTrain.Web/public/staticwebapp.config.json`. | `deploy.yml` `web` job |
| API | Azure Container Apps `nexttrain-api` in `nexttrain-rg`, 0.25 vCPU / 0.5 GiB. Image `ghcr.io/<owner>/nexttrain-api:<sha>`, a .NET 10 chiseled runtime with ReadyToRun, which makes cold starts shorter (`Dockerfile`). | `deploy.yml` `api` job |
| Database | SQLite file `/data/nexttrain.db` on an Azure Files share mounted at `/data` (`appsettings.Production.json:2-5`) | Azure (volume, mount options) |
| Logs | Log Analytics, Warning and up, one line per entry (`appsettings.Production.json:6-15`) | Azure |
| Edge | Cloudflare in front of the website and the API. `Proxy:Hops` (default 1; 2 behind Cloudflare) picks the client IP out of `X-Forwarded-For` (`Program.cs:106-117`) | Azure setting `Proxy__Hops` |

**Not in the repo:** there is no infrastructure code. Set by hand in Azure:

- the replica range (min 0, max 1) and the `http` scale rule;
- the `/data` volume and its `nobrl` mount option;
- the secrets: `Mbta__ApiKey`, `MapKit__*`, `Apns__*`, and `Ops__Token`;
- `Cors__AllowedOrigins__2`, the website's origin;
- `Proxy__Hops=2`.

Two things change the app automatically: `deploy.yml`, which updates only the image, and `wake-windows.yml`, which updates only `template.scale`.

## Scaling: scale to zero, awake for commutes

- **Replicas: 0 to 1.** The `http` rule wakes the API on any request, so opening the app wakes it in a few seconds. The ReadyToRun build and the Development-only Swagger keep that start short (`Program.cs:152-158`).
- **Before wake windows:** one `cron` rule, `service-hours`, keeps a replica up from 4:30 AM to 2:00 AM Eastern, about 645 h a month (`wake-windows.yml:3-4`).
- **Wake windows** (`wake-windows.yml`, `GET /ops/wake-windows`; PR #136, with #155 making it skip until the token exists; live since 2026-12-24). It's scheduled nightly at 08:00 UTC (3-4 AM in Boston), but GitHub starts it hours late: every December 2026 run started between 9:30 AM and 1:30 PM in Boston. Every scheduled workflow here is late, so moving the minute wouldn't help. The workflow:
  1. Calls `GET /ops/wake-windows` with `X-Ops-Token: $OPS_TOKEN`. The API checks it against `Ops:Token` in constant time and answers 404 when that setting is unset or the token is wrong (`WakeWindowsController.cs:36-46`).
  2. Gets the union of the windows of each commute whose rider has delay alerts on: a push token, the riders `DelayNotifier` sends to. Counting every commute kept the API up around the clock on weekdays (about 683 h a month in December 2026). A window runs from `DelayNotifier.Lead` (30 min) before the start, rounded down to the half-hour, to the end or an hour after the start, whichever comes first, rounded up (`AwakeAfterStart`). Nothing limits how long a commute is, and one all-day commute with alerts kept the API up 5 AM to 11 PM every day (544 h a month). Later in a long window, an alert arrives the next time the API is awake. That becomes one cron rule per distinct daily stretch, in `America/New_York`, plus `weeklyHours` (`WakeWindowsController.cs:56-98`). The answer carries no user IDs, stations or counts.
  3. Replaces **every** cron rule (`service-hours` included) with those rules, and keeps the non-cron rules: the `http` rule. It sends a merge patch of `template.scale` only, so containers, env and secrets are untouched, then checks that the containers didn't change (`wake-windows.yml:70-104`).
  4. Leaves things as they are when:
     - the `OPS_TOKEN` secret isn't set: it exits before calling, so the API isn't woken;
     - the API answers with 0 rules (more likely a database problem than no commutes with alerts);
     - the app is mid-change (a deploy).

     It fails when there's no `http` rule to keep. Over the 150 h budget it only warns, and applies the rules anyway (about $0.01 an hour more).
- **What sleeping means:**
  - `DelayNotifier` runs only while a replica is up: during the commute windows of riders with alerts on, which start 30 min early, or while someone uses the app.
  - `LiveActivityUpdater` keeps the API up while any Live Activity is on, whoever's it is. Each minute that one is running, it requests the API's own `/health` at `https://$CONTAINER_APP_NAME.$CONTAINER_APP_ENV_DNS_SUFFIX`, which Container Apps sets. That request counts for the `http` rule. So a Live Activity keeps updating with the app closed, and at the window's end it's ended and its token deleted, as the Privacy page says (`LiveActivityUpdater.cs:20-29, 67-81`).
  - `StationRefreshService` imports on a wake only if the last import is older than 24 h (marker file next to the database), not on every start (`StationRefreshService.cs:8-11, 43-55`).
  - A commute added today is covered from the next run, which may come late the next morning (above).
  - The first request after sleep can take longer than the app's 15 s request timeout. `usePolling` retries from 10 s (`usePolling.ts:99-111`).
- **Uptime** (`uptime.yml`): loads the website every 15 min. Once a day at 12:00 UTC (inside morning commutes) it checks `/health` and `/routes?type=all`. It was every 3 hours before #155: each check that finds the API asleep keeps it up, and billed, for minutes.

### Turning wake windows on (owner)

1. Make a long random token. Never print it: workflow logs are public.
2. Container App: a secret plus an env var, for example:

   ```
   az containerapp secret set -g nexttrain-rg -n nexttrain-api --secrets ops-token=<token>
   az containerapp update -g nexttrain-rg -n nexttrain-api --set-env-vars Ops__Token=secretref:ops-token
   ```

3. Repository secret, with the same value: `gh secret set OPS_TOKEN`.
4. Actions → Wake windows → Run workflow. Check the log ("N rules, about H hours a month"), then the app's scale rules in Azure.

## Database: SQLite on Azure Files

- **`nobrl`.** SQLite's byte-range locks fail over SMB, so the share is mounted with `nobrl`, which turns locking off. Nothing stops two writers, so it's safe only with one replica (`Program.cs:32-38`). A deploy runs the old and new revisions side by side for about a minute, so startup calls `Migrate()` only when migrations are pending (EF's SQLite lock is a row with no timeout: a start killed while holding it would hang every later start), and `DelayNotifier` and `LiveActivityUpdater` wait `DelayNotifier.StartupDelay` (2 minutes) before their first round (#160).
- **Rollback journal, never WAL (#154).** EF creates SQLite files in WAL mode. WAL's shared memory (`-shm`) only works between processes on one machine: over the share, a new revision couldn't open the file while the old one held it, so every deploy crash-looped until the nightly scale to zero. At each start, `Program.cs` runs `PRAGMA journal_mode = DELETE`. The mode is stored in the file, so only the first start switches it. `HostingTests.Startup_SwitchesAWalDatabaseToTheRollbackJournal` locks this in.
- **Write cost on the share** (each commit is a journal write plus an fsync). `DELETE /me` and the Live Activity token swap are single transactions (`MeController.cs:24-37, 82-88`). Re-sending a push token that's already stored writes nothing (`MeController.cs:47-49`). The station import touches a row only when it changed (`StationImportService.cs:157-167`).
- **Files on the share:** `nexttrain.db`, its `-journal` while writing, and `nexttrain.db.stations-imported` (the import marker).
- **Backup:** download `nexttrain.db` from the share (Azure portal → storage account → File shares → `data`). Stations re-import from MBTA by themselves; the rest is riders' commutes, push tokens and Live Activity tokens.

## Why one replica

Each of these assumes exactly one running copy:

- Startup migrations (`Program.cs:191-196`).
- `DelayNotifier`: two copies could send the same alert (`DelayNotifier.cs:14`).
- `LiveActivityUpdater`: double pushes (`LiveActivityUpdater.cs:13`).
- SQLite with `nobrl`, which allows one writer.

The wake-window cron rules ask for `desiredReplicas: "1"`. Don't add anything that needs two; move to a database server first (`Program.cs:35-36`).

## Logs

- Production keeps Warning and up, one line per entry (each line is a billed Log Analytics row), and `Microsoft.Hosting.Lifetime` at Information (`appsettings.Production.json`).
- No IPs, request bodies or user IDs.
- An MBTA outage logs at most one line a minute (`MbtaUnavailableFilter.cs:40-48`).
- Each app error report is one line, with line breaks flattened (`ClientErrorsController.cs:22-33`).
- **404 route log (#157).** A third of production requests were 404s, in bursts at commute times, and each burst outside a window wakes the API. Every 404 logs `404 from <route template> (<method>)`, for example `404 from stations/{mbtaStopId}/predictions (GET)`, never the IDs in the path. A path no route matches logs `no route: /<first segment>`: letters, digits and `.-_` only, at most 40 characters (`Program.cs:172-183, 226-228`; `NotFoundLogTests`). To find the cause: `ContainerAppConsoleLogs_CL | where Log_s has "404 from" | summarize count() by Log_s`.

## Deploys

1. A merge to `main` runs CI (`ci.yml`, job `build-and-test`: `dotnet test`, web lint, test and build, and the TestFlight script tests).
2. `deploy.yml` runs on CI's `workflow_run`, only for a successful push run from this repository, or by hand.
3. Its `latest` job skips the deploy unless the commit is still `main`'s head. When merges land close together, the newest commit's deploy ships everything (`deploy.yml:30-49`).
4. `api` builds the root `Dockerfile` and pushes `ghcr.io/<owner>/nexttrain-api:<sha>`. It signs in to Azure with OIDC (`AZURE_CLIENT_ID`, `AZURE_TENANT_ID`, `AZURE_SUBSCRIPTION_ID` variables) and runs `az containerapp update --image`, which makes a new revision.
5. `web` runs `npm ci && npm run build` with `VITE_API_URL=$API_URL` and the optional `VITE_GA_ID`, then uploads `dist` with `SWA_DEPLOY_TOKEN`.
6. Deploys queue and are never canceled (concurrency group `deploy`).

`main` is protected by the "Protect main" ruleset (read from GitHub, not in the repo): pull requests required, no force-push or deletion, and `build-and-test` required with the branch up to date. Branches are deleted on merge.

## iPhone builds

- **`ios.yml`** (#134) is a PR check, not required. It runs on pull requests that touch `NextTrain.Web/**` or `ios.yml`, and by hand. On `macos-26` it runs `npm run ios` and an unsigned Release `xcodebuild`, then checks that `LiveActivity.appex` is embedded and `NSSupportsLiveActivities` is set. It isn't part of `ci.yml`, so it doesn't hold up deploys.
- **`testflight.yml`** is manual. It builds the web app with `VITE_API_URL=$API_URL` and no analytics, archives with `CURRENT_PROJECT_VERSION=<run number>`, uploads to TestFlight, then sends the build to testers through `.github/scripts/testflight-testers.mjs`.

## Costs

These figures come from the owner's billing, not from the code:

- **Before wake windows:** about $4.50/month. Container App about $3.90, Azure Files about $0.59. Azure SQL, formerly over half the bill, was deleted on 2026-12-23.
- **December 2026:** Container Apps $5.15: the API was up about 22 h a day all month, first under the `service-hours` rule and then under wake windows that counted every commute. Azure SQL $3.70 until it was deleted; Azure Files $0.65. The empty SQL server was deleted on 2026-12-31.
- **With wake windows:** under $1/month is the aim. Commute windows of at most 150 h a month fit inside Container Apps' free grant of about 200 h at this size, which leaves mostly the Azure Files share. Hours over the budget cost about $0.01 each (`wake-windows.yml:3-4, 28-30, 60`).
- Log Analytics stays inside the free 5 GB a month. Single-line logs keep the row count down.
