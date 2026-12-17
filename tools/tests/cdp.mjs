// Общий запуск браузера без окна (Chrome или Edge) и связь с ним по CDP.
// Используется проверками интерфейса: ui-width.mjs и ui-smoke.mjs.

import { spawn } from 'node:child_process';
import { existsSync, mkdtempSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';

export const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

export function arg(name, fallback = '') {
  const i = process.argv.indexOf(`--${name}`);
  return i > 0 && process.argv[i + 1] ? process.argv[i + 1] : fallback;
}

// Адрес стенда, логин и пароль из аргументов или переменных TRIADA_UI_*.
export function loginOptions(defaultUrl) {
  const base = arg('url', process.env.TRIADA_UI_URL || defaultUrl).replace(/\/+$/, '');
  const login = arg('login', process.env.TRIADA_UI_LOGIN || '');
  const password = arg('password', process.env.TRIADA_UI_PASSWORD || '');
  if (!login || !password) {
    console.error('Укажите --login и --password или переменные TRIADA_UI_LOGIN и TRIADA_UI_PASSWORD.');
    process.exit(2);
  }
  return { base, login, password };
}

export function findBrowser() {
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

export class Cdp {
  constructor(ws) {
    this.ws = ws;
    this.id = 0;
    this.pending = new Map();
    this.exceptions = [];
    ws.addEventListener('message', (e) => {
      const msg = JSON.parse(typeof e.data === 'string' ? e.data : e.data.toString());
      if (msg.method === 'Runtime.exceptionThrown') {
        const d = msg.params?.exceptionDetails;
        this.exceptions.push(d?.exception?.description || d?.text || 'exception');
        return;
      }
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

// Запускает браузер без окна, открывает пустую вкладку и возвращает
// связь cdp и функцию close для уборки за собой.
export async function openBrowser({ width = 1280, height = 900 } = {}) {
  const port = 9200 + Math.floor(Math.random() * 400);
  const profile = mkdtempSync(join(tmpdir(), 'triada-cdp-'));
  const browser = spawn(findBrowser(), [
    '--headless=new', '--disable-gpu', '--no-first-run', '--no-default-browser-check',
    `--remote-debugging-port=${port}`, `--user-data-dir=${profile}`, `--window-size=${width},${height}`
  ], { stdio: 'ignore' });

  let ws;
  const close = async () => {
    try { ws?.close(); } catch { /* уже закрыт */ }
    browser.kill();
    await sleep(700);
    try { rmSync(profile, { recursive: true, force: true }); }
    catch { /* Windows может держать профиль ещё секунду — не мешает проверке */ }
  };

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
      width, height, deviceScaleFactor: 1, mobile: false
    });
    return { cdp, close };
  } catch (e) {
    await close();
    throw e;
  }
}

// Открывает страницу, входит под логином и возвращает сведения о пользователе.
export async function signIn(cdp, base, login, password) {
  await cdp.send('Page.navigate', { url: `${base}/?cdp=0` });
  await cdp.waitFor("document.readyState === 'complete'");
  const status = await cdp.eval(`fetch('/api/auth/login', {
    method: 'POST', headers: { 'Content-Type': 'application/json' },
    body: ${JSON.stringify(JSON.stringify({ login, password }))}
  }).then((r) => r.status)`);
  if (status !== 200) throw new Error(`Вход не удался: HTTP ${status}.`);
  return cdp.eval("fetch('/api/auth/me').then((r) => r.json())");
}
