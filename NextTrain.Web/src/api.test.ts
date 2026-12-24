import { afterEach, describe, expect, it, vi } from 'vitest'
import {
  api, ApiError, busRouteIds, connectionsPath, deleteCommute, forgetUserId, getMapKitToken, getTrips, isSubwayRoute, NETWORK_MESSAGE, routeName, searchStations, TIMEOUT_MESSAGE,
  type Commute, type Route, type Station,
} from './api'

const station = (name: string): Station => ({
  mbtaStopId: name, name, latitude: 0, longitude: 0, routeId: 'Red', averageWeekdayBoardings: null, isAccessible: null,
})

// Real station names (alphabetical, as the API returns them), plus "Parker" to test prefix ranking.
const stations = [
  'Charles/MGH', 'Downtown Crossing', 'Government Center', 'Harvard', 'Harvard Avenue', 'Massachusetts Avenue',
  'Museum of Fine Arts', 'Newton Centre', 'Park Street', 'Parker', "Saint Mary's Street", 'State',
].map(station)
const search = (query: string) => searchStations(stations, query).map((s) => s.name)

it('puts names starting with the query first, case-insensitively', () => {
  expect(search('  PAR')).toEqual(['Park Street', 'Parker'])
  expect(search(' ')).toEqual([])
})

it.each([
  ['harvard sq', ['Harvard', 'Harvard Avenue']], // "Square" isn't in the name
  ['park st station', ['Park Street']],
  ['st marys', ["Saint Mary's Street"]], // "st" for Saint, apostrophe ignored
  ['gov ctr', ['Government Center']],
  ['mass ave', ['Massachusetts Avenue']],
  ['newton center', ['Newton Centre']],
  ['mgh', ['Charles/MGH']],
  ['mfa', ['Museum of Fine Arts']],
  ['town', ['Downtown Crossing']], // still finds a match inside a word, last
])('"%s" finds %j', (query, expected) => {
  expect(search(query)).toEqual(expected)
})

it('does not match on optional words alone or on unrelated words', () => {
  expect(search('station')).toEqual([])
  expect(search('harvard zzz')).toEqual([])
})

describe('getMapKitToken', () => {
  afterEach(() => vi.unstubAllGlobals())

  it('returns the token text from /mapkit/token, without the user ID', async () => {
    const fetch = vi.fn().mockResolvedValue(new Response('eyJ.token.sig', { status: 200 }))
    vi.stubGlobal('fetch', fetch)
    expect(await getMapKitToken()).toBe('eyJ.token.sig')
    const [url, init] = fetch.mock.calls[0]
    expect(url).toBe('/api/mapkit/token')
    expect(init.headers).toBeUndefined() // no X-User-Id, and no CORS preflight
    expect(init.signal).toBeInstanceOf(AbortSignal) // times out like every request
  })

  it('throws an ApiError when the server refuses', async () => {
    vi.stubGlobal('fetch', vi.fn().mockResolvedValue(new Response('{}', { status: 403 })))
    await expect(getMapKitToken()).rejects.toMatchObject({ status: 403 })
  })
})

describe('getTrips', () => {
  afterEach(() => vi.unstubAllGlobals())

  it("asks for trips without the user ID, and passes on the API's message", async () => {
    const fetch = vi.fn().mockResolvedValue(new Response('[]', { status: 200 }))
    vi.stubGlobal('fetch', fetch)
    expect(await getTrips('/trips?from=1308:4&to=place-gover:3')).toEqual([])
    const [url, init] = fetch.mock.calls[0]
    expect(url).toBe('/api/trips?from=1308:4&to=place-gover:3')
    expect(init.headers).toBeUndefined() // no X-User-Id
    fetch.mockResolvedValue(new Response(JSON.stringify({ errors: { from: ['Bad stops.'] } }), { status: 400 }))
    await expect(getTrips('/trips?from=x&to=y')).rejects.toMatchObject({ status: 400, message: 'Bad stops.' })
  })
})

