// node --test ".github/scripts/*.test.mjs" (CI runs it). A fake App Store Connect; no key or network needed.
import assert from 'node:assert/strict'
import { test } from 'node:test'
import { submitForReview } from './app-store-submit.mjs'

// Answers like App Store Connect for an app whose last version said "every 10 seconds".
function fakeApi({ existingVersion = false, draftSubmission = false, buildState = 'VALID' } = {}) {
  const calls = []
  const api = async (method, path, body) => {
    const route = `${method} ${path.split('?')[0]}`
    calls.push({ route, body })
    if (route === 'GET /v1/apps') return { data: [{ id: 'app1' }] }
    if (route === 'GET /v1/builds') return { data: buildState ? [{ id: 'build13', attributes: { processingState: buildState } }] : [] }
    if (route === 'GET /v1/apps/app1/appStoreVersions') return { data: existingVersion ? [{ id: 'v15' }] : [] }
    if (route === 'POST /v1/appStoreVersions') return { data: { id: 'v15' } }
    if (route === 'GET /v1/appStoreVersions/v15/appStoreVersionLocalizations') {
      return { data: [{ id: 'loc1', attributes: { locale: 'en-US', description: 'Counting down and refreshing every 10 seconds.' } }] }
    }
    if (route === 'GET /v1/reviewSubmissions') return { data: draftSubmission ? [{ id: 'sub0' }] : [] }
    if (route === 'POST /v1/reviewSubmissions') return { data: { id: 'sub1' } }
    if (route.startsWith('GET /v1/reviewSubmissions/') && route.endsWith('/items')) return { data: draftSubmission ? [{ id: 'item0' }] : [] }
    if (route === 'GET /v1/appStoreVersions/v15') return { data: { attributes: { appStoreState: 'WAITING_FOR_REVIEW' } } }
    return undefined
  }
  return { api, calls }
}

const submit = (api) => submitForReview({ api, bundleId: 'com.longledev.nexttrain', version: '1.5', buildNumber: '13', whatsNew: 'Faster.' })

test('a new version gets the build, What\'s New, the 30-second description, and is submitted for review', async () => {
  const { api, calls } = fakeApi()

  const result = await submit(api)

  assert.equal(result.review, 'WAITING_FOR_REVIEW')
  assert.deepEqual(result.fixed, ['en-US: "every 10 seconds" → "every 30 seconds"'])
  const body = (route) => calls.find((c) => c.route === route)?.body
  assert.equal(body('POST /v1/appStoreVersions').data.attributes.versionString, '1.5')
  assert.deepEqual(body('PATCH /v1/appStoreVersions/v15/relationships/build'), { data: { type: 'builds', id: 'build13' } })
  assert.deepEqual(body('PATCH /v1/appStoreVersionLocalizations/loc1').data.attributes, {
    whatsNew: 'Faster.',
    description: 'Counting down and refreshing every 30 seconds.',
  })
  assert.equal(body('POST /v1/reviewSubmissionItems').data.relationships.appStoreVersion.data.id, 'v15')
  assert.deepEqual(body('PATCH /v1/reviewSubmissions/sub1').data.attributes, { submitted: true })
})

test('a run again reuses the version and the draft submission instead of making new ones', async () => {
  const { api, calls } = fakeApi({ existingVersion: true, draftSubmission: true })

  await submit(api)

  const routes = calls.map((c) => c.route)
  assert.ok(!routes.includes('POST /v1/appStoreVersions'))
  assert.ok(!routes.includes('POST /v1/reviewSubmissions'))
  assert.ok(!routes.includes('POST /v1/reviewSubmissionItems'))
  assert.ok(routes.includes('PATCH /v1/reviewSubmissions/sub0'))
})

test('a build Apple hasn\'t finished processing is never submitted', async () => {
  const { api, calls } = fakeApi({ buildState: 'PROCESSING' })

  await assert.rejects(submit(api), /Build 13 of version 1.5 isn't ready in App Store Connect \(PROCESSING\)/)
  assert.ok(!calls.some((c) => c.route.startsWith('PATCH')))
})
