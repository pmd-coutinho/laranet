// M12 conformance: the official clients, laravel-echo 2.6.3 with pusher-js 8.6.0 (pinned in samples/Publishing/Publishing.App), against a
// LaraNet app. Prints one JSON line per thing it sees; the C# test drives the server side and checks the lines.
//   node echo-client.mjs <node_modules dir> <port> <key>
import { createRequire } from 'node:module';
import readline from 'node:readline';

const [modules, port, key] = process.argv.slice(2);
const require = createRequire(`${modules}/`);
const Pusher = require('pusher-js');
const { default: Echo } = await import(`${modules}/laravel-echo/dist/echo.js`);

const out = (kind, value = null) => process.stdout.write(JSON.stringify({ kind, value }) + '\n');
setTimeout(() => {
  out('timeout');
  process.exit(2);
}, 30_000);

const connect = (user) =>
  new Echo({
    broadcaster: 'reverb',
    key,
    wsHost: '127.0.0.1',
    wsPort: Number(port),
    forceTLS: false,
    enabledTransports: ['ws'],
    Pusher,
    authorizer: (channel) => ({
      authorize: (socketId, callback) => {
        fetch(`http://127.0.0.1:${port}/broadcasting/auth`, {
          method: 'POST',
          headers: { 'Content-Type': 'application/x-www-form-urlencoded', 'X-Test-User': user },
          body: new URLSearchParams({ socket_id: socketId, channel_name: channel.name }),
        })
          .then(async (response) => (response.ok ? callback(null, await response.json()) : callback(new Error(`HTTP ${response.status}`), null)))
          .catch((error) => callback(error, null));
      },
    }),
  });

const subscribed = (channel) => new Promise((resolve) => channel.subscribed(resolve));

// Connection state changes and socket ids go to the log too (the C# side ignores these kinds): a failure on CI is
// only diagnosable with them, a reconnect for example.
const traced = (name, echo) => {
  echo.connector.pusher.connection.bind('state_change', (states) =>
    out(`state-${name}`, `${states.previous}->${states.current} ${echo.connector.pusher.connection.socket_id ?? ''}`));
  return echo;
};

const ada = traced('ada', connect('ada'));
const expected = new Set(['public', 'private', 'encrypted', 'notification']);
const seen = (kind, value) => {
  out(kind, value);
  expected.delete(kind);
  if (expected.size === 0) finish();
};

const orders = ada.channel('orders').listen('.OrderShipped', (e) => seen('public', e));
const privateOrders = ada.private('orders.1').listen('OrderUpdated', (e) => seen('private', e));
const vault = ada.encryptedPrivate('vault').listen('.Secret', (e) => seen('encrypted', e));
const inbox = ada.private('App.Models.User.7').notification((n) => seen('notification', n));
const adaChat = ada.private('chat');
const room = ada
  .join('room')
  .here((users) => out('here', users))
  .joining((user) => out('joining', user))
  .leaving((user) => out('leaving', user));
await Promise.all([orders, privateOrders, vault, inbox, adaChat, room].map(subscribed));
out('socket', ada.socketId() ? 'ada-connected' : null);

const bob = traced('bob', connect('bob'));
const bobChat = bob.private('chat').listenForWhisper('typing', (e) => out('whisper', e));
const bobRoom = bob.join('room');
await Promise.all([subscribed(bobChat), subscribed(bobRoom)]);
await new Promise((resolve) => {
  bob.private('orders.2').error((error) => {
    out('denied', error?.status ?? error?.type ?? 'error');
    resolve();
  });
});
adaChat.whisper('typing', { name: 'Ada' });
await new Promise((r) => setTimeout(r, 300));
out('ready');

// The C# side broadcasts once it reads "ready"; it may also send "socket" queries on stdin.
readline.createInterface({ input: process.stdin }).on('line', (line) => {
  if (line === 'socket') out('socket-id', ada.socketId());
});

async function finish() {
  bob.leave('room');
  await new Promise((r) => setTimeout(r, 500));
  out('done');
  ada.disconnect();
  bob.disconnect();
  process.exit(0);
}
