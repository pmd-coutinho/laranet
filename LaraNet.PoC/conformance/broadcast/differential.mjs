// M12 differential run: one scripted Pusher-protocol client, played against Laravel Reverb (pinned 1.15.0) and against
// LaraNet, recording every frame, close code and HTTP API answer. Node 22+ only (built-in WebSocket and fetch).
//   node differential.mjs <host:port> <out.json>
// run.sh starts both servers, records both transcripts and diffs them; differences.md explains each difference.
import { createHash, createHmac } from 'node:crypto';
import { writeFileSync } from 'node:fs';

const [target, out] = process.argv.slice(2);
if (!target || !out) {
  console.error('usage: node differential.mjs <host:port> <out.json>');
  process.exit(2);
}
const base = `http://${target}`;
const apps = {
  main: { id: '1001', key: 'test-key', secret: 'test-secret' },
  all: { id: '1002', key: 'all-key', secret: 'all-secret' },
  origin: { id: '1003', key: 'origin-key', secret: 'origin-secret' },
  none: { id: '1004', key: 'none-key', secret: 'none-secret' },
};
const QUIET = 400;
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const hmac = (secret, value) => createHmac('sha256', secret).update(value).digest('hex');

// ------------------------------------------------------------------ transcript

let transcript = [];
let socketIds = [];
const norm = (text) => {
  let result = text;
  socketIds.forEach((id, i) => {
    result = result.split(id).join(`<socket${i + 1}>`);
  });
  // Signatures embed the socket id: a well-formed one is shown as <signed>.
  return result.replace(/("auth\\?":\\?")([a-z-]+):[0-9a-f]{64}/g, '$1$2:<signed>');
};
const log = (who, kind, value) => transcript.push(`${who} ${kind} ${norm(typeof value === 'string' ? value : JSON.stringify(value))}`);

class Client {
  constructor(name, app, headers = {}) {
    this.name = name;
    this.app = app;
    this.headers = headers;
    this.queue = [];
    this.closed = null;
  }

  open(query = '?protocol=7&client=js&version=8.6.0&flash=false') {
    return new Promise((resolve) => {
      this.ws = new WebSocket(`ws://${target}/app/${this.app.key}${query}`, { headers: this.headers });
      this.ws.onmessage = (e) => {
        const text = typeof e.data === 'string' ? e.data : '<binary>';
        if (!this.socketId) {
          try {
            const parsed = JSON.parse(text);
            if (parsed.event === 'pusher:connection_established') {
              this.socketId = JSON.parse(parsed.data).socket_id;
              socketIds.push(this.socketId);
            }
          } catch {}
        }
        log(this.name, '<', text);
      };
      this.ws.onclose = (e) => {
        this.closed = e.code;
        log(this.name, 'closed', String(e.code));
        resolve();
      };
      this.ws.onerror = () => {};
      this.ws.onopen = () => setTimeout(resolve, QUIET);
    });
  }

  send(message) {
    const text = typeof message === 'string' ? message : JSON.stringify(message);
    log(this.name, '>', text);
    this.ws.send(text);
    return sleep(QUIET);
  }

  subscribe(channel, extra = {}) {
    return this.send({ event: 'pusher:subscribe', data: { channel, ...extra } });
  }

  auth(channel, channelData) {
    const signature = hmac(this.app.secret, `${this.socketId}:${channel}${channelData ? ':' + channelData : ''}`);
    return `${this.app.key}:${signature}`;
  }

  close() {
    if (this.ws.readyState === WebSocket.OPEN) this.ws.close(1000);
    return sleep(QUIET);
  }
}

// tamper: a wrong signature. tamperBody: the body is signed (body_md5), then a different body is sent: a server that
// trusted the client's body_md5 instead of hashing what it received would accept it (mutation M5 of the M12 review).
async function api(app, method, path, body, { tamper, tamperBody, omit, timestamp, extra } = {}) {
  const params = { auth_key: app.key, auth_timestamp: String(timestamp ?? Math.floor(Date.now() / 1000)), auth_version: '1.0', ...(extra ?? {}) };
  if (body !== undefined) params.body_md5 = createHash('md5').update(body).digest('hex');
  const sorted = Object.keys(params).sort().map((k) => `${k}=${params[k]}`).join('&');
  params.auth_signature = hmac(app.secret, `${method}\n${path}\n${sorted}`);
  if (tamper) params.auth_signature = 'f'.repeat(64);
  for (const key of omit ?? []) delete params[key];
  const query = new URLSearchParams(params).toString();
  const response = await fetch(`${base}${path}?${query}`, {
    method,
    body: tamperBody ?? body,
    headers: body !== undefined ? { 'content-type': 'application/json' } : {},
  });
  const text = await response.text();
  // Frames the request caused are logged first, whichever arrives first, so both servers' transcripts line up.
  await sleep(QUIET);
  log('http', `${method} ${path}${tamper ? ' (bad signature)' : ''}${tamperBody ? ' (tampered body)' : ''}${omit ? ' (without ' + omit.join(',') + ')' : ''}`, `${response.status} ${response.headers.get('content-type') ?? ''} ${text}`);
  return { status: response.status, text };
}

const trigger = (channel, name, data, socketId) =>
  api(apps.main, 'POST', `/apps/${apps.main.id}/events`, JSON.stringify({ name, data, channel, ...(socketId ? { socket_id: socketId } : {}) }));

// ------------------------------------------------------------------ scenarios

const scenarios = {
  async connect() {
    const a = new Client('a', apps.main);
    await a.open();
    await a.close();
  },
  async unknownApp() {
    const a = new Client('a', { key: 'nope' });
    await a.open();
  },
  async ping() {
    const a = new Client('a', apps.main);
    await a.open();
    await a.send({ event: 'pusher:ping', data: {} });
    await a.send({ event: 'pusher:ping' });
    await a.close();
  },
  async publicChannel() {
    const a = new Client('a', apps.main);
    await a.open();
    await a.subscribe('orders');
    await a.subscribe('orders');
    await trigger('orders', 'OrderShipped', JSON.stringify({ id: 1, url: 'http://x/é', n: 1.5, s: '</script>' }));
    await trigger('orders', 'Skipped', '{}', a.socketId);
    await trigger('orders', 'Plain', 'not json');
    await a.send({ event: 'pusher:unsubscribe', data: { channel: 'orders' } });
    await a.send({ event: 'pusher:unsubscribe', data: { channel: 'never' } });
    await trigger('orders', 'AfterUnsubscribe', '{}');
    await a.close();
  },
  async privateChannel() {
    const a = new Client('a', apps.main);
    await a.open();
    await a.subscribe('private-orders.1');
    await a.subscribe('private-orders.1', { auth: 'test-key:bad' });
    await a.subscribe('private-orders.1', { auth: a.auth('private-orders.2') });
    await a.subscribe('private-orders.1', { auth: a.auth('private-orders.1') });
    await trigger('private-orders.1', 'Updated', '{"ok":true}');
    await a.close();
  },
  async presence() {
    const a = new Client('a', apps.main);
    const b = new Client('b', apps.main);
    await a.open();
    await b.open();
    const dataA = JSON.stringify({ user_id: '1', user_info: { name: 'Ada' } });
    const dataB = JSON.stringify({ user_id: 2, user_info: { name: 'Bob/é' } });
    await a.subscribe('presence-room', { auth: a.auth('presence-room', dataA), channel_data: dataA });
    await b.subscribe('presence-room', { auth: b.auth('presence-room', dataB), channel_data: dataB });
    await api(apps.main, 'GET', `/apps/${apps.main.id}/channels/presence-room/users`);
    await api(apps.main, 'GET', `/apps/${apps.main.id}/channels/presence-room`, undefined, { extra: { info: 'user_count,subscription_count' } });
    await api(apps.main, 'GET', `/apps/${apps.main.id}/channels`, undefined, { extra: { filter_by_prefix: 'presence-', info: 'user_count' } });
    await b.send({ event: 'pusher:unsubscribe', data: { channel: 'presence-room' } });
    await b.subscribe('presence-room', { auth: b.auth('presence-room', dataB), channel_data: dataB });
    await b.close();
    await a.close();
  },
  async presenceWithoutData() {
    const a = new Client('a', apps.main);
    await a.open();
    await a.subscribe('presence-room', { auth: a.auth('presence-room') });
    await a.close();
  },
  async clientEvents() {
    const a = new Client('a', apps.main);
    const b = new Client('b', apps.main);
    await a.open();
    await b.open();
    await a.subscribe('private-chat', { auth: a.auth('private-chat') });
    await b.subscribe('private-chat', { auth: b.auth('private-chat') });
    // A second subscriber on the public channel sees what a whisper there does; a claims a user_id it was never
    // given (channel_data on a public channel is not signed): D5.
    await a.subscribe('public', { channel_data: JSON.stringify({ user_id: 'admin' }) });
    await b.subscribe('public');
    await a.send({ event: 'client-typing', channel: 'private-chat', data: { who: 'a' } });
    await a.send({ event: 'client-typing', channel: 'private-other', data: {} });
    await a.send({ event: 'client-typing', channel: 'public', data: {} });
    await a.send({ event: 'client-typing', channel: 'private-chat', data: '{"raw":1}' });
    await b.close();
    await a.close();
  },
  async malformed() {
    const a = new Client('a', apps.main);
    await a.open();
    await a.send('not json');
    await a.send('[]');
    await a.send('{"event":"pusher:subscribe"}');
    await a.send({ event: 'pusher:subscribe', data: { channel: 'x'.repeat(200) } });
    await a.send({ event: 'pusher:unknown', data: {} });
    await a.send({ event: 'other', data: {} });
    await a.send({ data: {} });
    await a.close();
  },
  async cacheChannel() {
    const a = new Client('a', apps.main);
    const b = new Client('b', apps.main);
    await a.open();
    await a.subscribe('cache-prices');
    await trigger('cache-prices', 'Price', '{"p":1}');
    await b.open();
    await b.subscribe('cache-prices');
    await b.close();
    await a.close();
  },
  async encryptedChannel() {
    const a = new Client('a', apps.main);
    await a.open();
    await a.subscribe('private-encrypted-vault', { auth: a.auth('private-encrypted-vault') });
    await a.close();
  },
  async httpApi() {
    const a = new Client('a', apps.main);
    await a.open();
    await a.subscribe('orders');
    await api(apps.main, 'GET', '/up');
    await api(apps.main, 'GET', `/apps/${apps.main.id}/channels`);
    await api(apps.main, 'GET', `/apps/${apps.main.id}/channels/orders`, undefined, { extra: { info: 'subscription_count' } });
    await api(apps.main, 'GET', `/apps/${apps.main.id}/channels/empty`);
    await api(apps.main, 'GET', `/apps/${apps.main.id}/connections`);
    await api(apps.main, 'GET', `/apps/${apps.main.id}/channels/orders/users`);
    await api(apps.main, 'POST', `/apps/${apps.main.id}/events`, '{"name":"X","data":"{}","channel":"orders"}', { tamper: true });
    await api(apps.main, 'POST', `/apps/${apps.main.id}/events`, '{"name":"X","data":"{}","channel":"orders"}', { tamperBody: '{"name":"Forged","data":"{}","channel":"orders"}' });
    await api(apps.main, 'POST', `/apps/${apps.main.id}/events`, '{"name":"X","data":"{}","channel":"orders"}', { omit: ['auth_signature'] });
    await api(apps.main, 'POST', `/apps/${apps.main.id}/events`, '{"name":"X","data":"{}","channel":"orders"}', { timestamp: 1000 });
    await api(apps.main, 'POST', `/apps/${apps.main.id}/events`, '{"data":"{}"}');
    await api(apps.main, 'POST', `/apps/${apps.main.id}/events`, '{"name":"X","data":"{}","channels":["orders","other"],"info":"subscription_count"}');
    await api(apps.main, 'POST', `/apps/${apps.main.id}/events`, 'not json');
    await api(apps.main, 'POST', `/apps/${apps.main.id}/batch_events`, JSON.stringify({ batch: [{ name: 'B1', data: '{}', channel: 'orders' }, { name: 'B2', data: '{"x":1}', channel: 'orders', info: 'subscription_count' }] }));
    await api(apps.main, 'POST', `/apps/${apps.main.id}/batch_events`, JSON.stringify({ batch: [{ data: '{}' }] }));
    await api(apps.main, 'POST', '/apps/9999/events', '{"name":"X","data":"{}","channel":"orders"}');
    await api(apps.main, 'GET', `/apps/${apps.main.id}/events`);
    await api(apps.main, 'DELETE', `/apps/${apps.main.id}/channels`);
    await a.close();
  },
  async terminate() {
    const a = new Client('a', apps.main);
    await a.open();
    const data = JSON.stringify({ user_id: '42', user_info: {} });
    await a.subscribe('presence-x', { auth: a.auth('presence-x', data), channel_data: data });
    await api(apps.main, 'POST', `/apps/${apps.main.id}/users/42/terminate_connections`, '{}');
    await sleep(QUIET);
  },
  async quotaAndLimits() {
    const a = new Client('a', apps.all);
    const b = new Client('b', apps.all);
    const c = new Client('c', apps.all);
    await a.open();
    await b.open();
    await c.open();
    await a.subscribe('one');
    await a.subscribe('two');
    await a.subscribe('three');
    await a.send({ event: 'client-hi', channel: 'one', data: {} });
    await a.send({ event: 'pusher:ping', data: { pad: 'x'.repeat(300) } });
    await sleep(QUIET);
    await b.close();
  },
  async clientEventsFromAll() {
    const a = new Client('a', apps.all);
    const b = new Client('b', apps.all);
    await a.open();
    await b.open();
    await b.subscribe('open');
    await a.send({ event: 'client-hi', channel: 'open', data: { a: 1 } });
    await b.close();
    await a.close();
  },
  async origins() {
    const none = new Client('none', apps.origin);
    await none.open();
    const wrong = new Client('wrong', apps.origin, { Origin: 'http://evil.test' });
    await wrong.open();
    const right = new Client('right', apps.origin, { Origin: 'http://allowed.test' });
    await right.open();
    for (let i = 0; i < 5; i++) await right.send({ event: 'pusher:ping', data: {} });
    await right.close();
  },
  async rateLimitTerminate() {
    const a = new Client('a', apps.none);
    await a.open();
    await a.subscribe('private-x', { auth: a.auth('private-x') });
    await a.send({ event: 'client-hi', channel: 'private-x', data: {} });
    await a.send({ event: 'pusher:ping', data: {} });
    await sleep(QUIET);
  },
};

// SCENARIOS=a,b runs only those (the mutation self-test does).
const only = process.env.SCENARIOS ? process.env.SCENARIOS.split(',') : null;
const results = {};
for (const [name, run] of Object.entries(scenarios)) {
  if (only && !only.includes(name)) continue;
  transcript = [];
  socketIds = [];
  try {
    await run();
  } catch (error) {
    log('runner', 'error', String(error));
  }
  results[name] = transcript;
  process.stdout.write(`${name}: ${transcript.length} lines\n`);
}
writeFileSync(out, JSON.stringify(results, null, 2) + '\n');
