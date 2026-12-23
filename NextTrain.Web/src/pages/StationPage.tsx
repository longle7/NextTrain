import { useEffect, useMemo, useRef, useState } from 'react'
import { Link, useLocation, useParams } from 'react-router'
import { alertsFor, majorAlert } from '../alerts'
import {
  ALERTS_REFRESH_MS, api, ApiError, busRouteIds, getAlerts, getRoutes, isSubwayRoute, PREDICTIONS_REFRESH_MS, ROUTES, STATIC_REFRESH_MS, stationRouteIds, stopTitle, towardLabel,
  type Alert, type Prediction, type Route, type Station,
} from '../api'
import { remembered } from '../cache'
import { AccessibleIcon, AlertBanner, Card, LineBadge, LoadingText, NotFound, secondaryButton, Status } from '../components'
import { hasStreetView, showLookAround } from '../lookAround'
import { agoLabel, clock, departureLabel, groupDepartures, noTrainsMessage, secondsAgo, STALE_AFTER_SECONDS } from '../time'
import { failure, useNow, usePolling, useTitle } from '../usePolling'

const ACCESS_REFRESH_MS = 5 * 60_000

export default function StationPage() {
  const { stopId = '' } = useParams()
  const routes = usePolling(getRoutes, ROUTES, STATIC_REFRESH_MS)
  const stationPath = `/stations/${encodeURIComponent(stopId)}`
  // The station as the page that linked here had it (a search result, Nearby), or from the phone's station list: no
  // request for what's already on the phone. Otherwise from the API.
  const linked = (useLocation().state as { station?: Station } | null)?.station
  const known = useMemo(
    () => (linked?.mbtaStopId === stopId ? linked : remembered<Station[]>('stations')?.data.find((s) => s.mbtaStopId === stopId)),
    [linked, stopId],
  )
  const fetched = usePolling(() => (known ? Promise.resolve(undefined) : api<Station>(stationPath)), known ? 'station|known' : stationPath)
  const station = known ? { data: known, error: undefined, updatedAt: undefined } : fetched
  // Its buses too: a station's bus routes, or everything at a bus stop. Timetable times fill in where nothing is
  // predicted (late at night, an infrequent bus).
  const predictionsPath = `${stationPath}/predictions?bus=true&schedules=true`
  const predictions = usePolling(() => api<Prediction[]>(predictionsPath), predictionsPath, PREDICTIONS_REFRESH_MS)

  const busOnly = station.data?.routeId === ''
  // The subway's alerts, shared with Home and Lines; a bus-only stop's are all in its routes' bus alerts below.
  const alerts = usePolling(busOnly ? () => Promise.resolve<Alert[]>([]) : getAlerts, busOnly ? 'alerts|bus-stop' : 'alerts', ALERTS_REFRESH_MS, { remember: !busOnly })
  // Bus alerts only come per route (too many to load them all): this stop's routes.
  const busIds = station.data ? busRouteIds(station.data) : []
  const busAlertsPath = `/alerts?routes=${encodeURIComponent(busIds.join(','))}`
  const busAlerts = usePolling(() => (busIds.length ? api<Alert[]>(busAlertsPath) : Promise.resolve([])), busAlertsPath, ALERTS_REFRESH_MS)
  // Elevator and escalator outages (MBTA leaves them out of the usual alerts), every 5 minutes: they last hours. A bus
  // stop has none.
  const accessPath = `${stationPath}/access`
  const access = usePolling(() => (station.data?.routeId ? api<Alert[]>(accessPath) : Promise.resolve<Alert[]>([])), `${accessPath}|${!!station.data?.routeId}`, ACCESS_REFRESH_MS)
  const notFound = station.error instanceof ApiError && station.error.status === 404
  useTitle(notFound ? 'Stop not found' : station.data && stopTitle(station.data.name, station.data.landmark))

  const stationAlerts =
    station.data && alerts.data
      ? alertsFor([...alerts.data, ...(busAlerts.data ?? [])], {
          routeIds: [...stationRouteIds(station.data), ...busIds],
          stopId: station.data.mbtaStopId,
        })
      : []

  if (notFound) {
    return <NotFound title="Stop not found" message="There's no station or bus stop at this address." back={{ to: '/lines', label: 'Browse lines' }} />
  }

  return (
    <>
      <div>
        <h1 className="text-2xl font-bold">
          {station.data?.name ?? <LoadingText className="h-7 w-48" />}
          {/* Both sides of a street share a name: the landmark says which stop this is. */}
          {station.data?.landmark && <span className="text-lg font-normal text-neutral-500 dark:text-neutral-400"> (near {station.data.landmark})</span>}
        </h1>
        <div className="mt-1 flex flex-wrap gap-1">
          {station.data &&
            [...stationRouteIds(station.data), ...busIds].map((id) => <LineBadge key={id} routeId={id} routes={routes.data} />)}
        </div>
        {/* Each side of the street is its own bus stop: say which way this one's buses go. */}
        {station.data && busOnly && (
          <p className="mt-1 text-sm text-neutral-600 dark:text-neutral-300">Bus stop · {towardLabel(station.data, routes.data, 4)}</p>
        )}
        {/* Wheelchair users need to know before they go; elevator and escalator outages are listed below. */}
        {station.data?.isAccessible != null && (
          <p className={`mt-2 flex items-center gap-1.5 text-sm font-semibold ${station.data.isAccessible ? 'text-blue-700 dark:text-blue-300' : 'text-neutral-500'}`}>
            <AccessibleIcon className="size-5" />
            {station.data.isAccessible ? 'Wheelchair accessible' : 'Not wheelchair accessible'}
          </p>
        )}
        {/* Stations only: a bus stop is at street level, so its (empty) list says nothing. */}
        {station.data?.routeId && station.data.isAccessible && access.data?.length === 0 && (
          <p className="mt-0.5 pl-6.5 text-sm text-neutral-500">No elevator or escalator outages reported</p>
        )}
      </div>

      {/* What the stop looks like from the street, to find the right side. */}
      {station.data && busOnly && <StreetView key={stopId} station={station.data} />}

      <div className="grid grid-cols-2 gap-2">
        {/* Apple Maps walking directions from where you are (opens the Maps app on iPhone). */}
        {station.data && (
          <a
            href={`https://maps.apple.com/?daddr=${station.data.latitude},${station.data.longitude}&dirflg=w`}
            target="_blank"
            rel="noreferrer"
            className={secondaryButton}
          >
            <svg viewBox="0 0 24 24" className="size-5 fill-current" aria-hidden>
              <path d="M21 3 3 10.5l7.5 2.9L13.5 21z" />
            </svg>
            Directions<span className="sr-only"> to {station.data.name} (opens Apple Maps)</span>
          </a>
        )}
        <Link to={`/commutes/new?station=${encodeURIComponent(stopId)}`} className={secondaryButton}>
          <svg viewBox="0 0 24 24" className="size-5 fill-none stroke-current stroke-2" aria-hidden>
            <path d="M12 5v14M5 12h14" />
          </svg>
          Add commute
        </Link>
      </div>

      {stationAlerts.map((alert) => (
        <AlertBanner key={alert.id} alert={alert} />
      ))}

      {!!access.data?.length && (
        <section className="space-y-2">
          <h2 className="px-1 text-lg font-bold">Elevators & escalators</h2>
          {access.data.map((alert) => (
            <AlertBanner key={alert.id} alert={alert} />
          ))}
        </section>
      )}

      <Status error={failure(station) ?? failure(predictions)} loading={!predictions.data && !predictions.error} />

      <LiveDepartures predictions={predictions} routes={routes.data} busOnly={busOnly} majorAlert={!!majorAlert(stationAlerts)} />
    </>
  )
}

