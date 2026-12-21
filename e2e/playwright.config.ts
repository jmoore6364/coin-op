import { defineConfig, devices } from '@playwright/test';

/**
 * Playwright starts the whole app with Aspire (Postgres, RabbitMQ, Azurite, API, intake worker,
 * Angular) as a preview copy:
 * - COINOP_INSTANCE: throwaway containers, so your local data is never touched.
 * - COINOP_SAMPLE_DATA: the committed sample names (Owner, Acme LLC), never appsettings.Local.json.
 * - COINOP_WEB_PORT: the Angular app's port, which Playwright waits for.
 *
 * If something already answers on that port (a preview you left running), it is reused locally.
 */
const port = Number(process.env.E2E_PORT ?? 4310);
const baseURL = `http://localhost:${port}`;

export default defineConfig({
  testDir: './tests',
  fullyParallel: false, // one app, shared state
  workers: 1,
  forbidOnly: !!process.env.CI,
  retries: process.env.CI ? 1 : 0,
  reporter: [['list'], ['html', { open: 'never' }]],
  timeout: 30_000,
  expect: { timeout: 10_000 },
  use: {
    baseURL,
    trace: 'retain-on-failure',
    screenshot: 'only-on-failure',
  },
  projects: [{ name: 'chromium', use: { ...devices['Desktop Chrome'] } }],
  webServer: {
    command: 'dotnet run --project ../src/CoinOp.AppHost',
    url: baseURL,
    reuseExistingServer: !process.env.CI,
    timeout: 300_000, // the first run builds the solution and pulls container images
    stdout: 'ignore',
    stderr: 'pipe',
    env: {
      COINOP_INSTANCE: 'e2e',
      COINOP_SAMPLE_DATA: '1',
      COINOP_WEB_PORT: String(port),
    },
  },
});
