// M14: runs translation cases through laravel-vue-i18n 2.9.0 with LaraNet's rules installed (patchI18n), the code
// the Vue pages run. InertiaTranslationsM14Tests copies this file and resources/js/i18n/laravel.ts to a temporary
// folder beside the app's node_modules and runs it with `node --experimental-strip-types`.
//
// stdin: { sets: { name: { locale, fallbackLocale, lines, fallback } }, cases: [{ id, set, kind, key, number?, replace }] }
// stdout: { id: text }
import { readFileSync } from 'node:fs'
import { I18n } from 'laravel-vue-i18n'
import { computed } from 'vue'
import { patchI18n, type Replacements } from './laravel.ts'

interface Translations { locale: string; fallbackLocale: string; lines: Record<string, string>; fallback: Record<string, string> }
interface Case { id: string; set: string; kind: 'trans' | 'choice'; key: string; number?: number; replace: Array<[string, unknown]> }

const input = JSON.parse(readFileSync(0, 'utf8')) as { sets: Record<string, Translations>; cases: Case[] }

let current: Translations | null = null
patchI18n(I18n, computed, (lang, key) =>
  current && current.locale === lang && !(key in current.lines) ? current.fallbackLocale : lang)

const out: Record<string, string> = {}
const instances = new Map<string, InstanceType<typeof I18n>>()
for (const c of input.cases) {
  const set = input.sets[c.set]
  current = set
  let i18n = instances.get(c.set)
  if (!i18n) {
    // The loaded languages are static in the package; each set is its own catalog here.
    I18n.loaded = []
    i18n = new I18n({ lang: set.locale, fallbackLang: set.fallbackLocale, resolve: () => ({ ...set.fallback, ...set.lines }) })
    instances.set(c.set, i18n)
  }
  const replace = Object.fromEntries(c.replace) as Replacements
  out[c.id] = c.kind === 'choice'
    ? i18n.transChoice(c.key, c.number!, replace as Record<string, string>)
    : i18n.trans(c.key, replace as Record<string, string>)
}
process.stdout.write(JSON.stringify(out))