describe('api: headers (each one makes the browser send a CORS preflight first)', () => {
  afterEach(() => vi.unstubAllGlobals())

  const headersFor = async (path: string, init?: RequestInit) => {
    const fetch = vi.fn().mockResolvedValue(new Response('[]', { status: 200 }))
    vi.stubGlobal('fetch', fetch)
    await api(path, init)
    return fetch.mock.calls[0][1].headers as Record<string, string>
  }

  it.each(['/stations/place-pktrm/predictions?schedules=true', '/alerts', '/vehicles', '/connections?from=1', '/mechanics', '/commutesx'])(
    'sends a plain GET for %s: no user ID, no Content-Type',
    async (path) => {
      expect(await headersFor(path)).toEqual({})
    },
  )

  it.each(['/commutes', '/commutes/5', '/me', '/me/live-activity', '/me?x=1'])('sends the user ID to %s, which owns data', async (path) => {
    expect(Object.keys(await headersFor(path))).toEqual(['X-User-Id'])
  })

  it('types a JSON body', async () => {
    const headers = await headersFor('/commutes', { method: 'POST', body: '{}' })
    expect(headers['Content-Type']).toBe('application/json')
    expect(headers['X-User-Id']).toBeTruthy()
  })
})

describe('api: requests that get no answer', () => {
  afterEach(() => vi.unstubAllGlobals())

  it('gives every request a timeout signal', async () => {
    const fetch = vi.fn().mockResolvedValue(new Response('[]', { status: 200 }))
    vi.stubGlobal('fetch', fetch)
    await api('/routes')
    expect(fetch.mock.calls[0][1].signal).toBeInstanceOf(AbortSignal)
  })

  it('turns a timeout into an ApiError (status 0) with a message people can act on', async () => {
    vi.stubGlobal('fetch', vi.fn().mockRejectedValue(new DOMException('signal timed out', 'TimeoutError')))
    const error = await api('/routes').catch((e: unknown) => e)
    expect(error).toBeInstanceOf(ApiError)
    expect(error).toMatchObject({ status: 0, message: TIMEOUT_MESSAGE })
  })

  it('turns a network failure (no connection, server unreachable) into its own message', async () => {
    vi.stubGlobal('fetch', vi.fn().mockRejectedValue(new TypeError('Failed to fetch')))
    await expect(api('/routes')).rejects.toMatchObject({ status: 0, message: NETWORK_MESSAGE })
  })

  it("still reports HTTP errors with the API's own message", async () => {
    const body = JSON.stringify({ title: 'Validation failed', errors: { WindowEnd: ['End must be after start.'] } })
    vi.stubGlobal('fetch', vi.fn().mockResolvedValue(new Response(body, { status: 400 })))
    await expect(api('/commutes')).rejects.toMatchObject({ status: 400, message: 'End must be after start.' })
  })
})

describe('connectionsPath', () => {
  const commute: Commute = {
    id: 1, mbtaStopId: '1308', stationName: 'Harvard St @ Beacon St', routeId: '66', directionId: 1,
    windowStart: '07:45:00', windowEnd: '08:15:00', activeDays: 'Mon',
    transferStopId: '1222', transferRouteId: '22', transferDirectionId: 1, transferMinutes: 2,
  }

  it('times the first ride where the rider gets off when the change is a walk', () => {
    expect(connectionsPath({ ...commute, transferFromStopId: '1323' })).toBe(
      '/connections?from=1308&route=66&direction=1&via=1222&toRoute=22&toDirection=1&minutes=2&off=1323')
  })

  it('leaves off out for a change at the same stop, as before', () => {
    expect(connectionsPath(commute)).not.toContain('off=')
  })
})

