import type { Prediction } from './api'

/**
 * MBTA-style countdown label for a departure: "Boarding", "Approaching", or "N min".
 * Returns undefined for trains that already left.
 */
export function countdown(departureIso: string, now: Date): string | undefined {
  const seconds = (new Date(departureIso).getTime() - now.getTime()) / 1000
  if (seconds < -15) return undefined
  if (seconds <= 30) return 'Boarding'
  if (seconds <= 60) return 'Approaching'
  return `${Math.round(seconds / 60)} min`
}

/**
 * Upcoming departures grouped by route and direction, soonest first. Trains that already left are dropped. A group is
 * `scheduled` when its times come from the timetable (the API never mixes them with live ones for a route one way).
 */
export function groupDepartures(predictions: Prediction[], now: Date, perGroup = 3) {
  const groups = new Map<string, { routeId: string; directionId: number; scheduled: boolean; departures: string[] }>()

  for (const p of predictions) {
    if (countdown(p.departureTime, now) === undefined) continue
    const key = `${p.routeId}|${p.directionId}`
    const group = groups.get(key) ?? { routeId: p.routeId, directionId: p.directionId, scheduled: !!p.scheduled, departures: [] }
    group.departures.push(p.departureTime)
    groups.set(key, group)
  }

  return [...groups.values()]
    .map((g) => ({ ...g, departures: g.departures.sort((x, y) => Date.parse(x) - Date.parse(y)).slice(0, perGroup) }))
    .sort((a, b) => a.routeId.localeCompare(b.routeId) || a.directionId - b.directionId)
}

/** "Updated 5s ago" helper. */
export function secondsAgo(date: Date, now: Date): number {
  return Math.max(0, Math.round((now.getTime() - date.getTime()) / 1000))
}

/** Live times refresh every 30 seconds; older than this, a refresh was missed (offline, MBTA down). */
export const STALE_AFTER_SECONDS = 60

/** "45s ago" or "3 min ago". */
export const agoLabel = (seconds: number) => (seconds < 60 ? `${seconds}s ago` : `${Math.floor(seconds / 60)} min ago`)

// One formatter for every clock time: toLocaleTimeString with options builds a new one per call (about 12x slower), and
// countdowns format every departure every second.
const clockFormat = new Intl.DateTimeFormat([], { hour: 'numeric', minute: '2-digit' })

/** "7:45 AM" in the device's locale. */
export const clock = (time: Date | string) => clockFormat.format(new Date(time))

/**
 * When a planned change applies: "Sat, Oct 17 – Sun, Oct 18". MBTA's periods end at 3 AM, the end of a service day,
 * so a period ending then ends the day before.
 */
export function dateRange(start: string, end: string | null | undefined): string {
  // In Boston time: MBTA's days are Boston days, wherever the phone is set.
  const day = (time: number) => new Date(time).toLocaleDateString([], { weekday: 'short', month: 'short', day: 'numeric', timeZone: 'America/New_York' })
  const from = day(Date.parse(start))
  if (!end) return `From ${from}`
  const to = day(serviceDayEnd(end))
  return to === from ? from : `${from} – ${to}`
}

/** When a period ending at `end` really ends: MBTA's periods end at 3 AM, the end of the service day before. */
export const serviceDayEnd = (end: string) => Date.parse(end) - 4 * 3_600_000

/** A departure as shown: a live countdown ("5 min"), or a timetable time as the clock time ("5:32 AM"). */
export const departureLabel = (time: string, scheduled: boolean, now: Date) => (scheduled ? clock(time) : countdown(time, now))

/** Why a station shows no departures: a service alert, the overnight closure (about 1 to 5 AM), or nothing predicted yet. */
export function noTrainsMessage(hasMajorAlert: boolean, now: Date): string {
  if (hasMajorAlert) return 'No trains are predicted here right now. See the service alert above.'
  const hour = bostonParts(now).hour
  if (hour >= 1 && hour < 5) return 'The subway is closed overnight. Trains start again around 5 AM.'
  return 'No trains are predicted here right now. Check back in a minute.'
}

// Boston's clock: MBTA's days and a commute's window are Boston times, wherever the phone is set.
const bostonClock = new Intl.DateTimeFormat('en-US', {
  timeZone: 'America/New_York', year: 'numeric', month: 'numeric', day: 'numeric', hour: 'numeric', minute: 'numeric', hourCycle: 'h23',
})

/** Boston's date and time at `time`, month from 0 as in Date. */
export function bostonParts(time: Date | number) {
  const p = Object.fromEntries(bostonClock.formatToParts(time).map((x) => [x.type, Number(x.value)]))
  return { year: p.year, month: p.month - 1, day: p.day, hour: p.hour, minute: p.minute }
}

/** The moment Boston's clocks show `hours:minutes` on that Boston date (`day` may run past the month, as in Date.UTC). */
export function bostonTime(year: number, month: number, day: number, hours: number, minutes: number): Date {
  const wall = Date.UTC(year, month, day, hours, minutes)
  const offset = (t: number) => {
    const p = bostonParts(t)
    return Date.UTC(p.year, p.month, p.day, p.hour, p.minute) - t
  }
  // Twice: the first guess can land on the other side of a clock change.
  return new Date(wall - offset(wall - offset(wall)))
}
