import { api } from './api.js';
import { isOwner, groupOptions, studentOptions, directionOptions, locationOptions } from './store.js';
import {
  esc, money, fmtDate, fmtDateTime, todayISO, isoDate, openModal, confirmBox, field, formValues,
  toast, table, emptyState, DOW, attendanceBadge, roleLabel, head, errorNotice
} from './ui.js';

const TAB_KEY = 'triada.opsTab';
const TABS = [
  ['monitoring', 'Мониторинг'],
  ['notifications', 'Уведомления'],
  ['conflicts', 'Конфликты'],
  ['trials', 'Пробные и ожидание'],
  ['reconciliation', 'Сверка оплат'],
  ['analytics', 'Аналитика'],
  ['import', 'Импорт Excel'],
  ['selfcheck', 'Самопроверка']
];

const statusLabels = {
  new: 'Новая', scheduled: 'Записан', attended: 'Пришёл', converted: 'Купил', declined: 'Отказ',
  waiting: 'Ожидает', offered: 'Предложено', enrolled: 'Зачислен', cancelled: 'Отменён'
};
const statusBadge = (s) => {
  const cls = s === 'converted' || s === 'enrolled' ? 'good'
    : s === 'declined' || s === 'cancelled' ? 'bad'
      : s === 'attended' || s === 'offered' ? 'info' : '';
  return `<span class="badge ${cls}">${esc(statusLabels[s] || s || '—')}</span>`;
};
const fmtSize = (n) => n >= 1024 ** 3 ? (n / 1024 ** 3).toFixed(1) + ' ГБ'
  : n >= 1024 ** 2 ? (n / 1024 ** 2).toFixed(1) + ' МБ' : Math.max(1, Math.round(n / 1024)) + ' КБ';
const fmtMemory = (used, total) => (Number(total) > 0
  ? `${fmtSize(Number(used) || 0)} / ${fmtSize(Number(total))}`
  : '—');
const metric = (label, value, hint = '', act = '', key = '', actText = 'нажмите, чтобы посмотреть список') => `
  <div class="card" style="padding:14px${act ? ';cursor:pointer' : ''}"${act ? ` data-act="${act}" role="button" tabindex="0"` : ''}>
    <div class="small muted">${esc(label)}</div>
    <div style="font-size:22px;font-weight:700;margin-top:4px"${key ? ` data-mv="${key}"` : ''}>${esc(value)}</div>
    ${hint ? `<div class="small muted" style="margin-top:2px"${key ? ` data-mh="${key}"` : ''}>${esc(hint)}</div>` : ''}
    ${act ? `<div class="small muted" style="margin-top:2px">${esc(actText)}</div>` : ''}
  </div>`;

const fmtClock = (d = new Date()) => d.toLocaleTimeString('ru-RU', { hour12: false });

/* загрузка процессора: компьютера и самого процесса Triada через «/ » */
const cpuValue = (m) =>
  `${m.machine_cpu_percent == null ? '—' : `${m.machine_cpu_percent}%`} / ${m.cpu_percent}%`;
const cpuHint = (m) => `компьютер / процесс · ${m.processor_count} ядер`;

const fmtUptime = (seconds) => {
  let s = Math.max(0, Math.floor(Number(seconds) || 0));
  const d = Math.floor(s / 86400); s -= d * 86400;
  const h = Math.floor(s / 3600); s -= h * 3600;
  const m = Math.floor(s / 60);
  if (d) return `${d} д ${h} ч`;
  if (h) return `${h} ч ${m} мин`;
  if (m) return `${m} мин`;
  return `${Math.max(1, Math.floor(Number(seconds) || 0))} с`;
};

const shortUA = (ua) => {
  const s = String(ua || '');
  return s ? (s.length > 70 ? s.slice(0, 70) + '…' : s) : '—';
};

/* автообновление мониторинга: один таймер, только пока раздел открыт и виден */
const MONITOR_INTERVAL_MS = 10000;
let stopMonitorLive = null;

/* карточка «Непрочитанных уведомлений» включает фильтр и переключает вкладку */
let unreadOnly = false;
let notifySearch = '';
let notifyLimit = 30;
let opsSelectTab = null;

export async function OpsPage(root) {
  const tabs = TABS.filter(([key]) => isOwner() || !['import', 'selfcheck'].includes(key));
  let tab = 'monitoring';
  try { tab = localStorage.getItem(TAB_KEY) || tab; } catch { /* ignore */ }
  if (!tabs.some(([key]) => key === tab)) tab = 'monitoring';

  root.innerHTML = head('Операции', 'Уведомления, качество расписания, оплаты, аналитика и состояние сервера')
    + `<div class="tabs" style="display:flex;gap:6px;flex-wrap:wrap;margin-bottom:14px">
        ${tabs.map(([key, label]) => `<button class="btn btn-sm" data-ops-tab="${key}" type="button">${esc(label)}</button>`).join('')}
      </div>
      <div id="ops-body"><div class="empty">Загрузка…</div></div>`;

  const body = root.querySelector('#ops-body');
  const buttons = [...root.querySelectorAll('[data-ops-tab]')];
  unreadOnly = false;
  notifySearch = '';
  notifyLimit = 30;
  const select = async (key) => {
    if (stopMonitorLive) { stopMonitorLive(); stopMonitorLive = null; }
    tab = key;
    try { localStorage.setItem(TAB_KEY, key); } catch { /* ignore */ }
    buttons.forEach((b) => b.classList.toggle('btn-primary', b.dataset.opsTab === key));
    body.innerHTML = '<div class="empty">Загрузка…</div>';
    try {
      await render(key, body);
    } catch (e) {
      body.innerHTML = `${errorNotice(e)}`;
    }
  };
  buttons.forEach((b) => { b.onclick = () => { unreadOnly = false; select(b.dataset.opsTab); }; });
  opsSelectTab = select;
  await select(tab);
}

