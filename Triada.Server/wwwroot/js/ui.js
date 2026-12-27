import { OFFLINE_MESSAGE } from './api.js';

/* Общие помощники интерфейса: разметка, модальные окна, календарь, форматирование. */

export const esc = (value) => String(value ?? '').replace(/[&<>"']/g, (c) => (
  { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]
));

export const head = (title, desc, actions = '') => `
  <div class="page-head">
    <div><h1>${esc(title)}</h1>${desc ? `<div class="desc">${esc(desc)}</div>` : ''}</div>
    ${actions ? `<div class="actions">${actions}</div>` : ''}
  </div>`;

/*
 * Ошибка загрузки или действия. При обрыве связи её уже показывает общая плашка
 * #net-banner, поэтому вторую такую же плашку не рисуем.
 */
export const errorNotice = (e, fallback = 'Не удалось загрузить раздел', style = '') =>
  (e && e.status === 0) ? '' : `<div class="notice bad"${style ? ` style="${style}"` : ''}>${esc(e?.message || fallback)}</div>`;

const nf = new Intl.NumberFormat('ru-RU', { maximumFractionDigits: 0 });
const nf2 = new Intl.NumberFormat('ru-RU', { maximumFractionDigits: 2 });
/* сумма, скрытая сервером (режим разработчика): вместо цифр «•••» */
const HIDDEN = '•••';
export const isHidden = (v) => typeof v === 'string' && v.includes(HIDDEN);
export const money = (n) => (isHidden(n) ? HIDDEN : `${nf.format(Number(n) || 0)} ₽`);
export const moneyExact = (n) => (isHidden(n) ? HIDDEN : `${nf2.format(Number(n) || 0)} ₽`);
/* сумма по строкам таблицы: если хотя бы одна скрыта, итог тоже без цифр */
export const sumOf = (rows, key) => ((rows || []).some((r) => isHidden(r?.[key]))
  ? HIDDEN
  : (rows || []).reduce((s, r) => s + Number(r?.[key] || 0), 0));
/* итог по двум спискам (долг по абонементам и счетам) */
export const sumMoney = (rowsA, keyA, rowsB, keyB) => {
  const hidden = (rows, key) => (rows || []).some((r) => isHidden(r?.[key]));
  if (hidden(rowsA, keyA) || hidden(rowsB, keyB)) return HIDDEN;
  const sum = (rows, key) => (rows || []).reduce((s, r) => s + Number(r?.[key] || 0), 0);
  return sum(rowsA, keyA) + sum(rowsB, keyB);
};
export const num = (n) => nf.format(Number(n) || 0);

export function plural(n, forms) {
  const abs = Math.abs(Number(n) || 0) % 100;
  const last = abs % 10;
  if (abs > 10 && abs < 20) return forms[2];
  if (last > 1 && last < 5) return forms[1];
  if (last === 1) return forms[0];
  return forms[2];
}

export const MONTHS = ['января', 'февраля', 'марта', 'апреля', 'мая', 'июня', 'июля', 'августа', 'сентября', 'октября', 'ноября', 'декабря'];
export const MONTHS_NOM = ['Январь', 'Февраль', 'Март', 'Апрель', 'Май', 'Июнь', 'Июль', 'Август', 'Сентябрь', 'Октябрь', 'Ноябрь', 'Декабрь'];
export const DOW = ['Пн', 'Вт', 'Ср', 'Чт', 'Пт', 'Сб', 'Вс'];
export const DOW_FULL = ['Понедельник', 'Вторник', 'Среда', 'Четверг', 'Пятница', 'Суббота', 'Воскресенье'];

export const isoDate = (d) => {
  const x = new Date(d);
  return `${x.getFullYear()}-${String(x.getMonth() + 1).padStart(2, '0')}-${String(x.getDate()).padStart(2, '0')}`;
};
export const todayISO = () => isoDate(new Date());

const parseLocal = (value) => {
  if (!value) return null;
  if (value instanceof Date) return value;
  const s = String(value);
  const d = new Date(s.length <= 10 ? `${s}T00:00` : s);
  return isNaN(d) ? null : d;
};

