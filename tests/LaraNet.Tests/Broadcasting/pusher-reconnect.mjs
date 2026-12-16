// MIN-3 of the M12 review: pusher-js 8.6.0 (pinned in samples/Publishing/Publishing.App) against an app whose rate limit terminates the
// connection. pusher-js gives up for good on a close code of 4300 or more; LaraNet must close with one it retries.
//   node pusher-reconnect.mjs <node_modules dir> <port> <key>
// Prints one JSON line: {"reconnected":bool,"states":[...],"errors":[...]}.
import { createRequire } from 'node:module';

const [modules, port, key] = process.argv.slice(2);
const require = createRequire(`${modules}/`);
const Pusher = require('pusher-js');

const states = [];
const errors = [];
let connects = 0;
const pusher = new Pusher(key, {
  cluster: '',
  wsHost: '127.0.0.1',
  wsPort: Number(port),
  forceTLS: false,
  enabledTransports: ['ws'],
  disableStats: true,
});
const finish = (reconnected) => {
  process.stdout.write(JSON.stringify({ reconnected, states, errors }) + '\n');
  pusher.disconnect();
  process.exit(0);
};
pusher.connection.bind('state_change', ({ current }) => states.push(current));
pusher.connection.bind('error', (error) => errors.push(error?.data?.code ?? error?.error?.data?.code ?? null));
pusher.connection.bind('connected', () => {
  connects++;
  if (connects === 1) {
    // Three messages over a limit of two: the third is answered with 4301 and the connection is closed.
    for (let i = 0; i < 3; i++) pusher.send_event('pusher:ping', {});
  } else {
    finish(true);
  }
});
setTimeout(() => finish(false), 15_000);
