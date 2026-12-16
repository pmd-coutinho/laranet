// M14: laravel-vue-i18n on LaraNet's shared lines. The pages call trans(), wTrans(), transChoice() and wTransChoice()
// from here; the key is typed as a TranslationKey, the generated union of the fallback locale's keys in the shared
// groups, so a key with no line fails vue-tsc as LN111 fails a Blade view. The package's $t and $tChoice work in
// templates too, but it declares them (ComponentCustomProperties) with a string key, which an augmentation cannot
// narrow, so vue-tsc does not check their keys: the pages use the functions here (InertiaTranslationsM14Tests checks).
//
// The lines come from the page, not from the Vite build: the `translations` shared prop (InertiaTranslations on the
// server) carries the request locale's lines, once per locale and content version. They are installed before the app
// mounts or renders, so an SSR page hydrates in its own language with no English in between.
import type { Page } from '@inertiajs/core'
import { router, usePage } from '@inertiajs/vue3'
import {
  I18n,
  i18nVue,
  isLoaded as packageIsLoaded,
  getActiveLanguage as packageGetActiveLanguage,
  currentLocale,
} from 'laravel-vue-i18n'
import { computed, getCurrentInstance, inject, watch, type App, type ComputedRef } from 'vue'
import type { InertiaTranslations, TranslationKey } from '../types/inertia.generated'
import { patchI18n, type Replacements } from './laravel'

export type { TranslationKey }
export { currentLocale }

// Per locale: the lines for laravel-vue-i18n (the locale's own merged with the fallback's), the keys the locale has
// itself, for the plural rule of a key that came from the fallback locale, and the lines' content version.
const lines = new Map<string, Record<string, string>>()
const ownKeys = new Map<string, Set<string>>()
const fallbackLocales = new Map<string, string>()
const versions = new Map<string, string>()

/** Keeps the lines of a locale; true when they are new or a new version (a deploy changed the line files). */
function remember(translations: InertiaTranslations | undefined): boolean {
  if (!translations || versions.get(translations.locale) === translations.version) return false
  lines.set(translations.locale, { ...translations.fallback, ...translations.lines })
  ownKeys.set(translations.locale, new Set(Object.keys(translations.lines)))
  fallbackLocales.set(translations.locale, translations.fallbackLocale)
  versions.set(translations.locale, translations.version)
  // laravel-vue-i18n keeps every loaded language in a static list (one per process on the SSR server): drop the old
  // version so the next loadLanguage resolves the new lines.
  const loaded = I18n.loaded.findIndex((row) => row.lang === translations.locale)
  if (loaded !== -1) I18n.loaded.splice(loaded, 1)
  return true
}

patchI18n(I18n, computed, (lang, key) =>
  ownKeys.get(lang)?.has(key) === false ? (fallbackLocales.get(lang) ?? lang) : lang)

// A locale the page has not shared yet (loadLanguageAsync('pt') on an English page) is fetched from the server.
function resolve(lang: string): Record<string, string> | Promise<{ default: Record<string, string> }> {
  const known = lines.get(lang)
  if (known) return known
  // The package also asks for `php_{lang}` (its Vite plugin's PHP lines) on the SSR server; LaraNet has none, and
  // the SSR server only renders the locale its page brought.
  if (lang.startsWith('php_') || typeof window === 'undefined') return {}
  return fetch(`/inertia/translations/${encodeURIComponent(lang)}`, { headers: { Accept: 'application/json' } })
    .then((response) => (response.ok ? (response.json() as Promise<InertiaTranslations>) : undefined))
    .then((translations) => {
      remember(translations)
      return { default: lines.get(lang) ?? {} }
    })
}

/**
 * Installs laravel-vue-i18n on the app with the page's locale and lines (createInertiaApp's withApp). On the SSR
 * server each render gets its own I18n instance, so concurrent renders in different locales do not share state; in
 * the browser the instance is shared, and it follows the page's locale after each Inertia visit.
 */