export function fmtDate(value, opts = {}) {
  const d = parseLocal(value);
  if (!d) return '—';
  const now = new Date();
  const sameYear = d.getFullYear() === now.getFullYear();
  const base = `${d.getDate()} ${MONTHS[d.getMonth()]}`;
  return sameYear ? base : `${base} ${d.getFullYear()}`;
}

export function fmtDateFull(value) {
  const d = parseLocal(value);
  if (!d) return '—';
  return `${DOW_FULL[(d.getDay() + 6) % 7]}, ${d.getDate()} ${MONTHS[d.getMonth()]} ${d.getFullYear()}`;
}

export function fmtTime(value) {
  const d = parseLocal(value);
  if (!d) return '';
  return `${String(d.getHours()).padStart(2, '0')}:${String(d.getMinutes()).padStart(2, '0')}`;
}

export function fmtDateTime(value) {
  const d = parseLocal(value);
  if (!d) return '—';
  return `${fmtDate(d)}, ${fmtTime(d)}`;
}

export function monthTitle(date) {
  return `${MONTHS_NOM[date.getMonth()]} ${date.getFullYear()}`;
}

export function initials(name) {
  return String(name || '?').trim().split(/\s+/).slice(0, 2).map((w) => w[0] || '').join('').toUpperCase();
}

export function avatar(name, size = '') {
  return `<div class="avatar" style="${size ? `width:${size}px;height:${size}px;font-size:${Math.round(size / 2.7)}px` : ''}">${esc(initials(name))}</div>`;
}

/* ---------- уведомления ---------- */
export function toast(message, type = '') {
  // обрыв связи уже показан общей плашкой — не дублируем тостом
  if (message === OFFLINE_MESSAGE) return;
  const host = document.getElementById('toasts');
  const el = document.createElement('div');
  el.className = `toast ${type}`;
  el.textContent = message;
  host.appendChild(el);
  setTimeout(() => {
    el.style.opacity = '0';
    el.style.transition = 'opacity .25s';
    setTimeout(() => el.remove(), 250);
  }, 3600);
}

/* ---------- модальные окна ---------- */
export function openModal({ title = '', content = '', wide = false, footer = '', onClose = null }) {
  const backdrop = document.createElement('div');
  backdrop.className = 'modal-backdrop';
  backdrop.innerHTML = `
    <div class="modal${wide ? ' wide' : ''}" role="dialog" aria-modal="true">
      <div class="modal-head">
        <h3>${esc(title)}</h3>
        <button class="btn btn-ghost btn-sm close" type="button" aria-label="Закрыть">✕</button>
      </div>
      <div class="modal-body">${content}</div>
      ${footer ? `<div class="modal-foot">${footer}</div>` : ''}
    </div>`;
  document.body.appendChild(backdrop);
  const modal = backdrop.querySelector('.modal');
  let closed = false;
  const close = () => {
    if (closed) return;
    closed = true;
    document.removeEventListener('keydown', onKey);
    backdrop.remove();
    if (onClose) onClose();
  };
  const onKey = (e) => { if (e.key === 'Escape') close(); };
  document.addEventListener('keydown', onKey);
  backdrop.addEventListener('mousedown', (e) => { if (e.target === backdrop) close(); });
  backdrop.querySelector('.close').addEventListener('click', close);
  return { root: modal, close, backdrop };
}

export function confirmBox(message, { title = 'Подтвердите действие', okText = 'Подтвердить', danger = true } = {}) {
  return new Promise((resolve) => {
    const m = openModal({
      title,
      content: `<p class="muted">${esc(message)}</p>`,
      footer: `<button class="btn" data-act="no" type="button">Отмена</button>
               <button class="btn ${danger ? 'btn-danger' : 'btn-primary'}" data-act="yes" type="button">${esc(okText)}</button>`
    });
    m.root.querySelector('[data-act="no"]').onclick = () => { m.close(); resolve(false); };
    m.root.querySelector('[data-act="yes"]').onclick = () => { m.close(); resolve(true); };
    m.root.querySelector('[data-act="yes"]').focus();
  });
}

