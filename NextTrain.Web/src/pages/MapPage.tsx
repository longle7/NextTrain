import { useEffect, useEffectEvent, useMemo, useRef, useState, type ReactNode } from 'react'
import { Link, useNavigate, useSearchParams } from 'react-router'
import {
  api, BUS_VEHICLES_REFRESH_MS, busGroups, busRouteIds, findRoute, getRoutes, getStations, getSubwayShapes, PREDICTIONS_REFRESH_MS, ROUTES, STATIC_REFRESH_MS, searchRoutes, stationRouteIds, stopTitle, towardLabel,
  type Car, type Prediction, type Route, type RouteShape, type Station, type Vehicle,
} from '../api'
import { directionOf, showsDirection, type Direction } from '../direction'
import { LineBadge, linkButton, primaryButton, SearchInput, secondaryButton, Status, StopName } from '../components'
import { boundsOf, currentPosition, locationAllowed, locationErrorMessage, nearestStations, OUT_OF_AREA_MILES } from '../geo'
import { keepLabels, loadMapKit, stationElement, trainCallout, trainElement, updateTrainElement, userElement, type Preview } from '../mapkit'
import { lastMapView, rememberMapView } from '../mapSession'
import { decodePolyline } from '../polyline'
import { trackSnapper } from '../snap'
import { departureLabel, groupDepartures, noTrainsMessage } from '../time'
import { useNow, usePolling, useTitle } from '../usePolling'

const REFRESH_MS = 10_000 // where the trains are

// The one-time tip over the map (see MapTip). Listed on the Cookies page.
const TIP_KEY = 'nexttrain.mapTipSeen'

// Filter chips. Red and Green offer a second row to narrow to one branch; Mattapan sits under Red, as MBTA runs it.
interface Line {
  id: string
  routes: string[]
  branches?: [routeId: string, label: string][]
}
const LINES: Line[] = [
  { id: 'Red', routes: ['Red', 'Mattapan'], branches: [['Red', 'Red Line'], ['Mattapan', 'Mattapan']] },
  { id: 'Orange', routes: ['Orange'] },
  { id: 'Blue', routes: ['Blue'] },
  { id: 'Green', routes: ['Green-B', 'Green-C', 'Green-D', 'Green-E'], branches: [['Green-B', 'B'], ['Green-C', 'C'], ['Green-D', 'D'], ['Green-E', 'E']] },
]
// The route IDs a selection shows: a line's routes, or one branch; undefined for All. Fixed arrays, so effects that
// depend on them only rerun when the selection changes.
const BRANCH_ROUTES = new Map(LINES.flatMap((l) => (l.branches ?? []).map(([id]): [string, string[]] => [id, [id]])))
const routesFor = (line: Line | undefined, branch: string | undefined) => (branch ? BRANCH_ROUTES.get(branch) : line?.routes)
const onLine = (shown: string[] | undefined, routeId: string) => !shown || shown.includes(routeId)

const coordinate = ([lat, lon]: [number, number]) => new mapkit.Coordinate(lat, lon)
const regionAround = (points: [number, number][]) => {
  const b = boundsOf(points)
  return b && new mapkit.BoundingRegion(b.north, b.east, b.south, b.west).toCoordinateRegion()
}
// Downtown and the inner stops, where most trains are; the whole system would make downtown too crowded on a phone.
const bostonRegion = () => new mapkit.CoordinateRegion(new mapkit.Coordinate(42.355, -71.08), new mapkit.CoordinateSpan(0.1, 0.12))

// Zoomed in closer than this (degrees of latitude across the map, about 2 km), station names show beside the dots.
const SHOW_NAMES_BELOW = 0.02

// Glide to a new view, or jump there for people who've asked their device for less motion.
const animate = () => !matchMedia('(prefers-reduced-motion: reduce)').matches

// Dots are centered on their spot. MapKit puts an element's bottom-center there (like a pin), and a positive
// anchorOffset y moves it up, so shift down by half the height. The e2e tests check markers land on their coordinates.
const centered = (size: number) => ({ size: { width: size, height: size }, anchorOffset: new DOMPoint(0, -size / 2) })

// The map, kept for the session once made: leaving the tab takes it off the page, coming back puts it back, with its
// street tiles loaded and where you'd zoomed to. `shown` is the routes it was last fitted to (String(shown)).
// ponytail: one MapKit map stays in memory while you're on other tabs; destroy it on a memory warning if that matters.
let parked: { map: mapkit.Map; element: HTMLDivElement; shown?: string } | undefined

// Hides station names that would overlap one already shown (see keepLabels). Only while names are shown.
function declutter(root: HTMLElement | null) {
  const labels = [...(root?.querySelectorAll<HTMLElement>('.show-names .station-name') ?? [])]
  const keep = keepLabels(labels.map((l) => l.getBoundingClientRect()))
  labels.forEach((l, i) => (l.style.visibility = keep[i] ? '' : 'hidden')) // still measured when hidden
}

