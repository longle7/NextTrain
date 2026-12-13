import { App } from '@capacitor/app'
import { Capacitor } from '@capacitor/core'
import { useEffect, useState, type ReactNode } from 'react'
import { Link } from 'react-router'
import { analyticsBlocked, forgetAnalyticsChoice, setAnalyticsChoice, useAnalyticsChoice } from '../analytics'
import { forgetRemembered, writeKey } from '../cache'
import { api, commutePredictionsPath, forgetUserId, getRoutes, type Commute, type Prediction } from '../api'
import { GET_STARTED_KEY, sortCommutes } from '../commutes'
import { Card, dangerButton, primaryButton } from '../components'
import { rememberLocation } from '../geo'
import { legalPages } from '../legal'
import { endLiveActivities, liveActivitiesAvailable, liveActivityDetails, showLiveActivity, updateWidget } from '../liveActivity'
import { forgetNotificationChoice, notificationChoice, notificationsAvailable, notificationsBlocked, turnOffNotifications, turnOnNotifications } from '../notifications'
import { chooseReminder, forgetReminders, REMINDER_CHOICES, reminderMinutes } from '../reminders'
import { groupDepartures } from '../time'
import { useTitle } from '../usePolling'
import { ExternalLink } from './LegalLayout'

export default function SettingsPage() {
  const [deletion, setDeletion] = useState<'idle' | 'deleting' | 'done' | 'failed'>('idle')
  useTitle('Settings')
  // The iPhone app's real version and build, e.g. "1.1 (12)", so support emails say which build; the website's own otherwise.
  const [version, setVersion] = useState(__APP_VERSION__)
  useEffect(() => {
    if (Capacitor.isNativePlatform()) void App.getInfo().then((info) => setVersion(`${info.version} (${info.build})`), () => {})
  }, [])

  const deleteMyData = async () => {
    if (!confirm("Delete your saved commutes from NextTrain? This can't be undone.")) return
    setDeletion('deleting')
    try {
      await api('/me', { method: 'DELETE' })
      forgetUserId()
      forgetRemembered()
      forgetAnalyticsChoice()
      forgetNotificationChoice()
      void forgetReminders() // and cancels the pending ones
      writeKey(GET_STARTED_KEY, null)
      rememberLocation(false)
      void endLiveActivities()
      void updateWidget([]) // the Home Screen widget forgets them too
      setDeletion('done')
    } catch {
      setDeletion('failed')
    }
  }

  return (
    <>
      <h1 className="text-2xl font-bold">Settings</h1>

      <Section title="Your data">
        <Card>
          <p className="text-sm text-neutral-500">
            NextTrain has no accounts. Your saved commutes are stored under a random ID created on this device, never your
            name, email, or location. Delete my data removes your commutes
            from our server and clears everything NextTrain stored on this device, including your analytics choice.
          </p>
          <button onClick={deleteMyData} disabled={deletion === 'deleting'} className={`mt-2 ${dangerButton}`}>
            {deletion === 'deleting' ? 'Deleting…' : 'Delete my data'}
          </button>
          <p role="status" className="text-center text-sm text-neutral-500">
            {deletion === 'done' && 'Your data was deleted.'}
            {deletion === 'failed' && "Couldn't delete your data. Check your connection and try again."}
          </p>
        </Card>
      </Section>

      <DelayNotifications />

      <LiveActivities />

      <AnalyticsChoice />

      <Section title="Legal">
        <ul className="divide-y divide-neutral-100 rounded-xl bg-white shadow-sm dark:divide-neutral-800 dark:bg-neutral-900">
          {legalPages.map(([to, label]) => (
            <LinkRow key={to} to={to}>{label}</LinkRow>
          ))}
        </ul>
      </Section>

      <Section title="About">
        <ul className="divide-y divide-neutral-100 rounded-xl bg-white shadow-sm dark:divide-neutral-800 dark:bg-neutral-900">
          <LinkRow to="/support">Help &amp; support</LinkRow>
          <Row>
            <span className="flex min-h-12 flex-1 items-center justify-between">
              Version <span className="text-neutral-500">{version}</span>
            </span>
          </Row>
        </ul>
      </Section>

      <p className="px-1 text-xs text-neutral-500">
        {/* The MassDOT developer license requires clearly acknowledging MassDOT as the provider of the data. */}
        Transit data provided by the Massachusetts Department of Transportation (MassDOT) and the MBTA. NextTrain is an
        independent app and isn't affiliated with or endorsed by MassDOT or the MBTA. MBTA is a trademark of MassDOT, used
        here only to describe the service. Maps by Apple.{' '}
        {/* OpenStreetMap's license (ODbL) asks for this credit wherever its data shows. */}
        Bus stop landmarks © <ExternalLink href="https://www.openstreetmap.org/copyright">OpenStreetMap contributors</ExternalLink>.
      </p>
    </>
  )
}