export function okButton(root, handler) {
  const btn = root.querySelector('[data-act="save"]');
  if (btn) btn.onclick = handler;
}

/* ---------- поля формы ---------- */
export function field({ name, label, type = 'text', value = '', options = null, required = false, placeholder = '', min = null, step = null, hint = '', wide = false, rows = 3, checked = false }) {
  const wrapStyle = wide ? ' style="grid-column:1/-1"' : '';
  const req = required ? ' required' : '';
  let control = '';
  if (type === 'multiselect') {
    const chosen = (Array.isArray(value) ? value : []).map(String);
    const opts = (options || []).map((o) => {
      const v = typeof o === 'object' ? o.value : o;
      const l = typeof o === 'object' ? o.label : o;
      return `<option value="${esc(v)}"${chosen.includes(String(v)) ? ' selected' : ''}>${esc(l)}</option>`;
    }).join('');
    control = `<select class="select" name="${esc(name)}" multiple size="${Math.min(6, Math.max(3, (options || []).length))}">${opts}</select>`;
  } else if (type === 'select') {
    const opts = (options || []).map((o) => {
      const v = typeof o === 'object' ? o.value : o;
      const l = typeof o === 'object' ? o.label : o;
      return `<option value="${esc(v)}"${String(v) === String(value) ? ' selected' : ''}>${esc(l)}</option>`;
    }).join('');
    control = `<select class="select" name="${esc(name)}"${req}>${opts}</select>`;
  } else if (type === 'textarea') {
    control = `<textarea class="textarea" name="${esc(name)}" rows="${rows}" placeholder="${esc(placeholder)}"${req}>${esc(value)}</textarea>`;
  } else if (type === 'checkbox') {
    return `<label class="check"${wrapStyle}><input type="checkbox" name="${esc(name)}"${checked ? ' checked' : ''}> ${esc(label)}</label>`;
  } else {
    const extra = `${min !== null ? ` min="${min}"` : ''}${step !== null ? ` step="${step}"` : ''}`;
    control = `<input class="input" type="${esc(type)}" name="${esc(name)}" value="${esc(value)}" placeholder="${esc(placeholder)}"${extra}${req}>`;
  }
  return `<div class="field"${wrapStyle}>
    <label>${esc(label)}${required ? ' <span style="color:var(--accent)">*</span>' : ''}</label>
    ${control}
    ${hint ? `<div class="form-hint">${esc(hint)}</div>` : ''}
  </div>`;
}

export function formValues(root) {
  const data = {};
  root.querySelectorAll('input[name], select[name], textarea[name]').forEach((el) => {
    if (el.multiple) data[el.name] = Array.from(el.selectedOptions).map((o) => o.value);
    else if (el.type === 'checkbox') data[el.name] = el.checked;
    else if (el.type === 'number' || el.dataset.number === '1') data[el.name] = el.value === '' ? 0 : Number(el.value);
    else data[el.name] = el.value;
  });
  return data;
}

/* ---------- бейджи ---------- */
export const ATT_LABELS = { present: 'Был', late: 'Опоздал', absent: 'Прогул', excused: 'Уважительная' };
export function attendanceBadge(status) {
  if (!status) return '<span class="badge">Не отмечено</span>';
  const cls = status === 'present' ? 'good' : status === 'late' ? 'warn' : status === 'absent' ? 'bad' : 'info';
  return `<span class="badge ${cls}">${esc(ATT_LABELS[status] || status)}</span>`;
}

export function lessonStatusBadge(status) {
  if (status === 'done') return '<span class="badge good">Проведено</span>';
  if (status === 'cancelled') return '<span class="badge bad">Отменено</span>';
  return '<span class="badge">Запланировано</span>';
}

