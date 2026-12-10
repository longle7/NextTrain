import { Capacitor } from '@capacitor/core'
import { LocalNotifications } from '@capacitor/local-notifications'
import { findRoute, ROUTES, routeName, type Commute, type Route } from './api'
import { readKey, remembered, writeKey } from './cache'
import { BY_DATE_DAY } from './commutes'

// "Time to leave" reminders (iPhone app only): weekly local notifications that iOS fires by itself, so they arrive while
// the app is closed and our API is asleep. Nothing leaves the phone.

const KEY = 'nexttrain.leaveReminder'
const TITLE = 'Time to leave' // also how ours are told apart from any other pending notification
const DAY = 24 * 60

/** The Settings choices, in minutes before a commute starts; 0 is off. */
export const REMINDER_CHOICES = [0, 5, 10, 15]

export const reminderMinutes = () => Number(readKey(KEY)) || 0

/** When to remind, each week: `minutesBefore` each active day's window start. weekday is the plugin's (1 = Sunday). */
export function reminderTimes(commutes: Pick<Commute, 'id' | 'windowStart' | 'activeDays'>[], minutesBefore: number) {
  if (!minutesBefore) return []
  return commutes.flatMap((c) => {
    const [h, m] = c.windowStart.split(':').map(Number)
    const at = h * 60 + m - minutesBefore // below 0: the evening before
    const dayShift = Math.floor(at / DAY)
    const minuteOfDay = at - dayShift * DAY
    return c.activeDays.split(',').filter((d) => BY_DATE_DAY.includes(d)).map((d) => ({
      weekday: ((BY_DATE_DAY.indexOf(d) + dayShift + 7) % 7) + 1,
      hour: Math.floor(minuteOfDay / 60),
      minute: minuteOfDay % 60,
      commuteId: c.id,
    }))
  })
}

// One at a time: Home's remembered then fresh commutes arrive together, and two overlapping rounds could each miss the
// other's notifications when cancelling.
let queue = Promise.resolve()

/** Replaces our pending reminders with one per commute and active day. Quietly does nothing on the website. */
export function scheduleReminders(commutes: Commute[], routes?: Route[]) {
  if (!Capacitor.isNativePlatform()) return Promise.resolve()
  queue = queue.then(async () => {
    const { notifications: pending } = await LocalNotifications.getPending()
    const ours = pending.filter((n) => n.title === TITLE)
    if (ours.length) await LocalNotifications.cancel({ notifications: ours.map(({ id }) => ({ id })) })
    // ponytail: iOS fires these in the phone's time zone, but commute times are Boston's; a rider away from Boston gets
    // them at Boston clock time there. Convert with Intl if that matters. iOS also keeps only 64 pending (9 daily commutes).
    const notifications = reminderTimes(commutes, reminderMinutes()).map(({ commuteId, ...on }) => {
      const c = commutes.find((x) => x.id === commuteId)!
      return {
        id: commuteId * 10 + on.weekday,
        title: TITLE,
        body: `Leave soon for ${c.stationName} (${routeName(c.routeId, findRoute(routes, c.routeId))}) — tap for live times`,
        schedule: { on, repeats: true },
      }
    })
    if (notifications.length) await LocalNotifications.schedule({ notifications })
  }).catch(() => {}) // tried again on the next Home visit
  return queue
}

/** Settings: turns reminders on (iOS asks the first time) or off. Resolves to false when iOS blocks notifications. */
export async function chooseReminder(minutes: number): Promise<boolean> {
  if (minutes && (await LocalNotifications.requestPermissions()).display !== 'granted') return false
  writeKey(KEY, minutes ? String(minutes) : null)
  // The commutes Home last loaded; Home schedules again with fresh ones on its next visit.
  await scheduleReminders(remembered<Commute[]>('commutes')?.data ?? [], remembered<Route[]>(ROUTES)?.data)
  return true
}

/** Delete my data: forgets the choice and cancels pending reminders. */
export function forgetReminders() {
  writeKey(KEY, null)
  return scheduleReminders([])
}