async function render(tab, body) {
  if (tab === 'monitoring') return renderMonitoring(body);
  if (tab === 'notifications') return renderNotifications(body);
  if (tab === 'conflicts') return renderConflicts(body);
  if (tab === 'trials') return renderTrials(body);
  if (tab === 'reconciliation') return renderReconciliation(body);
  if (tab === 'analytics') return renderAnalytics(body);
  if (tab === 'import') return renderImport(body);
  if (tab === 'selfcheck') return renderSelfCheck(body);
}

/* ---------- мониторинг ---------- */
const alertsHtml = (alerts) => (alerts || []).length
  ? `<div class="notice bad" style="margin-bottom:12px">
      <b>Требует внимания</b>
      <ul style="margin:6px 0 0 18px">${alerts.map((a) => `<li>${esc(a)}</li>`).join('')}</ul>
    </div>`
  : '<div class="notice" style="margin-bottom:12px">Сервер работает штатно, критичных замечаний нет.</div>';

/* только значения датчиков — без перерисовки раздела и лишних запросов */
function paintMonitoring(root, m) {
  const set = (sel, value) => {
    const el = root.querySelector(sel);
    if (el && el.textContent !== value) el.textContent = value;
  };
  set('[data-mv="osuptime"]', fmtUptime(m.os_uptime_seconds));
  set('[data-mh="osuptime"]', m.os_booted_at ? `ПК включён ${m.os_booted_at}` : '');
  set('[data-mv="uptime"]', fmtUptime(m.app_uptime_seconds ?? (Number(m.app_uptime_hours) || 0) * 3600));
  set('[data-mh="uptime"]', `с ${m.app_started_at}`);
  set('[data-mv="cpu"]', cpuValue(m));
  set('[data-mh="cpu"]', cpuHint(m));
  set('[data-mv="mmem"]', fmtMemory(m.machine_memory_used_bytes, m.machine_memory_total_bytes));
  set('[data-mh="mmem"]', m.machine_memory_total_bytes ? `занято ${m.machine_memory_percent}%` : '');
  set('[data-mv="memory"]', `${m.memory_mb} МБ`);
  set('[data-mh="memory"]', `процесс · потоков: ${m.threads}`);
  set('[data-mv="disk"]', fmtSize(m.disk_free_bytes));
  set('[data-mh="disk"]', `из ${fmtSize(m.disk_total_bytes)}`);
  set('[data-mv="db"]', fmtSize(m.db_size_bytes));
  set('[data-mv="online"]', String(m.users_online));
  set('[data-mh="online"]', `активных сессий: ${m.active_sessions}`);
  set('[data-mv="unread"]', String(m.unread_notifications));

  const alerts = root.querySelector('[data-live="alerts"]');
  const key = JSON.stringify(m.alerts || []);
  if (alerts && alerts.dataset.alerts !== key) {
    alerts.dataset.alerts = key;
    alerts.innerHTML = alertsHtml(m.alerts);
  }
}

async function renderMonitoring(body) {
  const m = await api.get('/api/ops/monitoring');
  const b = m.backup || {};
  body.innerHTML = `
    <div data-live="alerts" data-alerts="${esc(JSON.stringify(m.alerts || []))}">${alertsHtml(m.alerts)}</div>
    <div class="grid" data-live="grid" style="display:grid;grid-template-columns:repeat(auto-fit,minmax(180px,1fr));gap:10px">
      ${metric('Время работы ПК', fmtUptime(m.os_uptime_seconds), m.os_booted_at ? `ПК включён ${m.os_booted_at}` : 'не удалось определить', '', 'osuptime')}
      ${metric('Сервер работает', fmtUptime(m.app_uptime_seconds ?? (Number(m.app_uptime_hours) || 0) * 3600), `процесс с ${m.app_started_at}`, '', 'uptime')}
      ${metric('Процессор', cpuValue(m), cpuHint(m), '', 'cpu')}
      ${metric('Память компьютера', fmtMemory(m.machine_memory_used_bytes, m.machine_memory_total_bytes), m.machine_memory_total_bytes ? `занято ${m.machine_memory_percent}%` : '', '', 'mmem')}
      ${metric('Память сервера', `${m.memory_mb} МБ`, `процесс · потоков: ${m.threads}`, '', 'memory')}
      ${metric('Свободно на диске', fmtSize(m.disk_free_bytes), `из ${fmtSize(m.disk_total_bytes)}`, '', 'disk')}
      ${metric('База данных', fmtSize(m.db_size_bytes), m.db_path, '', 'db')}
      ${metric('Пользователей онлайн', m.users_online, `активных сессий: ${m.active_sessions}`, 'online', 'online')}
      ${metric('Непрочитанных уведомлений', m.unread_notifications, '', 'unread', 'unread', 'нажмите, чтобы открыть непрочитанные')}
      ${metric('Компьютер', m.machine, m.os)}
    </div>
    <div class="small muted" data-live="status" style="margin-top:8px">Обновляется автоматически каждые ${MONITOR_INTERVAL_MS / 1000} с · обновлено в ${esc(fmtClock())}</div>
    <div class="card" style="margin-top:12px">
      <div class="card-head"><h3>Резервные копии</h3></div>
      <div class="kv"><span class="k">Последняя копия</span><span>${b.last_success_at ? esc(fmtDateTime(b.last_success_at)) : '—'}</span></div>
      <div class="kv"><span class="k">Проверена</span><span>${b.last_verified ? '<span class="badge good">Да</span>' : '<span class="badge bad">Нет</span>'}</span></div>
      <div class="kv"><span class="k">Внешняя папка</span><span class="mono small">${esc(b.external_dir || 'не настроена')}</span></div>
      <div class="kv"><span class="k">Внешняя копия</span><span>${b.external_at ? `${esc(fmtDateTime(b.external_at))}${b.external_encrypted ? ' · зашифрована' : ' · без шифрования'}` : '—'}</span></div>
      <div class="kv"><span class="k">Ключ шифрования</span><span>${b.key_set ? '<span class="badge good">задан</span>' : '<span class="badge">не задан</span>'}</span></div>
      ${b.last_error || b.external_error ? `<div class="notice bad" style="margin-top:10px">${esc(b.last_error || b.external_error)}</div>` : ''}
      <p class="small muted" style="margin-top:10px">Внешнее копирование и шифрование включаются переменными окружения службы:
        <span class="mono">TRIADA_BACKUP_EXTERNAL_DIR</span> и <span class="mono">TRIADA_BACKUP_KEY</span>.
        Храните ключ отдельно от копий — без него зашифрованную копию не открыть.</p>
    </div>`;

  const onlineCard = body.querySelector('[data-act="online"]');
  if (onlineCard) {
    onlineCard.onclick = () => showUsers();
    onlineCard.onkeydown = (e) => {
      if (e.key === 'Enter' || e.key === ' ') { e.preventDefault(); showUsers(); }
    };
  }

  const unreadCard = body.querySelector('[data-act="unread"]');
  if (unreadCard) {
    const openUnread = () => {
      unreadOnly = true;
      opsSelectTab?.('notifications');
    };
    unreadCard.onclick = openUnread;
    unreadCard.onkeydown = (e) => {
      if (e.key === 'Enter' || e.key === ' ') { e.preventDefault(); openUnread(); }
    };
  }

  startMonitoringLive(body);
}

