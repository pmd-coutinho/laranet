import { expect, test as base, type Browser, type Page } from '@playwright/test';

// M12: the PoC app's /inertia/live page in two (or three) browsers at once. The app runs its websocket server in
// process; Echo (laravel-echo 2.6.3 + pusher-js 8.6.0, @laravel/echo-vue 2.6.3) connects to it, and Inertia's Echo
// transport keeps the page's live props current.

export const ssr = process.env.LARANET_INERTIA_SSR === '1';

/** Fails a test on an uncaught page error, a console error or a hydration mismatch (as the M11 suite does). */
const test = base.extend<{ errors: string[] }>({
  errors: [async ({ browser }, use) => {
    const errors: string[] = [];
    await use(errors);
    // Every context a test opened is closed, so no reader stays in the presence channel for the next test.
    await Promise.all(browser.contexts().map((context) => context.close()));
    expect(errors, 'page errors, console errors or hydration mismatches').toEqual([]);
  }, { auto: true }],
});

/** Waits until Vue has mounted (or hydrated the server-rendered page), so clicks reach the Vue handlers. */
async function mounted(page: Page) {
  await page.waitForFunction(() => Boolean((document.querySelector('#app') as { __vue_app__?: unknown } | null)?.__vue_app__));
}

async function open(browser: Browser, errors: string[], email?: string): Promise<Page> {
  const context = await browser.newContext();
  const page = await context.newPage();
  page.on('pageerror', (e) => errors.push(`pageerror: ${e.message}`));
  page.on('console', (m) => {
    if (m.type() === 'error' && !m.text().startsWith('Failed to load resource')) errors.push(`console.error: ${m.text()}`);
    if (/hydration/i.test(m.text())) errors.push(`hydration: ${m.text()}`);
  });
  if (email) {
    await page.goto('/inertia/login');
    await mounted(page);
    await page.getByLabel('Email').fill(email);
    await page.getByLabel('Password').fill('password');
    await page.getByRole('button', { name: 'Sign in' }).click();
    await expect(page.locator('nav .user')).toBeVisible();
  }
  return page;
}

/** Resolves once the page's websocket confirms the subscription to `channel` (register before the page opens). */
function subscribed(page: Page, channel: string) {
  return new Promise<void>((resolve) => {
    page.on('websocket', (socket) => socket.on('framereceived', ({ payload }) => {
      if (typeof payload === 'string' && payload.includes('subscription_succeeded') && payload.includes(`"channel":"${channel}"`)) resolve();
    }));
  });
}

/** Partial reloads (X-Inertia-Partial-Data) the page makes, by prop list. */
function partialReloads(page: Page) {
  const reloads: string[] = [];
  page.on('request', (r) => {
    const only = r.headers()['x-inertia-partial-data'];
    if (only) reloads.push(only);
  });
  return reloads;
}

/** The XSRF-TOKEN cookie, as Echo's authorizer in resources/js/echo.ts sends it. */
async function authorize(page: Page, channel: string, csrf = true) {
  return page.evaluate(async ({ channel, csrf }) => {
    const cookie = document.cookie.split('; ').find((c) => c.startsWith('XSRF-TOKEN='));
    const headers: Record<string, string> = { 'Content-Type': 'application/json', Accept: 'application/json' };
    if (csrf && cookie) headers['X-XSRF-TOKEN'] = decodeURIComponent(cookie.slice('XSRF-TOKEN='.length));
    const response = await fetch('/broadcasting/auth', {
      method: 'POST', credentials: 'same-origin', headers,
      body: JSON.stringify({ socket_id: '1234.5678', channel_name: channel }),
    });
    return { status: response.status, body: await response.text() };
  }, { channel, csrf });
}