// The countdowns, ticking every second on their own: the rest of the page re-renders only when its data changes.
function LiveDepartures({ predictions, routes, busOnly, majorAlert }: {
  predictions: { data?: Prediction[]; updatedAt?: Date }
  routes: Route[] | undefined
  busOnly: boolean
  majorAlert: boolean
}) {
  const now = useNow()
  const groups = predictions.data ? groupDepartures(predictions.data, now) : []
  // Trains and buses under their own headings at a station that has both.
  const trainGroups = groups.filter((g) => isSubwayRoute(g.routeId))
  const busGroups = groups.filter((g) => !isSubwayRoute(g.routeId))
  const headings = trainGroups.length > 0 && busGroups.length > 0
  const age = predictions.updatedAt && secondsAgo(predictions.updatedAt, now)

  return (
    <>
      {predictions.data && groups.length === 0 && (
        <Card>
          <p className="text-neutral-500">
            {busOnly
              ? "No buses are predicted here right now. Some routes don't run late at night or on weekends."
              : noTrainsMessage(majorAlert, now)}
          </p>
        </Card>
      )}

      {headings && <h2 className="px-1 text-lg font-bold">Trains</h2>}
      <Departures groups={trainGroups} routes={routes} now={now} />
      {headings && <h2 className="px-1 text-lg font-bold">Buses</h2>}
      <Departures groups={busGroups} routes={routes} now={now} />

      {age !== undefined &&
        (age > STALE_AFTER_SECONDS ? (
          // The countdowns keep ticking from old predictions; say so rather than let them look live.
          <p role="status" className="text-center text-sm font-semibold text-amber-700 dark:text-amber-400">
            Times may be out of date. Last updated {agoLabel(age)}.
          </p>
        ) : (
          <p className="text-center text-xs text-neutral-500">Live from MBTA, updated {agoLabel(age)}</p>
        ))}
    </>
  )
}

