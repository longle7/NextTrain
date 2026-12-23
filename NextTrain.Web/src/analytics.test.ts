import { afterEach, describe, expect, it, vi } from 'vitest'

const platform = vi.hoisted(() => ({ native: false }))
vi.mock('@capacitor/core', () => ({ Capacitor: { isNativePlatform: () => platform.native } }))

// analytics.ts reads VITE_GA_ID when it loads, so each test loads a fresh copy after setting it.
async function load(gaId: string | undefined, navigatorProps: Record<string, unknown> = {}) {
  vi.resetModules()
  vi.stubEnv('VITE_GA_ID', gaId ?? '')
  vi.stubGlobal('navigator', { ...navigatorProps })
  return import('./analytics')
}

afterEach(() => {
  vi.unstubAllEnvs()
  vi.unstubAllGlobals()
  platform.native = false
})

describe('analyticsBlocked', () => {
  it('is unavailable without a measurement ID, or with one that is not a GA4 ID', async () => {
    expect((await load(undefined)).analyticsBlocked()).toBe('unavailable')
    expect((await load('UA-12345-1')).analyticsBlocked()).toBe('unavailable')
    expect((await load('G-<script>')).analyticsBlocked()).toBe('unavailable')
  })

  it('is allowed (pending consent) with a GA4 ID and no privacy signal', async () => {
    expect((await load('G-ABC123XYZ')).analyticsBlocked()).toBeUndefined()
  })

  it('honors Global Privacy Control and Do Not Track', async () => {
    expect((await load('G-ABC123XYZ', { globalPrivacyControl: true })).analyticsBlocked()).toBe('privacy-signal')
    expect((await load('G-ABC123XYZ', { doNotTrack: '1' })).analyticsBlocked()).toBe('privacy-signal')
    expect((await load('G-ABC123XYZ', { doNotTrack: '0', globalPrivacyControl: false })).analyticsBlocked()).toBeUndefined()
  })
})

describe('cleanPath', () => {
  it.each([
    ['/commutes/42', '/commutes/:id'],
    ['/commutes/42?from=home#top', '/commutes/:id'],
    ['/commutes/new', '/commutes/new'],
    ['/commutes/new?station=place-pktrm', '/commutes/new'],
    ['/stations/place-pktrm', '/stations/place-pktrm'],
    ['/map?line=Red', '/map'],
    ['/', '/'],
  ])('%s -> %s', async (path, expected) => {
    expect((await load('G-ABC123XYZ')).cleanPath(path)).toBe(expected)
  })
})

describe('without consent', () => {
  it('does nothing at startup, and tracking a page is a no-op', async () => {
    const analytics = await load('G-ABC123XYZ')
    analytics.startAnalyticsIfAllowed() // no stored choice (and no localStorage here): must not start
    expect(() => analytics.trackPageView('/lines')).not.toThrow()
    expect((globalThis as { dataLayer?: unknown }).dataLayer).toBeUndefined()
  })
})

// A minimal browser: what analytics.ts touches to load gtag.js, queue its calls, and delete its cookies.
function browser(stored: Record<string, string> = {}, cookies: string[] = []) {
  const store = new Map(Object.entries(stored))
  vi.stubGlobal('localStorage', {
    getItem: (k: string) => store.get(k) ?? null,
    setItem: (k: string, v: string) => store.set(k, v),
    removeItem: (k: string) => store.delete(k),
  })
  const win: Record<string, unknown> = {}
  vi.stubGlobal('window', win)
  vi.stubGlobal('location', { origin: 'https://nexttrain.longledev.com', hostname: 'nexttrain.longledev.com', pathname: '/commutes/42' })
  const scripts: { src: string; async: boolean }[] = []
  const cookieWrites: string[] = []
  vi.stubGlobal('document', {
    title: 'Morning commute · NextTrain',
    head: { append: (script: { src: string; async: boolean }) => scripts.push(script) },
    createElement: () => ({}),
    get cookie() { return cookies.join('; ') },
    set cookie(value: string) { cookieWrites.push(value) },
  })
  // gtag queues the `arguments` object itself: read each call back as an array.
  const calls = () => ((win.dataLayer ?? []) as IArguments[]).map((args) => [...args])
  return { store, win, scripts, cookieWrites, calls }
}
const tick = () => new Promise((resolve) => setTimeout(resolve))

