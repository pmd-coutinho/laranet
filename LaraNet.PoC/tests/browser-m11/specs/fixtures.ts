import { expect, test as base } from '@playwright/test';

// Set by scripts/run-m11-browser.sh: "1" when the app was started with the SSR server running.
export const ssr = process.env.LARANET_INERTIA_SSR === '1';

/**
 * Every test fails on an uncaught page error or a console error, in both modes. With SSR this includes Vue's
 * "Hydration completed but contains mismatches." (logged by the production build), so every page a test visits is
 * also a hydration check. Chromium's "Failed to load resource" lines for the 4xx answers a test provokes on purpose
 * are not errors of the page.
 */
export interface PageErrors {
  /** Errors seen so far. */
  readonly errors: string[];
  /** Accepts errors matching `pattern` in this test, for a failure the test provokes on purpose. */
  allow(pattern: RegExp): void;
}

export const test = base.extend<{ pageErrors: PageErrors }>({
  pageErrors: [async ({ page }, use) => {
    const errors: string[] = [];
    const allowed: RegExp[] = [];
    page.on('pageerror', (e) => errors.push(`pageerror: ${e.message}\n${e.stack ?? ''}`));
    page.on('console', (m) => {
      if (m.type() === 'error' && !m.text().startsWith('Failed to load resource')) errors.push(`console.error: ${m.text()}`);
      if (/hydration/i.test(m.text())) errors.push(`hydration: ${m.text()}`);
    });
    await use({ errors, allow: (pattern) => allowed.push(pattern) });
    expect(errors.filter((e) => !allowed.some((p) => p.test(e))), 'page errors, console errors or hydration mismatches').toEqual([]);
  }, { auto: true }],
});

export { expect };

/**
 * Waits until the post list's infinite scroll has stopped loading pages. @inertiajs/core 3.11.0 tags the loaded
 * items in a requestAnimationFrame callback after each page arrives; when the component has been unmounted by then
 * (the user navigated away mid-load), the callback throws "Cannot read properties of null (reading
 * 'querySelectorAll')". That is a client race, the same against any server, so the tests let the list settle before
 * leaving the page instead of tolerating the error.
 */
export async function scrollSettled(page: import('@playwright/test').Page) {
  let last = -1;
  await expect.poll(async () => {
    const count = await page.locator('#published > li').count();
    const loading = await page.locator('p.loading:not(.drafts-loading)').count();
    const stable = count > 0 && count === last && loading === 0;
    last = count;
    return stable;
  }, { intervals: [300], timeout: 15_000 }).toBe(true);
  await page.evaluate(() => new Promise((resolve) => requestAnimationFrame(() => requestAnimationFrame(resolve))));
}