describe('api: error answers that are not the API problem JSON', () => {
  afterEach(() => vi.unstubAllGlobals())
  const answer = (body: string | null, status: number, statusText = '') =>
    vi.stubGlobal('fetch', vi.fn().mockResolvedValue(new Response(body, { status, statusText })))

  it("uses the problem's title when it lists no field errors", async () => {
    answer(JSON.stringify({ title: 'Commute not found', errors: {} }), 404)
    await expect(api('/commutes/9')).rejects.toMatchObject({ status: 404, message: 'Commute not found' })
  })

  it('takes a field error sent as a plain string, not a list', async () => {
    answer(JSON.stringify({ errors: { ActiveDays: 'Pick at least one day.' } }), 400)
    await expect(api('/commutes')).rejects.toMatchObject({ status: 400, message: 'Pick at least one day.' })
  })

  it.each([
    ['an HTML gateway page', '<html><body>502 Bad Gateway</body></html>', 502],
    ['an empty body', null, 504],
    ['JSON that is not an object', '"oops"', 500],
    ['JSON null', 'null', 500],
  ])('falls back to the status text for %s', async (_, body, status) => {
    answer(body, status, 'Bad Gateway')
    await expect(api('/alerts')).rejects.toMatchObject({ status, message: 'Bad Gateway' })
  })

  // Regression: over HTTP/2 there is no status text, so a gateway error (the API waking from zero) became an ApiError
  // with an empty message, and the commute form, which shows `error &&`, failed to save without saying anything.
  it.each([
    ['<html><body>502 Bad Gateway</body></html>', 502],
    [null, 504],
  ])('never throws an empty message when there is no status text either (%s, %i)', async (body, status) => {
    answer(body, status)
    await expect(api('/commutes', { method: 'POST', body: '{}' })).rejects.toMatchObject({
      status, message: `Something went wrong (error ${status}). Please try again.`,
    })
  })

  it('answers undefined for 204 No Content instead of failing to parse nothing', async () => {
    answer(null, 204)
    await expect(api('/commutes/5', { method: 'DELETE' })).resolves.toBeUndefined()
  })
})

describe('api: the anonymous user ID', () => {
  afterEach(() => vi.unstubAllGlobals())
  const userIdSent = async () => {
    const fetch = vi.fn().mockResolvedValue(new Response('[]', { status: 200 }))
    vi.stubGlobal('fetch', fetch)
    await api('/commutes')
    return (fetch.mock.calls[0][1].headers as Record<string, string>)['X-User-Id']
  }

  it('is made once and kept on the device', async () => {
    const stored = new Map<string, string>()
    vi.stubGlobal('localStorage', {
      getItem: (k: string) => stored.get(k) ?? null,
      setItem: (k: string, v: string) => stored.set(k, v),
      removeItem: (k: string) => stored.delete(k),
    })
    const first = await userIdSent()
    expect(first).toMatch(/^[0-9a-f-]{32,36}$/)
    expect(stored.get('nexttrain.userId')).toBe(first)
    expect(await userIdSent()).toBe(first)
    forgetUserId()
    expect(stored.has('nexttrain.userId')).toBe(false)
    expect(await userIdSent()).not.toBe(first)
  })

  it('lasts the visit when storage is blocked, and Delete my data starts a new one', async () => {
    vi.stubGlobal('localStorage', { getItem: () => { throw new Error('blocked') }, setItem: () => { throw new Error('blocked') } })
    const first = await userIdSent()
    expect(await userIdSent()).toBe(first)
    forgetUserId()
    expect(await userIdSent()).not.toBe(first)
  })
})

