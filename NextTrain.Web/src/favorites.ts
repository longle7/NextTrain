import { readKey, writeKey } from './cache'

// Favorite stations and bus stops, kept on this device only (no account to sync them to). Newest first.
export const FAVORITES_KEY = 'nexttrain.favorites'
const MAX = 10 // Home lists them all above Near you: more would push it off the screen

export interface Favorite {
  mbtaStopId: string
  name: string
}

/** Your favorites, newest first. Blocked or corrupted storage reads as none. */
export function favorites(): Favorite[] {
  try {
    const stored: unknown = JSON.parse(readKey(FAVORITES_KEY) ?? '[]')
    return Array.isArray(stored) ? stored.filter((f: Favorite) => typeof f?.mbtaStopId === 'string' && typeof f.name === 'string') : []
  } catch {
    return []
  }
}

export const isFavorite = (mbtaStopId: string) => favorites().some((f) => f.mbtaStopId === mbtaStopId)

/** Adds the stop (first, dropping the oldest past 10) or removes it. Returns whether it is now a favorite. */
export function toggleFavorite(favorite: Favorite): boolean {
  const all = favorites()
  const others = all.filter((f) => f.mbtaStopId !== favorite.mbtaStopId)
  const adding = others.length === all.length
  const next = adding ? [{ mbtaStopId: favorite.mbtaStopId, name: favorite.name }, ...others].slice(0, MAX) : others
  writeKey(FAVORITES_KEY, next.length ? JSON.stringify(next) : null)
  return adding
}
