import { expect, it, vi } from 'vitest'

vi.mock('@capacitor/core', () => ({ Capacitor: { isNativePlatform: () => false } }))
vi.mock('@capacitor/local-notifications', () => ({ LocalNotifications: {} }))

const { reminderTimes } = await import('./reminders')

// weekday is the plugin's: 1 = Sunday, 2 = Monday … 7 = Saturday.
it.each([
  ['8:00 with 10 minutes is 7:50 the same day', '08:00:00', 'Mon', 10, [{ weekday: 2, hour: 7, minute: 50 }]],
  ['00:05 with 10 minutes is 23:55 the day before', '00:05:00', 'Mon', 10, [{ weekday: 1, hour: 23, minute: 55 }]],
  ['00:05 on a Sunday wraps back to Saturday', '00:05:00', 'Sun', 10, [{ weekday: 7, hour: 23, minute: 55 }]],
  ['only the active days get one', '17:30:00', 'Tue,Thu', 5, [{ weekday: 3, hour: 17, minute: 25 }, { weekday: 5, hour: 17, minute: 25 }]],
  ['Off gives none', '08:00:00', 'Mon,Tue,Wed,Thu,Fri', 0, []],
])('%s (Park Street, Red Line)', (_, windowStart, activeDays, minutes, expected) => {
  const commute = { id: 7, stationName: 'Park Street', routeId: 'Red', windowStart, activeDays }
  expect(reminderTimes([commute], minutes)).toEqual(expected.map((t) => ({ ...t, commuteId: 7 })))
})
