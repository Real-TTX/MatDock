// The pictures of the README (docs/images) from a throwaway demo installation with real Docker engines: scripts/readme-shots.sh sets it up
// (two docker:dind hosts homelab and office, a restic REST server nas, MatDock in Development, the tunnel to 127.0.0.1:4456) and runs this file:
//   node readme-shots.js seed [base]    the demo: the user Alex Weber, the environments, the stacks of tests/e2e/demo/<environment>/<stack>.yml,
//                                       the target "NAS (restic)", templates, schedules, backups, an update rule, a restart in the activity
//   node readme-shots.js shots [base]   every picture (MATOS_SHOTS_ONLY=name,name; MATOS_SHOTS_DIR another folder)
// The browser is Playwright's headless shell (never Edge or Chrome on Windows), --lang=en-GB, 1360 x 900 at 2x (a phone 390 x 844).
// The account is the test account admin@example.com / Start12345; the API key is the throwaway key of the demo (scripts/readme-shots.sh).
const { chromium } = require('playwright-core');
const fs = require('fs');
const path = require('path');

const PHASE = process.argv[2] || 'shots';
const BASE = (process.argv[3] || process.env.BASE || 'http://127.0.0.1:4456').replace(/\/$/, '');
const KEY = process.env.MATDOCK_SHOTS_KEY || 'readme-shots-key';
const USER = { username: 'admin@example.com', password: 'Start12345', name: 'Alex Weber' };
const OUT = path.resolve(process.env.MATOS_SHOTS_DIR || path.join(__dirname, '..', '..', 'docs', 'images'));
const ONLY = (process.env.MATOS_SHOTS_ONLY || '').split(',').map(s => s.trim()).filter(Boolean);
const STATE = path.join(__dirname, '.readme-shots-state.json');
const DEMO = path.join(__dirname, 'demo');
const DESKTOP = { viewport: { width: 1360, height: 900 }, deviceScaleFactor: 2, colorScheme: 'light' };
const PHONE = { viewport: { width: 390, height: 844 }, deviceScaleFactor: 2, isMobile: true, hasTouch: true, colorScheme: 'light' };
const ENVIRONMENTS = [
  { name: 'homelab', description: 'The server in the basement', host: 'homelab' },
  { name: 'office', description: 'The mini PC in the office', host: 'office' },
];
const NAS = { name: 'NAS (restic)', repository: 'rest:http://nas:8000/matdock', password: 'restic-demo-1' };

const sleep = ms => new Promise(r => setTimeout(r, ms));
const wanted = name => !ONLY.length || ONLY.includes(name);

async function api(method, url, body) {
  const res = await fetch(BASE + '/api/v1' + url, {
    method, headers: { 'X-Api-Key': KEY, 'Content-Type': 'application/json' }, body: body === undefined ? undefined : JSON.stringify(body),
  });
  const text = await res.text();
  let json = null;
  try { json = JSON.parse(text); } catch { /* not JSON */ }
  if (!res.ok) { console.log(`  ${method} ${url}: ${res.status} ${text.slice(0, 200)}`); }
  return json;
}

// the id of a container of a stack (the pages of a container take its id)
async function containerId(env, name) {
  const stacks = await api('GET', '/stacks?environment=' + env) || [];
  for (const stack of stacks) { for (const c of stack.containers || []) { if (c.name === name) { return c.id; } } }
  return name;
}

async function newPage(browser, options = DESKTOP) {
  const ctx = await browser.newContext({ ...options, locale: 'en-GB', timezoneId: 'Europe/Berlin', ...(fs.existsSync(STATE) ? { storageState: STATE } : {}) });
  const page = await ctx.newPage();
  page.setDefaultTimeout(60000);
  page.on('pageerror', e => console.log('  page error: ' + e.message));
  return page;
}

async function visit(page, url) {
  await page.goto(url.startsWith('http') ? url : BASE + url);
  await page.waitForLoadState('networkidle', { timeout: 15000 }).catch(() => {});
}

async function shot(page, name, options = {}) {
  if (!wanted(name)) { return; }
  await page.waitForLoadState('networkidle', { timeout: 15000 }).catch(() => {});
  await Promise.race([page.evaluate(() => document.fonts && document.fonts.ready).catch(() => {}), sleep(5000)]);
  await sleep(options.wait || 800);
  await page.screenshot({ path: path.join(OUT, name + '.png'), fullPage: !!options.full, caret: 'initial', animations: 'disabled' });
  console.log('  ' + name + '.png');
}