export default function MapPage() {
  const navigate = useNavigate()
  const [params, setParams] = useSearchParams()
  // In the URL (?line=Green&branch=Green-B), so Back and shared links keep it.
  const line = LINES.find((l) => l.id === params.get('line'))
  const branch = line?.branches?.find(([id]) => id === params.get('branch'))?.[0]
  // Bus mode (?line=bus&route=741): one bus route at a time, its streets, stops, and buses. There are ~150 routes and
  // hundreds of buses; all at once would bury the map.
  const busMode = params.get('line') === 'bus'
  const busRoute = (busMode && params.get('route')) || undefined
  // ?dir=inbound or ?dir=outbound: only the trains and buses going that way (direction.ts). Kept when the line changes.
  const dir = (['inbound', 'outbound'] as const).find((d) => d === params.get('dir'))
  const go = (view: Record<string, string> | URLSearchParams) => {
    const next = new URLSearchParams(view)
    if (dir) next.set('dir', dir)
    setParams(next, { replace: true })
  }
  const shown = useMemo(() => (busMode ? (busRoute ? [busRoute] : []) : routesFor(line, branch)), [busMode, busRoute, line, branch])
  const routes = usePolling(getRoutes, ROUTES, STATIC_REFRESH_MS)
  // The Map tab and the Subway | Bus switch come back to this view (this session only).
  const search = params.toString()
  useEffect(() => rememberMapView(search ? `?${search}` : ''), [search])
  const bus = busMode ? `?route=${encodeURIComponent(busRoute ?? '')}` : '' // a query string, or nothing for the subway
  const stationsPath = busMode ? `/stations${bus}` : 'stations'
  const stations = usePolling(busMode ? () => (busRoute ? api<Station[]>(stationsPath) : Promise.resolve([])) : getStations, stationsPath)
  const shapesPath = busMode ? `/routes/${encodeURIComponent(busRoute ?? '')}/shapes` : '/routes/shapes'
  const shapes = usePolling(busMode ? () => (busRoute ? api<RouteShape[]>(shapesPath) : Promise.resolve([])) : getSubwayShapes, busMode ? shapesPath : 'shapes', STATIC_REFRESH_MS)
  const vehiclesPath = `/vehicles${bus}`
  const vehicles = usePolling(
    () => (busMode && !busRoute ? Promise.resolve([]) : api<Vehicle[]>(vehiclesPath)),
    busMode ? vehiclesPath : 'vehicles',
    busMode ? BUS_VEHICLES_REFRESH_MS : REFRESH_MS,
    { remember: false }, // old positions mislead
  )
  const busRouteInfo = busRoute ? findRoute(routes.data, busRoute) : undefined
  const tracks = useMemo(() => shapes.data?.map((s) => ({ routeId: s.routeId, points: decodePolyline(s.polyline) })), [shapes.data])
  // Puts each train on its own line, arrow along the track the way it's going (see snap.ts).
  const place = useMemo(
    () => tracks && stations.data && trackSnapper(tracks, stations.data),
    [tracks, stations.data],
  )

  const container = useRef<HTMLDivElement>(null)
  const trains = useRef(new Map<string, mapkit.Annotation>())
  const me = useRef<mapkit.Annotation>(undefined)
  const [map, setMap] = useState<mapkit.Map>()
  // Back on a map already made this session (see parked): it's on screen at once, as you left it.
  const [reused] = useState(() => !!parked)
  // Lines, stations, and trains are drawn together once all of them have loaded (or failed), not one after another,
  // and trains go straight onto their tracks. Coming back, lines and stations (remembered) don't wait for the trains.
  const settled = (poll: { data?: unknown; error?: Error }) => poll.data !== undefined || !!poll.error
  const ready = !!map && settled(shapes) && settled(stations) && settled(routes) && (reused || settled(vehicles))
  // MapKit paints lines right away but its markers a moment later, so the map stays covered until the markers are on
  // it too. Only the first time: after that, changes draw in place.
  const [drawn, setDrawn] = useState(reused)
  const [mapError, setMapError] = useState<Error>()
  const [locating, setLocating] = useState(false)
  const [locateMessage, setLocateMessage] = useState<string>()
  useTitle('Live map')

  // The station or train whose card is showing (hover, keyboard focus, or a tap on a train), and where to draw it.
  const frame = useRef<HTMLDivElement>(null)
  const [preview, setPreview] = useState<CardAt & ({ station: Station } | { trainId: string })>()
  const previewTimer = useRef<ReturnType<typeof setTimeout>>(undefined)
  const overCard = useRef(false) // checked when a delayed hide fires: the dot's leave and the card's enter race
  const previews = useMemo(() => {
    // A short delay each way: sweeping the mouse across the map doesn't flash cards, and there's time to move the
    // pointer onto the card (WCAG 1.4.13: hover content must be hoverable and dismissible).
    const later = (fn: () => void, ms: number) => {
      clearTimeout(previewTimer.current)
      previewTimer.current = setTimeout(fn, ms)
    }
    const hide = (now?: boolean) => {
      if (!now) return later(() => !overCard.current && setPreview(undefined), 200)
      clearTimeout(previewTimer.current)
      overCard.current = false
      setPreview(undefined)
    }
    const showFor = (what: { station: Station } | { trainId: string }): Preview => ({
      show: (marker) =>
        later(() => {
          const at = cardAt(marker, frame.current)
          if (at) setPreview({ ...at, ...what })
        }, 120),
      hide,
    })
    const enterCard = () => {
      overCard.current = true
      clearTimeout(previewTimer.current)
    }
    const leaveCard = () => {
      overCard.current = false
      hide()
    }
    return { showFor, hide, enterCard, leaveCard }
  }, [])
  useEffect(() => () => clearTimeout(previewTimer.current), [])

  // Station names appear beside the dots once zoomed in far enough that they have room (about a neighborhood across),
  // except where they'd overlap: after each zoom or pan, and whenever MapKit puts dots on the map (it adds their
  // elements a moment after we add the stations, so it's watched rather than timed).
  const [showNames, setShowNames] = useState(false)
  useEffect(() => {
    if (!map) return
    const update = () => {
      setShowNames(map.region.span.latitudeDelta < SHOW_NAMES_BELOW)
      requestAnimationFrame(() => declutter(container.current))
    }
    update()
    map.addEventListener('region-change-end', update)
    return () => map.removeEventListener('region-change-end', update)
  }, [map])
  useEffect(() => {
    const element = container.current
    if (!showNames || !element) return
    let frame = 0
    const soon = () => {
      cancelAnimationFrame(frame)
      frame = requestAnimationFrame(() => declutter(element)) // once a frame, however many dots arrive
    }
    const observer = new MutationObserver(soon) // declutter only changes styles, so it never retriggers this
    observer.observe(element, { childList: true, subtree: true })
    soon()
    return () => {
      observer.disconnect()
      cancelAnimationFrame(frame)
    }
  }, [showNames])

  // Light or dark map, following the phone's setting, including when it changes while the map is open.
  useEffect(() => {
    if (!map) return
    const dark = matchMedia('(prefers-color-scheme: dark)')
    const apply = () => {
      // oxlint-disable-next-line react/immutability -- Apple's map object, not React state; this is its API
      map.colorScheme = dark.matches ? mapkit.Map.ColorSchemes.Dark : mapkit.Map.ColorSchemes.Light
    }
    apply()
    dark.addEventListener('change', apply)
    return () => dark.removeEventListener('change', apply)
  }, [map])

  // Lines (and bus routes). Bus yellow is too pale on a light map by itself, so a darker line runs underneath it.
  useEffect(() => {
    if (!ready || !map || !tracks) return
    const line = (t: { routeId: string; points: [number, number][] }, color: string, lineWidth: number) =>
      new mapkit.PolylineOverlay(t.points.map(coordinate), {
        style: new mapkit.Style({ strokeColor: color, lineWidth, strokeOpacity: 0.9, lineJoin: 'round', lineCap: 'round' }),
      })
    const visible = tracks.filter((t) => onLine(shown, t.routeId))
    const pale = (id: string) => findRoute(routes.data, id)?.textColor === '#000000'
    const overlays = [
      ...visible.filter((t) => pale(t.routeId)).map((t) => line(t, '#6b4f00', 8)),
      ...visible.map((t) => line(t, findRoute(routes.data, t.routeId)?.color ?? 'gray', 5)),
    ]
    map.addOverlays(overlays)
    return () => void map.removeOverlays(overlays)
  }, [ready, map, tracks, routes.data, shown])

  // Picking a line or branch zooms to fit it (and you, once located, so your dot stays in view); All goes back to downtown.
  // Coming back to the same lines keeps your zoom and pan.
  useEffect(() => {
    if (!ready || !map || !tracks || !parked || parked.shown === String(shown)) return
    parked.shown = String(shown)
    const you = me.current ? [[me.current.coordinate.latitude, me.current.coordinate.longitude] as [number, number]] : []
    const region = shown && regionAround([...tracks.filter((t) => onLine(shown, t.routeId)).flatMap((t) => t.points), ...you])
    map.setRegionAnimated(region || bostonRegion(), animate())
  }, [ready, map, tracks, shown])

  // Stations: tap to open departures
  useEffect(() => {
    if (!ready || !map || !stations.data) return
    // In bus mode the list is already the route's stops (bus stops have no subway lines to filter on).
    const annotations = stations.data.filter((s) => busMode || stationRouteIds(s).some((id) => onLine(shown, id))).map((s) => {
      const open = () => navigate(`/stations/${s.mbtaStopId}`)
      const kind = s.routeId ? 'station' : 'stop'
      return new mapkit.Annotation(new mapkit.Coordinate(s.latitude, s.longitude), () => stationElement(s.name, open, previews.showFor({ station: s }), kind), {
        ...centered(24), // the dot's tap area; it looks 12 px
        title: s.name, // plain text: MapKit never parses it as HTML
        enabled: false, // the dot handles its own taps (see stationElement)
        displayPriority: mapkit.Annotation.DisplayPriority.Required, // never hidden to avoid overlaps
      })
    })
    map.addAnnotations(annotations)
    return () => {
      map.removeAnnotations(annotations)
      previews.hide(true) // its dot is gone
    }
  }, [ready, map, stations.data, navigate, shown, previews, busMode])

  useEffect(() => {
    const element = container.current
    if (!ready || drawn || !element) return
    const check = () => (!stations.data?.length || element.querySelector('.station-dot')) && setDrawn(true)
    const observer = new MutationObserver(check)
    observer.observe(element, { childList: true, subtree: true })
    const timer = setTimeout(() => setDrawn(true), 5000) // never stay covered, whatever MapKit does
    check()
    return () => {
      observer.disconnect()
      clearTimeout(timer)
    }
  }, [ready, drawn, stations.data])

  // Panning or zooming moves the markers out from under the card, so close it; Escape, or a tap on the map away from
  // a marker (how a phone closes a train's card), closes it too.
  const cardOpen = !!preview
  const trainCard = preview && 'trainId' in preview ? vehicles.data?.find((v) => v.id === preview.trainId) : undefined
  useEffect(() => {
    if (!map || !cardOpen) return
    const close = () => previews.hide(true)
    const onKey = (event: KeyboardEvent) => event.key === 'Escape' && close()
    const onTap = (event: PointerEvent) => !(event.target as Element).closest?.('.station-dot, .train') && close()
    // MapKit also reports a move when a button on the card is pressed with a mouse; that one mustn't close the card.
    const onMove = () => !overCard.current && close()
    map.addEventListener('region-change-start', onMove)
    document.addEventListener('keydown', onKey)
    container.current?.addEventListener('pointerdown', onTap)
    const element = container.current
    return () => {
      map.removeEventListener('region-change-start', onMove)
      document.removeEventListener('keydown', onKey)
      element?.removeEventListener('pointerdown', onTap)
    }
  }, [map, cardOpen, previews])

  // The trains (or buses) to draw: the shown lines', each placed on its track, going the chosen way.
  const onMap = useMemo(
    () =>
      vehicles.data
        ?.filter((v) => onLine(shown, v.routeId))
        .map((v) => {
          const route = findRoute(routes.data, v.routeId)
          // Until the tracks load, the raw GPS position and compass bearing.
          const destination = route?.directionDestinations[v.directionId] ?? null
          return { v, route, ...(place?.({ ...v, destination }) ?? { ...v, heading: v.bearing }) }
        })
        .filter(({ v, route, latitude, longitude, heading }) => showsDirection(dir, directionOf(route, v.directionId, latitude, longitude, heading))),
    [vehicles.data, routes.data, shown, place, dir],
  )

  // Trains: move existing markers instead of recreating them, so an open card follows its train through a refresh.
  useEffect(() => {
    if (!ready || !map || !onMap) return
    const live = new Set<string>()
    let added = false
    for (const { v, route, latitude, longitude, heading } of onMap) {
      live.add(v.id)
      const color = route?.color ?? 'gray'
      const ink = route?.textColor ?? 'white' // the arrow: white on the subway's colors, black on bus yellow
      const { title, subtitle } = trainCallout(v, route)
      const label = subtitle ? `${title}. ${subtitle}` : title
      let annotation = trains.current.get(v.id)
      if (!annotation) {
        annotation = new mapkit.Annotation(coordinate([latitude, longitude]), () => trainElement(color, heading, label, previews.showFor({ trainId: v.id }), ink), {
          ...centered(24),
          enabled: false, // the train handles its own hover and taps (our card, not MapKit's callout)
          displayPriority: mapkit.Annotation.DisplayPriority.Required,
        })
        map.addAnnotation(annotation)
        trains.current.set(v.id, annotation)
        added = true
      } else {
        annotation.coordinate = coordinate([latitude, longitude])
        updateTrainElement(annotation.element, color, heading, label, ink)
      }
    }
    for (const [id, annotation] of trains.current) {
      if (!live.has(id)) {
        map.removeAnnotation(annotation)
        trains.current.delete(id)
      }
    }
    if (added) keepOnTop(map, me.current) // a new train mustn't cover your location
    // An open train card moves with its train (or closes if it left the map).
    setPreview((p) => {
      if (!p || !('trainId' in p)) return p
      const element = trains.current.get(p.trainId)?.element
      const at = element && cardAt(element, frame.current)
      return at ? { ...p, ...at } : undefined
    })
  }, [ready, map, onMap, previews])

  // Keep trains above stations, and your location above both: MapKit draws annotations in the order they were added,
  // and the station effect above re-adds stations whenever they or the line change.
  useEffect(() => {
    if (!ready || !map || !stations.data) return
    keepOnTop(map, ...trains.current.values(), me.current)
  }, [ready, map, stations.data, shown])

  // Apple Maps: loads MapKit (once per visit) with a token from our API, then draws the map, or puts back the one
  // made earlier this session (see parked). Leaving the page takes it off the page but keeps it.
  // Declared after the effects that add lines and markers: React runs cleanups in declaration order, so leaving the
  // page removes those first, then the trains and your dot, leaving a bare map for next time.
  useEffect(() => {
    let cancelled = false
    const host = container.current!
    loadMapKit().then(
      () => {
        if (cancelled) return
        if (parked) host.append(parked.element)
        else {
          // On the page before MapKit measures it.
          const element = host.appendChild(Object.assign(document.createElement('div'), { className: 'size-full' }))
          parked = {
            element,
            map: new mapkit.Map(element, {
              region: bostonRegion(),
              isRotationEnabled: false, // north stays up, like the line diagrams
              showsCompass: mapkit.FeatureVisibility.Hidden,
              showsScale: mapkit.FeatureVisibility.Hidden,
              showsMapTypeControl: false,
              showsUserLocationControl: false, // our own button, which knows when you're outside the T's area
              pointOfInterestFilter: mapkit.PointOfInterestFilter.excludingAllCategories, // stations, not coffee shops
            }),
          }
        }
        setMap(parked.map)
      },
      () => !cancelled && setMapError(new Error("The map isn't available right now.")), // Status shows a friendly message and Try again
    )
    const markers = trains.current
    return () => {
      cancelled = true
      if (parked?.element.parentNode === host) {
        parked.map.removeAnnotations([...markers.values(), ...(me.current ? [me.current] : [])])
        parked.element.remove()
      }
      markers.clear()
      me.current = undefined
    }
  }, [])

  // Scroll to zoom, like other web maps. MapKit zooms only on Ctrl + wheel (a trackpad pinch sends that too) and leaves
  // a plain wheel to the page whenever the page could scroll. So hand MapKit each plain wheel as Ctrl + wheel, and
  // glide: a mouse notch arrives as one big jump, so it's fed to MapKit a fraction per frame (eases out over ~150 ms).
  // On iPhone, stop Safari from pinch-zooming the whole page over the map (MapKit still gets the pinch).
  useEffect(() => {
    const element = container.current
    if (!map || !element) return
    let pending = 0 // wheel distance not yet sent, in pixels
    let last: WheelEvent | undefined
    let frame = 0
    const step = () => {
      const delta = Math.abs(pending) < 2 ? pending : pending * 0.35
      pending -= delta
      last!.target?.dispatchEvent(new WheelEvent('wheel', { ...pick(last!), deltaY: delta, deltaMode: 0, ctrlKey: true, bubbles: true, cancelable: true }))
      frame = pending ? requestAnimationFrame(step) : 0
    }
    const onWheel = (event: WheelEvent) => {
      if (event.ctrlKey || !event.isTrusted) return // already a zoom (pinch), or our own re-sent event
      event.preventDefault()
      event.stopPropagation()
      pending += WHEEL_SPEED * event.deltaY * (event.deltaMode === 1 ? 16 : event.deltaMode === 2 ? element.clientHeight : 1) // lines, pages -> px
      last = event
      frame ||= requestAnimationFrame(step)
    }
    const noPageZoom = (event: Event) => event.preventDefault() // Safari's gesturestart/gesturechange
    element.addEventListener('wheel', onWheel, { capture: true, passive: false })
    element.addEventListener('gesturestart', noPageZoom)
    element.addEventListener('gesturechange', noPageZoom)
    return () => {
      cancelAnimationFrame(frame)
      element.removeEventListener('wheel', onWheel, { capture: true })
      element.removeEventListener('gesturestart', noPageZoom)
      element.removeEventListener('gesturechange', noPageZoom)
    }
  }, [map])

  // Center on the user with a blue dot, unless they're nowhere near the T.
  const locate = () => {
    if (!map) return
    setLocating(true)
    setLocateMessage(undefined)
    findMe(true)
  }
  // With move false (the map opening, for a rider who has used their location before), only the dot: the map stays
  // where it is, and nothing is said.
  const findMe = (move: boolean) => {
    if (!map) return
    currentPosition().then(
      (coords) => {
        setLocating(false)
        const nearest = stations.data && nearestStations(stations.data, coords, 1)[0]
        if (nearest && nearest.miles > OUT_OF_AREA_MILES) {
          if (move) setLocateMessage("You're outside the MBTA area.")
          return
        }
        const here = new mapkit.Coordinate(coords.latitude, coords.longitude)
        if (!me.current) {
          me.current = new mapkit.Annotation(here, userElement, {
            ...centered(20),
            accessibilityLabel: 'Your location',
            calloutEnabled: false,
            enabled: false, // not tappable
            displayPriority: mapkit.Annotation.DisplayPriority.Required,
          })
          map.addAnnotation(me.current)
        }
        me.current.coordinate = here
        if (move) map.setRegionAnimated(new mapkit.CoordinateRegion(here, new mapkit.CoordinateSpan(0.012, 0.012)), animate())
      },
      (error: GeolocationPositionError) => {
        setLocating(false)
        if (move) setLocateMessage(locationErrorMessage(error))
      },
    )
  }

  // Your dot, without a tap, once location is allowed (geo.ts locationAllowed).
  const showMe = useEffectEvent(() => findMe(false))
  useEffect(() => {
    if (map) void locationAllowed().then((allowed) => allowed && showMe())
  }, [map])

  return (
    <>
      <h1 className="text-2xl font-bold">Live map</h1>
      {/* MapKit that failed to load comes back only with a reload; the rest load again in place. */}
      <Status error={mapError ?? vehicles.error ?? shapes.error ?? stations.error} onRetry={mapError ? () => location.reload() : undefined} />
      <ModeSwitch bus={busMode} onSelect={(toBus) => go(new URLSearchParams(lastMapView(toBus ? 'bus' : 'subway')))} />
      {!busMode && (
        // Five chips that share the row, so all of them fit on a phone (it still scrolls on the narrowest).
        <div role="radiogroup" aria-label="Show line" className="-mx-4 flex gap-1.5 overflow-x-auto px-4 [scrollbar-width:none]">
          {[undefined, ...LINES].map((l) => (
            <Chip
              key={l?.id ?? 'all'}
              label={l?.id ?? 'All'}
              name={l ? `${l.id} Line` : 'All lines'}
              color={l && routes.data?.find((r) => r.id.startsWith(l.id))?.color}
              selected={line === l}
              onSelect={() => go(l ? { line: l.id } : {})}
            />
          ))}
        </div>
      )}
      {busMode && (
        <BusPicker
          routes={routes.data}
          selected={busRoute}
          onSelect={(id) => go({ line: 'bus', route: id })}
        />
      )}
      {line?.branches && (
        <div role="radiogroup" aria-label={`Show ${line.id} Line branch`} className="-mx-4 -mt-2 flex gap-2 overflow-x-auto px-4 [scrollbar-width:none]">
          {[undefined, ...line.branches].map((b) => (
            <Chip
              key={b?.[0] ?? 'all'}
              small
              label={b?.[1] ?? 'All'}
              name={b ? (routes.data?.find((r) => r.id === b[0])?.name ?? b[1]) : `All ${line.id} Line`}
              color={b && routes.data?.find((r) => r.id === b[0])?.color}
              selected={branch === b?.[0]}
              onSelect={() => go(b ? { line: line.id, branch: b[0] } : { line: line.id })}
            />
          ))}
        </div>
      )}
      {(!busMode || busRoute) && (
        <DirectionSwitch
          selected={dir}
          route={busRouteInfo}
          bus={busMode}
          onSelect={(d) =>
            setParams((p) => {
              if (d) p.set('dir', d)
              else p.delete('dir')
              return p
            }, { replace: true })
          }
        />
      )}
      <MapTip />
      {/* isolate keeps the map's own z-indexes below the sticky header; touch-none gives every touch gesture (pan,
          pinch) to the map, never the page */}
      <div ref={frame} className="relative isolate">
        <div
          ref={container}
          data-testid="map"
          className={`${showNames ? 'show-names ' : ''}${drawn ? '' : '*:opacity-0 '}touch-none h-[calc(100dvh-26rem-env(safe-area-inset-top)-env(safe-area-inset-bottom))] min-h-80 overflow-hidden rounded-xl bg-neutral-200 shadow-sm dark:bg-neutral-800`}
        />
        {!drawn && !mapError && (
          <p role="status" className="absolute inset-0 grid place-items-center text-sm font-semibold text-neutral-500 motion-safe:animate-pulse">
            Loading map…
          </p>
        )}
        {preview && 'station' in preview && (
          <StationPreview
            key={preview.station.mbtaStopId}
            station={preview.station}
            at={preview}
            routes={routes.data}
            bus={busMode}
            shown={shown}
            onPointerEnter={previews.enterCard}
            onPointerLeave={previews.leaveCard}
          />
        )}
        {preview && 'trainId' in preview && trainCard && (
          <TrainPreview vehicle={trainCard} at={preview} routes={routes.data} onPointerEnter={previews.enterCard} onPointerLeave={previews.leaveCard} />
        )}
        <button
          onClick={locate}
          disabled={locating || !map}
          aria-label="Show my location"
          className="absolute top-3 right-3 z-10 grid size-11 place-items-center rounded-full bg-white text-blue-600 shadow-md active:opacity-70 disabled:opacity-60 dark:bg-neutral-800 dark:text-blue-400"
        >
          <svg viewBox="0 0 24 24" className={`size-6 fill-current ${locating ? 'motion-safe:animate-pulse' : ''}`} aria-hidden>
            <path d="M21 3 3 10.5l7.5 2.9L13.5 21z" />
          </svg>
        </button>
      </div>
      {busMode && !busRoute && (
        <p className="text-center text-sm font-semibold text-neutral-500">Pick a bus route to see its streets, stops, and buses.</p>
      )}
      {vehicles.data && (!busMode || busRoute) && !vehicles.data.some((v) => onLine(shown, v.routeId)) && (
        <p role="status" className="text-center text-sm font-semibold text-neutral-500">
          {busMode
            ? `No ${busRouteInfo ? `Route ${busRouteInfo.shortName || busRouteInfo.id} ` : ''}buses are running right now.`
            : noTrainsRunning(branch ? routes.data?.find((r) => r.id === branch)?.name : line && `${line.id} Line`)}
        </p>
      )}
      {dir && onMap?.length === 0 && vehicles.data?.some((v) => onLine(shown, v.routeId)) && (
        <p role="status" className="text-center text-sm font-semibold text-neutral-500">
          No {dir} {busMode ? 'buses' : 'trains'} right now. Choose Both ways to see the rest.
        </p>
      )}
      {locateMessage && (
        <p role="status" className="text-center text-sm text-neutral-500">
          {locateMessage}
        </p>
      )}
      <MapKey bus={busMode} />
    </>
  )
}

