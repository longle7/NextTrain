import { afterEach, expect, it, vi } from 'vitest'
import { ACCEPTED_KEY, EFFECTIVE_DATE, termsAccepted } from './legal'

afterEach(() => vi.unstubAllGlobals())

const storedTerms = (value: string | null) => {
  vi.stubGlobal('localStorage', { getItem: (k: string) => (k === ACCEPTED_KEY ? value : null) })
}

it('counts the terms as accepted only for the current effective date', () => {
  storedTerms(EFFECTIVE_DATE)
  expect(termsAccepted()).toBe(true)
})

it.each([
  ['nothing stored', null],
  ['an older version', 'September 1, 2026'],
  ['a value with stray spaces', ` ${EFFECTIVE_DATE} `],
])('asks again with %s', (_, value) => {
  storedTerms(value)
  expect(termsAccepted()).toBe(false)
})

it('never assumes agreement when storage is blocked', () => {
  vi.stubGlobal('localStorage', { getItem: () => { throw new Error('blocked') } })
  expect(termsAccepted()).toBe(false)
})
