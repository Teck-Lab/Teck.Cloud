import { dirname, join } from "node:path";
import { defineConfig } from "@playwright/test";

const discovery = process.env.COMMERCE_E2E_DISCOVERY_FILE;
if (!discovery) throw new Error("Missing private Commerce discovery channel");
const home = dirname(discovery);
const browserEnv: NodeJS.ProcessEnv = {
  ...process.env,
  COMMERCE_E2E_BROWSER_MARKER: process.env.COMMERCE_E2E_BROWSER_MARKER,
  HOME: home,
  XDG_DATA_HOME: join(home, ".local/share"),
};
delete browserEnv.COMMERCE_E2E_CONTROL_TOKEN;
delete browserEnv.COMMERCE_E2E_USER_PASSWORD;
delete browserEnv.COMMERCE_E2E_CONTROL_URL;
delete browserEnv.COMMERCE_E2E_DISCOVERY_FILE;
delete browserEnv.COMMERCE_E2E_DISCOVERY_JSON;
delete browserEnv.COMMERCE_E2E_RESULT_STAGE;
export default defineConfig({
  testDir: import.meta.dirname,
  testMatch: "commerce.spec.ts",
  outputDir: join(home, "playwright"),
  reporter: [["./reporter.ts"]],
  workers: 1,
  retries: 0,
  forbidOnly: true,
  timeout: 240_000,
  globalTimeout: 510_000,
  use: {
    browserName: "chromium",
    video: "off",
    screenshot: "off",
    trace: "off",
    launchOptions: {
      env: browserEnv,
    },
  },
});