// All directions, or only inbound (toward downtown Boston) or outbound trains and buses. One bus route: its own ends.
function DirectionSwitch({ selected, route, bus, onSelect }: {
  selected: Direction | undefined
  route: Route | undefined // the bus route shown, if one
  bus: boolean
  onSelect: (direction: Direction | undefined) => void
}) {
  // A bus route's own end that way, e.g. "to South Station"; on the subway, inbound means toward downtown.
  const end = (d: Direction) => {
    const i = route?.directionNames.indexOf(d === 'inbound' ? 'Inbound' : 'Outbound') ?? -1
    return route && i >= 0 ? `to ${route.directionDestinations[i]}` : d === 'inbound' ? 'to downtown' : 'from downtown'
  }
  const option = (d: Direction | undefined, label: string, icon?: ReactNode) => (
    <button
      role="radio"
      aria-checked={selected === d}
      onClick={() => selected !== d && onSelect(d)}
      className={`flex min-h-11 min-w-0 flex-col items-center justify-center rounded-lg px-1 leading-tight ${selected === d ? 'bg-white font-semibold shadow-sm dark:bg-neutral-950' : 'text-neutral-600 dark:text-neutral-300'}`}
    >
      <span className="flex items-center gap-1 text-sm">
        {icon}
        {label}
      </span>
      {d && <span className="w-full truncate text-xs font-normal text-neutral-500 dark:text-neutral-400">{end(d)}</span>}
    </button>
  )
  return (
    <div role="radiogroup" aria-label={`Show ${bus ? 'buses' : 'trains'} going`} className="grid grid-cols-3 gap-1 rounded-xl bg-neutral-200 p-1 dark:bg-neutral-800">
      {option(undefined, 'Both ways')}
      {option('inbound', 'Inbound', <ArrowIcon inward />)}
      {option('outbound', 'Outbound', <ArrowIcon />)}
    </div>
  )
}