test('a post published in one browser appears on the live page of another, from the broadcast alone', async ({ browser, errors }) => {
  const reader = await open(browser, errors);
  const reloads = partialReloads(reader);
  const listening = subscribed(reader, 'posts');
  await reader.goto('/inertia/live');
  await expect(reader.locator('ul.latest > li')).toHaveCount(5);
  await listening;
  const documents: string[] = [];
  reader.on('request', (r) => { if (r.resourceType() === 'document') documents.push(r.url()); });

  const author = await open(browser, errors, 'ada@laranet.dev');
  await author.goto('/inertia/posts/create');
  await mounted(author);
  await author.getByLabel('Slug').fill('live-news');
  await author.getByLabel('Title').fill('Live News');
  await author.getByLabel('Body').fill('Published while someone was watching.');
  await author.getByRole('button', { name: 'Create draft' }).click();
  await expect(author).toHaveURL(/\/inertia\/posts\/live-news\/edit$/);
  await author.getByRole('button', { name: 'Publish' }).click();
  await expect(author).toHaveURL(/\/inertia\/posts$/);

  // The event carried __inertia.props.latest: the reader's page changed without a request of its own.
  await expect(reader.locator('ul.latest > li').first()).toHaveText('Live News by Ada Lovelace');
  await expect(reader.locator('ul.latest > li')).toHaveCount(5);
  expect(reloads.filter((only) => only.includes('latest'))).toEqual([]);
  expect(documents).toEqual([]);
});

test('saving a draft reloads the drafts prop on the author\'s live page in another tab', async ({ browser, errors }) => {
  const live = await open(browser, errors, 'grace@laranet.dev');
  const reloads = partialReloads(live);
  const listening = subscribed(live, 'private-drafts.2');
  await live.goto('/inertia/live');
  await expect(live.locator('ul.drafts')).toContainText('Draft Roadmap');
  await listening;

  const editor = await live.context().newPage();
  await editor.goto('/inertia/posts/draft-roadmap/edit');
  await mounted(editor);
  await editor.getByLabel('Title').fill('Draft Roadmap, revised');
  await editor.getByRole('button', { name: 'Save draft' }).click();
  await expect(editor.locator('.flash')).toHaveText('Draft saved.');

  // DraftSaved has no props in it, so Inertia reloads the prop (only: drafts) and the list shows the new title.
  await expect(live.locator('ul.drafts')).toContainText('Draft Roadmap, revised');
  expect(reloads).toContain('drafts');
});

test('the editor of a draft sees a save made in another tab and can load it', async ({ browser, errors }) => {
  const first = await open(browser, errors, 'ada@laranet.dev');
  const listening = subscribed(first, 'private-drafts.1');
  await first.goto('/inertia/posts/draft-welcome/edit');
  await mounted(first);
  await listening;
  await first.getByLabel('Body').fill('Typed in the first tab, not saved.');

  const second = await first.context().newPage();
  const secondListening = subscribed(second, 'private-drafts.1');
  const secondReloads = partialReloads(second);
  await second.goto('/inertia/posts/draft-welcome/edit');
  await mounted(second);
  await secondListening;
  await second.getByLabel('Title').fill('Draft Welcome, from the second tab');
  const put = second.waitForRequest((r) => r.method() === 'PUT' && r.url().endsWith('/inertia/posts/draft-welcome'));
  await second.getByRole('button', { name: 'Save draft' }).click();
  await expect(second.locator('.flash')).toHaveText('Draft saved.');

  // The first tab reloaded its live `post` prop; what was typed there is kept until the author chooses.
  await expect(first.locator('.changed')).toBeVisible();

  // The tab that saved is skipped (toOthers): Inertia sent Echo's socket id with the save, and that tab never
  // reloaded `post`, though the broadcast has reached the first tab (and the second listens on the same channel).
  // Hiding `.changed` alone could not tell: the saving tab ends with the saved values either way (MIN-6).
  expect((await put).headers()['x-socket-id']).toMatch(/^\d+\.\d+$/);
  await second.waitForTimeout(500);
  expect(secondReloads, 'the saving tab must not reload the post it just saved').not.toContain('post');
  await expect(second.locator('.changed')).toHaveCount(0);
  await expect(first.getByLabel('Body')).toHaveValue('Typed in the first tab, not saved.');
  await first.getByRole('button', { name: 'Load the saved version' }).click();
  await expect(first.getByLabel('Title')).toHaveValue('Draft Welcome, from the second tab');
  await expect(first.locator('.changed')).toHaveCount(0);
});

