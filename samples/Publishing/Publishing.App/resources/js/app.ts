import { createInertiaApp } from '@inertiajs/vue3'
import { echo } from '@inertiajs/vue3/echo'
import './echo'
import { installI18n } from './i18n'

// The @inertiajs/vite plugin resolves ./Pages/<Component>.vue and writes the SSR entry from this call. withApp runs
// before the app mounts (browser) or renders (SSR server): M14 installs laravel-vue-i18n there with the page's lines.
// The layout writes the whole title (page · app name), in the page's language.
// M12: `live` is Inertia's Echo transport for live props (the pages' liveProps subscribe through it).
createInertiaApp({
  title: (title) => title,
  progress: { color: '#4b5563' },
  withApp: (app, { ssr, page }) => installI18n(app, page, ssr),
  live: echo(),
})