// Arrows for the direction switch: pointing in to a dot (inbound) or out from it (outbound).
function ArrowIcon({ inward = false }: { inward?: boolean }) {
  return (
    <svg viewBox="0 0 24 24" className="size-4 fill-none stroke-current stroke-2" aria-hidden>
      <circle cx={inward ? 18 : 6} cy="12" r="2.5" className="fill-current" />
      <path d={inward ? 'M3 12h10m-4-4 4 4-4 4' : 'M10 12h11m-4-4 4 4-4 4'} />
    </svg>
  )
}

// Moves markers to the top, in the order given (MapKit draws the last added on top).
function keepOnTop(map: mapkit.Map, ...markers: (mapkit.Annotation | undefined)[]) {
  const present = markers.filter((m): m is mapkit.Annotation => !!m)
  map.removeAnnotations(present)
  map.addAnnotations(present)
}

// First visit to the map: what you can tap, until "Got it". Above the map, not over it, so it hides nothing; a note,
// not a dialog, so it never takes focus.
function MapTip() {
  const [seen, setSeen] = useState(() => {
    try {
      return !!localStorage.getItem(TIP_KEY)
    } catch {
      return false
    }
  })
  if (seen) return null
  const dismiss = () => {
    try {
      localStorage.setItem(TIP_KEY, '1')
    } catch {
      // Can't remember it; it's closed for this visit.
    }
    setSeen(true)
  }
  return (
    <div role="note" aria-label="Map tip" className="flex items-center gap-3 rounded-xl bg-white p-3 text-sm shadow-sm dark:bg-neutral-900">
      <ul className="flex-1 space-y-0.5">
        <li>Tap a station for its departures.</li>
        <li>Tap a train to see where it's headed.</li>
        <li>Pick a line above to show just that line.</li>
      </ul>
      <button onClick={dismiss} className="min-h-11 shrink-0 rounded-lg bg-neutral-900 px-4 font-semibold text-white dark:bg-white dark:text-neutral-900">
        Got it
      </button>
    </div>
  )
}