export function installI18n(app: App, page: Page, ssr: boolean): void {
  const props = page.props as unknown as { locale: string; translations?: InertiaTranslations }
  remember(props.translations)
  app.use(i18nVue, { lang: props.locale, fallbackLang: props.translations?.fallbackLocale ?? 'en', resolve, shared: !ssr })
  if (ssr) return
  const shared = I18n.getSharedInstance()
  // Apply the lines synchronously before the first render: the instance's own first load is asynchronous.
  shared.loadLanguage(props.locale)

  // Back and Forward restore a page from history with the props it had, which after a language switch are in the old
  // language. The language is client state, as in laravel-vue-i18n, which never changes it on a history restore: so
  // the restore keeps the current language (no flash of the old one), and when the restored page's locale differs the
  // page reloads its props from the server, in the current language. `restoring` spans the restore: set by popstate
  // (and by a Back into this document, which Inertia restores from history state), cleared by its navigate event.
  let restoring = (performance.getEntriesByType?.('navigation')[0] as PerformanceNavigationTiming | undefined)?.type === 'back_forward'
  window.addEventListener('popstate', () => { restoring = true })
  router.on('start', () => { restoring = false })
  router.on('navigate', (event) => {
    const history = event.detail.type === 'history'
    restoring = false
    const locale = (event.detail.page.props as { locale?: string }).locale
    if (history && locale && locale !== shared.getActiveLanguage()) router.reload()
  })

  // A visit that changes the locale (the language switch) brings that locale's lines in the same response, so
  // switching happens before the new page renders; so does a new version of the lines after a deploy.
  const current = usePage()
  watch(
    // The page is set when the app mounts; until then its props are undefined.
    () => [current.props?.locale, current.props?.translations] as const,
    ([locale, translations]) => {
      if (restoring) return
      const changed = remember(translations as InertiaTranslations | undefined)
      if (locale && (changed || locale !== shared.getActiveLanguage())) shared.loadLanguage(locale as string)
    },
    { flush: 'sync' },
  )
}

// In a component, the app's instance (one per SSR render); elsewhere the shared one.
function instance(): I18n {
  const own = getCurrentInstance() ? inject<I18n | null>('i18n', null) : null
  return own ?? I18n.getSharedInstance()
}

/** The line of `key`, with its replacements (`trans` in laravel-vue-i18n, `__` on the server). */
export function trans(key: TranslationKey, replacements: Replacements = {}): string {
  return instance().trans(key, replacements as Record<string, string>)
}

/** `trans`, kept up to date when the locale changes. */
export function wTrans(key: TranslationKey, replacements: Replacements = {}): ComputedRef<string> {
  return instance().wTrans(key, replacements as Record<string, string>)
}

/** The pluralized line of `key` for `number` (`transChoice`, `trans_choice` on the server). */
export function transChoice(key: TranslationKey, number: number, replacements: Replacements = {}): string {
  return instance().transChoice(key, number, replacements as Record<string, string>)
}

/** `transChoice`, kept up to date when the locale changes. */
export function wTransChoice(key: TranslationKey, number: number, replacements: Replacements = {}): ComputedRef<string> {
  return instance().wTransChoice(key, number, replacements as Record<string, string>)
}

export const trans_choice = transChoice

/** Switches the client's lines to `lang`, fetching them when no page has shared them yet. */
export function loadLanguageAsync(lang: string): Promise<string | void> {
  return I18n.getSharedInstance().loadLanguageAsync(lang)
}

export function isLoaded(lang?: string): boolean {
  return packageIsLoaded(lang)
}

export function getActiveLanguage(): string {
  return packageGetActiveLanguage()
}

/**
 * Switches the request locale on the server (session), then re-renders the current page in it through Inertia. The
 * prefetch cache is flushed: a page prefetched before the switch holds the old language and its lines.
 */
export function switchLocale(locale: string): void {
  router.post('/inertia/locale', { locale }, { preserveScroll: true, onSuccess: () => router.flushAll() })
}