describe('with consent', () => {
  it('loads gtag.js once, with ads denied and Google Signals off, then counts the page without its ID', async () => {
    const analytics = await load('G-ABC123XYZ')
    const page = browser()
    analytics.setAnalyticsChoice('granted')
    analytics.setAnalyticsChoice('granted') // the banner and Settings agreeing twice loads nothing more
    expect(page.store.get('nexttrain.analyticsConsent')).toBe('granted')
    expect(page.scripts).toEqual([{ src: 'https://www.googletagmanager.com/gtag/js?id=G-ABC123XYZ', async: true }])
    expect(page.win['ga-disable-G-ABC123XYZ']).toBe(false)
    const calls = page.calls()
    expect(calls[0]).toEqual(['consent', 'default', { analytics_storage: 'granted', ad_storage: 'denied', ad_user_data: 'denied', ad_personalization: 'denied' }])
    expect(calls.find(([name]) => name === 'config')?.[2]).toMatchObject({
      send_page_view: false, allow_google_signals: false, allow_ad_personalization_signals: false, cookie_domain: 'nexttrain.longledev.com',
    })
    await tick()
    expect(page.calls().filter(([, event]) => event === 'page_view')).toEqual([[
      'event', 'page_view',
      { page_path: '/commutes/:id', page_location: 'https://nexttrain.longledev.com/commutes/:id', page_title: 'Morning commute · NextTrain' },
    ]])
  })

  it('resumes at startup only for a stored yes, not for anything else stored there', async () => {
    let analytics = await load('G-ABC123XYZ')
    let page = browser({ 'nexttrain.analyticsConsent': 'yes' })
    analytics.startAnalyticsIfAllowed()
    expect(page.scripts).toHaveLength(0)

    analytics = await load('G-ABC123XYZ')
    page = browser({ 'nexttrain.analyticsConsent': 'granted' })
    analytics.startAnalyticsIfAllowed()
    expect(page.scripts).toHaveLength(1)
    await tick() // let its first page view go out here, not into the next test's page
  })
})

describe('never runs', () => {
  it('in the iPhone app, even after Allow', async () => {
    platform.native = true
    const analytics = await load('G-ABC123XYZ')
    const page = browser()
    expect(analytics.analyticsBlocked()).toBe('unavailable')
    analytics.setAnalyticsChoice('granted')
    analytics.trackPageView('/lines')
    await tick()
    expect(page.scripts).toHaveLength(0)
    expect(page.calls()).toEqual([])
  })

  it('when the browser sends Global Privacy Control, even after Allow', async () => {
    const analytics = await load('G-ABC123XYZ', { globalPrivacyControl: true })
    const page = browser()
    analytics.setAnalyticsChoice('granted')
    expect(page.scripts).toHaveLength(0)
    expect(page.calls()).toEqual([])
  })
})

describe('withdrawing consent', () => {
  it("turns gtag off, stops counting pages, and deletes Google's cookies on every domain they could be set for", async () => {
    const analytics = await load('G-ABC123XYZ')
    const page = browser({}, ['_ga=GA1.1.123', '_ga_ABC123XYZ=GS1.1.456', 'theme=dark'])
    analytics.setAnalyticsChoice('granted')
    await tick()
    analytics.setAnalyticsChoice('denied')
    expect(page.win['ga-disable-G-ABC123XYZ']).toBe(true)
    expect(page.calls().at(-1)).toEqual(['consent', 'update', { analytics_storage: 'denied' }])
    expect(page.cookieWrites).toEqual([
      '_ga=; Max-Age=0; path=/',
      '_ga=; Max-Age=0; path=/; domain=nexttrain.longledev.com',
      '_ga=; Max-Age=0; path=/; domain=.nexttrain.longledev.com',
      '_ga_ABC123XYZ=; Max-Age=0; path=/',
      '_ga_ABC123XYZ=; Max-Age=0; path=/; domain=nexttrain.longledev.com',
      '_ga_ABC123XYZ=; Max-Age=0; path=/; domain=.nexttrain.longledev.com',
    ])
    const before = page.calls().length
    analytics.trackPageView('/stations/place-pktrm')
    await tick()
    expect(page.calls()).toHaveLength(before)
  })

  it('Delete my data forgets the choice, so the banner asks again', async () => {
    const analytics = await load('G-ABC123XYZ')
    const page = browser({ 'nexttrain.analyticsConsent': 'granted' })
    analytics.forgetAnalyticsChoice()
    expect(page.store.has('nexttrain.analyticsConsent')).toBe(false)
  })
})
