/* Сервис-воркер: кэш оболочки приложения, данные — всегда с сервера,
   push-уведомления о важных событиях. */
const CACHE = 'triada-v4';
const SHELL = [
  '/',
  '/index.html',
  '/offline.html',
  '/css/app.css',
  '/js/app.js',
  '/js/api.js',
  '/js/ui.js',
  '/js/store.js',
  '/js/views-schedule.js',
  '/js/views-me.js',
  '/js/views-admin.js',
  '/js/views-ops.js',
  '/js/views-feedback.js',
  '/js/views-search.js',
  '/manifest.webmanifest',
  '/icons/icon-192.png',
  '/icons/icon-512.png'
];

self.addEventListener('install', (event) => {
  event.waitUntil(caches.open(CACHE).then((c) => c.addAll(SHELL)).catch(() => {}));
  self.skipWaiting();
});

self.addEventListener('activate', (event) => {
  event.waitUntil(
    caches.keys().then((keys) => Promise.all(keys.filter((k) => k !== CACHE).map((k) => caches.delete(k))))
  );
  self.clients.claim();
});

self.addEventListener('fetch', (event) => {
  const url = new URL(event.request.url);
  if (event.request.method !== 'GET' || url.origin !== self.location.origin) return;
  if (url.pathname.startsWith('/api/')) {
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
    data: { link: data.link || '', kind: data.kind || 'info' }
  };
  event.waitUntil(self.registration.showNotification(title, options));
});

self.addEventListener('notificationclick', (event) => {
  event.notification.close();
  const link = (event.notification.data && event.notification.data.link) || '';
  const target = link ? new URL(link, self.location.origin).href : self.location.origin + '/';

  event.waitUntil((async () => {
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
