import { test, expect } from '@playwright/test';

const PULSE_URL = process.env.PULSE_BASE_URL ?? 'http://127.0.0.1:19530';
const PULSE_PROD_URL = process.env.PULSE_PROD_URL ?? 'http://127.0.0.1:19531';

test.describe('LaraNet Pulse dashboard (M28 Phase B)', () => {
    test('loads dashboard with all 9 built-in cards + custom card, zero CDN requests, zero console/page errors', async ({ page }) => {
        const externalRequests: string[] = [];
        const pageErrors: string[] = [];

        page.on('request', (req) => {
            const url = req.url();
            if (!url.startsWith('http://127.0.0.1:') && !url.startsWith('http://localhost:') && !url.startsWith('data:') && !url.startsWith('about:')) {
                externalRequests.push(url);
            }
        });
        page.on('pageerror', (err) => pageErrors.push(err.message));

        const resp = await page.goto(`${PULSE_URL}/pulse`, { waitUntil: 'networkidle' });
        expect(resp?.status()).toBe(200);

        const cardHeadings = [
            'Servers',
            'Application Usage',
            'Queues',
            'Cache',
            'Slow Queries',
            'Exceptions',
            'Slow Requests',
            'Slow Jobs',
            'Slow Outgoing Requests',
        ];

        for (const title of cardHeadings) {
            await expect(page.getByRole('heading', { name: title, exact: true })).toBeVisible();
        }
        await expect(page.getByRole('heading', { name: /Custom Card/ })).toBeVisible();

        expect(externalRequests, 'Pulse dashboard must never request external CDN assets').toEqual([]);
        expect(pageErrors, 'No uncaught page errors').toEqual([]);
    });

    test('stored XSS payloads in every recorded key on every card render safely and never execute', async ({ page }) => {
        await page.goto(`${PULSE_URL}/pulse`, { waitUntil: 'networkidle' });

        const body = page.locator('main');
        // Verify XSS strings are visibly rendered as escaped text across all 9 built-in cards + custom card
        await expect(body).toContainText('web-01 <script>');
        await expect(body).toContainText('Alice <script>');
        await expect(body).toContainText('redis:emails-<script>');
        await expect(body).toContainText('session:<script>');
        await expect(body).toContainText("SELECT * FROM notes WHERE title = '<script>");
        await expect(body).toContainText('InvalidOperationException <script>');
        await expect(body).toContainText('/checkout/<script>');
        await expect(body).toContainText('SendInvoiceJob <script>');
        await expect(body).toContainText('https://api.example.com/hook/<script>');
        await expect(body).toContainText('Custom summary <script>');

        await page.waitForTimeout(300);
        const executed = await page.evaluate(() => (window as unknown as Record<string, unknown>).__xssExecuted);
        expect(executed, 'Stored XSS in Pulse keys must never execute').toBeUndefined();
    });

    test('period switcher, theme toggle, and CSRF-protected clear work', async ({ page }) => {
        await page.goto(`${PULSE_URL}/pulse`, { waitUntil: 'networkidle' });

        // Switch period to 6h and verify API call succeeds
        const apiPromise = page.waitForResponse((res) => res.url().includes('/pulse/pulse-api/cards?period=6_hours'));
        await page.getByRole('button', { name: '6h', exact: true }).click();
        const apiResp = await apiPromise;
        expect(apiResp.status()).toBe(200);

        // Toggle theme
        const themeBtn = page.getByTestId('pulse-theme-toggle');
        const initialTheme = await themeBtn.innerText();
        await themeBtn.click();
        await expect(themeBtn).not.toHaveText(initialTheme);

        // Clear all data via CSRF-protected POST /pulse/pulse-api/clear
        const clearPromise = page.waitForResponse((res) => res.url().includes('/pulse/pulse-api/clear') && res.request().method() === 'POST');
        await page.getByTestId('pulse-clear-btn').click();
        const clearResp = await clearPromise;
        expect(clearResp.status()).toBe(200);
        await expect(page.locator('main')).not.toContainText('SendInvoiceJob <script>');
    });

    test('production host without viewPulse gate returns 403 on dashboard, every card API, and assets', async ({ request }) => {
        const endpoints = [
            '/pulse',
            '/pulse/pulse-api/cards',
            '/pulse/pulse-api/cards/servers',
            '/pulse/pulse-api/cards/usage',
            '/pulse/pulse-api/cards/queues',
            '/pulse/pulse-api/cards/cache',
            '/pulse/pulse-api/cards/slow-queries',
            '/pulse/pulse-api/cards/exceptions',
            '/pulse/pulse-api/cards/slow-requests',
            '/pulse/pulse-api/cards/slow-jobs',
            '/pulse/pulse-api/cards/slow-outgoing-requests',
            '/pulse/assets/pulse.js',
        ];

        for (const ep of endpoints) {
            const resp = await request.get(`${PULSE_PROD_URL}${ep}`);
            expect(resp.status(), `Production GET ${ep} must be 403`).toBe(403);
        }
    });
});
