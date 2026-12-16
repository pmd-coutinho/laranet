import { configureEcho } from '@laravel/echo-vue'
import type { ChannelAuthorizationCallback } from 'pusher-js'

// M12: Echo against the app's own websocket server (LaraNet's Reverb-compatible server runs in the app process, on
// the page's host and port). The key is public; VITE_REVERB_APP_KEY overrides it at build time, as in Laravel's
// resources/js/echo.js.
//
// The channel authorization request carries the XSRF-TOKEN cookie, read at each request: an Inertia sign-in does
// not reload the page, so a token read once at start-up would be stale. (Echo's documented `authorizer` option.)
function xsrfToken(): string {
  const cookie = document.cookie.split('; ').find((c) => c.startsWith('XSRF-TOKEN='))
  return cookie ? decodeURIComponent(cookie.slice('XSRF-TOKEN='.length)) : ''
}

if (typeof window !== 'undefined') {
  const secure = window.location.protocol === 'https:'
  const port = Number(window.location.port || (secure ? 443 : 80))
  configureEcho({
    broadcaster: 'reverb',
    key: import.meta.env.VITE_REVERB_APP_KEY ?? 'laranet-key',
    wsHost: window.location.hostname,
    wsPort: port,
    wssPort: port,
    forceTLS: secure,
    enabledTransports: ['ws', 'wss'],
    authorizer: (channel: { name: string }) => ({
      authorize: (socketId: string, callback: ChannelAuthorizationCallback) => {
        fetch('/broadcasting/auth', {
          method: 'POST',
          credentials: 'same-origin',
          headers: { 'Content-Type': 'application/json', Accept: 'application/json', 'X-XSRF-TOKEN': xsrfToken() },
          body: JSON.stringify({ socket_id: socketId, channel_name: channel.name }),
        })
          .then(async (response) => {
            if (!response.ok) throw new Error(`Channel authorization failed with ${response.status}`)
            callback(null, (await response.json()) as { auth: string })
          })
          .catch((error: Error) => callback(error, null))
      },
    }),
  })
}
