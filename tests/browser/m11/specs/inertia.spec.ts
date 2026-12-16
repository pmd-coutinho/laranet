import type { Page } from '@playwright/test';
import { expect, scrollSettled, ssr, test } from './fixtures';

async function signIn(page: Page, email = 'ada@laranet.dev') {
  await page.getByLabel('Email').fill(email);
  await page.getByLabel('Password').fill('password');
  await page.getByRole('button', { name: 'Sign in' }).click();
}

/** Visits that Inertia makes after the first page load are XHRs carrying X-Inertia; full page loads are documents. */
function trackDocuments(page: Page) {
  const documents: string[] = [];
  page.on('request', (r) => {
    if (r.resourceType() === 'document') documents.push(new URL(r.url()).pathname);
  });
  return documents;
}

test('the first response is server-rendered only with SSR, and the client takes over either way', async ({ page, request }) => {
  const html = await (await request.get('/inertia')).text();
  expect(html).toContain('<script data-page="app" type="application/json">');
  if (ssr) {
    // The SSR server rendered the body and the head: the heading is in the HTML before any script runs.
    expect(html).toMatch(/<div (?=[^>]*\bid="app")(?=[^>]*\bdata-server-rendered="true")[^>]*>/);
    expect(html).toContain('<h1>LaraNet Publishing</h1>');
    expect(html).toMatch(/<title[^>]*>LaraNet Publishing<\/title>/);
  } else {
    expect(html).toContain('<div id="app"></div>');
    expect(html).not.toContain('<h1>LaraNet Publishing</h1>');
  }

  await page.goto('/inertia');
  await expect(page.getByRole('heading', { name: 'LaraNet Publishing' })).toBeVisible();
  await expect(page).toHaveTitle('LaraNet Publishing');
});

test('sign in with validation errors, flash, upload with progress, sign out', async ({ page }) => {
  const documents = trackDocuments(page);
  await page.goto('/inertia');
  await page.getByRole('link', { name: 'Sign in' }).click();
  await expect(page).toHaveURL(/\/inertia\/login$/);
  await expect(page.getByRole('heading', { name: 'Sign in' })).toBeVisible();

  // Empty form: the validation errors come back as page props, without a reload.
  await page.getByRole('button', { name: 'Sign in' }).click();
  await expect(page.locator('[data-field=email]')).toHaveText('The email field is required.');
  await expect(page.locator('[data-field=password]')).toHaveText('The password field is required.');

  await page.getByLabel('Email').fill('ada@laranet.dev');
  await page.getByLabel('Password').fill('wrong');
  await page.getByRole('button', { name: 'Sign in' }).click();
  await expect(page.locator('[data-field=email]')).toHaveText('These credentials do not match our records.');
  // The form keeps what was typed (useForm state, not old input).
  await expect(page.getByLabel('Email')).toHaveValue('ada@laranet.dev');

  await page.getByLabel('Password').fill('password');
  await page.getByRole('button', { name: 'Sign in' }).click();
  // With nothing intended, sign-in lands on the post list.
  await expect(page).toHaveURL(/\/inertia\/posts$/);
  await expect(page.getByRole('status')).toHaveText('Welcome back, Ada Lovelace.');
  await expect(page.locator('nav .user')).toHaveText('Ada Lovelace');
  await scrollSettled(page);

  // Flash data is shown once: the next visit does not repeat it.
  await page.getByRole('link', { name: 'Home' }).click();
  await expect(page.getByRole('status')).toHaveCount(0);
  await page.getByRole('link', { name: 'Upload a file' }).click();
  await expect(page.getByRole('heading', { name: 'Upload' })).toBeVisible();

  await page.getByLabel('File').setInputFiles({ name: 'notes.txt', mimeType: 'text/plain', buffer: Buffer.from('hello inertia\n') });
  await page.getByLabel('Note').fill('from the browser');
  await page.getByRole('button', { name: 'Upload' }).click();
  await expect(page.getByRole('heading', { name: 'Uploaded' })).toBeVisible();
  await expect(page.locator('.file-name')).toHaveText('notes.txt');
  await expect(page.locator('.file-size')).toHaveText('14');
  await expect(page.locator('.file-sha256')).toHaveText(/^[0-9a-f]{64}$/i);
  await expect(page.locator('.note')).toHaveText('from the browser');

  await page.getByRole('button', { name: 'Sign out' }).click();
  await expect(page.getByRole('status')).toHaveText('You have been signed out.');
  await expect(page.getByRole('link', { name: 'Sign in' })).toBeVisible();

  // Every step after the first load was an Inertia visit, not a full page load.
  expect(documents).toEqual(['/inertia']);
});

