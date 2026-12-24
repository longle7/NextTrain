import { afterEach, describe, expect, it, vi } from 'vitest'
import { ROUTES } from './api'
import { forget, forgetRemembered, keysToEvict, readKey, remember, remembered, writeKey } from './cache'

it('keysToEvict drops the oldest entries beyond the limit, and nothing at or under it', () => {
  const entries: [string, number][] = [['b', 20], ['a', 10], ['d', 40], ['c', 30]]
  expect(keysToEvict(entries, 2)).toEqual(['a', 'b'])
  expect(keysToEvict(entries, 4)).toEqual([])
  expect(keysToEvict(entries, 10)).toEqual([])
})

describe('forget', () => {
  it('drops just that answer', () => {
    // The tests run without a browser: a minimal localStorage.
    const store = new Map<string, string>()
    vi.stubGlobal('localStorage', {
      getItem: (k: string) => store.get(k) ?? null,
      setItem: (k: string, v: string) => store.set(k, v),
      removeItem: (k: string) => store.delete(k),
    })
    remember('commutes', [1])
    remember('alerts', [2])
    forget('commutes')
    expect([remembered('commutes'), remembered<number[]>('alerts')?.data]).toEqual([undefined, [2]])
    vi.unstubAllGlobals()
  })
})

// localStorage as the browser has it: stored keys are its own enumerable properties (cache.ts lists them with
// Object.keys), and setItem can be made to throw like a full or blocked store.
function storage(quota = Infinity) {
  const store = new Map<string, string>()
  const methods = {
    getItem: (k: string) => store.get(k) ?? null,
    setItem: (k: string, v: string) => {
      if (store.size >= quota && !store.has(k)) throw new DOMException('The quota has been exceeded.', 'QuotaExceededError')
      store.set(k, v)
    },
    removeItem: (k: string) => void store.delete(k),
  }
  const local = new Proxy(methods, {
    ownKeys: () => [...store.keys()],
    getOwnPropertyDescriptor: (_, k) => (store.has(k as string) ? { value: store.get(k as string), enumerable: true, configurable: true } : undefined),
  })
  vi.stubGlobal('localStorage', local)
  return store
}
const blocked = () => {
  const fail = () => { throw new DOMException('The operation is insecure.', 'SecurityError') }
  vi.stubGlobal('localStorage', new Proxy({ getItem: fail, setItem: fail, removeItem: fail }, { ownKeys: fail }))
}

describe('storage that fails', () => {
  afterEach(() => vi.unstubAllGlobals())

  it('reads as nothing stored and skips writes when storage is blocked (Safari private mode, cookies off)', () => {
    blocked()
    expect(readKey('nexttrain.termsAccepted')).toBeNull()
    expect(() => writeKey('nexttrain.termsAccepted', 'October 17, 2026')).not.toThrow()
    expect(() => writeKey('nexttrain.termsAccepted', null)).not.toThrow()
    expect(() => remember('alerts', [])).not.toThrow()
    expect(remembered('alerts')).toBeUndefined()
    expect(() => forgetRemembered()).not.toThrow()
  })

  it('keeps working when storage is full: the new answer is just not remembered', () => {
    const store = storage(1)
    store.set('nexttrain.userId', 'abc')
    expect(() => remember('/stations/place-pktrm/predictions', [1])).not.toThrow()
    expect(remembered('/stations/place-pktrm/predictions')).toBeUndefined()
    expect(() => writeKey('nexttrain.location', 'on')).not.toThrow()
  })

  it.each([
    ['cut-off JSON', '{"data":[1,2'],
    ['not JSON at all', 'Park Street'],
  ])('remembers nothing for %s instead of throwing', (_, raw) => {
    storage().set('nexttrain.cache./alerts', raw)
    expect(remembered('/alerts')).toBeUndefined()
  })

  it('does not store undefined, so a poll that answered nothing keeps the last good data', () => {
    const store = storage()
    remember('/alerts', [{ id: 'red-delay' }])
    remember('/alerts', undefined)
    expect(remembered('/alerts')?.data).toEqual([{ id: 'red-delay' }])
    expect(store.size).toBe(1)
  })
})

describe('the remembered answers', () => {
  afterEach(() => vi.unstubAllGlobals())

  it('says when each answer was fetched', () => {
    storage()
    const before = Date.now()
    remember('/routes?type=all', [{ id: 'Red' }])
    const { data, updatedAt } = remembered<{ id: string }[]>('/routes?type=all')!
    expect(data).toEqual([{ id: 'Red' }])
    expect(updatedAt.getTime()).toBeGreaterThanOrEqual(before)
    expect(updatedAt.getTime()).toBeLessThanOrEqual(Date.now())
  })

  it('keeps the 40 newest, dropping the oldest once a 41st station is visited, and never touches other keys', () => {
    const store = storage()
    store.set('nexttrain.userId', 'abc')
    // Entries written as if fetched a minute apart, oldest first, so the test doesn't rely on Date.now() ticking.
    const t0 = Date.parse('2026-10-10T12:00:00-04:00')
    for (let i = 0; i < 40; i++) store.set(`nexttrain.cache./stations/s${i}/predictions`, JSON.stringify({ data: i, at: t0 + i * 60_000 }))
    remember('/stations/place-pktrm/predictions', 'newest')
    const cached = [...store.keys()].filter((k) => k.startsWith('nexttrain.cache.'))
    expect(cached).toHaveLength(40)
    expect(store.has('nexttrain.cache./stations/s0/predictions')).toBe(false)
    expect(store.has('nexttrain.cache./stations/s1/predictions')).toBe(true)
    expect(remembered('/stations/place-pktrm/predictions')?.data).toBe('newest')
    expect(store.get('nexttrain.userId')).toBe('abc')
  })

  it('keeps your commutes and the station and route lists, fetched only daily, when 40 newer answers come after them', () => {
    const store = storage()
    const t0 = Date.parse('2026-10-10T08:00:00-04:00')
    for (const key of ['commutes', 'stations', ROUTES]) store.set(`nexttrain.cache.${key}`, JSON.stringify({ data: key, at: t0 }))
    for (let i = 0; i < 40; i++) store.set(`nexttrain.cache./stations/s${i}/predictions`, JSON.stringify({ data: i, at: t0 + (i + 1) * 60_000 }))
    remember('/stations/place-pktrm/predictions', 'newest')
    expect(['commutes', 'stations', ROUTES].map((key) => remembered(key)?.data)).toEqual(['commutes', 'stations', ROUTES])
    expect(store.has('nexttrain.cache./stations/s0/predictions')).toBe(false) // the oldest station's times go instead
  })

  it('Delete my data clears every remembered answer but leaves other keys to their own clean-up', () => {
    const store = storage()
    store.set('nexttrain.termsAccepted', 'October 17, 2026')
    remember('/alerts', [])
    remember('/commutes', [])
    forgetRemembered()
    expect([...store.keys()]).toEqual(['nexttrain.termsAccepted'])
  })
})
