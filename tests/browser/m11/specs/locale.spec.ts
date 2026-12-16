import type { Page } from '@playwright/test';
import { expect, scrollSettled, ssr, test } from './fixtures';

// M14: the Vue pages in Portuguese. The language switch is an Inertia visit; the lines come with the page's props
// (a once prop per locale), and laravel-vue-i18n renders them with the server's plural and placeholder rules.

/**
 * The texts that show English (or an untranslated key) on these pages, recorded from the first byte of HTML until
 * the test reads them.
 */
async function recordEnglish(page: Page) {
  await page.addInitScript(() => {
    const english = ['Sign in', 'Posts', 'Home', 'Published', 'published posts', 'Language', 'The email field is required.', 'messages.'];
    const seen: string[] = ((window as unknown as { __english: string[] }).__english = []);
    const check = () => {
      const text = document.body?.innerText ?? '';
      for (const word of english) if (text.includes(word) && !seen.includes(word)) seen.push(word);
    };
    new MutationObserver(check).observe(document, { subtree: true, childList: true, characterData: true });
    document.addEventListener('DOMContentLoaded', check);
  });
  return () => page.evaluate(() => (window as unknown as { __english: string[] }).__english);
}

async function switchTo(page: Page, language: string, button: string) {
  await page.locator('select[name=locale]').selectOption(language);
  await page.getByRole('button', { name: button }).click();
}

test('the language switch renders the pages, errors and plurals in Portuguese, through Inertia visits', async ({ page }) => {
  const documents: string[] = [];
  page.on('request', (r) => { if (r.resourceType() === 'document') documents.push(new URL(r.url()).pathname); });

  await page.goto('/inertia');
  await expect(page.getByRole('heading', { name: 'LaraNet Publishing' })).toBeVisible();
  await expect(page.locator('html')).toHaveAttribute('lang', 'en');

  await switchTo(page, 'pt', 'Switch');
  await expect(page.getByRole('heading', { name: 'LaraNet Publicações' })).toBeVisible();
  await expect(page.getByRole('status')).toHaveText('O idioma é agora português.');
  await expect(page.locator('html')).toHaveAttribute('lang', 'pt');
  await expect(page).toHaveTitle('LaraNet Publicações');
  await expect(page.locator('nav')).toContainText('Publicações');
  await expect(page.locator('nav')).not.toContainText('Posts');

  // Validation errors are the server's, in the request locale.
  await page.getByRole('link', { name: 'Entrar' }).click();
  await expect(page.getByRole('heading', { name: 'Entrar' })).toBeVisible();
  await page.getByRole('button', { name: 'Entrar' }).click();
  await expect(page.locator('[data-field=email]')).toHaveText('O campo email é obrigatório.');
  await expect(page.locator('[data-field=password]')).toHaveText('O campo palavra-passe é obrigatório.');

  // A plural string from transChoice, as the server's trans_choice writes it for the same count.
  await page.locator('nav').getByRole('link', { name: 'Publicações', exact: true }).click();
  await expect(page.getByRole('heading', { name: 'Publicações', exact: true })).toBeVisible();
  const stats = await page.locator('.stats').innerText();
  const published = Number(/^(\d+) publicadas/.exec(stats)?.[1]);
  expect(published).toBeGreaterThan(1);
  await expect(page.locator('.published-count')).toHaveText(`${published} publicações.`);
  await expect(page.locator('#published > li').first()).toContainText(' por ');
  await scrollSettled(page);

  // Back to English, still without a full page load.
  await switchTo(page, 'en', 'Mudar');
  await expect(page.getByRole('heading', { name: 'Posts', exact: true })).toBeVisible();
  await expect(page.locator('.published-count')).toHaveText(`${published} published posts.`);
  await expect(page.getByRole('status')).toHaveText('The language is now English.');
  await scrollSettled(page);
  expect(documents).toEqual(['/inertia']);
});

test('a first visit in Portuguese shows no English, with SSR before and after hydration', async ({ page, request }) => {
  // The session's locale: switch once, then load pages as documents.
  await page.goto('/inertia');
  await switchTo(page, 'pt', 'Switch');
  await expect(page.getByRole('heading', { name: 'LaraNet Publicações' })).toBeVisible();

  const english = await recordEnglish(page);
  await page.goto('/inertia/posts');
  await expect(page.getByRole('heading', { name: 'Publicações', exact: true })).toBeVisible();
  await expect(page.locator('.published-count')).toHaveText(/^\d+ publicações\.$/);
  await scrollSettled(page);
  await page.goto('/inertia/login');
  await expect(page.getByRole('heading', { name: 'Entrar' })).toBeVisible();
  // Every text the page showed, from the server's HTML through hydration to now, was Portuguese.
  expect(await english()).toEqual([]);

  if (ssr) {
    // The server-rendered HTML itself is Portuguese (the cookie carries the session's locale).
    const cookies = await page.context().cookies();
    const html = await (await request.get('/inertia/login', {
      headers: { Cookie: cookies.map((c) => `${c.name}=${c.value}`).join('; ') },
    })).text();
    expect(html).toContain('<html lang="pt">');
    expect(html).toContain('<h1>Entrar</h1>');
    expect(html).toMatch(/<title[^>]*>Entrar · LaraNet Publicações<\/title>/);
    expect(html).not.toContain('>Sign in<');
  }
});

