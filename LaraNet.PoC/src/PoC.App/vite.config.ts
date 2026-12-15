import inertia from '@inertiajs/vite'
import vue from '@vitejs/plugin-vue'
import laravel from 'laravel-vite-plugin'
import { defineConfig } from 'vite'

// M11: the Vue pages under /inertia. `vite build` writes public/build (with the manifest where LaraNet's Vite reads
// it, .vite/manifest.json); `vite build --ssr` writes bootstrap/ssr/app.js, the SSR server (`node bootstrap/ssr/app.js`).
export default defineConfig(({ isSsrBuild }) => ({
  plugins: [
    laravel({
      input: ['resources/js/app.ts'],
      refresh: ['Views/**/*.blade.html'],
    }),
    inertia(),
    vue(),
  ],
  build: {
    manifest: isSsrBuild ? false : '.vite/manifest.json',
  },
}))
