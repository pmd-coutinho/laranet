import { defineConfig } from '@playwright/test';

export default defineConfig({
    testDir: './specs',
    timeout: 30_000,
    retries: 0,
    use: {
        baseURL: process.env.BASE_URL ?? 'http://127.0.0.1:19527',
        headless: true,
    },
});