export const METHOD_LABELS = { cash: 'Наличные', card: 'Карта', transfer: 'Перевод', online: 'Онлайн' };
export const ONLINE_PAYMENT_LABELS = {
  pending: ['Создаётся', 'warn'], waiting: ['Ждёт оплаты', 'warn'], processing: ['Обрабатывается', 'warn'],
  succeeded: ['Оплачено', 'good'], canceled: ['Отменён', 'bad'], failed: ['Ошибка', 'bad']
};
export const ONLINE_REFUND_LABELS = {
  pending: ['Создаётся', 'warn'], processing: ['В обработке', 'warn'],
  succeeded: ['Возвращено', 'good'], canceled: ['Отменён', 'bad'], failed: ['Ошибка', 'bad']
};
export const PAY_TYPE_LABELS = { percent: 'Процент от платежей', per_lesson: 'За проведённое занятие', fixed: 'Фиксированный оклад' };
export const EXPENSE_LABELS = { rent: 'Аренда', equipment: 'Оборудование', repair: 'Ремонт', salary: 'Зарплата', marketing: 'Реклама', other: 'Прочее' };
export const AUDIENCE_LABELS = { all: 'Все', trainers: 'Преподаватели', students: 'Ученики', parents: 'Родители', group: 'Группа' };

export function methodBadge(method) {
  return `<span class="badge info">${esc(METHOD_LABELS[method] || method || '—')}</span>`;
}

export function subscriptionBadge(status) {
  const map = { active: ['good', 'Активен'], frozen: ['info', 'Заморожен'], finished: ['', 'Завершён'], cancelled: ['bad', 'Отменён'] };
  const [cls, label] = map[status] || ['', status];
  return `<span class="badge ${cls}">${esc(label)}</span>`;
}

export function roleLabel(role) {
  return { owner: 'Владелец', admin: 'Администратор', developer: 'Разработчик', trainer: 'Преподаватель', student: 'Ученик', parent: 'Родитель' }[role] || role;
}

export function emptyState(text) {
  return `<div class="empty">${esc(text)}</div>`;
}

export function announcementCard(a) {
  return `<div class="announce">
    <h4>${esc(a.title)}${a.pinned ? ' <span class="badge accent">важное</span>' : ''}</h4>
    <div class="txt">${esc(a.body)}</div>
    <div class="meta">${esc(fmtDate(a.created_at))}${a.author ? ' · ' + esc(a.author) : ''}${a.group_name ? ' · ' + esc(a.group_name) : ''}</div>
  </div>`;
}

/* ---------- календарь ---------- */
export class Calendar {
  constructor(container, { onMonthChange, onDaySelect, onLessonClick, selected = todayISO() } = {}) {
    this.el = container;
    this.onMonthChange = onMonthChange || (() => {});
    this.onDaySelect = onDaySelect || (() => {});
    this.onLessonClick = onLessonClick || (() => {});
    this.selected = selected;
    const now = new Date();
    this.month = new Date(now.getFullYear(), now.getMonth(), 1);
    this.lessons = [];
    this.el.addEventListener('click', (e) => this.handleClick(e));
    this.render();
  }

  setMonth(date) {
    this.month = new Date(date.getFullYear(), date.getMonth(), 1);
    this.render();
    this.onMonthChange(this.month);
  }

  setLessons(lessons) {
    this.lessons = lessons || [];
    this.render();
  }

  setSelected(iso) {
    this.selected = iso;
    this.render();
  }

  handleClick(e) {
    const nav = e.target.closest('[data-cal]');
    if (nav) {
      const action = nav.dataset.cal;
      if (action === 'prev') this.setMonth(new Date(this.month.getFullYear(), this.month.getMonth() - 1, 1));
      if (action === 'next') this.setMonth(new Date(this.month.getFullYear(), this.month.getMonth() + 1, 1));
      if (action === 'today') {
        const now = new Date();
        this.setMonth(new Date(now.getFullYear(), now.getMonth(), 1));
        this.selected = todayISO();
        this.onDaySelect(this.selected);
      }
      return;
    }
    const lesson = e.target.closest('[data-lesson]');
    if (lesson) {
      e.stopPropagation();
      this.onLessonClick(Number(lesson.dataset.lesson));
      return;
    }
    const cell = e.target.closest('[data-day]');
    if (cell) {
      this.selected = cell.dataset.day;
      this.render();
      this.onDaySelect(this.selected);
    }
  }