test('posts: intended redirect, infinite scroll, deferred drafts, precognition, create, edit, publish', async ({ page }) => {
  const documents = trackDocuments(page);
  // A guest who asks for the create form is sent to the login page, then back to the form.
  await page.goto('/inertia/posts/create');
  await expect(page).toHaveURL(/\/inertia\/login$/);
  await signIn(page);
  await expect(page).toHaveURL(/\/inertia\/posts\/create$/);
  await expect(page.getByRole('heading', { name: 'New draft' })).toBeVisible();

  await page.getByRole('link', { name: 'Posts', exact: true }).click();
  await expect(page.getByRole('heading', { name: 'Posts', exact: true })).toBeVisible();
  await expect(page.locator('.stats')).toContainText('published');

  // Deferred drafts arrive after the first render.
  await expect(page.locator('ul.drafts')).toBeVisible();

  // Infinite scroll: pages of 10 are appended while the end of the list is near the viewport; scrolling loads more.
  // The flash message survives those partial reloads (they carry no flash data).
  const items = page.locator('#published > li');
  await expect.poll(() => items.count()).toBeGreaterThanOrEqual(10);
  const before = await items.count();
  expect(before % 10).toBe(0);
  await items.last().scrollIntoViewIfNeeded();
  await page.mouse.wheel(0, 5000);
  await expect.poll(() => items.count()).toBeGreaterThan(before);
  await scrollSettled(page);
  // Every post is listed once: the pages were merged, not replaced or repeated.
  const titles = await items.allTextContents();
  expect(new Set(titles).size).toBe(titles.length);

  // Create: precognition validates the slug on change, before submit.
  await page.getByRole('link', { name: 'New draft' }).click();
  await expect(page.getByRole('heading', { name: 'New draft' })).toBeVisible();
  const precognitive = page.waitForRequest((r) => r.method() === 'POST' && r.headers()['precognition'] === 'true');
  await page.getByLabel('Slug').fill('Not A Slug');
  await page.getByLabel('Slug').blur();
  await precognitive;
  await expect(page.locator('[data-field=slug]')).toBeVisible();
  await expect(page.locator('[data-field=title]')).toHaveCount(0); // only the touched field is validated

  const slug = `browser-${ssr ? 'ssr' : 'csr'}-${Date.now()}`;
  await page.getByLabel('Slug').fill(slug);
  await page.getByLabel('Slug').blur();
  await expect(page.locator('[data-field=slug]')).toHaveCount(0);
  await page.getByLabel('Title').fill('Written in Chromium');
  await page.getByLabel('Body').fill('Through Inertia.');
  await page.getByRole('button', { name: 'Create draft' }).click();

  await expect(page).toHaveURL(new RegExp(`/inertia/posts/${slug}/edit$`));
  await expect(page.getByRole('status')).toHaveText('Draft created.');
  await expect(page.getByLabel('Title')).toHaveValue('Written in Chromium');

  // Encrypted history: the editor's history entry is stored encrypted.
  const historyState = await page.evaluate(() => history.state as { page?: unknown } | null);
  expect(historyState?.page).toBeInstanceOf(Object);
  expect(JSON.stringify(historyState)).not.toContain('Written in Chromium');

  await page.getByLabel('Title').fill('Edited in Chromium');
  await page.getByRole('button', { name: 'Save draft' }).click();
  await expect(page.getByRole('status')).toHaveText('Draft saved.');
  await expect(page.getByLabel('Title')).toHaveValue('Edited in Chromium');

  await page.getByRole('button', { name: 'Publish' }).click();
  await expect(page).toHaveURL(/\/inertia\/posts$/);
  await expect(page.getByRole('status')).toHaveText('Published "Edited in Chromium".');
  await scrollSettled(page);

  // Back and forward restore pages from history without a reload.
  await page.goBack();
  await expect(page).toHaveURL(new RegExp(`/inertia/posts/${slug}/edit$`));
  await page.goForward();
  await expect(page).toHaveURL(/\/inertia\/posts$/);

  expect(documents).toEqual(['/inertia/posts/create', '/inertia/login']);
});