async function signIn(browser) {
  const ctx = await browser.newContext({ ...DESKTOP });
  const page = await ctx.newPage();
  await page.goto(BASE + '/Account/Login');
  await page.fill('#Input_Username', USER.username);
  await page.fill('#Input_Password', USER.password);
  await Promise.all([page.waitForURL(u => !/Login/i.test(u.toString())), page.locator('button[type=submit]').last().click()]);
  await ctx.storageState({ path: STATE });
  await ctx.close();
}

async function waitOperation(answer) {
  const id = answer && (answer.operationId || answer.operation && answer.operation.id || answer.id);
  if (!id) { await sleep(15000); return; }
  for (let i = 0; i < 120; i++) {
    const op = await api('GET', '/operations/' + id);
    if (op && /succeeded|failed|done|completed/i.test(op.status || op.state || '')) { console.log('    operation ' + id + ': ' + (op.status || op.state)); return; }
    await sleep(3000);
  }
}

async function seed(browser) {
  await signIn(browser);
  const page = await newPage(browser);

  // the person of the pictures: the test account with a name
  await visit(page, '/Users');
  const edit = page.locator('a[href*="/Users/Edit"]').first();
  if (await edit.count()) {
    await Promise.all([page.waitForLoadState('load'), edit.click()]);
    await page.fill('#Input_DisplayName', USER.name);
    await Promise.all([page.waitForLoadState('load'), page.locator('button[type=submit]', { hasText: 'Save' }).first().click()]);
  }

  // two Docker API hosts
  for (const env of ENVIRONMENTS) {
    await visit(page, '/Environments');
    if (await page.locator('a', { hasText: new RegExp('^' + env.name + '$') }).count()) { continue; }
    await visit(page, '/Environments/Edit');
    await page.fill('#Input_Name', env.name);
    await page.fill('#Input_Description', env.description);
    await page.selectOption('#ConnectionType', 'Tcp');
    await page.fill('#Input_Host', env.host);
    await page.fill('#Input_Port', '2375');
    await Promise.all([page.waitForLoadState('load'), page.locator('button[type=submit]', { hasText: 'Save' }).first().click()]);
    console.log('  environment ' + env.name + ': ' + page.url());
  }

  // the stacks of the demo, deployed with their images
  for (const env of ENVIRONMENTS) {
    for (const file of fs.readdirSync(path.join(DEMO, env.name)).filter(f => f.endsWith('.yml'))) {
      const name = file.replace(/\.yml$/, '');
      const answer = await api('PUT', `/stacks/${name}?environment=${env.name}`, { composeYaml: fs.readFileSync(path.join(DEMO, env.name, file), 'utf8'), deploy: true, pull: true });
      console.log('  stack ' + env.name + '/' + name);
      await waitOperation(answer);
    }
  }
  // staging is there, but stopped
  await waitOperation(await api('POST', '/stacks/staging/actions/stop?environment=office'));

  // the backup target and a backup of gitea there
  const targets = await api('GET', '/backup-targets') || [];
  let nas = (Array.isArray(targets) ? targets : targets.items || []).find(t => t.name === NAS.name);
  if (!nas) {
    nas = await api('POST', '/backup-targets', { name: NAS.name, type: 'Restic', resticRepository: NAS.repository, resticPassword: NAS.password });
  }
  console.log('  target: ' + JSON.stringify(nas).slice(0, 120));
  if (nas && nas.id) {
    // every stack once to the NAS (bundles: the compose file, its .env and its volumes)
    for (const env of ENVIRONMENTS) {
      for (const file of fs.readdirSync(path.join(DEMO, env.name)).filter(f => f.endsWith('.yml'))) {
        await waitOperation(await api('POST', `/stacks/${file.replace(/\.yml$/, '')}/backups?environment=${env.name}`, { targetId: nas.id }));
      }
    }
  }
  await page.context().close();
  await lists(browser);
  await extras(browser);
}

// fills the form of a page by field name (also the fields another choice hides) and saves it
async function saveForm(page, url, values) {
  await visit(page, url);
  await page.evaluate(entries => {
    for (const [name, value] of entries) {
      for (const field of document.getElementsByName('Input.' + name)) {
        if (field.type === 'hidden' && typeof value === 'boolean') { continue; }
        if (field.type === 'checkbox') { field.checked = value; } else { field.value = value; }
        field.dispatchEvent(new Event('change', { bubbles: true }));
      }
    }
  }, Object.entries(values));
  // the editor of the time writes the hidden field itself: a cron line goes in as the person types it
  if (values.Cron) {
    await page.locator('[data-cron-mode=custom]').click();
    await page.locator('[data-cron-text]').fill(values.Cron);
  }
  await Promise.all([page.waitForLoadState('load'), page.locator('button[type=submit]', { hasText: 'Save' }).first().click()]);
  await sleep(500);
}