// iPhone app only: the delay notifications switch (notifications.ts).
function DelayNotifications() {
  const [on, setOn] = useState(() => notificationChoice() === 'on')
  const [busy, setBusy] = useState(false)
  const [blocked, setBlocked] = useState(false)
  useEffect(() => {
    if (notificationsAvailable()) void notificationsBlocked().then(setBlocked, () => {})
  }, [])
  if (!notificationsAvailable()) return null

  const toggle = async () => {
    setBusy(true)
    try {
      if (on) {
        await turnOffNotifications()
        setOn(false)
      } else {
        const granted = await turnOnNotifications()
        setOn(granted)
        setBlocked(!granted)
      }
    } catch {
      // offline: the switch stays as it was
    } finally {
      setBusy(false)
    }
  }

  return (
    <Section title="Notifications">
      <Card>
        <div className="flex items-center justify-between gap-3">
          <span id="notifications-label" className="font-semibold">
            Delay alerts
          </span>
          <Switch on={on && !blocked} disabled={busy} labelledBy="notifications-label" describedBy="notifications-help" onClick={toggle} />
        </div>
        <p id="notifications-help" className="mt-2 text-sm text-neutral-500">
          {blocked
            ? 'Notifications are off for NextTrain in iPhone Settings → NextTrain → Notifications. Turn them on there first.'
            : 'A notification when a suspension, closure, or long delay hits one of your commutes, from 30 minutes before it starts.'}
        </p>
      </Card>
      <LeaveReminder />
    </Section>
  )
}

// iPhone app only (inside DelayNotifications' section): a "Time to leave" reminder before each commute (reminders.ts).
function LeaveReminder() {
  const [minutes, setMinutes] = useState(reminderMinutes)
  const [blocked, setBlocked] = useState(false)
  const choose = async (value: number) => {
    const allowed = await chooseReminder(value).catch(() => false)
    setBlocked(!allowed)
    if (allowed) setMinutes(value)
  }

  return (
    <Card>
      <div className="flex items-center justify-between gap-3">
        <label htmlFor="leave-reminder" className="font-semibold">
          Remind me before my commute
        </label>
        <select
          id="leave-reminder"
          value={minutes}
          onChange={(e) => void choose(Number(e.target.value))}
          aria-describedby="leave-reminder-help"
          className="min-h-11 rounded-lg bg-neutral-100 px-3 text-base dark:bg-neutral-800"
        >
          {REMINDER_CHOICES.map((m) => (
            <option key={m} value={m}>{m ? `${m} min` : 'Off'}</option>
          ))}
        </select>
      </div>
      <p id="leave-reminder-help" className="mt-2 text-sm text-neutral-500">
        {blocked
          ? 'Notifications are off for NextTrain in iPhone Settings → NextTrain → Notifications. Turn them on there first.'
          : 'A "Time to leave" notification before each saved commute starts, on its days. Your iPhone sends it, even with NextTrain closed.'}
      </p>
    </Card>
  )
}

