/* Сервис-воркер: кэш оболочки приложения, данные — всегда с сервера,
   push-уведомления о важных событиях. */
const CACHE = 'triada-v21';
const SHELL = [
  '/',
  '/index.html',
  '/offline.html',
  '/css/app.css',
  '/js/app.js',
  '/js/api.js',
  '/js/ui.js',
  '/js/store.js',
  '/js/ui-theme.js',
  '/js/views-schedule.js',
  '/js/views-me.js',
  '/js/views-admin.js',
  '/js/views-monitoring.js',
  '/js/views-notifications.js',
  '/js/views-sections.js',
  '/js/views-feedback.js',
  '/js/views-search.js',
  '/icons/icon-192.png',
  '/icons/icon-512.png',
  '/icons/logo-emblem.jpg',
  '/icons/pwa/emblem-192.png'
];

self.addEventListener('install', (event) => {
  event.waitUntil(caches.open(CACHE).then((c) => c.addAll(SHELL)).catch(() => {}));
  self.skipWaiting();
});

self.addEventListener('activate', (event) => {
  event.waitUntil((async () => {
    const keys = await caches.keys();
    await Promise.all(keys.filter((k) => k !== CACHE).map((k) => caches.delete(k)));
    await receiptFlush();
  })());
  self.clients.claim();
});

self.addEventListener('fetch', (event) => {
  const url = new URL(event.request.url);
  if (event.request.method !== 'GET' || url.origin !== self.location.origin) return;
  if (url.pathname.startsWith('/api/') || url.pathname === '/manifest.webmanifest') {
    event.respondWith(fetch(event.request));
    return;
  }
  event.respondWith(
    fetch(event.request)
      .then((res) => {
        const copy = res.clone();
        caches.open(CACHE).then((c) => c.put(event.request, copy)).catch(() => {});
        return res;
      })
      .catch(async () => {
        const cached = await caches.match(event.request);
        if (cached) return cached;
        // навигация без сети: сначала оболочка (данные подтянутся после связи),
        // затем понятная офлайн-страница
        if (event.request.mode === 'navigate') {
          return (await caches.match('/index.html')) || (await caches.match('/offline.html'));
        }
        return caches.match('/offline.html');
      })
  );
});

/* ---------- квитанции показа ---------- */
/* Если квитанцию не удалось отправить сразу, id ждёт в IndexedDB
   и уходит при следующем открытии приложения или следующем push. */
const RECEIPT_DB = 'triada-push';
const RECEIPT_STORE = 'receipts';
const RECEIPT_MAX = 50;

function receiptDb() {
  return new Promise((resolve, reject) => {
    const req = indexedDB.open(RECEIPT_DB, 1);
    req.onupgradeneeded = () => req.result.createObjectStore(RECEIPT_STORE, { keyPath: 'id' });
    req.onsuccess = () => resolve(req.result);
    req.onerror = () => reject(req.error);
  });
}

async function receiptPut(id, device) {
  const db = await receiptDb();
  await new Promise((resolve, reject) => {
    const tx = db.transaction(RECEIPT_STORE, 'readwrite');
    tx.objectStore(RECEIPT_STORE).put({ id: Number(id), device: Number(device) || 0, at: Date.now() });
    tx.oncomplete = resolve;
    tx.onerror = () => reject(tx.error);
  });
  db.close();
  // старые квитанции сверх лимита больше не нужны
  const all = await receiptList();
  if (all.length > RECEIPT_MAX) {
    const extra = all.slice(0, all.length - RECEIPT_MAX).map((x) => x.id);
    await receiptDelete(extra);
  }
}

async function receiptList() {
  const db = await receiptDb();
  const all = await new Promise((resolve, reject) => {
    const tx = db.transaction(RECEIPT_STORE, 'readonly');
    const req = tx.objectStore(RECEIPT_STORE).getAll();
    req.onsuccess = () => resolve(req.result || []);
    req.onerror = () => reject(req.error);
  });
  db.close();
  return all.sort((a, b) => (a.at || 0) - (b.at || 0));
}

async function receiptDelete(ids) {
  if (!ids.length) return;
  const db = await receiptDb();
  await new Promise((resolve, reject) => {
    const tx = db.transaction(RECEIPT_STORE, 'readwrite');
    const store = tx.objectStore(RECEIPT_STORE);
    ids.forEach((id) => store.delete(Number(id)));
    tx.oncomplete = resolve;
    tx.onerror = () => reject(tx.error);
  });
  db.close();
}