// the templates and the schedules (each only once)
async function lists(browser) {
  await signIn(browser);
  const page = await newPage(browser);
  const templates = [
    ['Gitea', 'Development', 'Lightweight Git hosting with issues and pull requests', 'gitea/gitea:1.22', 3000],
    ['Jellyfin', 'Media', 'Media server for films, series and music', 'jellyfin/jellyfin:latest', 8096],
    ['Nextcloud', 'Office', 'Files, calendars and contacts for the whole team', 'nextcloud:30', 8080],
    ['Paperless-ngx', 'Office', 'Scan, OCR and search a document archive', 'ghcr.io/paperless-ngx/paperless-ngx:latest', 8000],
    ['Uptime Kuma', 'Monitoring', 'Self-hosted monitoring and status pages', 'louislam/uptime-kuma:1', 3001],
    ['Vaultwarden', 'Security', 'Password manager compatible with Bitwarden clients', 'vaultwarden/server:latest', 8222],
  ];
  const has = async (url, name) => { await visit(page, url); return (await page.locator('main').innerText()).includes(name); };
  for (const [Name, Category, Description, image, port] of templates) {
    if (await has('/Apps', Name)) { continue; }
    await saveForm(page, '/Apps/Edit', { Name, Category, Description, ComposeYaml: `services:\n  app:\n    image: ${image}\n    restart: unless-stopped\n    ports:\n      - "${port}:${port}"\n` });
  }
  const schedules = [
    { Name: 'Crash alarm', Action: 'Notify', Trigger: 'Event', Event: 'ContainerDied' },
    { Name: 'Host over a limit', Action: 'Notify', Trigger: 'Event', Event: 'HostThreshold' },
    { Name: 'Nightly stack backups', Action: 'BundleBackup', Trigger: 'Cron', Cron: 'CRON_TZ=Europe/Berlin 0 2 * * *', RetentionCount: '7' },
    { Name: 'Prune dangling images', Action: 'PruneImages', Trigger: 'Cron', Cron: 'CRON_TZ=Europe/Berlin 0 5 * * 0' },
    { Name: 'Vulnerability scan', Action: 'ScanImages', Trigger: 'Cron', Cron: 'CRON_TZ=Europe/Berlin 0 4 * * 1', NotifyOnResult: true },
    { Name: 'Weekly image updates', Action: 'UpdateStacks', Trigger: 'Cron', Cron: 'CRON_TZ=Europe/Berlin 0 5 * * 6', UpdateApply: false },
  ];
  for (const schedule of schedules) {
    if (!(await has('/Schedules', schedule.Name))) { await saveForm(page, '/Schedules/Edit', { ...schedule, Enabled: true }); }
  }
  await page.context().close();
}

// what the activity, the updates and the dashboard show: the rules of the update management, a look for updates, a restart by the person
async function extras(browser) {
  await api('PUT', '/update-rules/global/0', { mode: 1, checkEveryHours: 6, notifyAvailable: true });
  const envs = await api('GET', '/environments') || [];
  const office = (Array.isArray(envs) ? envs : envs.items || envs.environments || []).find(e => e.name === 'office');
  // office updates by itself at night (a backup first, put back when it does not start), the rest is said
  if (office) { await api('PUT', '/update-rules/environment/' + office.id, { mode: 2, windowStartHour: 3, windowEndHour: 5, windowTimeZone: 'Europe/Berlin', preBackup: true, rollback: true }); }
  await waitOperation(await api('POST', '/updates/check'));
  if (office) {
    await signIn(browser);
    const page = await newPage(browser);
    await visit(page, `/Containers/ContainerDetail?envId=${office.id}&id=${await containerId('office', 'intranet-web-1')}`);
    // Restart sits in the menu of the container: its form sent as the click would
    const sent = await Promise.all([page.waitForLoadState('load'), page.evaluate(() => {
      const b = [...document.querySelectorAll('form button')].find(x => x.textContent.trim() === 'Restart');
      if (b) { b.closest('form').requestSubmit(b); }
      return !!b;
    })]);
    console.log('  restart of intranet-web-1: ' + sent[1]);
    await sleep(5000);
    await page.context().close();
  }
}

