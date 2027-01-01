// Submits a TestFlight build for App Store review through the App Store Connect API (Node 24, no dependencies):
//   1. finds the App Store version, or creates it (Apple copies the last version's listing into it),
//   2. attaches the build,
//   3. sets What's New and fixes listing text that went stale,
//   4. submits it for review.
// Run by .github/workflows/app-store.yml, which sets ASC_KEY_ID, ASC_ISSUER_ID, ASC_KEY_PATH, BUNDLE_ID, VERSION,
// BUILD_NUMBER, and WHATS_NEW.
import { appendFileSync, readFileSync } from 'node:fs'
import { pathToFileURL } from 'node:url'
import { client } from './testflight-testers.mjs'

// Description text the app outgrew: since 1.5 it refreshes every 30 seconds.
export const FIXES = [['every 10 seconds', 'every 30 seconds']]

/** `api(method, path, body)` calls App Store Connect. Returns the text fixes made and the version's review state. */
export async function submitForReview({ api, bundleId, version, buildNumber, whatsNew }) {
  const app = (await api('GET', `/v1/apps?filter[bundleId]=${encodeURIComponent(bundleId)}`)).data[0]
  if (!app) throw new Error(`No app with bundle ID ${bundleId} in App Store Connect`)

  const build = (await api('GET', `/v1/builds?filter[app]=${app.id}&filter[version]=${buildNumber}&filter[preReleaseVersion.version]=${version}&fields[builds]=processingState`)).data[0]
  const state = build?.attributes.processingState
  if (state !== 'VALID') throw new Error(`Build ${buildNumber} of version ${version} isn't ready in App Store Connect (${state ?? 'not found'})`)

  const rel = (type, id) => ({ data: { type, id } })
  let appVersion = (await api('GET', `/v1/apps/${app.id}/appStoreVersions?filter[versionString]=${version}&filter[platform]=IOS`)).data[0]
  appVersion ??= (await api('POST', '/v1/appStoreVersions', {
    data: { type: 'appStoreVersions', attributes: { platform: 'IOS', versionString: version }, relationships: { app: rel('apps', app.id) } },
  })).data
  await api('PATCH', `/v1/appStoreVersions/${appVersion.id}/relationships/build`, rel('builds', build.id))

  const fixed = []
  for (const l of (await api('GET', `/v1/appStoreVersions/${appVersion.id}/appStoreVersionLocalizations`)).data) {
    let description = l.attributes.description ?? ''
    for (const [from, to] of FIXES) {
      if (!description.includes(from)) continue
      description = description.replaceAll(from, to)
      fixed.push(`${l.attributes.locale}: "${from}" → "${to}"`)
    }
    const attributes = { whatsNew, ...(description !== (l.attributes.description ?? '') && { description }) }
    await api('PATCH', `/v1/appStoreVersionLocalizations/${l.id}`, { data: { type: 'appStoreVersionLocalizations', id: l.id, attributes } })
  }

  // Apple allows one open review submission per app: reuse a draft an earlier run left.
  let submission = (await api('GET', `/v1/reviewSubmissions?filter[app]=${app.id}&filter[platform]=IOS&filter[state]=READY_FOR_REVIEW`)).data[0]
  submission ??= (await api('POST', '/v1/reviewSubmissions', {
    data: { type: 'reviewSubmissions', attributes: { platform: 'IOS' }, relationships: { app: rel('apps', app.id) } },
  })).data
  if (!(await api('GET', `/v1/reviewSubmissions/${submission.id}/items`)).data.length) {
    await api('POST', '/v1/reviewSubmissionItems', {
      data: { type: 'reviewSubmissionItems', relationships: { reviewSubmission: rel('reviewSubmissions', submission.id), appStoreVersion: rel('appStoreVersions', appVersion.id) } },
    })
  }
  await api('PATCH', `/v1/reviewSubmissions/${submission.id}`, { data: { type: 'reviewSubmissions', id: submission.id, attributes: { submitted: true } } })

  const review = (await api('GET', `/v1/appStoreVersions/${appVersion.id}?fields[appStoreVersions]=appStoreState`)).data.attributes.appStoreState
  return { fixed, review }
}

async function main() {
  const { ASC_KEY_ID, ASC_ISSUER_ID, ASC_KEY_PATH, BUNDLE_ID, VERSION = '', BUILD_NUMBER = '', WHATS_NEW = '', GITHUB_STEP_SUMMARY } = process.env
  if (!/^\d+(\.\d+){1,2}$/.test(VERSION)) throw new Error(`The version must look like 1.5, not "${VERSION}"`)
  if (!/^\d+$/.test(BUILD_NUMBER)) throw new Error(`The build number must be digits, not "${BUILD_NUMBER}"`)
  if (!WHATS_NEW.trim()) throw new Error("What's New can't be empty: Apple requires it for an update")
  const { fixed, review } = await submitForReview({
    api: client(ASC_KEY_ID, ASC_ISSUER_ID, readFileSync(ASC_KEY_PATH, 'utf8')),
    bundleId: BUNDLE_ID,
    version: VERSION,
    buildNumber: BUILD_NUMBER,
    whatsNew: WHATS_NEW.trim(),
  })
  const summary = `Version ${VERSION} (build ${BUILD_NUMBER}) submitted for App Store review: ${review}.` +
    (fixed.length ? ` Description fixed: ${fixed.join('; ')}.` : ' No description text needed fixing.')
  console.log(summary)
  if (GITHUB_STEP_SUMMARY) appendFileSync(GITHUB_STEP_SUMMARY, `${summary}\n`)
}

if (import.meta.url === pathToFileURL(process.argv[1] ?? '').href) await main()