/* таймер живёт только пока открыт раздел и виден таб; при ошибках — пауза с ростом интервала */
function startMonitoringLive(body) {
  if (stopMonitorLive) { stopMonitorLive(); stopMonitorLive = null; }
  const grid = body.querySelector('[data-live="grid"]');
  const statusEl = body.querySelector('[data-live="status"]');
  if (!grid) return;

  let stopped = false;
  let timer = null;
  let inflight = false;
  let failures = 0;
  let lastOk = Date.now();

  const setStatus = (text) => {
    if (statusEl && statusEl.isConnected) statusEl.textContent = text;
  };
  const alive = () => !stopped && grid.isConnected && grid.parentElement === body;
  const schedule = (delay) => {
    if (timer) clearTimeout(timer);
    timer = stopped ? null : setTimeout(tick, delay);
  };
  const stop = () => {
    stopped = true;
    if (timer) { clearTimeout(timer); timer = null; }
    document.removeEventListener('visibilitychange', onVisibility);
    if (stopMonitorLive === stop) stopMonitorLive = null;
  };

  const tick = async () => {
    timer = null;
    if (!alive()) { stop(); return; }
    // в фоновом табе не обращаемся к серверу — продолжим при возвращении
    if (document.visibilityState === 'hidden' || inflight) return;
    inflight = true;
    try {
      const d = await api.get('/api/ops/monitoring');
      if (!alive()) { stop(); return; }
      failures = 0;
      lastOk = Date.now();
      paintMonitoring(body, d);
      setStatus(`Обновляется автоматически каждые ${MONITOR_INTERVAL_MS / 1000} с · обновлено в ${fmtClock()}`);
      schedule(MONITOR_INTERVAL_MS);
    } catch (e) {
      if (e && e.status === 401) { stop(); return; }
      if (!alive()) { stop(); return; }
      failures++;
      lastOk = Date.now();
      setStatus(`Автообновление: не удалось получить данные (${e.message || 'ошибка'}). Повторим позже.`);
      schedule(Math.min(MONITOR_INTERVAL_MS * 2 ** failures, 60000));
    } finally {
      inflight = false;
    }
  };

  function onVisibility() {
    if (!alive()) { stop(); return; }
    if (document.visibilityState === 'visible' && !inflight && Date.now() - lastOk >= 3000) {
      if (timer) { clearTimeout(timer); timer = null; }
      tick();
    }
  }

  document.addEventListener('visibilitychange', onVisibility);
  stopMonitorLive = stop;
  schedule(MONITOR_INTERVAL_MS);
}

/* ---------- пользователи: онлайн, активность, IP, поиск ---------- */
async function showUsers() {
  let content = '<div class="empty">Загрузка…</div>';
  const modal = openModal({ title: 'Пользователи', content, wide: true });
  const box = modal.root.querySelector('.modal-body');
  try {
    const d = await api.get('/api/ops/users');
    const items = d.items || [];
    const online = Number(d.online) || 0;
    const total = Number(d.total) || items.length;
    const minutes = Number(d.window_minutes) || 5;
    if (!box) return;

    const rows = (list) => table(
      [{ label: 'Пользователь' }, { label: 'Роль' }, { label: 'Статус' }, { label: 'Последняя активность' }, { label: 'IP-адрес' }, { label: 'Устройство' }],
      list,
      (r) => `<tr>
        <td><b>${esc(r.full_name)}</b><div class="small muted">${esc(r.login)}</div></td>
        <td class="small">${esc(roleLabel(r.role))}</td>
        <td>${r.online ? '<span class="badge good">онлайн</span>' : '<span class="badge">не в сети</span>'}</td>
        <td class="small">${r.last_seen_at ? esc(fmtDateTime(r.last_seen_at)) : '<span class="muted">не заходил</span>'}</td>
        <td class="mono small">${esc(r.ip || '—')}${Number(r.sessions) > 1 ? `<div class="muted">сессий: ${Number(r.sessions)}</div>` : ''}</td>
        <td class="small muted">${esc(shortUA(r.user_agent))}</td>
      </tr>`);

    box.innerHTML = `
      <div style="margin-bottom:8px">
        <input class="input" data-users-search type="search" autocomplete="off"
               placeholder="Поиск по имени или логину" aria-label="Поиск по имени или логину">
      </div>
      <p class="small muted" data-users-stats style="margin-top:0"></p>
      <div data-users-list></div>`;

    const input = box.querySelector('[data-users-search]');
    const list = box.querySelector('[data-users-list]');
    const stats = box.querySelector('[data-users-stats]');

    const paint = () => {
      const q = (input.value || '').trim().toLowerCase();
      const found = q
        ? items.filter((r) => `${r.full_name || ''} ${r.login || ''}`.toLowerCase().includes(q))
        : items;
      list.innerHTML = found.length
        ? rows(found)
        : emptyState(q ? 'Никого не нашли — проверьте имя или логин' : 'Зарегистрированных пользователей нет');
      stats.textContent = q
        ? `Найдено: ${found.length} из ${items.length}`
        : `Онлайн: ${online} из ${total} зарегистрированных. Онлайном считается активность за последние ${minutes} мин.`;
    };

    input.addEventListener('input', paint);
    paint();
    input.focus();
  } catch (e) {
    if (box) box.innerHTML = `${errorNotice(e, 'Не удалось загрузить список')}`;
  }
}