async function shots(browser) {
  await signIn(browser);
  const scenes = [
    ['dashboard', '/'],
    ['stacks', '/Stacks'],
    ['containers', '/Containers'],
    ['environments', '/Environments'],
    ['volumes', '/Volumes'],
    ['backups-targets', '/Backups/Targets'],
    ['apps', '/Apps'],
    ['schedules', '/Schedules'],
    ['updates', '/Updates'],
    ['activity', '/Settings/Activity'],
  ];
  // what a scene does before its picture
  const before = {
    // the gitea row open to its db and gitea containers
    stacks: p => p.locator('[data-toggle-row][aria-label="Containers of gitea"]').first().click(),
    // the archives of the NAS: its line on the tab "Targets" leads there
    'backups-targets': async p => {
      const nas = (await api('GET', '/backup-targets') || []).find(t => t.name === NAS.name);
      if (nas) { await visit(p, '/Backups/Targets?targetId=' + nas.id); }
    },
  };
  for (const [name, url] of scenes) {
    if (!wanted(name)) { continue; }
    const page = await newPage(browser);
    await visit(page, url);
    if (before[name]) { await before[name](page).catch(e => console.log('  ' + name + ': ' + e.message.split('\n')[0])); }
    await shot(page, name);
    await page.context().close();
  }
  for (const [name, url] of [['dashboard-dark', '/'], ['stacks-dark', '/Stacks']]) {
    if (!wanted(name)) { continue; }
    const page = await newPage(browser, { ...DESKTOP, colorScheme: 'dark' });
    await visit(page, url);
    await shot(page, name);
    await page.context().close();
  }
  // the pages of one thing of homelab (its id from the API)
  const envs = await api('GET', '/environments') || [];
  const homelab = (Array.isArray(envs) ? envs : envs.items || envs.environments || []).find(e => e.name === 'homelab');
  const h = homelab ? homelab.id : 1;
  const deep = [
    ['container-detail', `/Containers/ContainerDetail?envId=${h}&id=${await containerId('homelab', 'gitea-gitea-1')}`, null],
    ['logs', `/Containers/Logs?envId=${h}&stack=gitea`, async p => {
      await p.waitForTimeout(3000);
      await p.fill('[data-log-search]', 'Starting');
      await p.press('[data-log-search]', 'Enter');
    }],
    ['files', `/Volumes/Files?envId=${h}&volume=gitea_gitea-data`, null],
    ['network-map', `/Networks/Map?envId=${h}`, null],
    ['image-scan', `/Images/Detail?envId=${h}&reference=${encodeURIComponent('gitea/gitea:1.22')}`, async p => {
      const scan = p.locator('button', { hasText: 'Scan now' }).first();
      if (await scan.count() && !(await p.getByText(/CVE-/).count())) {
        await Promise.all([p.waitForLoadState('load'), scan.click()]);
        for (let i = 0; i < 60 && !(await p.getByText(/CVE-|No vulnerabilities/).count()); i++) { await sleep(5000); await p.reload(); }
      }
      await p.getByText(/Vulnerabilit/).first().scrollIntoViewIfNeeded().catch(() => {});
    }],
  ];
  for (const [name, url, act] of deep) {
    if (!wanted(name)) { continue; }
    const page = await newPage(browser);
    await visit(page, url);
    if (act) { await act(page).catch(e => console.log('  ' + name + ': ' + e.message.split('\n')[0])); }
    await shot(page, name, { wait: 1500 });
    await page.context().close();
  }

  if (wanted('mobile-containers')) {
    const page = await newPage(browser, PHONE);
    await visit(page, '/Containers');
    await shot(page, 'mobile-containers');
    await page.context().close();
  }
  if (wanted('mobile-nav')) {
    const page = await newPage(browser, PHONE);
    await visit(page, '/');
    await page.locator('[data-nav-toggle]').click();
    await shot(page, 'mobile-nav');
    await page.context().close();
  }
}

(async () => {
  fs.mkdirSync(OUT, { recursive: true });
  const browser = await chromium.launch({ ...launchTarget(), headless: true, args: ['--lang=en-GB'] });
  try {
    if (PHASE === 'seed') { await seed(browser); } else if (PHASE === 'lists') { await lists(browser); } else if (PHASE === 'extras') { await extras(browser); } else { await shots(browser); }
  } finally {
    await browser.close();
  }
})().catch(e => { console.error(e); process.exit(1); });

function launchTarget() {
  if (process.platform !== 'win32') return {};
  const root = process.env.PLAYWRIGHT_BROWSERS_PATH && process.env.PLAYWRIGHT_BROWSERS_PATH !== '0'
    ? process.env.PLAYWRIGHT_BROWSERS_PATH : path.join(process.env.LOCALAPPDATA || '', 'ms-playwright');
  const shells = fs.existsSync(root) ? fs.readdirSync(root).filter(d => d.startsWith('chromium_headless_shell-')) : [];
  shells.sort((a, b) => Number(b.split('-')[1]) - Number(a.split('-')[1]));
  for (const d of shells) {
    const exe = path.join(root, d, 'chrome-headless-shell-win64', 'chrome-headless-shell.exe');
    if (fs.existsSync(exe)) return { executablePath: exe };
  }
  throw new Error(`No Playwright headless shell under ${root}: run "npx playwright-core install chromium-headless-shell" (never Edge or Chrome on Windows).`);
}