// "No Red Line trains are running right now." (or the overnight closure), for an empty map.
function noTrainsRunning(name: string | undefined) {
  const hour = new Date().getHours()
  if (hour >= 1 && hour < 5) return 'The subway is closed overnight. Trains start again around 5 AM.'
  return `No ${name ? `${name} ` : ''}trains are running right now.`
}

const BUS_YELLOW = '#FFC72C'

/**
 * A filter chip. `label` is what it shows ("B"); `name` is what screen readers hear ("Green Line B"). `ink` is the text
 * color when selected: white on the subway's colors, black on bus yellow.
 */
function Chip({ label, name, icon, color, ink = '#FFFFFF', selected, small, onSelect }: {
  label: string
  name: string
  icon?: ReactNode
  color: string | undefined
  ink?: string
  selected: boolean
  small?: boolean
  onSelect: () => void
}) {
  return (
    <button
      role="radio"
      aria-checked={selected}
      aria-label={name}
      onClick={onSelect}
      className={`flex shrink-0 items-center gap-1.5 rounded-full font-semibold shadow-sm ${small ? 'min-h-8 px-3 text-xs' : 'min-h-9 grow justify-center px-2 text-sm'} ${selected ? 'text-white' : 'bg-white dark:bg-neutral-900'} ${selected && !color ? 'bg-neutral-900 dark:bg-white dark:text-neutral-900' : ''}`}
      style={selected && color ? { backgroundColor: color, color: ink } : undefined}
    >
      {color && !selected && !icon && <span className="size-2.5 rounded-full" style={{ backgroundColor: color }} />}
      {icon}
      {label}
    </button>
  )
}