/* ---------- уведомления ---------- */
const notificationCard = (n, withDelivery = false) => `
  <div class="card" style="padding:12px;${n.read_at ? 'opacity:.65' : 'border-left:3px solid var(--accent)'}">
    <div style="display:flex;gap:10px;justify-content:space-between;align-items:flex-start">
      <div>
        <div class="strong">${esc(n.title)}</div>
        <div class="small" style="margin-top:3px">${esc(n.body)}</div>
        <div class="small muted" style="margin-top:5px">${esc(fmtDateTime(n.created_at))}</div>
        ${withDelivery && isOwner() && Number(n.deliveries) > 0
          ? `<div class="small muted" style="margin-top:3px">push: доставлено ${Number(n.delivered) || 0} из ${Number(n.deliveries)}${Number(n.shown) ? ` · показано на устройстве ${Number(n.shown)}` : ''}</div>` : ''}
      </div>
      <div style="display:flex;gap:6px;flex-shrink:0">
        ${n.link ? `<a class="btn btn-sm" href="${esc(n.link)}">Открыть</a>` : ''}
        ${n.read_at ? '' : `<button class="btn btn-sm" data-read="${n.id}" type="button">Прочитано</button>`}
      </div>
    </div>
  </div>`;

async function renderNotifications(body) {
  const d = await api.get('/api/ops/notifications');
  const all = d.items || [];
  const unread = Number(d.unread) || 0;
  const total = Number(d.total) || all.length;
  const q = notifySearch.trim().toLowerCase();
  const matched = all.filter((n) => (!unreadOnly || !n.read_at)
    && (!q || `${n.title} ${n.body}`.toLowerCase().includes(q)));
  const items = matched.slice(0, notifyLimit);
  body.innerHTML = head(unreadOnly ? 'Непрочитанные уведомления' : 'Уведомления',
    unreadOnly ? (matched.length ? `Непрочитанных: ${matched.length}` : 'Непрочитанных нет')
      : (unread ? `Непрочитанных: ${unread}` : 'Все прочитаны'),
    `<button class="btn btn-sm" data-act="filter" type="button">${unreadOnly ? 'Показать все' : `Только непрочитанные${unread ? ` (${unread})` : ''}`}</button>`
    + (unread ? ' <button class="btn btn-sm" data-act="read-all" type="button">Отметить все прочитанными</button>' : '')
    + (total ? ' <button class="btn btn-sm btn-danger" data-act="clear" type="button">Очистить все</button>' : ''))
    + `<div class="card" style="margin-bottom:10px;padding:10px">
         <input class="input" id="notify-search" type="search" placeholder="Поиск по сообщениям" value="${esc(notifySearch)}">
       </div>`
    + (items.length ? `<div style="display:flex;flex-direction:column;gap:8px">${items.map((n) => notificationCard(n, true)).join('')}</div>`
      + (matched.length > items.length
        ? `<div style="margin-top:10px"><button class="btn" data-act="more" type="button">Показать ещё (${matched.length - items.length})</button></div>`
        : '')
      : emptyState(q ? 'Ничего не найдено' : unreadOnly ? 'Непрочитанных уведомлений нет' : 'Уведомлений пока нет'));

  const filter = body.querySelector('[data-act="filter"]');
  if (filter) filter.onclick = () => { unreadOnly = !unreadOnly; notifyLimit = 30; renderNotifications(body); };

  const more = body.querySelector('[data-act="more"]');
  if (more) more.onclick = () => { notifyLimit += 30; renderNotifications(body); };

  const searchBox = body.querySelector('#notify-search');
  if (searchBox) searchBox.oninput = () => {
    notifySearch = searchBox.value;
    notifyLimit = 30;
    const caret = searchBox.selectionStart;
    renderNotifications(body).then(() => {
      const again = body.querySelector('#notify-search');
      if (!again) return;
      again.focus();
      try { again.setSelectionRange(caret, caret); } catch { /* поле поиска не критично */ }
    });
  };

  body.querySelectorAll('[data-read]').forEach((btn) => {
    btn.onclick = async () => {
      try {
        await api.post('/api/ops/notifications/read', { id: Number(btn.dataset.read) });
        window.dispatchEvent(new Event('triada:unread'));
        await renderNotifications(body);
      } catch (e) { toast(e.message, 'bad'); }
    };
  });
  const readAll = body.querySelector('[data-act="read-all"]');
  if (readAll) readAll.onclick = async () => {
    try {
      await api.post('/api/ops/notifications/read', { all: true });
      window.dispatchEvent(new Event('triada:unread'));
      await renderNotifications(body);
    } catch (e) { toast(e.message, 'bad'); }
  };

  // очистка: человек удаляет все свои уведомления одной кнопкой
  const clearAll = body.querySelector('[data-act="clear"]');
  if (clearAll) clearAll.onclick = async () => {
    if (!(await confirmBox('Удалить все уведомления? Это действие нельзя отменить.',
      { okText: 'Очистить' }))) return;
    try {
      await api.post('/api/ops/notifications/clear', {});
      notifyLimit = 30;
      window.dispatchEvent(new Event('triada:unread'));
      toast('Уведомления очищены', 'good');
      await renderNotifications(body);
    } catch (e) { toast(e.message, 'bad'); }
  };
}

