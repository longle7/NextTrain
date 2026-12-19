import { useEffect, useState, useSyncExternalStore } from 'react'
import { remember, remembered } from './cache'

interface PollState<T> {
  data: T | undefined
  error: Error | undefined
  updatedAt: Date | undefined
}

/**
 * Calls `fetcher` now and every `intervalMs` (if given) while mounted and visible, or until `key` changes. A poll
 * whose data is younger than `intervalMs` (remembered from another page, or from before the app went away) waits
 * until it's due instead of fetching again at once. `key` names what's fetched and is where it's remembered, so it must be unique per request: use its API path.
 * Keeps the last good data when a refresh fails, and waits twice as long before each retry (up to 5 minutes). With
 * `remember` (the default), the last good data is also kept on the device and shown at once on the next visit, even
 * offline; `updatedAt` says how old it is.
 */
export function usePolling<T>(
  fetcher: () => Promise<T>,
  key: string,
  intervalMs?: number,
  { remember: keep = true }: { remember?: boolean } = {},
): PollState<T> {
  const start = (k: string) => ({ key: k, error: undefined, ...((keep && remembered<T>(k)) || { data: undefined, updatedAt: undefined }) })
  const [state, setState] = useState<PollState<T> & { key: string }>(() => start(key))
  // A new key starts from what's remembered for it, not the previous key's data.
  if (state.key !== key) setState(start(key))

  useEffect(() => {
    let cancelled = false
    let at = state.updatedAt // when what's showing was fetched: remembered on the device, or nothing yet
    let timer: ReturnType<typeof setTimeout> | undefined
    let failures = 0 // in a row: an MBTA outage shouldn't have every open screen retrying at full speed
    const load = () =>
      fetcher().then(
        (data) => {
          if (cancelled) return
          failures = 0
          at = new Date()
          setState({ key, data, error: undefined, updatedAt: at })
          if (keep) remember(key, data)
        },
        (error: Error) => {
          if (cancelled) return
          failures++
          setState((s) => ({ ...s, key, error }))
        },
      )
    // Loads unless what's showing is still fresh (another page fetched it moments ago, or the app was away only
    // briefly), then again when due. Never in the background: the next one waits for the app to be back on screen.
    const poll = () => {
      clearTimeout(timer)
      const next = (ms: number | undefined) => {
        clearTimeout(timer)
        if (ms && !cancelled) timer = setTimeout(() => !document.hidden && poll(), ms)
      }
      const wait = dueIn(at, intervalMs)
      if (wait) next(wait)
      else load().then(() => next(nextPollIn(intervalMs, failures, !!at)))
    }
    poll()
    // Back on screen: what's due, or a one-off that failed with nothing to show (its retry waits for the app to be back).
    const onVisible = () => !document.hidden && (intervalMs || (failures && !at)) && poll()
    document.addEventListener('visibilitychange', onVisible)
    // Back online (e.g. out of a tunnel): refetch what's due, including one-off loads that failed while offline. Through
    // poll, so a connection that keeps dropping doesn't refetch fresh data each time it comes back.
    // "Try again" (retryAll) goes the same way.
    const onOnline = () => !document.hidden && poll()
    window.addEventListener('online', onOnline)
    window.addEventListener(RETRY_EVENT, onOnline)
    return () => {
      cancelled = true
      clearTimeout(timer)
      document.removeEventListener('visibilitychange', onVisible)
      window.removeEventListener('online', onOnline)
      window.removeEventListener(RETRY_EVENT, onOnline)
    }
    // fetcher is recreated every render, so `key` (not fetcher) identifies what is being fetched; `state` is read
    // once, for the age of what this key starts with.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [key, intervalMs])

  // Don't show the previous key's data while the new key loads.
  return state.key === key ? state : { data: undefined, error: undefined, updatedAt: undefined }
}

/**
 * How long until a poll every `intervalMs` is due, for data fetched `at`: 0 means now. A one-off load (no interval),
 * nothing fetched yet, or a time in the future (the phone's clock was changed) is always due.
 */
export function dueIn(at: Date | undefined, intervalMs: number | undefined, now = Date.now()): number {
  const age = at ? now - at.getTime() : -1
  return intervalMs && age >= 0 && age < intervalMs ? intervalMs - age : 0
}

/** The wait before the next poll after `failures` failed loads in a row: doubling, up to 5 minutes (never below `intervalMs`). */
export const retryDelay = (intervalMs: number, failures: number) => Math.max(intervalMs, Math.min(intervalMs * 2 ** failures, 5 * 60_000))

// The first retry when a load failed and there's nothing to show. A sleeping API can take longer to wake than one
// request waits (api.ts), so the rider would otherwise stare at an error until they reload.
const FIRST_RETRY_MS = 10_000

/**
 * The wait before the next poll, after `failures` failed loads in a row; undefined for none (a one-off that worked, or
 * that failed with last-known data showing). With nothing to show, a failure is retried soon (from 10 seconds,
 * doubling up to 5 minutes), even a one-off's or one polled only daily.
 */
export function nextPollIn(intervalMs: number | undefined, failures: number, showing: boolean): number | undefined {
  if (failures && !showing) return retryDelay(Math.min(intervalMs ?? FIRST_RETRY_MS, FIRST_RETRY_MS), failures - 1)
  return intervalMs && retryDelay(intervalMs, failures)
}

const RETRY_EVENT = 'nexttrain-retry'
/** Every poll on screen tries again now if it's due (a failed one is): the error box's "Try again", without a reload. */
export const retryAll = () => window.dispatchEvent(new Event(RETRY_EVENT))

/** The error worth a red box: only when there's nothing to show. With last-known data, pages say how old it is instead. */
export const failure = <T,>(poll: PollState<T>) => (poll.data === undefined ? poll.error : undefined)

/** Current time, updated every `intervalMs` (for countdowns). */
export function useNow(intervalMs = 1000): Date {
  const [now, setNow] = useState(() => new Date())
  useEffect(() => {
    const timer = setInterval(() => setNow(new Date()), intervalMs)
    return () => clearInterval(timer)
  }, [intervalMs])
  return now
}

/** Whether the device has a network connection, updated as it comes and goes. */
export const useOnline = () => useSyncExternalStore(subscribeOnline, () => navigator.onLine)

function subscribeOnline(onChange: () => void) {
  window.addEventListener('online', onChange)
  window.addEventListener('offline', onChange)
  return () => {
    window.removeEventListener('online', onChange)
    window.removeEventListener('offline', onChange)
  }
}

/** The browser tab / history title: "Park Street · NextTrain" (VoiceOver announces it on navigation). */
export function useTitle(title: string | undefined) {
  useEffect(() => {
    document.title = title ? `${title} · NextTrain` : 'NextTrain'
  }, [title])
}
