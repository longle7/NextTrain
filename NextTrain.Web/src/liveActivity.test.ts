import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { Commute, Route } from './api'
import { liveActivityDetails, widgetCommutes } from './liveActivity'

// The native plugin (LiveActivityPlugin.swift) and our API, as the iPhone app or the website sees them.
const native = vi.hoisted(() => ({
  on: false,
  plugin: {
    isAvailable: vi.fn(async () => ({ available: true })),
    show: vi.fn(async () => {}),
    endAll: vi.fn(async () => {}),
    setWidgetCommutes: vi.fn(async () => {}),
    addListener: vi.fn(async () => ({ remove: async () => {} })),
  },
  api: vi.fn(async () => undefined),
}))
vi.mock('@capacitor/core', () => ({ Capacitor: { isNativePlatform: () => native.on }, registerPlugin: () => native.plugin }))
vi.mock('./api', async (original) => ({ ...(await original<typeof import('./api')>()), api: native.api }))

const commute: Commute = {
  id: 7, mbtaStopId: 'place-pktrm', stationName: 'Park Street', routeId: 'Red', directionId: 1,
  windowStart: '07:45:00', windowEnd: '08:15:00', activeDays: 'Mon,Tue,Wed,Thu,Fri',
}
const red: Route = {
  id: 'Red', name: 'Red Line', color: '#DA291C', textColor: '#FFFFFF',
  directionNames: ['South', 'North'], directionDestinations: ['Ashmont/Braintree', 'Alewife'], type: 'subway', shortName: '',
}

it('sends the Live Activity the commute, its line, the next trains, and the worst alert, with times in Unix seconds', () => {
  const details = liveActivityDetails(
    commute, red, ['2026-09-29T07:52:00-04:00', '2026-09-29T07:59:30-04:00'], new Date('2026-09-29T08:15:00-04:00'),
    { summary: 'Red Line delay' } as never,
  )
  expect(details).toEqual({
    commuteId: 7, stationName: 'Park Street', destination: 'Alewife', lineName: 'RL',
    lineColor: '#DA291C', lineTextColor: '#FFFFFF',
    endsAt: Date.parse('2026-09-29T08:15:00-04:00') / 1000,
    departures: [Date.parse('2026-09-29T07:52:00-04:00') / 1000, Date.parse('2026-09-29T07:59:30-04:00') / 1000],
    alert: 'Red Line delay',
  })
})

it('labels Green Line branches like the app does', () => {
  expect(liveActivityDetails({ ...commute, routeId: 'Green-B' }, undefined, [], new Date(0), undefined).lineName).toBe('GL B')
})

it("names a bus stop with its landmark, so the Lock Screen says which side of the street", () => {
  const stop = { ...commute, mbtaStopId: '1308', stationName: 'Harvard St @ Beacon St', routeId: '66', stationLandmark: 'Taco Bell' }
  expect(liveActivityDetails(stop, undefined, [], new Date(0), undefined).stationName).toBe('Harvard St @ Beacon St (near Taco Bell)')
})

it('gives the Home Screen widget each commute with its window, days, badge, colors, and destination', () => {
  expect(widgetCommutes([commute, { ...commute, id: 8, routeId: 'Green-B', directionId: 0 }], [red])).toEqual([
    {
      stopId: 'place-pktrm', stationName: 'Park Street', routeId: 'Red', directionId: 1, destination: 'Alewife',
      lineName: 'RL', lineColor: '#DA291C', lineTextColor: '#FFFFFF',
      windowStart: '07:45:00', windowEnd: '08:15:00', activeDays: 'Mon,Tue,Wed,Thu,Fri',
    },
    // A route not loaded yet still gets its badge text, in gray.
    expect.objectContaining({ routeId: 'Green-B', lineName: 'GL B', lineColor: '#7C878E', destination: '' }),
  ])
})

// liveActivity.ts reads the platform, and remembers what it sent, when it loads: each test loads a fresh copy.
async function launch(onIPhone: boolean) {
  native.on = onIPhone
  vi.resetModules()
  return import('./liveActivity')
}

describe('Live Activities and the widget, by platform', () => {
  beforeEach(() => {
    for (const fn of [...Object.values(native.plugin), native.api]) fn.mockClear()
    vi.spyOn(console, 'warn').mockImplementation(() => {})
  })
  afterEach(() => vi.restoreAllMocks())
  const details = liveActivityDetails(commute, red, [], new Date(0), undefined)

  it('does nothing on the website: no plugin calls and no API calls', async () => {
    const live = await launch(false)
    expect(await live.liveActivitiesAvailable()).toBe(false)
    expect(await live.showLiveActivity(details)).toBe(false)
    expect(await live.endLiveActivities()).toBe(false)
    expect(await live.updateWidget(widgetCommutes([commute], [red]))).toBe(false)
    live.sendLiveActivityTokens()
    expect(Object.values(native.plugin).every((fn) => fn.mock.calls.length === 0)).toBe(true)
    expect(native.api).not.toHaveBeenCalled()
  })

  it('carries on when iOS refuses a Live Activity (turned off in Settings, too many running)', async () => {
    const live = await launch(true)
    native.plugin.isAvailable.mockRejectedValueOnce(new Error('unimplemented'))
    expect(await live.liveActivitiesAvailable()).toBe(false)
    native.plugin.show.mockRejectedValueOnce(new Error('Activity limit reached'))
    expect(await live.showLiveActivity(details)).toBe(false)
    expect(await live.showLiveActivity(details)).toBe(true)
  })

  it('asks our API to stop updating at most once per launch, and again only after a new push token', async () => {
    const live = await launch(true)
    await live.endLiveActivities()
    await live.endLiveActivities() // Home ends them on every visit with no commute on
    expect(native.api.mock.calls).toEqual([['/me/live-activity', { method: 'DELETE' }]])
    expect(native.plugin.endAll).toHaveBeenCalledTimes(2)

    live.sendLiveActivityTokens()
    await vi.waitFor(() => expect(native.plugin.addListener).toHaveBeenCalled())
    const onToken = (native.plugin.addListener.mock.calls[0] as unknown[])[1] as (a: object) => void
    onToken({ commuteId: 7, token: 'ab12', endsAt: 1_790_000_000 })
    expect(native.api).toHaveBeenLastCalledWith('/me/live-activity', { method: 'PUT', body: '{"commuteId":7,"token":"ab12","endsAt":1790000000}' })
    await live.endLiveActivities()
    expect(native.api).toHaveBeenLastCalledWith('/me/live-activity', { method: 'DELETE' })
  })

  it('still ends the Live Activity when our API is unreachable', async () => {
    const live = await launch(true)
    native.api.mockRejectedValueOnce(new Error('offline'))
    expect(await live.endLiveActivities()).toBe(true)
  })

  it('redraws the widget only when the commutes change, and tries again after a failed send', async () => {
    const live = await launch(true)
    const commutes = widgetCommutes([commute], [red])
    native.plugin.setWidgetCommutes.mockRejectedValueOnce(new Error('keychain locked'))
    expect(await live.updateWidget(commutes)).toBe(false)
    expect(await live.updateWidget(commutes)).toBe(true)
    expect(await live.updateWidget(widgetCommutes([commute], [red]))).toBe(false) // same commutes: nothing to redraw
    expect(await live.updateWidget([])).toBe(true) // Delete my data empties it
    expect(native.plugin.setWidgetCommutes).toHaveBeenCalledTimes(3)
    expect(native.plugin.setWidgetCommutes).toHaveBeenLastCalledWith({ apiUrl: '/api', commutes: [] })
  })
})