/* Личные уведомления: своя учётная запись. Разработчик видит их отдельно от выбранного кабинета. */
export function openMyNotifications() {
  const m = openModal({
    title: 'Мои уведомления',
    wide: true,
    content: `
      <p class="small muted">Здесь ваши уведомления: оплаты, отмены занятий, напоминания и сообщения школы.</p>
      <div id="my-notify-actions" style="display:flex;gap:8px;flex-wrap:wrap;margin-bottom:12px"></div>
      <div id="my-notify-box"><div class="empty">Загрузка уведомлений…</div></div>`,
    footer: '<button class="btn" data-act="close" type="button">Закрыть</button>'
  });

  const root = m.root;
  const box = root.querySelector('#my-notify-box');
  const actions = root.querySelector('#my-notify-actions');
  root.querySelector('[data-act="close"]').onclick = () => m.close();

  async function load() {
    box.innerHTML = '<div class="empty">Загрузка уведомлений…</div>';
    try {
      const d = await api.get('/api/me/notifications');
      const items = d.items || [];
      const unread = Number(d.unread) || 0;
      const total = Number(d.total) || items.length;
      actions.innerHTML = (unread ? '<button class="btn btn-sm" data-act="read-all" type="button">Отметить все прочитанными</button>' : '')
        + (total ? '<button class="btn btn-sm btn-danger" data-act="clear" type="button">Очистить все</button>' : '');
      box.innerHTML = items.length
        ? `<div style="display:flex;flex-direction:column;gap:8px">${items.map((n) => notificationCard(n)).join('')}</div>`
        : emptyState('Уведомлений пока нет');

      box.querySelectorAll('[data-read]').forEach((btn) => {
        btn.onclick = async () => {
          try {
            await api.post('/api/me/notifications/read', { id: Number(btn.dataset.read) });
            await load();
          } catch (e) { toast(e.message, 'bad'); }
        };
      });
      actions.querySelector('[data-act="read-all"]')?.addEventListener('click', async () => {
        try {
          await api.post('/api/me/notifications/read', { all: true });
          await load();
        } catch (e) { toast(e.message, 'bad'); }
      });
      actions.querySelector('[data-act="clear"]')?.addEventListener('click', async () => {
        if (!(await confirmBox('Удалить все ваши уведомления? Это действие нельзя отменить.',
          { okText: 'Очистить' }))) return;
        try {
          await api.post('/api/me/notifications/clear', {});
          toast('Уведомления очищены', 'good');
          await load();
        } catch (e) { toast(e.message, 'bad'); }
      });
    } catch (e) {
      actions.innerHTML = '';
      box.innerHTML = `${errorNotice(e, 'Не удалось загрузить уведомления')}`;
    }
  }

  load();
}

/* Отдельная страница уведомлений — доступна всем ролям, а не только персоналу. */
export async function NotificationsPage(root) {
  try {
    await renderNotifications(root);
  } catch (e) {
    root.innerHTML = errorNotice(e, 'Не удалось загрузить уведомления');
  }
}

/* ---------- конфликты ---------- */
async function renderConflicts(body) {
  const from = isoDate(new Date(new Date().getFullYear(), new Date().getMonth(), 1));
  const to = isoDate(new Date(new Date().getFullYear(), new Date().getMonth() + 2, 0));
  body.innerHTML = `
    <div class="card" style="margin-bottom:12px">
      <div class="form-row">
        ${field({ name: 'from', label: 'С даты', type: 'date', value: from })}
        ${field({ name: 'to', label: 'По дату', type: 'date', value: to })}
      </div>
      <button class="btn btn-primary" data-act="load" type="button">Проверить расписание</button>
      <p class="small muted" style="margin-top:8px">Проверяются занятия, где один преподаватель ведёт два занятия одновременно,
        а также две группы в одно время. Новые занятия с конфликтом блокируются, если в настройках включено <span class="mono">conflict_block</span>.</p>
    </div>
    <div id="conflict-result"></div>`;
  const box = body.querySelector('#conflict-result');
  const load = async () => {
    const v = formValues(body);
    box.innerHTML = '<div class="empty">Проверяем…</div>';
    try {
      const d = await api.get(`/api/ops/conflicts?from=${encodeURIComponent(v.from)}&to=${encodeURIComponent(v.to)}`);
      box.innerHTML = d.count
        ? `<div class="notice bad" style="margin-bottom:10px">Найдено конфликтов: ${d.count}</div>`
          + table([{ label: 'Причина' }, { label: 'Занятие 1' }, { label: 'Занятие 2' }, { label: 'Площадка' }],
            d.items, (r) => `<tr>
              <td>${esc(r.reason)}</td>
              <td class="small"><b>${esc(fmtDateTime(r.a_start))}</b><div class="muted">${esc(r.a_group_name || '')} · ${esc(r.a_trainer_names || '—')}</div></td>
              <td class="small"><b>${esc(fmtDateTime(r.b_start))}</b><div class="muted">${esc(r.b_group_name || '')} · ${esc(r.b_trainer_names || '—')}</div></td>
              <td class="small">${esc(r.location_name || '—')}</td>
            </tr>`)
        : '<div class="notice">Конфликтов не найдено.</div>';
    } catch (e) { box.innerHTML = `${errorNotice(e)}`; }
  };
  body.querySelector('[data-act="load"]').onclick = load;
  await load();
}