  render() {
    const byDay = {};
    for (const l of this.lessons) {
      const key = String(l.starts_at || '').slice(0, 10);
      (byDay[key] = byDay[key] || []).push(l);
    }
    Object.values(byDay).forEach((list) => list.sort((a, b) => String(a.starts_at).localeCompare(String(b.starts_at))));

    const first = new Date(this.month.getFullYear(), this.month.getMonth(), 1);
    const startOffset = (first.getDay() + 6) % 7;
    const gridStart = new Date(first.getFullYear(), first.getMonth(), 1 - startOffset);
    const today = todayISO();

    let cells = '';
    for (let i = 0; i < 42; i++) {
      const d = new Date(gridStart.getFullYear(), gridStart.getMonth(), gridStart.getDate() + i);
      const iso = isoDate(d);
      const list = byDay[iso] || [];
      const out = d.getMonth() !== this.month.getMonth();
      const chips = list.slice(0, 2).map((l) => `
        <div class="cal-lesson ${l.status === 'cancelled' ? 'cancelled' : l.status === 'done' ? 'done' : ''}"
             data-lesson="${l.id}"
             style="border-left-color:${esc(l.direction_color || '#ff4b2b')}">
          ${esc(fmtTime(l.starts_at))} ${esc(l.group_name || l.title || '')}
        </div>`).join('');
      cells += `<div class="cal-cell${out ? ' out' : ''}${iso === today ? ' today' : ''}${iso === this.selected ? ' selected' : ''}" data-day="${iso}">
        <div class="cal-day"><span>${d.getDate()}</span>${list.length ? `<span class="muted" style="font-size:10px">${list.length}</span>` : ''}</div>
        ${chips}
        ${list.length > 2 ? `<div class="cal-more">+${list.length - 2}</div>` : ''}
      </div>`;
    }

    this.el.innerHTML = `
      <div class="cal-toolbar">
        <button class="icon-btn" data-cal="prev" type="button" aria-label="Предыдущий месяц">‹</button>
        <button class="icon-btn" data-cal="next" type="button" aria-label="Следующий месяц">›</button>
        <div class="month">${esc(monthTitle(this.month))}</div>
        <button class="btn btn-sm" data-cal="today" type="button">Сегодня</button>
      </div>
      <div class="cal-scroll">
        <div class="calendar">
          ${DOW.map((d) => `<div class="cal-dow">${d}</div>`).join('')}
          ${cells}
        </div>
      </div>`;
  }
}

/* ---------- списочный вид расписания ---------- */
// Та же панель месяца, что и у календаря: нужна списку, где плиток нет.
// Панель липнет под верхней строкой, чтобы кнопка «Сегодня» была под рукой при прокрутке.
export function listToolbar(month) {
  const top = (document.querySelector('.topbar')?.offsetHeight || 0) + 1;
  return `<div class="cal-toolbar list-toolbar" style="top:${top}px">
    <button class="icon-btn" data-month="prev" type="button" aria-label="Предыдущий месяц">‹</button>
    <button class="icon-btn" data-month="next" type="button" aria-label="Следующий месяц">›</button>
    <div class="month">${esc(monthTitle(month))}</div>
    <button class="btn btn-sm" data-month="today" type="button">Сегодня</button>
  </div>`;
}

export function bindListToolbar(box, { onPrev, onNext, onToday }) {
  box.querySelectorAll('[data-month]').forEach((b) => {
    b.onclick = () => {
      const act = b.dataset.month;
      if (act === 'prev') onPrev();
      else if (act === 'next') onNext();
      else if (act === 'today') onToday();
    };
  });
}

// Прокрутка к дню: выбранный день, иначе ближайший следующий, иначе последний прошедший.
export function scrollToDay(box, day = todayISO()) {
  const marks = [...box.querySelectorAll('[data-day]')];
  const target = marks.find((el) => el.dataset.day === day)
    || marks.find((el) => el.dataset.day > day)
    || marks[marks.length - 1];
  if (target) target.scrollIntoView({ block: 'start' });
}

