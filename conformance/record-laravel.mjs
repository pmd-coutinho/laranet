// M11 conformance recorder: sends conformance/scenarios.json to a running app and writes what it answered.
// Usage: node record-laravel.mjs http://127.0.0.1:19150 recorded/laravel.json
// No dependencies (Node 22's fetch). Cookies are kept per scenario; redirects are not followed.
import { readFile, writeFile, mkdir } from 'node:fs/promises'
import { dirname, join } from 'node:path'
import { fileURLToPath } from 'node:url'

const here = dirname(fileURLToPath(import.meta.url))
const [base, output] = process.argv.slice(2)
if (!base || !output) {
  console.error('usage: node record-laravel.mjs <base-url> <output.json>')
  process.exit(2)
}
const { scenarios } = JSON.parse(await readFile(join(here, 'scenarios.json'), 'utf8'))

const recorded = []
for (const scenario of scenarios) {
  const jar = new Map()
  const steps = []
  for (const step of scenario.steps) {
    const headers = new Headers()
    if (step.inertia) {
      headers.set('X-Inertia', 'true')
      headers.set('X-Requested-With', 'XMLHttpRequest')
      headers.set('Accept', 'text/html, application/xhtml+xml')
      headers.set('X-Inertia-Version', step.version ?? 'v1')
    } else {
      headers.set('Accept', 'text/html,application/xhtml+xml')
    }
    for (const [name, value] of Object.entries(step.headers ?? {})) headers.set(name, value)
    if (step.referer) headers.set('Referer', base + step.referer)
    if (step.method !== 'GET' && jar.has('XSRF-TOKEN')) headers.set('X-XSRF-TOKEN', decodeURIComponent(jar.get('XSRF-TOKEN')))
    if (jar.size) headers.set('Cookie', [...jar].map(([k, v]) => `${k}=${v}`).join('; '))
    let body
    if (step.json) {
      body = JSON.stringify(step.json)
      headers.set('Content-Type', 'application/json')
    } else if (step.method !== 'GET') {
      body = '{}'
      headers.set('Content-Type', 'application/json')
    }
    // PHP's built-in server (php artisan serve) answers 501 to a QUERY request line, so QUERY is sent as a POST with
    // X-HTTP-Method-Override: QUERY, which Symfony turns back into QUERY before Laravel routes it ($request->method()
    // is 'QUERY' in the routes and the Inertia middleware). LaraNet is sent a real QUERY.
    let method = step.method
    if (method === 'QUERY') {
      method = 'POST'
      headers.set('X-HTTP-Method-Override', 'QUERY')
    }
    const response = await fetch(base + step.path, { method, headers, body, redirect: 'manual' })
    for (const cookie of response.headers.getSetCookie()) {
      const [pair] = cookie.split(';')
      const at = pair.indexOf('=')
      const name = pair.slice(0, at)
      const value = pair.slice(at + 1)
      if (/max-age=0/i.test(cookie) || value === '' || /expires=Thu, 01 Jan 1970/i.test(cookie)) jar.delete(name)
      else jar.set(name, value)
    }
    const recordedHeaders = {}
    for (const name of ['x-inertia', 'x-inertia-version', 'vary', 'location', 'x-inertia-location', 'x-inertia-redirect', 'precognition', 'precognition-success', 'content-type', 'cache-control']) {
      const value = response.headers.get(name)
      if (value !== null) recordedHeaders[name] = value
    }
    // The names of the cookies set (values are encrypted and random), sorted.
    const cookieNames = response.headers.getSetCookie().map((c) => c.slice(0, c.indexOf('='))).sort()
    if (cookieNames.length) recordedHeaders['set-cookie'] = cookieNames.join(', ')
    steps.push({ status: response.status, headers: recordedHeaders, body: await response.text() })
  }
  recorded.push({ name: scenario.name, steps })
}

await mkdir(dirname(output), { recursive: true })
await writeFile(output, JSON.stringify({
  app: 'Laravel',
  recordedAt: new Date().toISOString().slice(0, 10),
  base,
  scenarios: recorded,
}, null, 2) + '\n')
console.log(`recorded ${recorded.reduce((n, s) => n + s.steps.length, 0)} responses to ${output}`)
