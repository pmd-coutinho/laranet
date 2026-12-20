import { expect, test, type Page } from '@playwright/test';
import crypto from 'node:crypto';

const MAILPIT_API = process.env.MAILPIT_API ?? 'http://127.0.0.1:19391';
const BASE_URL = process.env.BASE_URL ?? 'http://127.0.0.1:19527';

function base32Decode(input: string): Buffer {
    const alphabet = 'ABCDEFGHIJKLMNOPQRSTUVWXYZ234567';
    let bits = '';
    for (const raw of input.replace(/[\s=-]/g, '').toUpperCase()) {
        const idx = alphabet.indexOf(raw);
        if (idx < 0) continue;
        bits += idx.toString(2).padStart(5, '0');
    }
    const bytes: number[] = [];
    for (let i = 0; i + 8 <= bits.length; i += 8) {
        bytes.push(parseInt(bits.slice(i, i + 8), 2));
    }
    return Buffer.from(bytes);
}

function totp(base32Secret: string, offsetSteps = 0): string {
    const key = base32Decode(base32Secret);
    const counter = Math.floor(Date.now() / 1000 / 30) + offsetSteps;
    const buf = Buffer.alloc(8);
    buf.writeBigInt64BE(BigInt(counter), 0);
    const hmac = crypto.createHmac('sha1', key).update(buf).digest();
    const offset = hmac[hmac.length - 1] & 0x0f;
    const code =
        ((hmac[offset] & 0x7f) << 24) |
        ((hmac[offset + 1] & 0xff) << 16) |
        ((hmac[offset + 2] & 0xff) << 8) |
        (hmac[offset + 3] & 0xff);
    return String(code % 1_000_000).padStart(6, '0');
}

async function waitForMailLink(toEmail: string, pathPrefix: string, excludeIds = new Set<string>()): Promise<{ url: string; id: string }> {
    for (let attempt = 0; attempt < 30; attempt++) {
        const res = await fetch(`${MAILPIT_API}/api/v1/search?query=${encodeURIComponent(`to:${toEmail}`)}`);
        if (res.ok) {
            const data = (await res.json()) as { messages?: Array<{ ID: string; To?: Array<{ Address: string }> }> };
            for (const msg of data.messages ?? []) {
                if (excludeIds.has(msg.ID)) continue;
                const match = (msg.To ?? []).some((t) => t.Address.toLowerCase() === toEmail.toLowerCase());
                if (!match) continue;
                const detailRes = await fetch(`${MAILPIT_API}/api/v1/message/${msg.ID}`);
                if (!detailRes.ok) continue;
                const detail = (await detailRes.json()) as { Text?: string; HTML?: string };
                const body = `${detail.Text ?? ''}\n${detail.HTML ?? ''}`;
                const regex = new RegExp(`https?://[^\\s"'<>]+${pathPrefix}[^\\s"'<>]*`);
                const found = body.match(regex);
                if (found) {
                    const parsed = new URL(found[0].replace(/&amp;/g, '&'));
                    return { url: `${BASE_URL}${parsed.pathname}${parsed.search}`, id: msg.ID };
                }
            }
        }
        await new Promise((r) => setTimeout(r, 500));
    }
    throw new Error(`Timed out waiting for mail to ${toEmail} containing ${pathPrefix}`);
}

async function registerAndVerify(page: Page, email: string, password: string, name = 'E2E Developer'): Promise<string> {
    await page.goto('/');
    await expect(page.getByRole('link', { name: 'Register' })).toBeVisible();
    await page.getByRole('link', { name: 'Register' }).click();
    await expect(page).toHaveURL(/\/register$/);

    await page.getByLabel('Name').fill(name);
    await page.getByLabel('Email address').fill(email);
    await page.getByLabel('Password', { exact: true }).fill(password);
    await page.getByLabel('Confirm password').fill(password);
    await page.getByRole('button', { name: 'Create account' }).click();

    await expect(page).toHaveURL(/\/email\/verify$/);
    const mail = await waitForMailLink(email, '/email/verify/');
    await page.goto(mail.url);
    await expect(page).toHaveURL(/\/dashboard/);
    return mail.id;
}

async function logoutViaPost(page: Page): Promise<void> {
    await page.locator('[data-test="sidebar-menu-button"]').click();
    await page.locator('[data-test="logout-button"]').click();
    await expect(page).toHaveURL(/\/$/);
}

async function fillOtp(page: Page, code: string): Promise<void> {
    const input = page.locator('input#otp, input[data-input-otp], input[inputmode="numeric"]').first();
    await input.click();
    await input.fill(code);
}

async function confirmPasswordIfPrompted(page: Page, password: string): Promise<void> {
    if (page.url().includes('/user/confirm-password')) {
        await page.getByRole('textbox', { name: 'Password' }).fill(password);
        await page.getByRole('button', { name: 'Confirm Password' }).click();
    }
}