describe('getBusStops (fetched once per page load)', () => {
  afterEach(() => vi.unstubAllGlobals())
  // Each test needs a page load of its own: the shared answer lives in the module.
  const fresh = async () => {
    vi.resetModules()
    return (await import('./api')).getBusStops
  }
  const harvardSt = { mbtaStopId: '1308', name: 'Harvard St @ Beacon St', latitude: 42.34, longitude: -71.12, busRoutes: '66:1', isAccessible: true, landmark: 'Taco Bell' }

  it('shares one request between callers and shapes each stop like a station with no subway line', async () => {
    const fetch = vi.fn().mockResolvedValue(new Response(JSON.stringify([harvardSt]), { status: 200 }))
    vi.stubGlobal('fetch', fetch)
    const getBusStops = await fresh()
    const [a, b] = await Promise.all([getBusStops(), getBusStops()])
    expect(fetch).toHaveBeenCalledTimes(1)
    expect(a).toBe(b)
    expect(a).toEqual([{ ...harvardSt, routeId: '', averageWeekdayBoardings: null }])
    await getBusStops()
    expect(fetch).toHaveBeenCalledTimes(1)
  })

  it('asks again after a failure instead of keeping the error for the whole visit', async () => {
    const fetch = vi.fn()
      .mockRejectedValueOnce(new TypeError('Failed to fetch'))
      .mockResolvedValue(new Response(JSON.stringify([harvardSt]), { status: 200 }))
    vi.stubGlobal('fetch', fetch)
    const getBusStops = await fresh()
    await expect(getBusStops()).rejects.toMatchObject({ status: 0, message: NETWORK_MESSAGE })
    expect(await getBusStops()).toHaveLength(1)
    expect(fetch).toHaveBeenCalledTimes(2)
  })
})

describe('searchStations with odd input', () => {
  it.each([
    ['only punctuation', '!!! ---'],
    ['only accented letters', 'ü é'],
    ['an emoji', '🚇'],
    ['an empty string', ''],
  ])('finds nothing for %s', (_, query) => {
    expect(search(query)).toEqual([])
  })

  it.each([
    ['charles/mgh', ['Charles/MGH']], // the slash is a word break, as in the name
    ['Park St.', ['Park Street']],
    ["saint mary's", ["Saint Mary's Street"]],
    ['DOWNTOWN  crossing', ['Downtown Crossing']],
  ])('"%s" finds %j', (query, expected) => {
    expect(search(query)).toEqual(expected)
  })

  it('stops at the limit', () => {
    expect(searchStations(stations, 'a', 3)).toHaveLength(3)
  })
})

describe('route names', () => {
  const bus: Route = {
    id: '741', name: 'Logan Airport Terminals - South Station', color: '#7C878E', textColor: '#FFFFFF',
    directionNames: ['Outbound', 'Inbound'], directionDestinations: ['Logan Airport Terminals', 'South Station'], type: 'bus', shortName: 'SL1',
  }
  const red: Route = { ...bus, id: 'Red', name: 'Red Line', type: 'subway', shortName: '' }

  it.each([
    ['741', 'Route SL1', bus],
    ['Red', 'Red Line', red],
    ['Green-E', 'Green-E', undefined], // before routes load: the ID, never "undefined"
  ])('routeName(%s) is %s', (id, expected, route) => {
    expect(routeName(id, route)).toBe(expected)
  })

  it.each([
    ['Red', true], ['Orange', true], ['Blue', true], ['Mattapan', true], ['Green', true], ['Green-B', true], ['Green-E', true],
    ['red', false], ['Red ', false], ['Green-', false], ['Green-BC', false], ['741', false], ['CR-Fitchburg', false], ['', false],
  ])('isSubwayRoute(%j) is %s', (id, expected) => {
    expect(isSubwayRoute(id)).toBe(expected)
  })

  it.each([
    [null, []],
    ['', []],
    ['1:0,,1:1,', ['1']], // empty pairs from a stray comma are skipped
    ['741:1,1:0,741:0', ['741', '1']],
  ])('busRouteIds of %j is %j', (busRoutes, expected) => {
    const stop: Station = { ...station('Nubian'), routeId: '', busRoutes }
    expect(busRouteIds(stop)).toEqual(expected)
  })
})

describe('deleteCommute', () => {
  afterEach(() => vi.unstubAllGlobals())
  const answer = (status: number) => vi.stubGlobal('fetch', vi.fn().mockResolvedValue(new Response(null, { status })))

  it('counts a commute the server no longer has as deleted, so the phone can drop it too', async () => {
    answer(404)
    await expect(deleteCommute(7)).resolves.toBeUndefined()
  })

  it('still fails when the server could not delete it, so the commute stays and the error shows', async () => {
    answer(503)
    await expect(deleteCommute(7)).rejects.toMatchObject({ status: 503 })
  })
})
