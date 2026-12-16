import { expect } from '@playwright/test';

// Mailpit's HTTP API (the laranet-mailpit container: SMTP 127.0.0.1:19390, API 127.0.0.1:19391). The server is
// shared, so every test writes to its own new address and reads only the mail sent to it.
const api = process.env.MAILPIT_API ?? 'http://127.0.0.1:19391';

export interface Mail {
  id: string;
  subject: string;
  to: string;
  text: string;
  html: string;
  /** The button's link: the first URL in the text body with a path (the header's link is APP_URL alone). */
  link: string;
}

/** A new address on the reserved .test domain, unique to this run. */
export function address(label: string): string {
  return `m17-${label}-${Date.now()}-${Math.random().toString(36).slice(2, 8)}@example.test`;
}

async function search(to: string, subject: string): Promise<{ ID: string; Subject: string }[]> {
  const query = encodeURIComponent(`to:"${to}" subject:"${subject}"`);
  const response = await fetch(`${api}/api/v1/search?query=${query}&limit=50`);
  expect(response.ok, `Mailpit search answered ${response.status}`).toBe(true);
  const body = (await response.json()) as { messages: { ID: string; Subject: string; Created: string }[] };
  // Oldest first, so mails[n] is the (n+1)th one sent.
  return body.messages.sort((a, b) => a.Created.localeCompare(b.Created));
}

/** Waits until `count` mails with this subject reached `to`, and returns the last one. */
export async function mail(to: string, subject: string, count = 1): Promise<Mail> {
  let found: { ID: string; Subject: string }[] = [];
  await expect.poll(async () => (found = await search(to, subject)).length, {
    message: `${count} mail(s) "${subject}" to ${to}`, intervals: [250, 500, 1000], timeout: 20_000,
  }).toBeGreaterThanOrEqual(count);
  const id = found[count - 1].ID;
  const response = await fetch(`${api}/api/v1/message/${id}`);
  expect(response.ok).toBe(true);
  const message = (await response.json()) as { ID: string; Subject: string; To: { Address: string }[]; Text: string; HTML: string };
  const link = [...message.Text.matchAll(/https?:\/\/[^\s)\]]+/g)].map((m) => m[0]).find((url) => new URL(url).pathname.length > 1);
  expect(link, `a link in "${subject}"`).toBeTruthy();
  return { id, subject: message.Subject, to: message.To[0].Address, text: message.Text, html: message.HTML, link: link! };
}

/** How many mails with this subject reached `to`. */
export async function count(to: string, subject: string): Promise<number> {
  return (await search(to, subject)).length;
}

/** Deletes the mail sent to these addresses, so the shared server does not fill up. */
export async function forget(...addresses: string[]): Promise<void> {
  for (const to of addresses) {
    await fetch(`${api}/api/v1/search?query=${encodeURIComponent(`to:"${to}"`)}`, { method: 'DELETE' });
  }
}