test('polling reloads only the stats; a revisit skips once props; prefetch on hover', async ({ page }) => {
  const isPostsVisit = (r: { url(): string; headers(): Record<string, string> }) =>
    new URL(r.url()).pathname === '/inertia/posts' && !!r.headers()['x-inertia']
    && !r.headers()['x-inertia-partial-data'] && r.headers()['purpose'] !== 'prefetch';

  await page.goto('/inertia/posts');
  await expect(page.locator('.stats')).toContainText('by 5 authors');
  await scrollSettled(page);

  // usePoll reloads only `stats` every 10 seconds.
  const poll = await page.waitForRequest((r) => new URL(r.url()).pathname === '/inertia/posts' && r.headers()['x-inertia-partial-data'] === 'stats', { timeout: 15_000 });
  expect(poll.headers()['x-inertia-partial-component']).toBe('Posts/Index');

  // Visiting the page again: the page already holds the once prop `authors`, so the client asks the server to skip
  // it, the server leaves it out of `props`, and the client keeps the value it had.
  const revisit = page.waitForResponse((r) => isPostsVisit(r.request()));
  await page.locator('nav').getByRole('link', { name: 'Posts', exact: true }).click();
  const response = await revisit;
  // M14: the shared lines are a once prop too (one key per locale and version of the lines), so the client lists both.
  expect(response.request().headers()['x-inertia-except-once-props']).toMatch(/^laranet\.translations\.en\.[0-9a-f]{16},authors$/);
  const json = await response.json() as { props: Record<string, unknown>; onceProps?: Record<string, unknown> };
  expect(json.props).not.toHaveProperty('translations');
  expect(json.props).not.toHaveProperty('authors');
  expect(json.onceProps).toHaveProperty('authors');
  await expect(page.locator('.stats')).toContainText('by 5 authors');
  await scrollSettled(page);

  // Prefetch: from another page, hovering the Posts link fetches it ahead with Purpose: prefetch, and the click uses
  // that response without a new request.
  await page.locator('nav').getByRole('link', { name: 'Home' }).click();
  await expect(page.getByRole('heading', { name: 'LaraNet Publishing' })).toBeVisible();
  const prefetch = page.waitForRequest((r) => new URL(r.url()).pathname === '/inertia/posts' && r.headers()['purpose'] === 'prefetch');
  await page.locator('nav').getByRole('link', { name: 'Posts', exact: true }).hover();
  await prefetch;
  let visits = 0;
  const count = (r: { url(): string; headers(): Record<string, string> }) => { if (isPostsVisit(r)) visits++; };
  page.on('request', count);
  await page.locator('nav').getByRole('link', { name: 'Posts', exact: true }).click();
  await expect(page.getByRole('heading', { name: 'Posts', exact: true })).toBeVisible();
  page.off('request', count);
  expect(visits).toBe(0);
});