/* ---------- пробные и лист ожидания ---------- */
async function renderTrials(body) {
  const [t, w] = await Promise.all([api.get('/api/ops/trials'), api.get('/api/ops/waitlist')]);
  body.innerHTML = `
    <div class="grid" style="display:grid;grid-template-columns:repeat(auto-fit,minmax(150px,1fr));gap:10px;margin-bottom:12px">
      ${metric('Всего пробных', t.total, `конверсия ${t.conversion_percent}%`)}
      ${(t.funnel || []).map((f) => metric(statusLabels[f.status] || f.status, f.count)).join('')}
    </div>
    <div class="card" style="margin-bottom:12px">
      <div class="card-head"><h3>Пробные занятия</h3><button class="btn btn-sm btn-primary" data-act="add-trial" type="button">+ Пробное</button></div>
      ${table([{ label: 'Имя' }, { label: 'Телефон' }, { label: 'Направление' }, { label: 'Когда' }, { label: 'Статус' }, { label: '' }],
        t.items || [], (r) => `<tr data-trial="${r.id}">
          <td><b>${esc(r.name)}</b>${r.comment ? `<div class="small muted">${esc(r.comment)}</div>` : ''}</td>
          <td class="nowrap">${esc(r.phone || '—')}</td>
          <td class="small">${esc(r.direction_name || '—')}${r.location_name ? `<div class="muted">${esc(r.location_name)}</div>` : ''}</td>
          <td class="small">${r.scheduled_at ? esc(fmtDateTime(r.scheduled_at)) : '—'}</td>
          <td>${statusBadge(r.status)}</td>
          <td><div class="row-actions">
            <button class="btn btn-sm" data-act="trial-status" data-status="attended" type="button">Пришёл</button>
            <button class="btn btn-sm" data-act="trial-status" data-status="converted" type="button">Купил</button>
            <button class="btn btn-sm" data-act="edit-trial" type="button">Изменить</button>
          </div></td>
        </tr>`, 'Пробных пока нет')}
    </div>
    <div class="card">
      <div class="card-head"><h3>Лист ожидания</h3><button class="btn btn-sm btn-primary" data-act="add-wait" type="button">+ В ожидание</button></div>
      ${table([{ label: 'Ученик' }, { label: 'Группа' }, { label: 'Мест' }, { label: 'С какого дня' }, { label: 'Статус' }, { label: '' }],
        w || [], (r) => `<tr data-wait="${r.id}">
          <td><b>${esc(r.student_name)}</b><div class="small muted">${esc(r.student_phone || '')}</div></td>
          <td class="small">${esc(r.group_name)}${r.comment ? `<div class="muted">${esc(r.comment)}</div>` : ''}</td>
          <td class="num">${Number(r.enrolled)} / ${Number(r.capacity)}</td>
          <td class="small">${r.desired_from ? esc(fmtDate(r.desired_from)) : '—'}</td>
          <td>${statusBadge(r.status)}</td>
          <td><div class="row-actions">
            <button class="btn btn-sm" data-act="wait-status" data-status="offered" type="button">Предложить</button>
            <button class="btn btn-sm" data-act="wait-status" data-status="enrolled" type="button">Зачислить</button>
            <button class="btn btn-sm btn-danger" data-act="wait-del" type="button">Удалить</button>
          </div></td>
        </tr>`, 'Лист ожидания пуст')}
    </div>`;

  body.querySelector('[data-act="add-trial"]').onclick = () => trialForm(null, () => renderTrials(body));
  body.querySelector('[data-act="add-wait"]').onclick = () => waitForm(() => renderTrials(body));

  body.querySelectorAll('tr[data-trial]').forEach((tr) => {
    const row = (t.items || []).find((x) => String(x.id) === tr.dataset.trial);
    tr.querySelectorAll('[data-act="trial-status"]').forEach((btn) => {
      btn.onclick = async () => {
        try {
          await api.put(`/api/ops/trials/${row.id}`, { status: btn.dataset.status });
          toast('Статус обновлён', 'good');
          await renderTrials(body);
        } catch (e) { toast(e.message, 'bad'); }
      };
    });
    tr.querySelector('[data-act="edit-trial"]').onclick = () => trialForm(row, () => renderTrials(body));
  });

  body.querySelectorAll('tr[data-wait]').forEach((tr) => {
    const row = (w || []).find((x) => String(x.id) === tr.dataset.wait);
    tr.querySelectorAll('[data-act="wait-status"]').forEach((btn) => {
      btn.onclick = async () => {
        try {
          await api.put(`/api/ops/waitlist/${row.id}`, { status: btn.dataset.status });
          toast(btn.dataset.status === 'enrolled' ? 'Ученик зачислен в группу' : 'Статус обновлён', 'good');
          await renderTrials(body);
        } catch (e) { toast(e.message, 'bad'); }
      };
    });
    tr.querySelector('[data-act="wait-del"]').onclick = async () => {
      if (!(await confirmBox('Удалить запись из листа ожидания?', { okText: 'Удалить' }))) return;
      try { await api.del(`/api/ops/waitlist/${row.id}`); await renderTrials(body); }
      catch (e) { toast(e.message, 'bad'); }
    };
  });
}

function trialForm(row, onSaved) {
  const m = openModal({
    title: row ? 'Пробное занятие' : 'Новое пробное',
    content: `
      <div class="form-row">
        ${field({ name: 'name', label: 'Имя', required: true, value: row?.name || '' })}
        ${field({ name: 'phone', label: 'Телефон', value: row?.phone || '' })}
      </div>
      <div class="form-row">
        ${field({ name: 'direction_id', label: 'Направление', type: 'select', value: row?.direction_id || '',
          options: [{ value: '', label: '— не выбрано —' }, ...directionOptions()] })}
        ${field({ name: 'location_id', label: 'Площадка', type: 'select', value: row?.location_id || '',
          options: [{ value: '', label: '— не выбрана —' }, ...locationOptions()] })}
      </div>
      <div class="form-row">
        ${field({ name: 'scheduled_at', label: 'Дата и время', type: 'datetime-local', value: row?.scheduled_at || '' })}
        ${field({ name: 'status', label: 'Статус', type: 'select', value: row?.status || 'new',
          options: Object.entries(statusLabels).filter(([k]) => ['new', 'scheduled', 'attended', 'converted', 'declined'].includes(k)).map(([value, label]) => ({ value, label })) })}
      </div>
      ${field({ name: 'comment', label: 'Комментарий', type: 'textarea', rows: 2, value: row?.comment || '' })}`,
    footer: '<button class="btn" data-act="cancel" type="button">Отмена</button><button class="btn btn-primary" data-act="save" type="button">Сохранить</button>'
  });
  m.root.querySelector('[data-act="cancel"]').onclick = m.close;
  m.root.querySelector('[data-act="save"]').onclick = async () => {
    const v = formValues(m.root);
    try {
      if (row) await api.put(`/api/ops/trials/${row.id}`, v);
      else await api.post('/api/ops/trials', v);
      m.close();
      toast('Сохранено', 'good');
      await onSaved();
    } catch (e) { toast(e.message, 'bad'); }
  };
}

