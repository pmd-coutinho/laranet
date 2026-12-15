import { createInertiaApp } from '@inertiajs/vue3'

// The @inertiajs/vite plugin resolves ./Pages/<Component>.vue and writes the SSR entry from this call.
createInertiaApp({
  title: (title) => (title && title !== 'LaraNet Publishing' ? `${title} · LaraNet Publishing` : 'LaraNet Publishing'),
  progress: { color: '#4b5563' },
})
