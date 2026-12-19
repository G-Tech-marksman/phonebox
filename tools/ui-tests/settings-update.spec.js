const { test, expect } = require('@playwright/test');

// A waiting update shows in the settings page's header, seen from every section: Updates is its own
// sidebar item, so the button runs the same update as the card's "Update now".
async function open(page, status, installed = true) {
  // land on a non-Updates hash first so auth/boot finishes with #save visible (Updates is admin-only)
  await page.goto('/settings/#shortcuts');
  await expect(page.locator('#save')).toBeVisible();
  await page.evaluate(([st, installed]) => {
    const original = window.fetch;
    window.applied = 0;
    window.apkChecked = 0;
    window.apkDownloaded = 0;
    window.updateStatus = st;
    window.fetch = (url, options) => {
      const path = String(url);
      if (path === '/api/update') return Promise.resolve(Response.json({ status: window.updateStatus, auto: true, installed, zipUpload: installed }));
      if (path === '/api/update/check') {
        window.apkChecked++;
        return Promise.resolve(Response.json(window.updateStatus));
      }
      if (path === '/api/update/apply') { window.applied++; return Promise.resolve(Response.json({ ok: true })); }
      if (path === '/api/update/apk') {
        window.apkDownloaded++;
        return Promise.resolve(new Response(new Blob(['apk-bytes']), {
          status: 200,
          headers: { 'Content-Type': 'application/vnd.android.package-archive', 'Content-Disposition': 'attachment; filename="PhoneBox.apk"' },
        }));
      }
      return original(url, options);
    };
    return loadInfo();
  }, [status, installed]);
  return page.locator('#updTop');
}
const status = (over) => ({ agentVersion: '0.9.22', appVersion: '0.9.22', latest: '0.9.23', agentUpdate: false, appUpdate: false,
  lastCheck: Date.now(), state: 'idle', error: null, progress: null, apkLatest: null, apkUrl: null, apkName: null, ...over });

test('no update, no button in the header', async ({ page }) => {
  const top = await open(page, status({ latest: '0.9.22' }));
  await expect(top).toBeHidden();
});

test('an update shows in the header on every section, and the button installs it', async ({ page }) => {
  page.on('dialog', (d) => d.accept());
  const top = await open(page, status({ agentUpdate: true, appUpdate: true }));
  await expect(top).toBeVisible();
  await expect(top).toHaveText('Update to 0.9.23');
  await expect(top).toHaveAttribute('title', /0\.9\.22 → 0\.9\.23/);
  await page.goto('/settings/#webhooks'); // same document: the header stays
  await expect(top).toBeVisible();
  await top.click();
  await expect.poll(() => page.evaluate(() => window.applied)).toBe(1);
});

test('the header button waits for unsaved changes, since the agent restarts', async ({ page }) => {
  const top = await open(page, status({ agentUpdate: true }));
  await page.goto('/settings/#general');
  const theme = page.locator('[data-bind="display.theme"]');
  await theme.selectOption((await theme.inputValue()) === 'graphite' ? 'warm' : 'graphite');
  await expect(page.locator('#save')).toBeEnabled();
  await top.click();
  await expect(page.locator('#toast')).toContainText('Save your changes first');
  expect(await page.evaluate(() => window.applied)).toBe(0);
});

test('while the update runs the button says so and cannot be pressed again', async ({ page }) => {
  const top = await open(page, status({ agentUpdate: true, state: 'updating agent' }));
  await expect(top).toHaveText('Updating…');
  await expect(top).toBeDisabled();
});

test('a copy outside the installed folder gets no update button for itself, only for the phone app', async ({ page }) => {
  // it never updates itself (#497): a button would do nothing; the Updates card says why instead
  const top = await open(page, status({ agentUpdate: true }), false);
  await expect(top).toBeHidden();
  await expect(page.locator('#updApply')).toBeHidden();
  await expect(page.locator('#updInfo')).toContainText('not the installed copy');
  await page.evaluate(() => { window.updateStatus = { ...window.updateStatus, appUpdate: true }; return loadInfo(); });
  await expect(top).toBeVisible();
  await expect(top).not.toHaveAttribute('title', /Agent:/);
});

test('Check latest APK and Download latest APK are on Updates', async ({ page }) => {
  await open(page, status({
    apkLatest: '0.9.29-gtech.27',
    apkUrl: 'https://example/PhoneBox.apk',
    apkName: 'PhoneBox.apk',
  }));
  await page.goto('/settings/#updates');
  await expect(page.locator('#updApkCheck')).toBeVisible();
  await expect(page.locator('#updApkCheck')).toHaveText('Check latest APK');
  await expect(page.locator('#updApkDownload')).toBeVisible();
  await expect(page.locator('#updApkDownload')).toHaveText('Download latest APK');
  await expect(page.locator('#updApkInfo')).toContainText('0.9.29-gtech.27');
});

test('Check latest APK runs the GitHub check', async ({ page }) => {
  await open(page, status({
    apkLatest: '0.9.29-gtech.28',
    apkUrl: 'https://example/PhoneBox-0.9.29-gtech.28.apk',
    apkName: 'PhoneBox-0.9.29-gtech.28.apk',
  }));
  await page.goto('/settings/#updates');
  await page.locator('#updApkCheck').click();
  await expect.poll(() => page.evaluate(() => window.apkChecked)).toBe(1);
  await expect(page.locator('#updApkState')).toContainText(/0\.9\.29-gtech\.28/);
});

test('Download latest APK fetches the APK file', async ({ page }) => {
  await open(page, status({
    apkLatest: '0.9.29-gtech.27',
    apkUrl: 'https://example/PhoneBox.apk',
    apkName: 'PhoneBox.apk',
  }));
  await page.goto('/settings/#updates');
  await page.locator('#updApkDownload').click();
  await expect.poll(() => page.evaluate(() => window.apkDownloaded)).toBe(1);
  await expect(page.locator('#updApkState')).toContainText(/PhoneBox\.apk/);
});

test('Download latest APK stays hidden until an APK URL is known', async ({ page }) => {
  await open(page, status({ latest: '0.9.22' }));
  await page.goto('/settings/#updates');
  await expect(page.locator('#updApkDownload')).toBeHidden();
});
