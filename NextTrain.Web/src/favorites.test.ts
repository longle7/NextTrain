import { beforeEach, expect, it, vi } from 'vitest'
import { favorites, FAVORITES_KEY, isFavorite, toggleFavorite } from './favorites'

const parkStreet = { mbtaStopId: 'place-pktrm', name: 'Park Street' }
const harvard = { mbtaStopId: 'place-harsq', name: 'Harvard' }
const store = new Map<string, string>()

// The tests run without a browser: a minimal localStorage.
beforeEach(() => {
  store.clear()
  vi.stubGlobal('localStorage', {
    getItem: (k: string) => store.get(k) ?? null,
    setItem: (k: string, v: string) => store.set(k, v),
    removeItem: (k: string) => store.delete(k),
  })
})

it('Toggling a station adds it, and toggling it again removes it.', () => {
  expect(toggleFavorite(parkStreet)).toBe(true)
  expect(isFavorite('place-pktrm')).toBe(true)
  expect(toggleFavorite(parkStreet)).toBe(false)
  expect(isFavorite('place-pktrm')).toBe(false)
  expect(favorites()).toEqual([])
})

it('The newest favorite comes first.', () => {
  toggleFavorite(parkStreet)
  toggleFavorite(harvard)
  expect(favorites().map((f) => f.name)).toEqual(['Harvard', 'Park Street'])
})

it('An eleventh favorite drops the oldest one.', () => {
  for (let i = 1; i <= 11; i++) toggleFavorite({ mbtaStopId: `${i}`, name: `Stop ${i}` })
  expect(favorites()).toHaveLength(10)
  expect(favorites()[0].mbtaStopId).toBe('11')
  expect(isFavorite('1')).toBe(false)
})

it('A stop is listed once, matched by its ID whatever its name, and moves to the front when added again.', () => {
  toggleFavorite(parkStreet)
  toggleFavorite(harvard)
  expect(toggleFavorite({ mbtaStopId: 'place-pktrm', name: 'Park St' })).toBe(false)
  toggleFavorite(parkStreet)
  expect(favorites()).toEqual([parkStreet, harvard])
})

it.each([['not json'], ['{"place-pktrm":true}'], ['[null, 42, {"mbtaStopId":"place-pktrm"}]']])('Corrupt storage (%s) reads as no favorites.', (stored) => {
  store.set(FAVORITES_KEY, stored)
  expect(favorites()).toEqual([])
})