async function receiptSend(ids, device) {
  const body = { ids: ids.map(Number) };
  // id подписки: сервер отметит показ только на этом устройстве
  if (device) body.device = Number(device);
  const res = await fetch('/api/push/receipt', {
    method: 'POST',
    credentials: 'include',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(body)
  });
  if (!res.ok) throw new Error('receipt ' + res.status);
}

async function receiptReport(ids, device) {
  const list = (Array.isArray(ids) ? ids : [ids]).map(Number).filter((x) => x > 0);
  if (!list.length) return;
  try {
    await receiptSend(list, device);
  } catch {
    // каждая квитанция ждёт отдельно: одна неотправленная не тянет за собой остальные
    for (const id of list) {
      try { await receiptPut(id, device); } catch { /* без IndexedDB квитанция теряется */ }
    }
  }
}

/* Значок на иконке приложения: сколько непрочитанных. */
async function refreshBadge() {
  try {
    if (typeof self.navigator === 'undefined' || !self.navigator.setAppBadge) return;
    const res = await fetch('/api/me/notifications/count', { credentials: 'include' });
    if (!res.ok) return;
    const d = await res.json();
    const count = Number(d.unread) || 0;
    if (count > 0) await self.navigator.setAppBadge(count);
    else await self.navigator.clearAppBadge();
  } catch { /* значок не критичен */ }
}

async function receiptFlush() {
  let items = [];
  try { items = await receiptList(); } catch { return; }
  if (!items.length) return;
  // у каждого устройства своя группа: одно устройство не отмечает показ другому
  const groups = new Map();
  for (const item of items.slice(0, RECEIPT_MAX)) {
    const dev = Number(item.device) || 0;
    if (!groups.has(dev)) groups.set(dev, []);
    groups.get(dev).push(item.id);
  }
  const sent = [];
  for (const [dev, ids] of groups) {
    try {
      await receiptSend(ids, dev);
      sent.push(...ids);
    } catch { /* попробуем при следующем открытии */ }
  }
  if (sent.length) {
    try { await receiptDelete(sent); } catch { /* повторим позже */ }
  }
}

self.addEventListener('message', (event) => {
  if (event.data && event.data.type === 'flush-receipts') {
    event.waitUntil(receiptFlush());
  }
});

/* ---------- push-уведомления ---------- */
self.addEventListener('push', (event) => {
  let data = {};
  try {
    data = event.data ? event.data.json() : {};
  } catch {
    data = { title: 'ТриадА', body: event.data ? event.data.text() : '' };
  }
  const title = data.title || 'ТриадА';
  const options = {
    body: data.body || '',
    icon: '/icons/icon-192.png',
    badge: '/icons/icon-192.png',
    // один тег на уведомление: повторная доставка заменит плашку, а не добавит вторую
    tag: data.tag || 'triada',
    renotify: false,
    // тревоги не прячутся под другими плашками и не затихают сами
    requireInteraction: data.kind === 'alert',
    silent: false,
    data: { id: data.id || 0, link: data.link || '', kind: data.kind || 'info', device: data.device || 0 }
  };
  // сводка приходит без id, но со списком: показ относится ко всем её уведомлениям.
  // Новый сервер всегда присылает ids; data.id — запасной путь для старых сборок.
  const receiptIds = Array.isArray(data.ids) && data.ids.length ? data.ids : (data.id ? [data.id] : []);
  event.waitUntil((async () => {
    await self.registration.showNotification(title, options);
    // квитанция о показе: сервер отличает «push-служба приняла» от «плашка появилась»
    await receiptReport(receiptIds, data.device);
    // заодно повторяем квитанции, которые не ушли в прошлый раз
    await receiptFlush();
    await refreshBadge();
  })());
});

self.addEventListener('notificationclick', (event) => {
  event.notification.close();
  const data = event.notification.data || {};
  const link = data.link || '';
  const target = link ? new URL(link, self.location.origin).href : self.location.origin + '/';

  event.waitUntil((async () => {
    // клик по плашке = прочитано: счётчик и значок обновляются на всех устройствах
    if (data.id) {
      try {
        await fetch('/api/ops/notifications/read', {
          method: 'POST',
          credentials: 'include',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify({ id: Number(data.id) })
        });
        await refreshBadge();
      } catch { /* прочтение не должно мешать открытию */ }
    }
    const windows = await self.clients.matchAll({ type: 'window', includeUncontrolled: true });
    for (const client of windows) {
      if (new URL(client.url).origin !== self.location.origin) continue;
      // данные подтянутся заново, а хэш переведёт кабинет на нужный раздел
      try { await client.navigate(target); } catch { /* вкладка могла закрыться */ }
      try { await client.focus(); } catch { /* фокус не критичен */ }
      return;
    }
    await self.clients.openWindow(target);
  })());
});
