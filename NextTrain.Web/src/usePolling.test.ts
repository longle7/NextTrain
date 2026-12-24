import { expect, it } from 'vitest'
import { dueIn, failure, nextPollIn, retryDelay } from './usePolling'

const now = Date.parse('2026-10-17T08:00:00Z')
const ago = (ms: number) => new Date(now - ms)

it('waits out the rest of the interval when the data showing is younger than it', () => {
  expect(dueIn(ago(45_000), 120_000, now)).toBe(75_000) // alerts another page loaded 45 s ago
  expect(dueIn(ago(0), 10_000, now)).toBe(10_000)
})

it('loads at once when the data is as old as the interval or older, or there is none', () => {
  expect(dueIn(ago(10_000), 10_000, now)).toBe(0)
  expect(dueIn(ago(3_600_000), 10_000, now)).toBe(0) // remembered from yesterday's ride
  expect(dueIn(undefined, 10_000, now)).toBe(0)
})

it('always loads a one-off (no interval), and data dated in the future (the clock was changed)', () => {
  expect(dueIn(ago(1_000), undefined, now)).toBe(0)
  expect(dueIn(ago(-60_000), 10_000, now)).toBe(0)
})

it.each([
  [30_000, 0, 30_000], // train times after a good load
  [30_000, 1, 60_000],
  [30_000, 3, 240_000],
  [30_000, 4, 300_000], // capped at 5 minutes
  [30_000, 50, 300_000],
  [10 * 60_000, 2, 10 * 60_000], // planned changes: already longer than the cap, so never sooner
])('polls every %i ms after %i failures in a row with a wait of %i ms', (intervalMs, failures, expected) => {
  expect(retryDelay(intervalMs, failures)).toBe(expected)
})

it.each([
  [undefined, 1, 10_000], // a one-off (a station's details) that failed while the API was waking up
  [undefined, 2, 20_000],
  [undefined, 6, 300_000], // capped at 5 minutes
  [30_000, 1, 10_000], // train times with nothing showing yet: sooner than the usual failure wait
  [24 * 3600_000, 1, 10_000], // a daily poll with nothing to show doesn't wait a day
])('retries a load every %s ms that failed %i times in a row with nothing to show after %i ms', (intervalMs, failures, expected) => {
  expect(nextPollIn(intervalMs, failures, false)).toBe(expected)
})

it('does not load a one-off again once it worked, or when it failed with last-known data showing', () => {
  expect(nextPollIn(undefined, 0, true)).toBeUndefined()
  expect(nextPollIn(undefined, 2, true)).toBeUndefined()
})

it('keeps the usual interval and failure backoff while something is showing', () => {
  expect(nextPollIn(30_000, 0, true)).toBe(30_000)
  expect(nextPollIn(30_000, 2, true)).toBe(120_000)
})

it('treats an interval of 0 like a one-off load: always due', () => {
  expect(dueIn(ago(1_000), 0, now)).toBe(0)
})

it('shows an error only when there is nothing else to show', () => {
  const error = new Error('MBTA live data is temporarily unavailable.')
  expect(failure({ data: undefined, error, updatedAt: undefined })).toBe(error)
  expect(failure({ data: [], error, updatedAt: ago(90_000) })).toBeUndefined() // an empty list is still an answer
  expect(failure({ data: undefined, error: undefined, updatedAt: undefined })).toBeUndefined() // still loading
})
