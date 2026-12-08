const HEADERS = { 'Content-Type': 'application/json' };
const VIEW_KEY = 'triada.viewRole';
const VIEW_USER_KEY = 'triada.viewUser';

function requestHeaders(json = true) {
  const headers = json ? { ...HEADERS } : {};
  try {
    const view = localStorage.getItem(VIEW_KEY);
    if (view) headers['X-Triada-View-Role'] = view;
    const viewUser = localStorage.getItem(VIEW_USER_KEY);
    if (viewUser) headers['X-Triada-View-User'] = viewUser;
  } catch { /* localStorage может быть недоступен */ }
  return headers;
}

export class ApiError extends Error {
  constructor(message, status) {
    super(message);
    this.name = 'ApiError';
    this.status = status;
  }
}

export const OFFLINE_MESSAGE = 'Нет связи с сервером. Проверьте, что компьютер со школой включён.';

const offlineError = () => new ApiError(OFFLINE_MESSAGE, 0);

function notifyConnection(online) {
  try {
    window.dispatchEvent(new CustomEvent(online ? 'triada:online' : 'triada:offline'));
  } catch { /* окно могло быть закрыто */ }
}

async function fetchWithRetry(path, init, method) {
  const call = () => fetch(path, init);
  try {
    return await call();
  } catch {
    // чтение повторяем один раз: связь часто пропадает на пару секунд
    if (method !== 'GET') throw new Error('offline');
    await new Promise((resolve) => setTimeout(resolve, 1200));
    try { return await call(); } catch { throw new Error('offline'); }
  }
}

async function request(path, { method = 'GET', body, idempotencyKey } = {}) {
  const headers = requestHeaders(body !== undefined);
  if (idempotencyKey) headers['Idempotency-Key'] = idempotencyKey;
  let res;
  try {
    res = await fetchWithRetry(path, {
      method,
      headers,
      body: body === undefined ? undefined : JSON.stringify(body),
      credentials: 'same-origin',
      cache: 'no-store'
    }, method);
  } catch {
    notifyConnection(false);
    throw offlineError();
  }
  notifyConnection(true);

  if (res.status === 401 && !path.startsWith('/api/auth/login')) {
    window.dispatchEvent(new CustomEvent('triada:unauthorized'));
  }

  const type = res.headers.get('content-type') || '';
  const data = type.includes('application/json') ? await res.json().catch(() => null) : await res.text();
  if (!res.ok) {
    const message = data && typeof data === 'object' && data.error ? data.error : `Ошибка ${res.status}`;
    throw new ApiError(message, res.status);
  }
  return data;
}

export const api = {
  get: (path) => request(path),
  post: (path, body = {}) => request(path, { method: 'POST', body }),
  postForm: async (path, formData) => {
    let res;
    try {
      res = await fetch(path, {
        method: 'POST',
        headers: requestHeaders(false),
        body: formData,
        credentials: 'same-origin',
        cache: 'no-store'
      });
    } catch {
      notifyConnection(false);
      throw offlineError();
    }
    notifyConnection(true);
    const type = res.headers.get('content-type') || '';
    const data = type.includes('application/json') ? await res.json().catch(() => null) : await res.text();
    if (!res.ok) {
      const message = data && typeof data === 'object' && data.error ? data.error : `Ошибка ${res.status}`;
      throw new ApiError(message, res.status);
    }
    return data;
  },
  put: (path, body = {}) => request(path, { method: 'PUT', body }),
  del: (path) => request(path, { method: 'DELETE' }),
  postOnce: (path, body = {}, idempotencyKey = '') =>
    request(path, { method: 'POST', body, idempotencyKey })
};