function Departures({ groups, routes, now }: { groups: ReturnType<typeof groupDepartures>; routes: Route[] | undefined; now: Date }) {
  return (
    <ul className="space-y-3">
      {groups.map((g) => {
        const route = routes?.find((r) => r.id === g.routeId)
        const destination = route?.directionDestinations[g.directionId] ?? `Direction ${g.directionId}`
        return (
          <li key={`${g.routeId}|${g.directionId}`}>
            <Card>
              {/* Next one big on the right, the ones after it underneath: readable at a glance. */}
              <div className="flex items-center justify-between gap-3">
                <div className="min-w-0">
                  <div className="flex items-center gap-2">
                    <LineBadge routeId={g.routeId} routes={routes} />
                    <span className="truncate font-semibold">to {destination}</span>
                  </div>
                  {g.departures.length > 1 && (
                    <p className="mt-1 text-sm text-neutral-500">
                      Then {g.departures.slice(1).map((time) => departureLabel(time, g.scheduled, now)).join(', ')}
                    </p>
                  )}
                </div>
                <div className="shrink-0 text-right">
                  <div className="text-2xl font-bold tabular-nums">{departureLabel(g.departures[0], g.scheduled, now)}</div>
                  {/* A timetable time isn't a live prediction: say so where the clock time would be. */}
                  <div className="text-xs text-neutral-500">{g.scheduled ? 'Scheduled' : clock(g.departures[0])}</div>
                </div>
              </div>
            </Card>
          </li>
        )
      })}
    </ul>
  )
}

/**
 * A bus stop's street view (Apple Look Around, see lookAround.ts), gone if Apple has none there. Full screen moves the
 * same view into a dialog, so nothing reloads; closing it (or Escape) puts it back.
 */
function StreetView({ station: { mbtaStopId, name, landmark, latitude, longitude } }: { station: Station }) {
  const [state, setState] = useState<'loading' | 'shown' | 'none'>(() => (hasStreetView(mbtaStopId) ? 'loading' : 'none'))
  const box = useRef<HTMLDivElement>(null)
  const full = useRef<HTMLDivElement>(null)
  const dialog = useRef<HTMLDialogElement>(null)
  useEffect(() => {
    const host = box.current
    if (!host) return
    return showLookAround(host, mbtaStopId, latitude, longitude, (shown) => setState(shown ? 'shown' : 'none'))
  }, [mbtaStopId, latitude, longitude])

  if (state === 'none') return null
  const label = `Street view at ${stopTitle(name, landmark)}`
  return (
    <section aria-label={label} className="relative">
      <div ref={box} className="aspect-video overflow-hidden rounded-xl bg-neutral-200 shadow-sm dark:bg-neutral-800" />
      {state === 'loading' && (
        <div role="status" aria-label="Loading street view" className="absolute inset-0 rounded-xl bg-neutral-200 motion-safe:animate-pulse dark:bg-neutral-800" />
      )}
      {state === 'shown' && (
        <button
          onClick={() => {
            dialog.current!.showModal()
            full.current!.append(...box.current!.childNodes)
          }}
          className="absolute right-2 bottom-2 flex min-h-11 items-center gap-1.5 rounded-full bg-black/60 px-3 text-sm font-semibold text-white active:opacity-70"
        >
          <svg viewBox="0 0 24 24" className="size-4 fill-none stroke-current stroke-2" aria-hidden>
            <path d="M4 9V4h5M20 9V4h-5M4 15v5h5M20 15v5h-5" />
          </svg>
          Full screen
        </button>
      )}
      <dialog
        ref={dialog}
        aria-label={label}
        onClose={() => box.current?.append(...full.current!.childNodes)}
        className="m-0 size-full max-h-none max-w-none bg-black p-0 pt-[env(safe-area-inset-top)] pb-[env(safe-area-inset-bottom)] backdrop:bg-black"
      >
        <div ref={full} className="size-full" />
        <button
          onClick={() => dialog.current!.close()}
          aria-label="Close full screen"
          className="absolute top-[calc(env(safe-area-inset-top)+0.75rem)] left-3 grid size-11 place-items-center rounded-full bg-black/60 text-white active:opacity-70"
        >
          <svg viewBox="0 0 24 24" className="size-6 fill-none stroke-current stroke-2" aria-hidden>
            <path d="M6 6l12 12M18 6 6 18" />
          </svg>
        </button>
      </dialog>
    </section>
  )
}