// Bus mode's route picker. Every route, grouped (Silver Line, Crosstown, the rest) in a panel that scrolls by itself so
// the map stays on screen; type a number ("66", "sl1") or a place to narrow it. Once a route is picked, it folds down to
// that route and Change route.
function BusPicker({ routes, selected, onSelect }: { routes: Route[] | undefined; selected: string | undefined; onSelect: (id: string) => void }) {
  const [query, setQuery] = useState('')
  const [changing, setChanging] = useState(false)
  const chosen = selected ? findRoute(routes, selected) : undefined
  const pick = (id: string) => {
    setChanging(false)
    setQuery('')
    onSelect(id)
  }
  const chip = (r: Route) => (
    <Chip
      key={r.id}
      small
      label={r.shortName || r.id}
      name={`Route ${r.shortName || r.id}, ${r.name}`}
      color={r.color}
      ink={r.textColor}
      selected={selected === r.id}
      onSelect={() => pick(r.id)}
    />
  )
  if (chosen && !changing) {
    return (
      <div className="flex items-center gap-2">
        <div role="radiogroup" aria-label="Show bus route">{chip(chosen)}</div>
        <span className="min-w-0 flex-1 truncate text-sm text-neutral-500">{chosen.name}</span>
        <button onClick={() => setChanging(true)} className={linkButton}>
          Change route
        </button>
      </div>
    )
  }
  const matches = query.trim() ? searchRoutes(routes ?? [], query, 200) : undefined
  const groups = matches ? [['Matching routes', matches] as const] : busGroups(routes ?? [])
  return (
    <div className="space-y-2">
      <SearchInput value={query} onChange={setQuery} placeholder="Bus route number, e.g. 66 or SL1" onSubmit={() => matches?.[0] && pick(matches[0].id)} />
      <div className="max-h-64 space-y-3 overflow-y-auto rounded-xl bg-white p-3 shadow-sm dark:bg-neutral-900">
        {!routes && <Status loading rows={1} />}
        {matches?.length === 0 && <p className="text-sm text-neutral-500">No bus route matches “{query.trim()}”.</p>}
        {groups.map(([title, list]) => list.length > 0 && (
          <section key={title} className="space-y-1.5">
            <h2 id={`bus-group-${title}`} className="text-xs font-semibold tracking-wide text-neutral-500 uppercase">{title}</h2>
            <div role="radiogroup" aria-labelledby={`bus-group-${title}`} className="flex flex-wrap gap-2">
              {list.map(chip)}
            </div>
          </section>
        ))}
      </div>
    </div>
  )
}