// Порядок дней в списке: сегодня, затем будущие, затем прошедшие.
export function daysTodayFirst(days, today = todayISO()) {
  return [
    ...days.filter((d) => d === today),
    ...days.filter((d) => d > today),
    ...days.filter((d) => d < today).reverse()
  ];
}

/* Кнопка в шапке раздела: единый вид и способ привязать действие. */
export const actionButton = (label, act, cls = 'btn') =>
  `<button class="${cls}" data-act="${act}" type="button">${esc(label)}</button>`;
export function bindAction(root, act, run) {
  const el = root.querySelector(`[data-act="${act}"]`);
  if (el) el.onclick = run;
  return !!el;
}

// Клик или Enter/Пробел по строке. Кнопки и ссылки внутри работают сами.
export function bindActivate(el, run) {
  const act = (e) => {
    if (e.type === 'click' && e.target.closest('button, a')) return;
    run();
  };
  el.onclick = act;
  el.onkeydown = (e) => {
    if (e.key === 'Enter' || e.key === ' ') { e.preventDefault(); act(e); }
  };
}

/* ---------- защита от повторной ручной проверки оплаты ---------- */
// Кнопка «Проверить оплату» после нажатия неактивна 10 секунд и показывает отсчёт.
const SYNC_LABEL = 'Проверить оплату';
const syncPauses = new Map(); // id платежа -> время, до которого запрос запрещён
const syncKey = (id) => `online-sync-${id}`;
const syncLeft = (id) => (syncPauses.get(syncKey(id)) || 0) - Date.now();

export const pauseOnlineSync = (id) => syncPauses.set(syncKey(id), Date.now() + 10000);

export function lockSyncButton(btn, id) {
  if (!btn) return;
  const left = Math.ceil(syncLeft(id) / 1000);
  if (left <= 0) {
    syncPauses.delete(syncKey(id));
    if (btn.dataset.syncLocked === '1') {
      btn.disabled = false;
      btn.textContent = SYNC_LABEL;
      btn.dataset.syncLocked = '';
    }
    return;
  }
  btn.dataset.syncLocked = '1';
  btn.disabled = true;
  btn.textContent = `${SYNC_LABEL} (${left})`;
  clearTimeout(btn._syncTimer);
  btn._syncTimer = setTimeout(() => { if (btn.isConnected) lockSyncButton(btn, id); }, 500);
}

// Навешивает на кнопку паузу, отсчёт и вызов проверки. Пауза держится при любом
// исходе: сервер тоже занимает её на 10 секунд до запроса в ЮKassa.
export function bindOnlineSync(btn, run) {
  const id = btn.dataset.onlineSync;
  lockSyncButton(btn, id);
  btn.onclick = async () => {
    if (syncLeft(id) > 0) return lockSyncButton(btn, id);
    pauseOnlineSync(id);
    lockSyncButton(btn, id);
    try {
      await run();
    } catch (e) {
      toast(e.message, 'bad');
      lockSyncButton(btn, id);
    }
  };
}

/* ---------- таблица ---------- */
export function table(columns, rows, renderRow, emptyText = 'Пока пусто') {
  if (!rows || rows.length === 0) return emptyState(emptyText);
  return `<div class="table-wrap"><table>
    <thead><tr>${columns.map((c) => `<th class="${c.num ? 'num' : ''}">${esc(c.label)}</th>`).join('')}</tr></thead>
    <tbody>${rows.map(renderRow).join('')}</tbody>
  </table></div>`;
}

/* ---------- окно раздела: заголовок, тело с загрузкой и кнопка «Закрыть» ---------- */
export function openSectionModal(title, render) {
  const m = openModal({
    title,
    wide: true,
    content: '<div data-modal-body><div class="empty">Загрузка…</div></div>',
    footer: '<button class="btn" data-act="close" type="button">Закрыть</button>'
  });
  m.root.querySelector('[data-act="close"]').onclick = m.close;
  const body = m.root.querySelector('[data-modal-body]');
  render(body).catch((e) => { body.innerHTML = `${errorNotice(e)}`; });
}
