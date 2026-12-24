import { beforeEach, expect, it, vi } from 'vitest'

const push = vi.hoisted(() => ({
  native: true,
  permission: 'prompt' as string,
  token: (() => {}) as (token: { value: string }) => void,
}))
const api = vi.hoisted(() => vi.fn<(path: string, init?: RequestInit) => Promise<unknown>>(() => Promise.resolve()))

vi.mock('@capacitor/core', () => ({ Capacitor: { isNativePlatform: () => push.native } }))
vi.mock('./api', () => ({ api }))
vi.mock('@capacitor/push-notifications', () => ({
  PushNotifications: {
    requestPermissions: async () => ({ receive: push.permission }),
    checkPermissions: async () => ({ receive: push.permission }),
    addListener: async (_: string, listener: (token: { value: string }) => void) => {
      push.token = listener
    },
    register: async () => push.token({ value: 'ab12' }), // iOS answers with this phone's token
  },
}))

const {
  declineNotifications, forgetNotificationChoice, notificationChoice, notificationsAvailable, notificationsBlocked, refreshNotifications,
  turnOffNotifications, turnOnNotifications,
} = await import('./notifications')

// The tests run without a browser: a minimal localStorage.
const stored = new Map<string, string>()
vi.stubGlobal('localStorage', {
  getItem: (key: string) => stored.get(key) ?? null,
  setItem: (key: string, value: string) => stored.set(key, value),
  removeItem: (key: string) => stored.delete(key),
})

beforeEach(() => {
  stored.clear()
  api.mockClear()
  push.native = true
  push.permission = 'prompt'
})

it('turning on asks iOS, remembers the choice, and gives our API the token', async () => {
  push.permission = 'granted'

  expect(await turnOnNotifications()).toBe(true)

  expect(notificationChoice()).toBe('on')
  expect(api).toHaveBeenCalledWith('/me/push-token', { method: 'PUT', body: '{"token":"ab12"}' })
})

it('when iOS says no, nothing is sent and nothing is remembered', async () => {
  push.permission = 'denied'

  expect(await turnOnNotifications()).toBe(false)

  expect(notificationChoice()).toBeNull()
  expect(api).not.toHaveBeenCalled()
})

it('turning off makes our API forget the token', async () => {
  await turnOffNotifications()

  expect(notificationChoice()).toBe('off')
  expect(api).toHaveBeenCalledWith('/me/push-token', { method: 'DELETE' })
})

it('at launch, sends the token again only when they are on', async () => {
  push.permission = 'granted'
  await refreshNotifications()
  expect(api).not.toHaveBeenCalled()

  localStorage.setItem('nexttrain.notifications', 'on')
  await refreshNotifications()
  expect(api).toHaveBeenCalledWith('/me/push-token', { method: 'PUT', body: '{"token":"ab12"}' })
})

it('on the website, says notifications are unavailable and never sends a token, even with a stored "on"', async () => {
  push.native = false
  push.permission = 'granted'
  stored.set('nexttrain.notifications', 'on')
  expect(notificationsAvailable()).toBe(false)
  await refreshNotifications()
  expect(api).not.toHaveBeenCalled()
})

it('at launch, sends nothing when notifications were turned off in iPhone Settings since', async () => {
  push.permission = 'denied'
  stored.set('nexttrain.notifications', 'on')
  await refreshNotifications()
  expect(api).not.toHaveBeenCalled()
  expect(await notificationsBlocked()).toBe(true)
  push.permission = 'prompt'
  expect(await notificationsBlocked()).toBe(false)
})

it('"Not now" stops the prompt, Delete my data asks again, and anything else stored reads as not chosen', () => {
  declineNotifications()
  expect(notificationChoice()).toBe('off')
  forgetNotificationChoice()
  expect(notificationChoice()).toBeNull()
  stored.set('nexttrain.notifications', 'true')
  expect(notificationChoice()).toBeNull()
})
