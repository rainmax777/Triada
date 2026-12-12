// Проверка ширины на телефоне: страница не должна быть шире экрана.
//
// Запуск (нужен работающий стенд и любая учётная запись):
//   bun tools/tests/ui-width.mjs --url http://127.0.0.1:5090 --login owner --password ...
// Логин и пароль можно задать переменными TRIADA_UI_LOGIN и TRIADA_UI_PASSWORD.
// Браузер: Chrome из стандартной папки, Edge или путь в CHROME_PATH.
//
// Скрипт открывает главные маршруты роли в окне 390×844 и сравнивает
// document.documentElement.scrollWidth с window.innerWidth.

import { spawn } from 'node:child_process';
import { existsSync, mkdtempSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';

const WIDTH = 390;
const HEIGHT = 844;

const ROUTES = {
  owner: ['dashboard', 'calendar', 'students', 'notifications'],
  admin: ['dashboard', 'calendar', 'students', 'notifications'],
  trainer: ['dashboard', 'calendar', 'trainer-students', 'notifications'],
  student: ['me', 'me-schedule', 'me-subscriptions', 'notifications'],
  parent: ['me', 'me-schedule', 'me-subscriptions', 'notifications']
};

function arg(name, fallback = '') {
  const i = process.argv.indexOf(`--${name}`);
  return i > 0 && process.argv[i + 1] ? process.argv[i + 1] : fallback;
}

const base = arg('url', process.env.TRIADA_UI_URL || 'http://127.0.0.1:5090').replace(/\/+$/, '');
const login = arg('login', process.env.TRIADA_UI_LOGIN || '');
const password = arg('password', process.env.TRIADA_UI_PASSWORD || '');

if (!login || !password) {
  console.error('Укажите --login и --password или переменные TRIADA_UI_LOGIN и TRIADA_UI_PASSWORD.');
  process.exit(2);
}

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

function findBrowser() {
  const candidates = [
    process.env.CHROME_PATH,
    'C:\\Program Files\\Google\\Chrome\\Application\\chrome.exe',
    'C:\\Program Files (x86)\\Google\\Chrome\\Application\\chrome.exe',
    'C:\\Program Files (x86)\\Microsoft\\Edge\\Application\\msedge.exe',
    'C:\\Program Files\\Microsoft\\Edge\\Application\\msedge.exe'
  ].filter(Boolean);
  const found = candidates.find((p) => existsSync(p));
  if (!found) {
    console.error('Не нашёл Chrome или Edge. Задайте путь в CHROME_PATH.');
    process.exit(2);
  }
  return found;
}

class Cdp {
  constructor(ws) {
    this.ws = ws;
    this.id = 0;
    this.pending = new Map();
    ws.addEventListener('message', (e) => {
      const msg = JSON.parse(typeof e.data === 'string' ? e.data : e.data.toString());
      const p = this.pending.get(msg.id);
      if (!p) return;
      this.pending.delete(msg.id);
      if (msg.error) p.reject(new Error(msg.error.message));
      else p.resolve(msg.result);
    });
  }

  send(method, params = {}) {
    const id = ++this.id;
    return new Promise((resolve, reject) => {
      this.pending.set(id, { resolve, reject });
      this.ws.send(JSON.stringify({ id, method, params }));
    });
  }

  async eval(expression) {
    const res = await this.send('Runtime.evaluate', {
      expression, awaitPromise: true, returnByValue: true
    });
    if (res.exceptionDetails) throw new Error(res.exceptionDetails.text);
    return res.result.value;
  }

  async waitFor(expression, timeoutMs = 10000) {
    const end = Date.now() + timeoutMs;
    while (Date.now() < end) {
      try {
        if (await this.eval(expression)) return true;
      } catch { /* страница ещё грузится */ }
      await sleep(150);
    }
    return false;
  }
}

async function main() {
  const port = 9200 + Math.floor(Math.random() * 400);
  const profile = mkdtempSync(join(tmpdir(), 'triada-width-'));
  const browser = spawn(findBrowser(), [
    '--headless=new', '--disable-gpu', '--no-first-run', '--no-default-browser-check',
    `--remote-debugging-port=${port}`, `--user-data-dir=${profile}`, `--window-size=${WIDTH},${HEIGHT}`
  ], { stdio: 'ignore' });

  let ws;
  try {
    let version = null;
    for (let i = 0; i < 50 && !version; i++) {
      await sleep(200);
      try {
        version = await (await fetch(`http://127.0.0.1:${port}/json/version`)).json();
      } catch { /* браузер ещё стартует */ }
    }
    if (!version) throw new Error('Браузер не запустился за 10 секунд.');

    const target = await (await fetch(`http://127.0.0.1:${port}/json/new?about:blank`, { method: 'PUT' })).json();
    ws = new WebSocket(target.webSocketDebuggerUrl);
    await new Promise((resolve, reject) => {
      ws.addEventListener('open', resolve, { once: true });
      ws.addEventListener('error', reject, { once: true });
    });
    const cdp = new Cdp(ws);
    await cdp.send('Page.enable');
    await cdp.send('Runtime.enable');
    await cdp.send('Emulation.setDeviceMetricsOverride', {
      width: WIDTH, height: HEIGHT, deviceScaleFactor: 1, mobile: false
    });

    await cdp.send('Page.navigate', { url: `${base}/?width-check=0` });
    await cdp.waitFor("document.readyState === 'complete'");

    const status = await cdp.eval(`fetch('/api/auth/login', {
      method: 'POST', headers: { 'Content-Type': 'application/json' },
      body: ${JSON.stringify(JSON.stringify({ login, password }))}
    }).then((r) => r.status)`);
    if (status !== 200) throw new Error(`Вход не удался: HTTP ${status}.`);

    const me = await cdp.eval("fetch('/api/auth/me').then((r) => r.json())");
    const routes = ROUTES[me.role];
    if (!routes) throw new Error(`Неизвестная роль: ${me.role}`);

    console.log(`Ширина окна ${WIDTH} px · ${base} · роль ${me.role}`);
    let failed = 0;
    for (const route of routes) {
      const url = `${base}/?width-check=${encodeURIComponent(route)}#/${route}`;
      await cdp.send('Page.navigate', { url });
      const ready = await cdp.waitFor("!!document.querySelector('.topbar') && document.readyState === 'complete'");
      await sleep(500);
      if (!ready) {
        console.log(`  [fail] #/${route}: страница не загрузилась`);
        failed++;
        continue;
      }
      const m = await cdp.eval(`({
        inner: window.innerWidth,
        page: document.documentElement.scrollWidth,
        title: document.querySelector('#page-title')?.textContent || ''
      })`);
      const ok = m.page <= m.inner + 1;
      if (!ok) failed++;
      console.log(`  ${ok ? '[ ok ]' : '[fail]'} #/${route} · «${m.title}» · экран ${m.inner}, страница ${m.page}`);
    }

    console.log(failed === 0 ? '\nПереполнения нет.' : `\nМаршрутов с переполнением: ${failed}.`);
    process.exitCode = failed === 0 ? 0 : 1;
  } finally {
    try { ws?.close(); } catch { /* уже закрыт */ }
    browser.kill();
    await sleep(700);
    try { rmSync(profile, { recursive: true, force: true }); }
    catch { /* Windows может держать профиль ещё секунду — не мешает проверке */ }
  }
}

main().catch((e) => {
  console.error('Ошибка: ' + e.message);
  process.exit(2);
});