function waitForm(onSaved) {
  const m = openModal({
    title: 'В лист ожидания',
    content: `
      ${field({ name: 'student_id', label: 'Ученик', type: 'select', required: true, options: studentOptions() })}
      ${field({ name: 'group_id', label: 'Группа', type: 'select', required: true, options: groupOptions() })}
      <div class="form-row">
        ${field({ name: 'desired_from', label: 'Желаемый день', type: 'date', value: todayISO() })}
        ${field({ name: 'comment', label: 'Комментарий', value: '' })}
      </div>`,
    footer: '<button class="btn" data-act="cancel" type="button">Отмена</button><button class="btn btn-primary" data-act="save" type="button">Добавить</button>'
  });
  m.root.querySelector('[data-act="cancel"]').onclick = m.close;
  m.root.querySelector('[data-act="save"]').onclick = async () => {
    const v = formValues(m.root);
    try {
      await api.post('/api/ops/waitlist', v);
      m.close();
      await onSaved();
    } catch (e) { toast(e.message, 'bad'); }
  };
}

/* ---------- сверка оплат ---------- */
async function renderReconciliation(body) {
  const from = isoDate(new Date(new Date().getFullYear(), new Date().getMonth(), 1));
  const to = todayISO();
  body.innerHTML = `
    <div class="card" style="margin-bottom:12px">
      <div class="form-row">
        ${field({ name: 'from', label: 'Платежи с даты', type: 'date', value: from })}
        ${field({ name: 'to', label: 'По дату', type: 'date', value: to })}
      </div>
      <button class="btn btn-primary" data-act="load" type="button">Сверить</button>
    </div>
    <div id="recon-result"></div>`;
  const box = body.querySelector('#recon-result');
  const load = async () => {
    const v = formValues(body);
    box.innerHTML = '<div class="empty">Сверяем…</div>';
    try {
      const d = await api.get(`/api/ops/reconciliation?from=${encodeURIComponent(v.from)}&to=${encodeURIComponent(v.to)}`);
      const t = d.totals || {};
      box.innerHTML = `
        <div class="grid" style="display:grid;grid-template-columns:repeat(auto-fit,minmax(170px,1fr));gap:10px">
          ${metric('Платежи за период', money(t.payments), `операций: ${t.count}`)}
          ${metric('Привязано к абонементам', money(t.linked))}
          ${metric('Без привязки', money(t.unlinked), `операций: ${t.unlinked_count}`)}
          ${metric('Стоимость абонементов', money(t.subscriptions_expected))}
          ${metric('Распределено по абонементам', money(t.subscriptions_allocated))}
          ${metric('Расхождение', money(t.subscriptions_difference))}
          ${metric('Открытые счета', money(t.open_invoices))}
        </div>
        <div class="card" style="margin-top:12px">
          <div class="card-head"><h3>Абонементы с расхождениями</h3></div>
          ${table([{ label: 'Ученик' }, { label: 'Абонемент' }, { label: 'Период' }, { label: 'Стоимость' }, { label: 'Оплачено' }, { label: 'Разница' }],
            d.problem_subscriptions || [], (r) => `<tr>
              <td><b>${esc(r.student_name)}</b>${r.group_name ? `<div class="small muted">${esc(r.group_name)}</div>` : ''}</td>
              <td class="small">${esc(r.tariff_name || '—')}<div class="muted">${esc(statusLabels[r.status] || r.status)}</div></td>
              <td class="small nowrap">${esc(fmtDate(r.starts_on))} — ${esc(fmtDate(r.ends_on))}</td>
              <td class="num">${money(r.price)}</td>
              <td class="num">${money(r.paid_payments)}<div class="small muted">в карточке: ${money(r.amount_paid)}</div></td>
              <td class="num ${Math.abs(Number(r.diff)) > 0.01 ? 'strong' : ''}">${money(r.diff)}</td>
            </tr>`, 'Расхождений нет')}
        </div>
        <div class="card" style="margin-top:12px">
          <div class="card-head"><h3>Платежи без привязки</h3></div>
          ${table([{ label: 'Дата' }, { label: 'Ученик' }, { label: 'Сумма' }, { label: 'Назначение' }],
            d.unlinked || [], (r) => `<tr>
              <td class="small">${esc(fmtDate(r.paid_on))}</td>
              <td>${esc(r.student_name)}</td>
              <td class="num">${money(r.amount)}</td>
              <td class="small muted">${esc(r.purpose || '—')}</td>
            </tr>`, 'Все платежи привязаны')}
        </div>
        ${(d.mismatches || []).length ? `<div class="notice bad" style="margin-top:12px">
          Платежи, где ученик не совпадает с учеником абонемента: ${d.mismatches.length}.
        </div>` : ''}`;
    } catch (e) { box.innerHTML = `${errorNotice(e)}`; }
  };
  body.querySelector('[data-act="load"]').onclick = load;
  await load();
}