test.describe('M27 laranet-vue starter kit end-to-end flows', () => {
    test.beforeEach(async ({ page }) => {
        const baseOrigin = new URL(BASE_URL).origin;
        await page.route('**/*', (route) => {
            const url = route.request().url();
            if ((url.startsWith('http://') || url.startsWith('https://')) && !url.startsWith(baseOrigin)) {
                throw new Error(`Blocked unexpected external request: ${url}`);
            }
            return route.continue();
        });
    });

    test('register, verify email, appearance, profile & email change resets verification, password update, delete account', async ({ page }) => {
        const pageErrors: string[] = [];
        page.on('pageerror', (err) => pageErrors.push(err.message));

        const email = `life-${Date.now()}@example.com`;
        const changedEmail = `life-changed-${Date.now()}@example.com`;
        const initialPassword = 'password123';
        const updatedPassword = 'new-password-456';

        // 1. Register + verify email through Mailpit
        const firstVerifyMailId = await registerAndVerify(page, email, initialPassword);

        // 2. Appearance toggle persists across reload
        await page.goto('/settings/appearance');
        await page.getByRole('button', { name: 'Dark' }).click();
        await expect(page.locator('html')).toHaveClass(/dark/);
        await page.reload();
        await expect(page.locator('html')).toHaveClass(/dark/);

        // 3. Profile update (same email stays verified)
        await page.goto('/settings/profile');
        await page.getByLabel('Name').fill('Updated Developer');
        await page.locator('[data-test="update-profile-button"]').click();
        await expect(page.getByText('Saved.')).toBeVisible();

        // 4. Email change resets verification; re-verify through Mailpit
        await page.getByLabel('Email address').fill(changedEmail);
        await page.locator('[data-test="update-profile-button"]').click();
        await expect(page.getByText('Your email address is unverified.')).toBeVisible();
        await page.goto('/dashboard');
        await expect(page).toHaveURL(/\/email\/verify$/);
        await page.getByRole('button', { name: 'Resend verification email' }).click();
        const secondVerifyMail = await waitForMailLink(changedEmail, '/email/verify/', new Set([firstVerifyMailId]));
        await page.goto(secondVerifyMail.url);
        await expect(page).toHaveURL(/\/dashboard/);

        // 5. Security page requires password confirmation -> update password
        await page.goto('/settings/security');
        await expect(page).toHaveURL(/\/user\/confirm-password$/);
        await confirmPasswordIfPrompted(page, initialPassword);
        await expect(page).toHaveURL(/\/settings\/security$/);

        await page.getByLabel('Current password').fill(initialPassword);
        await page.getByLabel('New password').fill(updatedPassword);
        await page.getByLabel('Confirm password').fill(updatedPassword);
        await page.locator('[data-test="update-password-button"]').click();
        await expect(page.getByText('Saved.')).toBeVisible();

        // 6. Delete account: wrong password rejected, correct password succeeds
        await page.goto('/settings/profile');
        await page.locator('[data-test="delete-user-button"]').click();
        await page.getByPlaceholder('Password').fill('wrong-password');
        await page.locator('[data-test="confirm-delete-user-button"]').click();
        await expect(page).toHaveURL(/\/settings\/profile$/);
        await expect(page.getByPlaceholder('Password')).toBeVisible();

        await page.getByPlaceholder('Password').fill(updatedPassword);
        await page.locator('[data-test="confirm-delete-user-button"]').click();
        await expect(page).toHaveURL(/\/$/);

        // 7. Deleted account cannot log in
        await page.goto('/login');
        await page.getByLabel('Email address').fill(changedEmail);
        await page.getByRole('textbox', { name: 'Password' }).fill(updatedPassword);
        await page.locator('[data-test="login-button"]').click();
        await expect(page).toHaveURL(/\/login$/);

        expect(pageErrors).toEqual([]);
    });

    test('two-factor lifecycle: enable (QR + secret), confirm with TOTP, challenge with TOTP and recovery code, regenerate, disable', async ({ page }) => {
        const pageErrors: string[] = [];
        page.on('pageerror', (err) => pageErrors.push(err.message));

        const email = `tfa-${Date.now()}@example.com`;
        const password = 'password123';

        await registerAndVerify(page, email, password, 'TwoFactor User');

        await page.goto('/settings/security');
        await confirmPasswordIfPrompted(page, password);
        await expect(page).toHaveURL(/\/settings\/security$/);

        // Enable 2FA -> modal shows QR SVG and manual setup key
        await page.getByRole('button', { name: 'Enable 2FA' }).click();
        await expect(page.locator('[role="dialog"] .p-5 svg')).toBeVisible();
        const keyRes = await page.request.get(`${BASE_URL}/user/two-factor-secret-key`);
        expect(keyRes.ok()).toBeTruthy();
        const { secretKey } = (await keyRes.json()) as { secretKey: string };
        expect(secretKey.length).toBeGreaterThanOrEqual(16);
        await expect(page.locator('[role="dialog"] input[readonly]')).toHaveValue(secretKey);

        // Confirm with live TOTP code
        await page.getByRole('button', { name: 'Continue' }).click();
        const confirmCode = totp(secretKey, 0);
        await fillOtp(page, confirmCode);
        await page.getByRole('button', { name: 'Confirm' }).click();
        await expect(page.getByRole('button', { name: 'Disable 2FA' })).toBeVisible();

        // View and regenerate recovery codes
        await page.getByRole('button', { name: 'View recovery codes' }).click();
        const initialCodesRes = await page.request.get(`${BASE_URL}/user/two-factor-recovery-codes`);
        expect(initialCodesRes.ok()).toBeTruthy();
        const initialCodes = (await initialCodesRes.json()) as string[];
        expect(initialCodes.length).toBeGreaterThan(0);

        await page.getByRole('button', { name: 'Regenerate codes' }).click();
        await page.waitForTimeout(300);
        const regeneratedCodesRes = await page.request.get(`${BASE_URL}/user/two-factor-recovery-codes`);
        expect(regeneratedCodesRes.ok()).toBeTruthy();
        const regeneratedCodes = (await regeneratedCodesRes.json()) as string[];
        expect(regeneratedCodes.length).toBeGreaterThan(0);
        expect(regeneratedCodes[0]).not.toBe(initialCodes[0]);

        // Logout -> Login -> 2FA challenge using TOTP code (offset +1 step to avoid replay)
        await logoutViaPost(page);
        await page.goto('/login');
        await page.getByLabel('Email address').fill(email);
        await page.getByRole('textbox', { name: 'Password' }).fill(password);
        await page.locator('[data-test="login-button"]').click();
        await expect(page).toHaveURL(/\/two-factor-challenge$/);
        await fillOtp(page, totp(secretKey, 1));
        await page.getByRole('button', { name: 'Continue' }).click();
        await expect(page).toHaveURL(/\/dashboard$/);

        // Logout -> Login -> 2FA challenge using recovery code
        await logoutViaPost(page);
        await page.goto('/login');
        await page.getByLabel('Email address').fill(email);
        await page.getByRole('textbox', { name: 'Password' }).fill(password);
        await page.locator('[data-test="login-button"]').click();
        await expect(page).toHaveURL(/\/two-factor-challenge$/);
        await page.getByRole('button', { name: 'login using a recovery code' }).click();
        await page.getByPlaceholder('Enter recovery code').fill(regeneratedCodes[0]);
        await page.getByRole('button', { name: 'Continue' }).click();
        await expect(page).toHaveURL(/\/dashboard$/);

        // Disable 2FA
        await page.goto('/settings/security');
        await confirmPasswordIfPrompted(page, password);
        await page.getByRole('button', { name: 'Disable 2FA' }).click();
        await expect(page.getByRole('button', { name: 'Enable 2FA' })).toBeVisible();

        expect(pageErrors).toEqual([]);
    });

    test('login with remember me, logout, forgot and reset password through Mailpit', async ({ page, context }) => {
        const pageErrors: string[] = [];
        page.on('pageerror', (err) => pageErrors.push(err.message));

        const email = `reset-${Date.now()}@example.com`;
        const oldPassword = 'old-password-123';
        const newPassword = 'brand-new-password-789';

        await registerAndVerify(page, email, oldPassword, 'Reset User');
        await logoutViaPost(page);

        // Login with Remember me checked -> sets remember cookie
        await page.goto('/login');
        await page.getByLabel('Email address').fill(email);
        await page.getByRole('textbox', { name: 'Password' }).fill(oldPassword);
        await page.getByLabel('Remember me').click();
        await page.locator('[data-test="login-button"]').click();
        await expect(page).toHaveURL(/\/dashboard$/);
        const cookies = await context.cookies();
        expect(cookies.some((c) => c.name.includes('remember'))).toBeTruthy();

        await logoutViaPost(page);

        // Forgot password -> Mailpit reset link -> Reset password -> Login with new password
        await page.goto('/forgot-password');
        await page.getByLabel('Email address').fill(email);
        await page.locator('[data-test="email-password-reset-link-button"]').click();
        await expect(page.getByText(/We have emailed your password reset link/i)).toBeVisible();

        const resetMail = await waitForMailLink(email, '/reset-password/');
        await page.goto(resetMail.url);
        await expect(page).toHaveURL(/\/reset-password\//);
        await page.getByLabel('Password', { exact: true }).fill(newPassword);
        await page.getByLabel('Confirm Password').fill(newPassword);
        await page.locator('[data-test="reset-password-button"]').click();
        await expect(page).toHaveURL(/\/login$/);

        await page.getByLabel('Email address').fill(email);
        await page.getByRole('textbox', { name: 'Password' }).fill(newPassword);
        await page.locator('[data-test="login-button"]').click();
        await expect(page).toHaveURL(/\/dashboard$/);

        expect(pageErrors).toEqual([]);
    });

    test('login throttling locks out after repeated failed attempts', async ({ page }) => {
        const email = `throttle-${Date.now()}@example.com`;
        await page.goto('/login');
        for (let i = 0; i < 6; i++) {
            await page.getByLabel('Email address').fill(email);
            await page.getByRole('textbox', { name: 'Password' }).fill('definitely-wrong');
            await page.locator('[data-test="login-button"]').click();
            await page.waitForLoadState('networkidle');
        }
        await expect(page.getByText(/Too many login attempts/i)).toBeVisible();
    });
});