test('server rendering of pages with deferred, scroll and encrypted-history props, and their hydration', async ({ page }) => {
  // The post list: scroll prop (first page) and a deferred prop (its fallback until the client loads it).
  const list = await (await page.request.get('/inertia/posts')).text();
  if (ssr) {
    expect(list).toMatch(/<div (?=[^>]*\bid="app")(?=[^>]*\bdata-server-rendered="true")[^>]*>/);
    expect(list).toMatch(/<ul id="published" class="published">(<!--\[-->)?<li>/);
    expect(list).toContain('Loading your drafts');
  } else {
    expect(list).toContain('<div id="app"></div>');
  }
  await page.goto('/inertia/posts');
  await expect(page.locator('#published > li').first()).toBeVisible();
  await expect(page.locator('.drafts-loading')).toHaveCount(0); // the deferred prop arrived after hydration

  // Signed in: the drafts arrive as a deferred prop after the server-rendered fallback.
  await page.goto('/inertia/login');
  await signIn(page);
  await expect(page.locator('nav .user')).toBeVisible();
  const signedIn = await (await page.request.get('/inertia/posts')).text();
  if (ssr) expect(signedIn).toContain('Loading your drafts');
  await page.goto('/inertia/posts');
  await expect(page.locator('ul.drafts')).toContainText('Draft Welcome');

  // The editor (encryptHistory) as a first visit.
  const editor = await (await page.request.get('/inertia/posts/draft-welcome/edit')).text();
  expect(editor).toContain('"encryptHistory":true');
  if (ssr) expect(editor).toMatch(/<input[^>]*name="title"[^>]*value="Draft Welcome"|value="Draft Welcome"[^>]*name="title"/);
  await page.goto('/inertia/posts/draft-welcome/edit');
  await expect(page.getByLabel('Title')).toHaveValue('Draft Welcome');
});

test('history encryption: after sign-out, Back cannot show the draft', async ({ page }) => {
  await page.goto('/inertia/login');
  await signIn(page);
  await expect(page.locator('nav .user')).toBeVisible();
  await page.locator('nav').getByRole('link', { name: 'Posts', exact: true }).click();
  await expect(page.locator('ul.drafts')).toContainText('Draft Welcome');
  await scrollSettled(page);
  await page.locator('ul.drafts').getByRole('link', { name: 'Draft Welcome' }).click();
  await expect(page.getByLabel('Body')).toHaveValue(/Unpublished draft welcome post/);
  const keyBefore = await page.evaluate(() => sessionStorage.getItem('historyKey'));
  expect(keyBefore).not.toBeNull();

  // Sign-out answers with clearHistory: the client drops the key the editor's entry was encrypted with.
  await page.getByRole('button', { name: 'Sign out' }).click();
  await expect(page.getByRole('status')).toHaveText('You have been signed out.');
  expect(await page.evaluate(() => sessionStorage.getItem('historyKey'))).not.toBe(keyBefore);

  // Back to the editor's entry: it cannot be decrypted, so the client asks the server again, and a guest is sent to
  // sign in. The draft is never shown.
  await page.goBack();
  await expect(page.getByRole('heading', { name: 'Sign in' })).toBeVisible();
  await expect(page).toHaveURL(/\/inertia\/login$/);
  await expect(page.getByText('Draft Welcome')).toHaveCount(0);
  await expect(page.getByText(/Unpublished draft welcome post/)).toHaveCount(0);
  expect(await page.locator('input[name=title], textarea[name=body]').count()).toBe(0);
});

test('asset version change: the server answers 409 and the client reloads the page', async ({ page }) => {
  const documents: string[] = [];
  page.on('request', (r) => { if (r.resourceType() === 'document') documents.push(new URL(r.url()).pathname); });
  await page.goto('/inertia');
  await expect(page.getByRole('heading', { name: 'LaraNet Publishing' })).toBeVisible();

  // Pretend the client still runs an older build: its next visit sends a stale X-Inertia-Version.
  let conflict = 0;
  await page.route('**/inertia/uploads', async (route) => {
    const headers = { ...route.request().headers() };
    if (headers['x-inertia']) headers['x-inertia-version'] = 'stale-build';
    const response = await route.fetch({ headers });
    if (response.status() === 409) conflict++;
    await route.fulfill({ response });
  });
  await page.getByRole('link', { name: 'Upload a file' }).click();
  await expect(page.getByRole('heading', { name: 'Upload' })).toBeVisible();
  expect(conflict).toBe(1);
  // The 409's X-Inertia-Location made the client load the page as a document.
  expect(documents).toEqual(['/inertia', '/inertia/uploads']);
});

test('another author gets the Vue 403 page; an expired CSRF token gets the Vue 419 page', async ({ page, context, pageErrors }) => {
  // Without the token, the slug field's live validation (Precognition) also gets the 419 page instead of a
  // Precognition answer, and the client throws for it, as it does against Laravel (VerifyCsrfToken runs first there too).
  pageErrors.allow(/Did not receive a Precognition response/);
  await page.goto('/inertia/login');
  await signIn(page, 'grace@laranet.dev');
  await expect(page).toHaveURL(/\/inertia\/posts$/);
  await page.goto('/inertia/posts/draft-welcome/edit');
  await expect(page.getByRole('heading', { name: /^403 \| / })).toBeVisible();

  // Drop the XSRF-TOKEN cookie: the next Inertia submit fails CSRF and Inertia shows the error page.
  await page.goto('/inertia/posts/create');
  const cookies = await context.cookies();
  await context.clearCookies();
  await context.addCookies(cookies.filter((c) => c.name !== 'XSRF-TOKEN'));
  await page.getByLabel('Slug').fill('x');
  await page.getByLabel('Title').fill('x');
  await page.getByRole('button', { name: 'Create draft' }).click();
  await expect(page.getByRole('heading', { name: /^419 \| / })).toBeVisible();
});

test('the Blade pages still work beside the Vue pages', async ({ page }) => {
  await page.goto('/');
  await expect(page.locator('script[data-page]')).toHaveCount(0);
  await page.goto('/login');
  // The sign-in form and M14's locale switcher in the layout each carry the CSRF field.
  await expect(page.locator('form[action="/login"] input[name=_token]')).toHaveCount(1);
  await expect(page.locator('form.locale input[name=_token]')).toHaveCount(1);
});