/** Records whether any of `texts` appears on the page from now on (until the test reads it). */
async function watchFor(page: Page, texts: string[]) {
  await page.evaluate((watched) => {
    const seen: string[] = ((window as unknown as { __seen: string[] }).__seen = []);
    const check = () => {
      const text = document.body?.innerText ?? '';
      for (const word of watched) if (text.includes(word) && !seen.includes(word)) seen.push(word);
    };
    new MutationObserver(check).observe(document, { subtree: true, childList: true, characterData: true });
  }, texts);
  return () => page.evaluate(() => (window as unknown as { __seen: string[] }).__seen);
}

test('a page prefetched before the switch is shown in the new language', async ({ page }) => {
  await page.goto('/inertia');
  await expect(page.getByRole('heading', { name: 'LaraNet Publishing' })).toBeVisible();
  // Hovering the Posts link (<Link prefetch>) prefetches the English page.
  const prefetched = page.waitForResponse((r) => new URL(r.url()).pathname === '/inertia/posts' && r.request().headers()['x-inertia'] === 'true');
  await page.locator('nav').getByRole('link', { name: 'Posts', exact: true }).hover();
  await prefetched;

  await switchTo(page, 'pt', 'Switch');
  await expect(page.getByRole('heading', { name: 'LaraNet Publicações' })).toBeVisible();
  await page.locator('nav').getByRole('link', { name: 'Publicações', exact: true }).click();
  await expect(page.getByRole('heading', { name: 'Publicações', exact: true })).toBeVisible();
  await expect(page.locator('html')).toHaveAttribute('lang', 'pt');
  await expect(page.locator('.published-count')).toHaveText(/^\d+ publicações\.$/);
  await expect(page.locator('nav')).not.toContainText('Posts');
  await scrollSettled(page);
});

test('Back after a switch shows the earlier page in the current language', async ({ page }) => {
  await page.goto('/inertia');
  await page.locator('nav').getByRole('link', { name: 'Sign in' }).click();
  await expect(page.getByRole('heading', { name: 'Sign in' })).toBeVisible();
  await switchTo(page, 'pt', 'Switch');
  await expect(page.getByRole('heading', { name: 'Entrar' })).toBeVisible();

  // The history entry holds Home's English props; the restore keeps Portuguese, then reloads the props in it.
  const english = await watchFor(page, ['LaraNet Publishing', 'Sign in', 'Language']);
  const reloaded = page.waitForResponse((r) => new URL(r.url()).pathname === '/inertia' && r.request().headers()['x-inertia'] === 'true');
  await page.goBack();
  await expect(page.getByRole('heading', { name: 'LaraNet Publicações' })).toBeVisible();
  await reloaded;
  await expect(page.locator('html')).toHaveAttribute('lang', 'pt');
  await expect(page.locator('select[name=locale]')).toHaveValue('pt');
  await expect(page).toHaveTitle('LaraNet Publicações');
  expect(await english()).toEqual([]);

  // Forward is the page as it is now: Portuguese, as the session says.
  await page.goForward();
  await expect(page.getByRole('heading', { name: 'Entrar' })).toBeVisible();
  await expect(page.locator('html')).toHaveAttribute('lang', 'pt');
});

test('new lines after a deploy replace the old ones in an open tab and on the SSR server', async ({ page, request }) => {
  await page.goto('/inertia');
  await expect(page.getByRole('heading', { name: 'LaraNet Publishing' })).toBeVisible();

  // A deploy that changes only line files: the next visit's lines carry a new version (the server names it in the
  // once key, so an open tab is sent them; here the answer is edited, since the app's files cannot change mid-test).
  await page.route('**/inertia/login', async (route) => {
    if (route.request().headers()['x-inertia'] !== 'true') return route.continue();
    const response = await route.fetch();
    const json = await response.json();
    json.props.translations = {
      locale: 'en', fallbackLocale: 'en', version: 'deploy0000000002',
      lines: { ...json.props.translations?.lines, ...(await linesOf(request)), 'messages.auth.title': 'Sign in (new)' },
      fallback: {},
    };
    await route.fulfill({ response, json });
  });
  await page.locator('nav').getByRole('link', { name: 'Sign in' }).click();
  await expect(page.getByRole('heading', { name: 'Sign in (new)' })).toBeVisible();
  await page.unroute('**/inertia/login');

  if (ssr) {
    // The SSR server renders the page it is given. With one version of the English lines rendered, a page with a new
    // version must render the new text, not the lines the process saw first.
    // The page object the app sends the SSR server for a first visit, from the page's script element.
    const html = await (await request.get('/inertia/login')).text();
    const script = /<script data-page="app" type="application\/json">([\s\S]*?)<\/script>/.exec(html)?.[1];
    expect(script).toBeTruthy();
    const current = JSON.parse(script!);
    const render = async (pageObject: unknown) =>
      (await (await request.post('http://127.0.0.1:13714/render', { data: pageObject })).json()).body as string;
    expect(await render(current)).toContain('<h1>Sign in</h1>');
    const changed = structuredClone(current);
    changed.props.translations.version = 'deploy0000000002';
    changed.props.translations.lines['messages.auth.title'] = 'Sign in (new)';
    expect(await render(changed)).toContain('<h1>Sign in (new)</h1>');
    // And back, so the process holds the app's lines for the tests after this one.
    expect(await render(current)).toContain('<h1>Sign in</h1>');
  }
});

/** The app's English lines, as the translations endpoint serves them. */
async function linesOf(request: import('@playwright/test').APIRequestContext): Promise<Record<string, string>> {
  return (await (await request.get('/inertia/translations/en')).json()).lines;
}