/* ---------- аналитика ---------- */
async function renderAnalytics(body) {
  const d = await api.get('/api/ops/analytics?months=6');
  const months = d.months || [];
  body.innerHTML = `
    <div class="grid" style="display:grid;grid-template-columns:repeat(auto-fit,minmax(160px,1fr));gap:10px;margin-bottom:12px">
      ${metric('Занимаются', d.students?.active ?? 0, `на паузе: ${d.students?.paused ?? 0}, ушли: ${d.students?.left ?? 0}`)}
      ${metric('Пробные купили', d.trials?.converted ?? 0, `записей: ${Object.values(d.trials || {}).reduce((a, b) => a + b, 0)}`)}
    </div>
    <div class="card" style="margin-bottom:12px">
      <div class="card-head"><h3>Удержание по месяцам</h3></div>
      ${table([{ label: 'Месяц' }, { label: 'Новых' }, { label: 'Занятий' }, { label: 'Посещений' }, { label: 'Выручка' }, { label: 'Активных' }, { label: 'Удержание' }],
        months, (r) => `<tr>
          <td class="nowrap">${esc(r.month)}</td>
          <td class="num">${r.new_students}</td>
          <td class="num">${r.lessons}</td>
          <td class="num">${r.visits}</td>
          <td class="num">${money(r.revenue)}</td>
          <td class="num">${r.active_students}</td>
          <td class="num">${r.retention_percent == null ? '—' : `${r.retention_percent}%`}<div class="small muted">${r.retained} из ${r.retention_base}</div></td>
        </tr>`)}
    </div>
    <div class="grid grid-2" style="align-items:start">
      <div class="card">
        <div class="card-head"><h3>Загрузка групп, 30 дней</h3></div>
        ${table([{ label: 'Группа' }, { label: 'Состав' }, { label: 'Заполнено' }, { label: 'Посещаемость' }],
          d.load || [], (r) => `<tr>
            <td><b>${esc(r.name)}</b><div class="small muted">${esc(r.direction_name || '')}${r.location_name ? ' · ' + esc(r.location_name) : ''}</div></td>
            <td class="num">${r.enrolled} / ${r.capacity}</td>
            <td class="num">${r.fill_percent == null ? '—' : `${r.fill_percent}%`}</td>
            <td class="num">${r.avg_attendance}<div class="small muted">${r.lessons_30d} зан.</div></td>
          </tr>`)}
      </div>
      <div class="card">
        <div class="card-head"><h3>Нагрузка по дням недели, 60 дней</h3></div>
        ${table([{ label: 'День' }, { label: 'Занятий' }, { label: 'Посещений' }],
          d.weekday_load || [], (r) => `<tr>
            <td>${esc(DOW[(Number(r.weekday) + 6) % 7])}</td>
            <td class="num">${r.lessons}</td>
            <td class="num">${r.visits}</td>
          </tr>`)}
      </div>
    </div>`;
}

/* ---------- импорт ---------- */
async function renderImport(body) {
  body.innerHTML = `
    <div class="card" style="margin-bottom:12px">
      <div class="card-head"><h3>Импорт занятий</h3></div>
      <p class="small muted">Поддерживаются файлы Excel (.xlsx) и CSV. Колонки: <b>Дата</b>, <b>Время</b>, <b>Группа</b>,
        <b>Преподаватель</b>, <b>Площадка</b>, <b>Тема</b>, <b>Длительность</b>. Названия групп, преподавателей и площадок
        должны совпадать с базой. Существующие занятия и конфликты пропускаются.</p>
      <div style="display:flex;gap:8px;flex-wrap:wrap;align-items:center">
        <a class="btn" href="/api/ops/import/template">Скачать шаблон CSV</a>
        <label class="btn btn-primary" style="cursor:pointer">Выбрать файл
          <input id="import-file" type="file" accept=".xlsx,.xlsm,.csv" style="display:none">
        </label>
        <span id="import-name" class="small muted"></span>
      </div>
      <div id="import-result" style="margin-top:12px"></div>
      <div style="margin-top:16px"><div class="section-title">Журнал импортов</div><div id="import-log"></div></div>
    </div>`;

  const input = body.querySelector('#import-file');
  const name = body.querySelector('#import-name');
  const result = body.querySelector('#import-result');
  input.onchange = async () => {
    const file = input.files && input.files[0];
    if (!file) return;
    name.textContent = file.name;
    if (!(await confirmBox(`Импортировать занятия из файла ${file.name}?`, { okText: 'Импортировать', danger: false }))) return;
    const fd = new FormData();
    fd.append('file', file);
    result.innerHTML = '<div class="empty">Импортируем…</div>';
    try {
      const d = await api.postForm('/api/ops/import/lessons', fd);
      result.innerHTML = `<div class="notice ${d.errors?.length ? '' : 'good'}">
        Строк: ${d.rows}. Создано: <b>${d.created}</b>. Пропущено: ${d.skipped}.
        ${(d.errors || []).length ? `<div style="margin-top:8px"><b>Замечания:</b><ul style="margin:6px 0 0 18px">${d.errors.map((e) => `<li>${esc(e)}</li>`).join('')}</ul></div>` : ''}
      </div>`;
      input.value = '';
      name.textContent = '';
    } catch (e) { result.innerHTML = `${errorNotice(e)}`; }
  };
}

/* ---------- самопроверка ---------- */
async function renderSelfCheck(body) {
  body.innerHTML = `
    <div class="card">
      <div class="card-head"><h3>Проверка денег, абонементов и восстановления</h3></div>
      <p class="small muted">Проверяет целостность базы, суммы платежей, сроки и остатки абонементов,
        связи заявок с платежами и возможность восстановления из копии. Ничего не изменяет.</p>
      <button class="btn btn-primary" data-act="run" type="button">Запустить проверку</button>
      <div id="check-result" style="margin-top:12px"></div>
    </div>`;
  const box = body.querySelector('#check-result');
  const run = async () => {
    box.innerHTML = '<div class="empty">Проверяем…</div>';
    try {
      const d = await api.get('/api/ops/selfcheck');
      box.innerHTML = `<div class="notice ${d.ok ? 'good' : 'bad'}" style="margin-bottom:10px">
          ${d.ok ? 'Все проверки пройдены' : `Проблем: ${d.failed} из ${d.total}`} · ${esc(fmtDateTime(d.checked_at))}
        </div>`
        + table([{ label: 'Проверка' }, { label: 'Результат' }, { label: 'Подробности' }], d.checks || [], (r) => `<tr>
            <td>${esc(r.name)}</td>
            <td>${r.ok ? '<span class="badge good">OK</span>' : '<span class="badge bad">Ошибка</span>'}</td>
            <td class="small muted">${esc(r.details)}</td>
          </tr>`);
    } catch (e) { box.innerHTML = `${errorNotice(e)}`; }
  };
  body.querySelector('[data-act="run"]').onclick = run;
  await run();
}