// Subway or buses: two big buttons at the top, so buses aren't hidden past the end of the line chips.
function ModeSwitch({ bus, onSelect }: { bus: boolean; onSelect: (bus: boolean) => void }) {
  const option = (isBus: boolean, label: string, icon: ReactNode) => (
    <button
      role="radio"
      aria-checked={bus === isBus}
      onClick={() => bus !== isBus && onSelect(isBus)}
      className={`flex min-h-11 items-center justify-center gap-2 rounded-lg font-semibold ${bus !== isBus ? 'text-neutral-600 dark:text-neutral-300' : isBus ? 'text-black shadow-sm' : 'bg-white shadow-sm dark:bg-neutral-950'}`}
      style={bus === isBus && isBus ? { backgroundColor: BUS_YELLOW } : undefined}
    >
      {icon}
      {label}
    </button>
  )
  return (
    <div role="radiogroup" aria-label="Map" className="grid grid-cols-2 gap-1 rounded-xl bg-neutral-200 p-1 dark:bg-neutral-800">
      {option(false, 'Subway', <TrainIcon />)}
      {option(true, 'Bus', <BusIcon />)}
    </div>
  )
}

// What the map's markers mean, drawn like them; then how live it is.
function MapKey({ bus }: { bus: boolean }) {
  const item = (marker: ReactNode, label: string) => (
    <li className="flex items-center gap-1.5">
      {marker}
      {label}
    </li>
  )
  return (
    <div className="space-y-1 text-center text-xs text-neutral-500">
      <ul aria-label="Map key" className="flex flex-wrap justify-center gap-x-4 gap-y-1">
        {item(<span aria-hidden className="size-3 rounded-full border-2 border-neutral-800 bg-white" />, bus ? 'Stop' : 'Station')}
        {item(
          <span aria-hidden className="size-3 rounded-full border-2 border-white shadow-[0_0_0_1px_rgb(0_0_0/0.8)]" style={{ backgroundColor: bus ? BUS_YELLOW : '#DA291C' }} />,
          `${bus ? 'Bus' : 'Train'}: zoom in for its direction`,
        )}
        {item(<span aria-hidden className="size-3 rounded-full border-2 border-white bg-blue-600 shadow-sm" />, 'You')}
      </ul>
      <p>Updates every 10 seconds. Tap {bus ? 'a bus or a stop' : 'a train or a station'} for more.</p>
    </div>
  )
}

function TrainIcon() {
  return (
    <svg viewBox="0 0 24 24" className="size-4 fill-none stroke-current stroke-2" aria-hidden>
      <rect x="5" y="3" width="14" height="14" rx="3" />
      <path d="M5 10h14M9 21l1.5-4M15 21l-1.5-4" />
      <circle cx="9" cy="13.5" r="0.5" className="fill-current" />
      <circle cx="15" cy="13.5" r="0.5" className="fill-current" />
    </svg>
  )
}

// A bus, for the Bus switch. Drawn in the text color.
function BusIcon() {
  return (
    <svg viewBox="0 0 24 24" className="size-4 fill-none stroke-current stroke-2" aria-hidden>
      <rect x="5" y="3" width="14" height="15" rx="3" />
      <path d="M5 11h14M8 18v3M16 18v3" />
      <circle cx="8.5" cy="14.5" r="0.5" className="fill-current" />
      <circle cx="15.5" cy="14.5" r="0.5" className="fill-current" />
    </svg>
  )
}

// A bus stop narrowed to one route's "route:direction" pairs, for its "toward" label on that route's map.
const onlyRoute = (stop: Station, routeId: string | undefined): Station =>
  routeId && stop.busRoutes?.split(',').some((p) => p.startsWith(`${routeId}:`))
    ? { ...stop, busRoutes: stop.busRoutes.split(',').filter((p) => p.startsWith(`${routeId}:`)).join(',') }
    : stop

const CARD_WIDTH = 288 // px; w-72

// Where a marker is, relative to the map's frame, for placing its card.
type CardAt = { x: number; y: number; width: number }
function cardAt(marker: Element, frame: HTMLElement | null): CardAt | undefined {
  const box = frame?.getBoundingClientRect()
  const r = marker.getBoundingClientRect()
  return box && { x: r.left + r.width / 2 - box.left, y: r.top + r.height / 2 - box.top, width: box.width }
}

/** A card over the map beside a marker: centered on it, nudged in from the sides, above it unless that runs off the top. */
function MarkerCard({ id, role = 'tooltip', label, x, y, width, onPointerEnter, onPointerLeave, children }: CardAt & {
  id: string
  role?: 'tooltip' | 'dialog' // a dialog when it has buttons
  label?: string
  onPointerEnter: () => void
  onPointerLeave: () => void
  children: ReactNode
}) {
  const left = Math.min(Math.max(x, CARD_WIDTH / 2 + 8), Math.max(width - CARD_WIDTH / 2 - 8, CARD_WIDTH / 2 + 8))
  const below = y < 180
  return (
    <div
      id={id}
      role={role}
      aria-label={label}
      onPointerEnter={onPointerEnter}
      onPointerLeave={onPointerLeave}
      className="absolute z-20 w-72 space-y-2 rounded-xl bg-white p-3 text-sm shadow-lg ring-1 ring-black/5 dark:bg-neutral-900 dark:ring-white/10"
      style={{ left, top: below ? y + 14 : y - 14, transform: `translate(-50%, ${below ? '0' : '-100%'})` }}
    >
      {children}
    </div>
  )
}

/**
 * A station's next trains, over the map beside its dot: on mouse hover or keyboard focus. Each direction's next two
 * departures, refreshed every 30 seconds while it's open. Select the station for all of them.
 */
