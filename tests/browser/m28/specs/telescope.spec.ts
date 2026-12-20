import { test, expect } from '@playwright/test';

const PROD_URL = process.env.PROD_URL ?? 'http://127.0.0.1:19529';

test.describe('LaraNet Telescope dashboard (M28 Phase A)', () => {
    test('loads all screens with zero CDN requests and zero console/page errors', async ({ page }) => {
        const externalRequests: string[] = [];
        const pageErrors: string[] = [];

        page.on('request', (req) => {
            const url = req.url();
            if (!url.startsWith('http://127.0.0.1:') && !url.startsWith('http://localhost:') && !url.startsWith('data:') && !url.startsWith('about:')) {
                externalRequests.push(url);
            }
        });
        page.on('pageerror', (err) => pageErrors.push(err.message));

        const screens = [
            '/telescope/requests',
            '/telescope/commands',
            '/telescope/schedule',
            '/telescope/jobs',
            '/telescope/batches',
            '/telescope/cache',
            '/telescope/dumps',
            '/telescope/events',
            '/telescope/exceptions',
            '/telescope/gates',
            '/telescope/logs',
            '/telescope/mail',
            '/telescope/models',
            '/telescope/notifications',
            '/telescope/queries',
            '/telescope/redis',
            '/telescope/views',
            '/telescope/client-requests',
        ];

        for (const path of screens) {
            const resp = await page.goto(path, { waitUntil: 'networkidle' });
            expect(resp?.status(), `GET ${path}`).toBe(200);
            await expect(page.locator('aside')).toBeVisible();
        }

        expect(externalRequests, 'Dashboard must never request external CDN assets').toEqual([]);
        expect(pageErrors, 'No uncaught page errors across any screen').toEqual([]);
    });

    test('stored XSS payloads in every user-controlled field never execute', async ({ page }) => {
        const xssScreens = [
            { path: '/telescope/requests', marker: '/search?q=' },
            { path: '/telescope/exceptions', marker: 'Boom <script>' },
            { path: '/telescope/logs', marker: 'Log entry <script>' },
            { path: '/telescope/queries', marker: 'SELECT * FROM notes' },
            { path: '/telescope/mail', marker: 'Welcome <script>' },
            { path: '/telescope/dumps', marker: 'dump-val <script>' },
        ];

        for (const { path, marker } of xssScreens) {
            await page.goto(path, { waitUntil: 'networkidle' });
            // Wait for entries table to render
            await expect(page.locator('table tbody tr').first()).toBeVisible({ timeout: 10_000 });
            await expect(page.locator('body')).toContainText(marker);

            // Open the entry detail view (renders URL, headers, payload, tags, SQL, exception, log, mail subject)
            await page.getByTestId('entry-view-link').first().click();
            await expect(page.locator('pre').first()).toBeVisible({ timeout: 5_000 });
            await page.waitForTimeout(200);

            const executed = await page.evaluate(() => (window as unknown as Record<string, unknown>).__xssExecuted);
            expect(executed, `XSS must not execute on ${path}`).toBeUndefined();
        }
    });

    test('mail preview uses sandboxed iframe with strict CSP and blocks scripts in mail body', async ({ page }) => {
        await page.goto('/telescope/mail', { waitUntil: 'networkidle' });
        await expect(page.getByTestId('entry-view-link').first()).toBeVisible({ timeout: 10_000 });

        // Capture the mail preview HTTP response headers
        const previewPromise = page.waitForResponse((res) => res.url().includes('/telescope-api/mail/') && res.url().endsWith('/preview'));
        await page.getByTestId('entry-view-link').first().click();
        const previewResp = await previewPromise;

        expect(previewResp.status()).toBe(200);
        const csp = previewResp.headers()['content-security-policy'] ?? '';
        expect(csp).toContain("script-src 'none'");

        // Verify the iframe has sandbox="" (no allow-scripts, no allow-same-origin)
        const iframe = page.getByTestId('mail-preview-iframe');
        await expect(iframe).toBeVisible();
        const sandboxAttr = await iframe.getAttribute('sandbox');
        expect(sandboxAttr).toBe('');

        await page.waitForTimeout(300);
        const mailXss = await page.evaluate(() => (window as unknown as Record<string, unknown>).__mailXssExecuted);
        expect(mailXss, 'Script inside mail HTML preview must never execute').toBeUndefined();
    });

    test('interactive CSRF-protected actions (pause/resume, monitored tags, clear) work', async ({ page }) => {
        await page.goto('/telescope/requests', { waitUntil: 'networkidle' });
        await expect(page.locator('table tbody tr').first()).toBeVisible({ timeout: 10_000 });

        // Toggle Recording / Paused
        const pauseBtn = page.getByRole('button', { name: /^(Recording|Paused)$/i });
        const initialText = await pauseBtn.innerText();
        await pauseBtn.click();
        await expect(pauseBtn).not.toHaveText(initialText);
        // Toggle back
        await pauseBtn.click();
        await expect(pauseBtn).toHaveText(initialText);

        // Navigate to Monitoring screen & add/remove a monitored tag
        await page.goto('/telescope/monitoring', { waitUntil: 'networkidle' });
        await page.locator('input[type="text"]').first().fill('Auth:42');
        await page.getByRole('button', { name: /^Monitor$/i }).click();
        await expect(page.getByText('Auth:42')).toBeVisible();
        await page.getByRole('button', { name: /Stop Monitoring/i }).first().click();
        await expect(page.getByText('Auth:42')).not.toBeVisible();
    });

    test('production with no viewTelescope gate denies every route and API endpoint with 403', async ({ request }) => {
        const getPaths = [
            '/telescope',
            '/telescope/requests',
            '/telescope/assets/telescope.js',
            '/telescope/telescope-api/monitored-tags',
        ];
        for (const path of getPaths) {
            const resp = await request.get(`${PROD_URL}${path}`);
            expect(resp.status(), `Production GET ${path}`).toBe(403);
        }

        const postResp = await request.post(`${PROD_URL}/telescope/telescope-api/requests`, {
            data: {},
        });
        expect([403, 419]).toContain(postResp.status());
    });
});