// iPhone app only. iOS has the on/off switch itself (Settings → NextTrain → Live Activities), so there's none here.
function LiveActivities() {
  const [available, setAvailable] = useState(false)
  const [preview, setPreview] = useState<'idle' | 'starting' | 'shown' | 'no-commute' | 'failed'>('idle')
  useEffect(() => {
    void liveActivitiesAvailable().then(setAvailable)
  }, [])
  if (!available) return null

  // Shows your soonest commute's live trains now, whatever the time, so you can see what it looks like.
  const showPreview = async () => {
    setPreview('starting')
    try {
      const [commutes, routes] = await Promise.all([api<Commute[]>('/commutes'), getRoutes()])
      const commute = sortCommutes(commutes, new Date())[0]
      if (!commute) return setPreview('no-commute')
      const predictions = await api<Prediction[]>(commutePredictionsPath(commute))
      const departures = groupDepartures(predictions, new Date())[0]?.departures ?? []
      const route = routes.find((r) => r.id === commute.routeId)
      const endsAt = new Date(Date.now() + 5 * 60_000)
      setPreview((await showLiveActivity(liveActivityDetails(commute, route, departures, endsAt, undefined))) ? 'shown' : 'failed')
    } catch {
      setPreview('failed')
    }
  }

  return (
    <Section title="Live Activities">
      <Card>
        <p className="text-sm text-neutral-500">
          From 15 minutes before a saved commute until it ends, its next trains or buses count down on your Lock Screen and in the
          Dynamic Island. Turn this off in iPhone Settings → NextTrain → Live Activities.
        </p>
        <button onClick={showPreview} disabled={preview === 'starting'} className={`mt-2 ${primaryButton}`}>
          Preview Live Activity
        </button>
        <p role="status" className="text-center text-sm text-neutral-500">
          {preview === 'shown' && 'Lock your iPhone to see it.'}
          {preview === 'no-commute' && 'Add a commute first, then preview it here.'}
          {preview === 'failed' && "Couldn't show it. Check that Live Activities are on for NextTrain in iPhone Settings."}
        </p>
      </Card>
    </Section>
  )
}

// The website's analytics switch. Not shown where analytics can't run (the iPhone app, or no analytics set up).
function AnalyticsChoice() {
  const choice = useAnalyticsChoice()
  const blocked = analyticsBlocked()
  if (blocked === 'unavailable') return null
  const on = choice === 'granted' && !blocked
  return (
    <Section title="Privacy choices">
      <Card>
        <div className="flex items-center justify-between gap-3">
          <span id="analytics-label" className="font-semibold">
            Analytics cookies
          </span>
          <Switch
            on={on}
            disabled={!!blocked}
            labelledBy="analytics-label"
            describedBy="analytics-help"
            onClick={() => setAnalyticsChoice(on ? 'denied' : 'granted')}
          />
        </div>
        <p id="analytics-help" className="mt-2 text-sm text-neutral-500">
          {blocked === 'privacy-signal'
            ? "Off: your browser asks sites not to track you (Global Privacy Control or Do Not Track), so NextTrain doesn't use analytics."
            : 'Google Analytics helps us see which features people use. No ads, and we never sell your data. Turning this off deletes the analytics cookies.'}
        </p>
      </Card>
    </Section>
  )
}

function Section({ title, children }: { title: string; children: ReactNode }) {
  return (
    <section className="space-y-2">
      <h2 className="px-1 text-sm font-semibold text-neutral-500 uppercase">{title}</h2>
      {children}
    </section>
  )
}

function Switch({ on, disabled, labelledBy, describedBy, onClick }: {
  on: boolean
  disabled: boolean
  labelledBy: string
  describedBy: string
  onClick: () => void
}) {
  return (
    <button
      role="switch"
      aria-checked={on}
      aria-labelledby={labelledBy}
      aria-describedby={describedBy}
      disabled={disabled}
      onClick={onClick}
      className={`relative h-8 w-13 shrink-0 rounded-full transition disabled:opacity-50 ${on ? 'bg-green-600' : 'bg-neutral-300 dark:bg-neutral-700'}`}
    >
      <span className={`absolute top-1 left-1 size-6 rounded-full bg-white shadow transition ${on ? 'translate-x-5' : ''}`} />
    </button>
  )
}

const Row = ({ children }: { children: ReactNode }) => <li className="flex px-4">{children}</li>

const LinkRow = ({ to, children }: { to: string; children: ReactNode }) => (
  <Row>
    <Link to={to} className="flex min-h-12 flex-1 items-center justify-between">
      {children} <Chevron />
    </Link>
  </Row>
)

const Chevron = () => (
  <svg viewBox="0 0 24 24" className="size-5 fill-none stroke-neutral-400 stroke-2" aria-hidden>
    <path d="m9 5 7 7-7 7" />
  </svg>
)
