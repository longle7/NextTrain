import { describe, expect, it } from 'vitest'
import { commuteTiming, daysLabel, getStartedDue, liveActivityEnd, sortCommutes, stepNumbers, timingLabel } from './commutes'

// A Boston time in summer (EDT, UTC-4), whatever zone the computer running the tests is in.
const bos = (year: number, month: number, day: number, hours: number, minutes: number) =>
  new Date(Date.UTC(year, month, day, hours + 4, minutes))

// Tuesday 29 Sep 2026, 7:50 AM in Boston.
const now = bos(2026, 8, 29, 7, 50)
const commute = (windowStart: string, windowEnd: string, activeDays = 'Mon,Tue,Wed,Thu,Fri') => ({ windowStart, windowEnd, activeDays })

describe('commuteTiming', () => {
  it('is "now" inside the window', () => {
    expect(commuteTiming(commute('07:45:00', '08:15:00'), now)).toEqual({ state: 'now', ends: bos(2026, 8, 29, 8, 15) })
  })

  it('is "soon" within an hour of the start', () => {
    expect(commuteTiming(commute('08:30:00', '09:00:00'), now)).toEqual({ state: 'soon', starts: bos(2026, 8, 29, 8, 30) })
  })

  it('is "later" today, or on the next active day once today\'s window has passed', () => {
    expect(commuteTiming(commute('17:00:00', '17:30:00'), now)).toEqual({ state: 'later', starts: bos(2026, 8, 29, 17, 0) })
    expect(commuteTiming(commute('07:00:00', '07:30:00'), now)).toEqual({ state: 'later', starts: bos(2026, 8, 30, 7, 0) })
    expect(commuteTiming(commute('07:00:00', '07:30:00', 'Sat'), now)).toEqual({ state: 'later', starts: bos(2026, 9, 3, 7, 0) })
  })

  it('is "never" with no days', () => {
    expect(commuteTiming(commute('07:00:00', '07:30:00', ''), now)).toEqual({ state: 'never' })
  })

  it('goes by Boston time and days, as the widget and the API do, on a phone set to another time zone', () => {
    // 11:30 PM Monday in California is already 2:30 AM Tuesday in Boston: the Tuesday commute is today, not tomorrow.
    expect(commuteTiming(commute('07:45:00', '08:15:00', 'Tue'), bos(2026, 8, 29, 2, 30))).toEqual({ state: 'later', starts: bos(2026, 8, 29, 7, 45) })
  })

  it('finds a window on the morning the clocks go back (Sunday 1 Nov 2026), in standard time', () => {
    const fallBack = new Date('2026-11-01T07:00:00-05:00')
    expect(commuteTiming(commute('07:45:00', '08:15:00', 'Sun'), fallBack)).toEqual({ state: 'soon', starts: new Date('2026-11-01T07:45:00-05:00') })
  })
})

it('sortCommutes puts the one in progress first, then soonest', () => {
  const evening = commute('17:00:00', '17:30:00')
  const current = commute('07:45:00', '08:15:00')
  const soon = commute('08:30:00', '09:00:00')
  expect(sortCommutes([evening, soon, current], now)).toEqual([current, soon, evening])
})

it('timingLabel counts down to a commute starting soon', () => {
  expect(timingLabel(commuteTiming(commute('08:30:00', '09:00:00'), now), now)).toBe('In 40 min')
  expect(timingLabel(commuteTiming(commute('07:00:00', '07:30:00'), now), now)).toMatch(/^Tomorrow /)
})

it('timingLabel names the day and time on Boston\'s clock, matching the window shown under it', () => {
  expect(timingLabel(commuteTiming(commute('17:00:00', '17:30:00'), now), now)).toMatch(/^Today 5:00\sPM$/)
  expect(timingLabel(commuteTiming(commute('07:00:00', '07:30:00', 'Sat'), now), now)).toMatch(/^Sat 7:00\sAM$/)
  expect(timingLabel(commuteTiming(commute('07:45:00', '08:15:00'), now), now)).toMatch(/^Now until 8:15\sAM$/)
})

it.each([
  ['Mon,Tue,Wed,Thu,Fri', 'Weekdays'],
  ['Sun,Sat', 'Weekends'],
  ['Mon,Tue,Wed,Thu,Fri,Sat,Sun', 'Every day'],
  ['Fri,Mon,Wed', 'Mon, Wed, Fri'],
])('daysLabel(%s) is %s', (days, expected) => {
  expect(daysLabel(days)).toBe(expected)
})

describe('liveActivityEnd (the iPhone Live Activity shows from 15 min before a commute until it ends)', () => {
  it('shows during the window, until its end', () => {
    expect(liveActivityEnd(commute('07:45:00', '08:15:00'), now)).toEqual(bos(2026, 8, 29, 8, 15))
  })

  it('shows from 15 minutes before the start, ending when the window does', () => {
    expect(liveActivityEnd(commute('08:05:00', '08:35:00'), now)).toEqual(bos(2026, 8, 29, 8, 35))
  })

  it("doesn't show earlier than that, after the window, or on days the commute is off", () => {
    expect(liveActivityEnd(commute('08:06:00', '08:35:00'), now)).toBeUndefined()
    expect(liveActivityEnd(commute('07:00:00', '07:30:00'), now)).toBeUndefined()
    expect(liveActivityEnd(commute('07:45:00', '08:15:00', 'Sat,Sun'), now)).toBeUndefined()
  })

  it('covers a window that starts just after midnight', () => {
    const lateNight = bos(2026, 8, 29, 23, 50)
    expect(liveActivityEnd(commute('00:05:00', '00:35:00', 'Wed'), lateNight)).toEqual(bos(2026, 8, 30, 0, 35))
  })
})

describe('stepNumbers', () => {
  it('numbers the commute form steps as shown, skipping hidden ones', () => {
    expect(stepNumbers([true, true, true])).toEqual([2, 3, 4])
    expect(stepNumbers([false, true, true])).toEqual([undefined, 2, 3]) // one line: no "Which line?"
    expect(stepNumbers([false, false, true])).toEqual([undefined, undefined, 2]) // no stop picked yet
  })
})

describe('getStartedDue', () => {
  it('shows once a day, on up to 3 days, saving the count and the day', () => {
    expect(getStartedDue(null, '2026-10-17')).toBe('1|2026-10-17') // first time ever
    expect(getStartedDue('1|2026-10-17', '2026-10-17')).toBeUndefined() // not again today
    expect(getStartedDue('1|2026-10-17', '2026-10-18')).toBe('2|2026-10-18')
    expect(getStartedDue('2|2026-10-18', '2026-10-21')).toBe('3|2026-10-21') // the days needn't be in a row
    expect(getStartedDue('3|2026-10-21', '2026-10-22')).toBeUndefined() // never a fourth time
  })
})
