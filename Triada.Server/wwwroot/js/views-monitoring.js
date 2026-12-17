import { api } from './api.js';
import {
  esc, fmtDateTime, openModal, table, emptyState, roleLabel, head, errorNotice, bindActivate, openSectionModal
} from './ui.js';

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

export async function MonitoringPage(root) {
  root.innerHTML = head('Мониторинг', 'Состояние сервера, пользователи онлайн и резервные копии',
    '<button class="btn" data-act="selfcheck" type="button">Самопроверка</button>')
    + '<div id="monitor-body"><div class="empty">Загрузка…</div></div>';
  root.querySelector('[data-act="selfcheck"]').onclick = () => openSectionModal('Самопроверка', renderSelfCheck);
  const body = root.querySelector('#monitor-body');
  try {
    await renderMonitoring(body);
  } catch (e) {
    body.innerHTML = errorNotice(e);
  }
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
      ${metric('Непрочитанных уведомлений', m.unread_notifications, '', 'unread', 'unread', 'нажмите, чтобы открыть уведомления')}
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
  if (onlineCard) bindActivate(onlineCard, showUsers);
  const unreadCard = body.querySelector('[data-act="unread"]');
  if (unreadCard) bindActivate(unreadCard, () => { location.hash = '#/notifications'; });

  startMonitoringLive(body);
}

/* таймер живёт только пока открыт раздел и виден экран; при ошибках — пауза с ростом интервала */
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
  const modal = openModal({ title: 'Пользователи', content: '<div class="empty">Загрузка…</div>', wide: true });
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

/* ---------- самопроверка: окно по кнопке в «Мониторинге» ---------- */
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