test('presence: signed-in readers see each other arrive and leave', async ({ browser, errors }) => {
  const ada = await open(browser, errors, 'ada@laranet.dev');
  await ada.goto('/inertia/live');
  await expect(ada.locator('ul.readers')).toHaveAttribute('data-status', 'connected');
  await expect(ada.locator('ul.readers > li')).toHaveText(['Ada Lovelace']);

  const grace = await open(browser, errors, 'grace@laranet.dev');
  await grace.goto('/inertia/live');
  await expect(grace.locator('ul.readers > li')).toHaveText(['Ada Lovelace', 'Grace Hopper']);
  await expect(ada.locator('ul.readers > li')).toHaveText(['Ada Lovelace', 'Grace Hopper']);

  await grace.context().close();
  await expect(ada.locator('ul.readers > li')).toHaveText(['Ada Lovelace']);
});

test('private and presence channels refuse users the rules do not allow', async ({ browser, errors }) => {
  const grace = await open(browser, errors, 'grace@laranet.dev');
  await grace.goto('/inertia/live');

  // Grace (author 2) may hear about her own drafts, not Ada's.
  expect((await authorize(grace, 'private-drafts.1')).status).toBe(403);
  const own = await authorize(grace, 'private-drafts.2');
  expect(own.status).toBe(200);
  expect(JSON.parse(own.body).auth).toMatch(/^laranet-key:[0-9a-f]{64}$/);
  const presence = await authorize(grace, 'presence-posts.live');
  expect(JSON.parse(JSON.parse(presence.body).channel_data)).toEqual({ user_id: '2', user_info: { id: 2, name: 'Grace Hopper' } });
  // /broadcasting/auth is in the web group: no CSRF token, no authorization.
  expect((await authorize(grace, 'private-drafts.2', false)).status).toBe(419);

  // An expired session (here: its cookie is gone) fails the CSRF check first: 419, Laravel's "page expired".
  const cookies = await grace.context().cookies();
  await grace.context().clearCookies();
  await grace.context().addCookies(cookies.filter((c) => c.name !== 'laranet_session'));
  expect((await authorize(grace, 'private-drafts.2')).status).toBe(419);

  // A guest gets 403 for any private or presence channel, and sees no presence list.
  const guest = await open(browser, errors);
  await guest.goto('/inertia/live');
  await expect(guest.locator('ul.latest > li')).toHaveCount(5);
  await expect(guest.locator('ul.readers')).toHaveCount(0);
  expect((await authorize(guest, 'presence-posts.live')).status).toBe(403);
  expect((await authorize(guest, 'private-drafts.1')).status).toBe(403);

  // A forged signature is refused by the websocket server itself.
  const refused = await guest.evaluate(() => new Promise<string>((resolve) => {
    const socket = new WebSocket(`ws://${location.host}/app/laranet-key?protocol=7&client=js&version=8.6.0`);
    socket.onmessage = (event) => {
      const message = JSON.parse(event.data);
      if (message.event === 'pusher:connection_established') {
        socket.send(JSON.stringify({ event: 'pusher:subscribe', data: { channel: 'private-drafts.1', auth: 'laranet-key:' + '0'.repeat(64) } }));
      } else {
        resolve(event.data);
        socket.close();
      }
    };
  }));
  expect(JSON.parse(refused)).toMatchObject({ event: 'pusher:error' });
  expect(JSON.parse(JSON.parse(refused).data)).toEqual({ code: 4009, message: 'Connection is unauthorized' });
});