function StationPreview({ station, at, routes, bus, shown, onPointerEnter, onPointerLeave }: {
  station: Station
  at: CardAt
  routes: Route[] | undefined
  bus: boolean // on a bus route's map: include the station's buses
  shown: string[] | undefined // the routes on the map (undefined: all)
  onPointerEnter: () => void
  onPointerLeave: () => void
}) {
  const now = useNow()
  const path = `/stations/${encodeURIComponent(station.mbtaStopId)}/predictions?schedules=true${bus ? '&bus=true' : ''}`
  const what = bus || !station.routeId ? 'Bus' : 'Train'
  const predictions = usePolling(() => api<Prediction[]>(path), path, PREDICTIONS_REFRESH_MS)
  const groups = predictions.data ? groupDepartures(predictions.data, now, 2) : []
  // Add commute picks the route when exactly one of the map's routes stops here: Red at Davis, but nothing at Ashmont
  // (Red and Mattapan) or at a Green Line stop several branches share, where the form asks.
  const served = shown?.filter((id) => [...stationRouteIds(station), ...busRouteIds(station)].includes(id))
  const routeId = served?.length === 1 ? served[0] : undefined

  return (
    <MarkerCard id="station-preview" role="dialog" label={stopTitle(station.name, station.landmark)} {...at} onPointerEnter={onPointerEnter} onPointerLeave={onPointerLeave}>
      <div>
        <p>
          <StopName station={station} className="font-semibold" />
        </p>
        {/* Each side of a street is its own stop: say which way this one goes (on a route's map, just that route). */}
        {!station.routeId && <p className="text-xs text-neutral-500">{towardLabel(onlyRoute(station, routeId), routes)}</p>}
      </div>
      {predictions.error ? (
        <p className="text-neutral-500">{what} times aren't available right now.</p>
      ) : !predictions.data ? (
        <p className="text-neutral-500">Loading {what.toLowerCase()} times…</p>
      ) : groups.length === 0 ? (
        <p className="text-neutral-500">{what === 'Bus' ? 'No buses are predicted here right now.' : noTrainsMessage(false, now)}</p>
      ) : (
        <ul className="space-y-2">
          {groups.map((g) => (
            <li key={`${g.routeId}|${g.directionId}`} className="flex items-start gap-2">
              <LineBadge routeId={g.routeId} routes={routes} />
              {/* Times under the destination, so a long one ("Ashmont/Braintree") never runs into them. */}
              <div className="min-w-0 flex-1">
                <p>to {routes?.find((r) => r.id === g.routeId)?.directionDestinations[g.directionId] ?? '…'}</p>
                <p className="font-semibold tabular-nums">
                  {g.scheduled && 'Scheduled '}
                  {g.departures.map((d) => departureLabel(d, g.scheduled, now)).join(', ')}
                </p>
              </div>
            </li>
          ))}
        </ul>
      )}
      <div className="flex gap-2">
        <Link to={`/commutes/new?station=${encodeURIComponent(station.mbtaStopId)}${routeId ? `&route=${encodeURIComponent(routeId)}` : ''}`} className={`${primaryButton} min-h-11 flex-1 text-sm`}>
          Add commute
        </Link>
        <Link to={`/stations/${encodeURIComponent(station.mbtaStopId)}`} className={`${secondaryButton} flex-1 ring-1 ring-black/10 dark:ring-white/15`}>
          All departures
        </Link>
      </div>
    </MarkerCard>
  )
}

// How far one wheel notch zooms. MapKit speeds zoom up for fast wheel events, and the per-frame glide looks fast to it,
// so this scales the distance down. Tuned so a mouse notch is about a quarter zoom step, as before the glide.
const WHEEL_SPEED = 0.25

// The parts of a wheel event MapKit reads, to re-send it.
const pick = ({ deltaX, deltaY, deltaMode, clientX, clientY, screenX, screenY, shiftKey, altKey, metaKey }: WheelEvent) => ({
  deltaX, deltaY, deltaMode, clientX, clientY, screenX, screenY, shiftKey, altKey, metaKey,
})

const CROWDING: Record<NonNullable<Car['crowding']>, { label: string; color: string; fill: number }> = {
  MANY_SEATS_AVAILABLE: { label: 'Many seats', color: 'bg-green-600', fill: 25 },
  FEW_SEATS_AVAILABLE: { label: 'Few seats', color: 'bg-amber-500', fill: 50 },
  STANDING_ROOM_ONLY: { label: 'Standing room only', color: 'bg-orange-600', fill: 75 },
  CRUSHED_STANDING_ROOM_ONLY: { label: 'Very crowded', color: 'bg-red-600', fill: 90 },
  FULL: { label: 'Full', color: 'bg-red-700', fill: 100 },
}
const CROWDING_ORDER = Object.keys(CROWDING)

/**
 * A train's card: where it's going, where it is, its cars, and how full each is when MBTA reports it (today Orange
 * and the newer Red Line cars). The summary is the most common level among the cars, the busier one on a tie.
 */
function TrainPreview({ vehicle, at, routes, onPointerEnter, onPointerLeave }: {
  vehicle: Vehicle
  at: CardAt
  routes: Route[] | undefined
  onPointerEnter: () => void
  onPointerLeave: () => void
}) {
  const route = findRoute(routes, vehicle.routeId)
  const bus = route?.type === 'bus' // a bus reports crowding for the whole bus: one level, no cars
  const { title, subtitle } = trainCallout(vehicle, route)
  const reported = vehicle.cars.flatMap((c) => c.crowding ?? [])
  const counts = new Map(reported.map((c) => [c, reported.filter((x) => x === c).length]))
  const typical = [...counts.keys()].sort((a, b) => counts.get(b)! - counts.get(a)! || CROWDING_ORDER.indexOf(b) - CROWDING_ORDER.indexOf(a))[0]

  return (
    <MarkerCard id="train-preview" {...at} onPointerEnter={onPointerEnter} onPointerLeave={onPointerLeave}>
      <p className="flex items-center gap-2 font-semibold">
        <span aria-hidden>
          <LineBadge routeId={vehicle.routeId} routes={routes} />
        </span>
        {title}
      </p>
      {subtitle && <p className="text-neutral-600 dark:text-neutral-300">{subtitle}</p>}
      {typical && bus ? (
        <p>
          <span className="font-semibold">{CROWDING[typical].label}</span>
          <span className="text-neutral-500"> · crowding from MBTA</span>
        </p>
      ) : typical ? (
        <div className="space-y-1.5">
          <p>
            <span className="font-semibold">{CROWDING[typical].label}</span>
            <span className="text-neutral-500"> · {vehicle.cars.length} cars</span>
          </p>
          {/* One bar per car, front first, sized and colored by MBTA's crowding level. (Its percentages read low even
              when seats are scarce, e.g. 11% for "few seats", so they'd draw as slivers; screen readers get them.) */}
          <ol className="flex h-7 items-end gap-1" aria-label="Crowding by car, front to back">
            {vehicle.cars.map((car, i) => {
              const level = car.crowding && CROWDING[car.crowding]
              return (
                <li key={i} className="relative h-full flex-1 overflow-hidden rounded-sm bg-neutral-200 dark:bg-neutral-700">
                  {level && <span className={`absolute inset-x-0 bottom-0 ${level.color}`} style={{ height: `${level.fill}%` }} />}
                  <span className="sr-only">
                    Car {i + 1}: {level ? `${level.label}${car.percentFull !== null ? `, ${car.percentFull}% full` : ''}` : 'not reported'}
                  </span>
                </li>
              )
            })}
          </ol>
          <p className="text-xs text-neutral-500">Front car first. Crowding from MBTA.</p>
        </div>
      ) : (
        !bus && vehicle.cars.length > 0 && <p className="text-neutral-500">{vehicle.cars.length} cars</p>
      )}
    </MarkerCard>
  )
}
