import type { Commute } from './api'
import { bostonParts, bostonTime, clock } from './time'

/** Day names the API uses, in display order. */
export const WEEK = ['Mon', 'Tue', 'Wed', 'Thu', 'Fri', 'Sat', 'Sun']
const BY_DATE_DAY = ['Sun', 'Mon', 'Tue', 'Wed', 'Thu', 'Fri', 'Sat'] // Date.getDay() order

// How many days Home's Get started pop-up has shown, and the last one: "2|2026-10-17".
export const GET_STARTED_KEY = 'nexttrain.getStarted'

/**
 * Whether Home's Get started pop-up is due for someone with no commute: at most once a day, on up to 3 days. `stored`
 * is what was saved at the last showing; returns what to save now, or undefined when it isn't due.
 */
export function getStartedDue(stored: string | null, today: string): string | undefined {
  const [shown, day] = (stored ?? '').split('|')
  return Number(shown || 0) < 3 && day !== today ? `${Number(shown || 0) + 1}|${today}` : undefined
}

/** A commute starting within this long counts as "soon" and gets live departures. */
const SOON_MS = 60 * 60_000

type CommuteTiming =
  | { state: 'now'; ends: Date }
  | { state: 'soon' | 'later'; starts: Date }
  | { state: 'never' }

type Schedule = Pick<Commute, 'windowStart' | 'windowEnd' | 'activeDays'>

/**
 * Where a commute's window stands relative to `now`: in progress, starting within the hour, or later.
 * In Boston time and days, as the widget and the API's notifications have it, wherever the phone is set.
 */
export function commuteTiming(commute: Schedule, now: Date): CommuteTiming {
  const days = commute.activeDays.split(',')
  const today = bostonParts(now)
  const on = (offset: number, time: string) => {
    const [hours, minutes] = time.split(':').map(Number)
    return bostonTime(today.year, today.month, today.day + offset, hours, minutes)
  }
  for (let offset = 0; offset <= 7; offset++) {
    if (!days.includes(BY_DATE_DAY[new Date(Date.UTC(today.year, today.month, today.day + offset)).getUTCDay()])) continue
    const start = on(offset, commute.windowStart)
    const end = on(offset, commute.windowEnd)
    if (start <= now && now < end) return { state: 'now', ends: end }
    if (start > now) return { state: start.getTime() - now.getTime() <= SOON_MS ? 'soon' : 'later', starts: start }
  }
  return { state: 'never' }
}

/** The iPhone Live Activity shows from this long before a commute's window until the window ends. */
const LIVE_ACTIVITY_LEAD_MS = 15 * 60_000

/** When the commute's Live Activity should end, if it should be showing at `now`; otherwise undefined. */
export function liveActivityEnd(commute: Schedule, now: Date): Date | undefined {
  const timing = commuteTiming(commute, now)
  if (timing.state === 'now') return timing.ends
  if (timing.state === 'soon' && timing.starts.getTime() - now.getTime() <= LIVE_ACTIVITY_LEAD_MS) {
    const length = timeOn(now, commute.windowEnd).getTime() - timeOn(now, commute.windowStart).getTime()
    return new Date(timing.starts.getTime() + length)
  }
  return undefined
}

/** Commutes in progress first, then by how soon they start. */
export function sortCommutes<T extends Schedule>(commutes: T[], now: Date): T[] {
  const rank = (c: T) => {
    const t = commuteTiming(c, now)
    return t.state === 'now' ? 0 : t.state === 'never' ? Infinity : t.starts.getTime()
  }
  return [...commutes].sort((a, b) => rank(a) - rank(b))
}

/** "Now until 8:15 AM", "In 25 min", "Today 5:30 PM", "Tomorrow 7:45 AM", "Mon 7:45 AM". */
export function timingLabel(timing: CommuteTiming, now: Date): string {
  if (timing.state === 'never') return 'No days selected'
  if (timing.state === 'now') return `Now until ${bostonClockLabel(timing.ends)}`
  const minutes = Math.ceil((timing.starts.getTime() - now.getTime()) / 60_000)
  if (timing.state === 'soon') return `In ${minutes} min`
  // Boston's days and clock, like the window shown under it ("7:45 AM – 8:15 AM"), wherever the phone is set.
  const days = Math.round((bostonDay(timing.starts) - bostonDay(now)) / 86_400_000)
  const day = days === 0 ? 'Today' : days === 1 ? 'Tomorrow' : BY_DATE_DAY[new Date(bostonDay(timing.starts)).getUTCDay()]
  return `${day} ${bostonClockLabel(timing.starts)}`
}

const bostonClockLabel = (time: Date) => time.toLocaleTimeString([], { hour: 'numeric', minute: '2-digit', timeZone: 'America/New_York' })

// Boston's date at `time`, as midnight UTC of that date, so two of them are a whole number of days apart.
function bostonDay(time: Date) {
  const { year, month, day } = bostonParts(time)
  return Date.UTC(year, month, day)
}

/** "Weekdays", "Weekends", "Every day", or "Mon, Wed, Fri". */
export function daysLabel(activeDays: string): string {
  const days = WEEK.filter((d) => activeDays.split(',').includes(d)).join(',')
  if (days === 'Mon,Tue,Wed,Thu,Fri') return 'Weekdays'
  if (days === 'Sat,Sun') return 'Weekends'
  if (days === WEEK.join(',')) return 'Every day'
  return days.replaceAll(',', ', ')
}

/** "7:45 AM – 8:15 AM" from API times like "07:45:00". */
export const windowLabel = (commute: Schedule) =>
  `${clock(timeOn(new Date(), commute.windowStart))} – ${clock(timeOn(new Date(), commute.windowEnd))}`

function timeOn(day: Date, time: string): Date {
  const [hours, minutes] = time.split(':').map(Number)
  return new Date(day.getFullYear(), day.getMonth(), day.getDate(), hours, minutes)
}

// The commute form numbers its steps as shown; it skips "Which line?" and "Which way?" when there's only one choice.
/** Numbers for the steps after the first, given whether each one shows (undefined for a hidden step). */
export function stepNumbers(shown: boolean[]) {
  let n = 1
  return shown.map((s) => (s ? ++n : undefined))
}
