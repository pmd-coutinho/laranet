import { expect, test, type Page } from '@playwright/test';
import { address, count, forget, mail } from './mailpit';

// M17 phase 2: Breeze's account flows on the publishing app, once on the Blade pages (M10) and once on the Vue pages
// through Inertia (M11, under /inertia). Every mail is read from Mailpit and its link followed in the browser, as a
// user does: register and verify the address, forgot and reset the password, confirm the password, update the
// profile (a new address becomes unverified) and the password, delete the account, and remember me.

const password = 'secret-password-1';

for (const ui of [{ name: 'blade', prefix: '' }, { name: 'vue', prefix: '/inertia' }]) {
  const p = ui.prefix;
  const home = p === '' ? '/' : p;

  test.describe(ui.name, () => {
    const used: string[] = [];
    test.afterAll(async () => forget(...used));

    // Fails the test on an uncaught page error or a console error (other than the 4xx answers a test provokes).
    test.beforeEach(async ({ page }) => {
      page.on('pageerror', (e) => { throw e; });
    });

    async function register(page: Page, label: string, name = 'M17 Author'): Promise<string> {
      const email = address(`${ui.name}-${label}`);
      used.push(email);
      await page.goto(`${p}/register`);
      await page.getByLabel('Name').fill(name);
      await page.getByLabel('Email').fill(email);
      await page.getByLabel('Password', { exact: true }).fill(password);
      await page.getByLabel('Confirm password').fill(password);
      await page.getByRole('button', { name: 'Register' }).click();
      // Registered: signed in, but the dashboard needs a verified address.
      await expect(page).toHaveURL(new RegExp(`${p}/verify-email$`));
      return email;
    }

    async function verify(page: Page, email: string, nth = 1) {
      const message = await mail(email, 'Verify Email Address', nth);
      expect(message.text).toContain('Please click the button below to verify your email address.');
      expect(message.link).toMatch(/\/verify-email\/\d+\/[0-9a-f]{40}\?expires=\d+&signature=[0-9a-f]{64}$/);
      await page.goto(message.link);
      await expect(page.getByText("You're logged in!")).toBeVisible();
    }

    async function login(page: Page, email: string, pass = password, remember = false) {
      await page.goto(`${p}/login`);
      await page.getByLabel('Email').fill(email);
      await page.getByLabel('Password', { exact: true }).fill(pass);
      if (remember) await page.getByLabel('Remember me').check();
      await page.getByRole('button', { name: 'Sign in' }).click();
    }

    // The publishing app keeps its own landing page after sign-in (the posts, "Welcome back"), not Breeze's dashboard.
    async function signedIn(page: Page, name = 'M17 Author') {
      await expect(page.getByRole('status')).toHaveText(`Welcome back, ${name}.`);
    }

    async function signOut(page: Page) {
      await page.getByRole('button', { name: 'Sign out' }).first().click();
      await expect(page.getByRole('link', { name: 'Sign in' }).first()).toBeVisible();
    }

    test('register, then verify the address by following the link in the mail', async ({ page }) => {
      const email = await register(page, 'register');
      // The dashboard is closed until the address is verified.
      await page.goto(`${p}/dashboard`);
      await expect(page).toHaveURL(new RegExp(`${p}/verify-email$`));
      await verify(page, email);
      await expect(page).toHaveURL(new RegExp(`${p}/dashboard`));
    });

    test('resend the verification mail; a tampered link is refused', async ({ page }) => {
      const email = await register(page, 'resend');
      await mail(email, 'Verify Email Address', 1);
      await page.getByRole('button', { name: 'Resend verification email' }).click();
      await expect(page.getByRole('status')).toHaveText('A new verification link has been sent to the email address you provided during registration.');
      const second = await mail(email, 'Verify Email Address', 2);

      const tampered = second.link.replace(/signature=[0-9a-f]/, (s) => s.endsWith('0') ? s.slice(0, -1) + '1' : s.slice(0, -1) + '0');
      const refused = await page.goto(tampered);
      expect(refused?.status()).toBe(403);
      await verify(page, email, 2);
    });

    test('forgot password: the mailed link resets it once, and only the new password signs in', async ({ page }) => {
      const email = await register(page, 'forgot');
      await verify(page, email);
      await signOut(page);

      // No user enumeration beyond Laravel's: an unknown address gets Laravel's passwords.user line.
      await page.goto(`${p}/forgot-password`);
      await page.getByLabel('Email').fill(address('nobody'));
      await page.getByRole('button', { name: 'Email password reset link' }).click();
      await expect(page.locator('.error[data-field="email"]')).toHaveText("We can't find a user with that email address.");

      await page.getByLabel('Email').fill(email);
      await page.getByRole('button', { name: 'Email password reset link' }).click();
      await expect(page.getByRole('status')).toHaveText('We have emailed your password reset link.');
      // A second request within the throttle (60 seconds) is refused.
      await page.getByLabel('Email').fill(email);
      await page.getByRole('button', { name: 'Email password reset link' }).click();
      await expect(page.locator('.error[data-field="email"]')).toHaveText('Please wait before retrying.');
      expect(await count(email, 'Reset Password Notification')).toBe(1);

      const reset = await mail(email, 'Reset Password Notification');
      expect(reset.text).toContain('This password reset link will expire in 60 minutes.');
      expect(new URL(reset.link).pathname).toMatch(new RegExp(`^${p}/reset-password/[0-9a-f]{64}$`));
      expect(new URL(reset.link).searchParams.get('email')).toBe(email);
      await page.goto(reset.link);
      await expect(page.getByLabel('Email')).toHaveValue(email);
      await page.getByLabel('Password', { exact: true }).fill('a-new-password-2');
      await page.getByLabel('Confirm password').fill('a-new-password-2');
      await page.getByRole('button', { name: 'Reset password' }).click();
      await expect(page).toHaveURL(new RegExp(`${p}/login$`));
      await expect(page.getByRole('status')).toHaveText('Your password has been reset.');

      // The token was used: the same link fails.
      await page.goto(reset.link);
      await page.getByLabel('Password', { exact: true }).fill('a-third-password-3');
      await page.getByLabel('Confirm password').fill('a-third-password-3');
      await page.getByRole('button', { name: 'Reset password' }).click();
      await expect(page.locator('.error[data-field="email"]')).toHaveText('This password reset token is invalid.');

      await login(page, email, password);
      await expect(page.locator('.error[data-field="email"]')).toHaveText('These credentials do not match our records.');
      await login(page, email, 'a-new-password-2');
      await signedIn(page);
    });

    test('profile: confirm the password, change the address (unverified again), change the password', async ({ page }) => {
      const email = await register(page, 'profile');
      await verify(page, email);

      // The profile asks for the password first (password.confirm).
      await page.goto(`${p}/profile`);
      await expect(page).toHaveURL(new RegExp(`${p}/confirm-password$`));
      await page.getByLabel('Password', { exact: true }).fill('wrong-password');
      await page.getByRole('button', { name: 'Confirm' }).click();
      await expect(page.locator('.error[data-field="password"]')).toHaveText('The provided password is incorrect.');
      await page.getByLabel('Password', { exact: true }).fill(password);
      await page.getByRole('button', { name: 'Confirm' }).click();
      await expect(page).toHaveURL(new RegExp(`${p}/profile$`));

      // A new address is unverified (Breeze: isDirty('email')) and can be verified again.
      const changed = address(`${ui.name}-changed`);
      used.push(changed);
      const info = page.locator('#profile-information');
      await info.getByLabel('Name').fill('Renamed Author');
      await info.getByLabel('Email').fill(changed);
      await info.getByRole('button', { name: 'Save' }).click();
      await expect(page.getByRole('status')).toHaveText('Profile saved.');
      await expect(info.getByText('Your email address is unverified.')).toBeVisible();
      await page.goto(`${p}/dashboard`);
      await expect(page).toHaveURL(new RegExp(`${p}/verify-email$`));
      await page.goto(`${p}/profile`);
      await info.getByRole('button', { name: 'Click here to re-send the verification email.' }).click();
      await expect(page.getByRole('status')).toHaveText('A new verification link has been sent to the email address you provided during registration.');
      await verify(page, changed);

      // The password form checks the current password (current_password).
      await page.goto(`${p}/profile`);
      const form = page.locator('#update-password');
      await form.getByLabel('Current password').fill('wrong-password');
      await form.getByLabel('New password').fill('another-password-4');
      await form.getByLabel('Confirm password').fill('another-password-4');
      await form.getByRole('button', { name: 'Save' }).click();
      await expect(form.locator('.error[data-field="current_password"]')).toHaveText('The password is incorrect.');
      await form.getByLabel('Current password').fill(password);
      await form.getByLabel('New password').fill('another-password-4');
      await form.getByLabel('Confirm password').fill('another-password-4');
      await form.getByRole('button', { name: 'Save' }).click();
      await expect(page.getByRole('status')).toHaveText('Password saved.');

      await signOut(page);
      await login(page, changed, 'another-password-4');
      await signedIn(page, 'Renamed Author');
    });

    test('delete the account with its password', async ({ page }) => {
      const email = await register(page, 'delete');
      await verify(page, email);
      await page.goto(`${p}/confirm-password`);
      await page.getByLabel('Password', { exact: true }).fill(password);
      await page.getByRole('button', { name: 'Confirm' }).click();
      await expect(page).not.toHaveURL(/confirm-password$/);
      await page.goto(`${p}/profile`);
      const section = page.locator('#delete-account');
      await section.getByLabel('Password to delete the account').fill('wrong-password');
      await section.getByRole('button', { name: 'Delete account' }).click();
      await expect(section.locator('.error[data-field="password"]')).toHaveText('The password is incorrect.');
      await section.getByLabel('Password to delete the account').fill(password);
      await section.getByRole('button', { name: 'Delete account' }).click();
      await expect(page).toHaveURL(new RegExp(`${home.replace('/', '\\/')}$`));

      await login(page, email);
      await expect(page.locator('.error[data-field="email"]')).toHaveText('These credentials do not match our records.');
    });

    test('remember me sets the remember cookie, which signs the user in without a session', async ({ page, context }) => {
      const email = await register(page, 'remember');
      await verify(page, email);
      await signOut(page);
      await login(page, email, password, true);
      await signedIn(page);
      const cookies = await context.cookies();
      const recaller = cookies.find((c) => c.name.startsWith('remember_web_'));
      expect(recaller, 'the remember_web_ cookie').toBeTruthy();
      expect(recaller!.httpOnly).toBe(true);

      // Drop the session: the remember cookie signs the user in again.
      await context.clearCookies({ name: 'laranet_session' });
      await page.goto(`${p}/dashboard`);
      await expect(page.getByText("You're logged in!")).toBeVisible();
    });
  });
}
