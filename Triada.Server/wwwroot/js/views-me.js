import { api } from './api.js';
import { state, setting } from './store.js';
import {
  esc, money, fmtDate, fmtTime, fmtDateTime, isoDate, todayISO, Calendar, openModal, confirmBox, field, formValues,
  toast, attendanceBadge, lessonStatusBadge, subscriptionBadge, emptyState, plural, methodBadge, METHOD_LABELS,
  ONLINE_PAYMENT_LABELS, sumMoney, errorNotice, listToolbar, bindListToolbar, scrollToDay, daysTodayFirst, bindActivate,
  pauseOnlineSync, lockSyncButton, bindOnlineSync
} from './ui.js';

const CHILD_KEY = 'triada.child';
const RSVP_LABELS = { will: 'Буду', no: 'Не буду', late: 'Возможно опоздаю', sick: 'Болею' };
const CONFIRM_LABELS = { yes: 'Был', no: 'Не был' };

// Школа может выключить подтверждение посещений в своих настройках.
const confirmEnabled = () => String(setting('attendance_confirm_enabled', '1')) !== '0';

// Метка подтверждения прошедшего занятия для списков: видно, что можно отметить.
function confirmBadge(l) {
  if (!confirmEnabled() || l.status === 'cancelled' || new Date(l.starts_at) > new Date()) return '';
  if (l.confirm_status) return `<span class="badge good">${l.confirm_status === 'yes' ? 'был' : 'не был'}</span>`;
  return '<span class="badge warn">подтвердите посещение</span>';
}
const DEFAULT_SBP_PAYMENT_URL = 'https://qr.nspk.ru/AS1A000FPGGBTSVS84VRQ60HL0EB9DHJ?type=01&bank=100000000111&crc=5547';

// Ссылка на страницу оплаты ЮKassa живёт недолго: «Продолжить оплату» показываем
// только для платежей, созданных за последние 24 часа.
const ONLINE_RESUME_HOURS = 24;
function isRecentOnlinePayment(createdAt) {
  const t = new Date(String(createdAt || '').replace(' ', 'T')).getTime();
  return Number.isFinite(t) && Date.now() - t <= ONLINE_RESUME_HOURS * 3600 * 1000;
}
// Ссылка с ограниченным сроком: после expires_at она больше не действует.
function isLinkFresh(expiresAt) {
  if (!expiresAt) return true;
  const t = new Date(String(expiresAt).replace(' ', 'T')).getTime();
  return Number.isFinite(t) && t > Date.now();
}

// Ссылка на оплату по СБП задаётся владельцем в «Настройках школы».
// Если настройка пуста (или её нет в базе), используется стандартная ссылка школы.
function sbpPaymentUrl() {
  const raw = String(setting('sbp_payment_url', '') || '').trim();
  const url = raw || DEFAULT_SBP_PAYMENT_URL;
  return /^https?:\/\//i.test(url) ? url : '';
}

function persistChild(id) {
  try { sessionStorage.setItem(CHILD_KEY, String(id)); } catch { /* ignore */ }
}

function pickChild(children) {
  let stored = 0;
  try { stored = Number(sessionStorage.getItem(CHILD_KEY)) || 0; } catch { /* ignore */ }
  return children.find((c) => Number(c.id) === stored) || children[0];
}

function childSelector(children, currentId) {
  if (children.length <= 1) return '';
  return `<div class="chips" style="margin-bottom:16px">
    ${children.map((c) => `<button class="chip ${Number(c.id) === Number(currentId) ? 'active' : ''}" data-child="${c.id}" type="button">
      ${esc(c.full_name)}</button>`).join('')}
  </div>`;
}

function bindChildSelector(root, children, currentId, onChange) {
  root.querySelectorAll('[data-child]').forEach((b) => {
    b.onclick = () => {
      persistChild(b.dataset.child);
      onChange(children.find((c) => Number(c.id) === Number(b.dataset.child)));
    };
  });
}

/* ================= занятие ученика ================= */
// Загружает занятие с сервера и показывает его: из кабинета и с главной страницы.
export async function openMeLesson(lesson, studentId, onSaved) {
  const day = String(lesson?.starts_at || '').slice(0, 10);
  if (!day) return;
  let full = lesson;
  try {
    const rows = await api.get(`/api/me/lessons?studentId=${studentId}&from=${day}&to=${day}`);
    full = rows.find((r) => Number(r.id) === Number(lesson.id)) || lesson;
  } catch (e) {
    toast(e.message, 'bad');
    return;
  }
  showLessonModal(full, studentId, onSaved);
}

function showLessonModal(l, studentId, onSaved) {
  const upcoming = l.status !== 'cancelled' && new Date(l.starts_at) > new Date();
  const canConfirm = !upcoming && l.status !== 'cancelled' && confirmEnabled();
  const count = Number(l.rsvp_count) || 0;
  const m = openModal({
    title: l.group_name,
    content: `
      <div class="kv"><span class="k">Дата и время</span><span>${esc(fmtDate(l.starts_at))}, ${esc(fmtTime(l.starts_at))} (${l.duration_min} мин)</span></div>
      <div class="kv"><span class="k">Направление</span><span>${esc(l.direction_name || '—')}</span></div>
      <div class="kv"><span class="k">Преподаватели</span><span>${esc(l.trainer_names || l.trainer_name || '—')}</span></div>
      <div class="kv"><span class="k">Место</span><span>${esc(l.location_name || '—')}${l.location_address ? ' · ' + esc(l.location_address) : ''}</span></div>
      ${l.topic ? `<div class="kv"><span class="k">Тема</span><span>${esc(l.topic)}</span></div>` : ''}
      <div class="kv"><span class="k">Статус</span><span>${lessonStatusBadge(l.status)}</span></div>
      ${l.notice ? `<div class="notice" style="margin:10px 0">${esc(l.notice)}</div>` : ''}
      <div class="kv"><span class="k">Записались</span><span>${count} ${plural(count, ['человек', 'человека', 'человек'])} · буду: ${Number(l.rsvp_will) || 0}, возможно опоздают: ${Number(l.rsvp_late) || 0}</span></div>
      <div class="kv"><span class="k">Посещение</span><span>${attendanceBadge(l.attendance)}</span></div>
      <div class="kv"><span class="k">Занятие оплачено</span><span>${Number(l.paid) ? '<span class="badge good">Да</span>' : '<span class="badge warn">Нет</span>'}</span></div>
      ${l.attendance_comment ? `<div class="kv"><span class="k">Комментарий преподавателя</span><span>${esc(l.attendance_comment)}</span></div>` : ''}
      ${canConfirm ? `
        <div class="section-title">Подтверждение посещения</div>
        <div class="chips">
          ${Object.entries(CONFIRM_LABELS).map(([value, label]) => `<button class="chip ${l.confirm_status === value ? 'active' : ''}" data-confirm="${value}" type="button">${esc(label)}</button>`).join('')}
        </div>
        ${field({ name: 'confirm_comment', label: 'Комментарий', type: 'textarea', rows: 2, value: l.confirm_comment || '', placeholder: 'Например: был на занятии, отметку прошу проверить' })}
        <button class="btn btn-primary btn-block" data-act="save-confirm" type="button">Отправить подтверждение</button>
        <div class="form-hint">${l.confirm_status
          ? `Ваше подтверждение: ${esc(CONFIRM_LABELS[l.confirm_status] || l.confirm_status)}${l.confirm_at ? ' · ' + esc(fmtDate(String(l.confirm_at).slice(0, 10))) : ''}. Можно изменить.`
          : 'Отметьте, были ли вы на занятии. Школа увидит подтверждение, отметка преподавателя не изменится.'}</div>` : ''}
      ${upcoming ? `
        <div class="section-title">Подтверждение участия</div>
        <div class="chips">
          ${Object.entries(RSVP_LABELS).map(([value, label]) => `<button class="chip ${l.rsvp_status === value ? 'active' : ''}" data-rsvp="${value}" type="button">${esc(label)}</button>`).join('')}
        </div>
        ${field({ name: 'rsvp_comment', label: 'Комментарий', type: 'textarea', rows: 2, value: l.rsvp_comment || '', placeholder: 'Например: приду позже или буду с формы' })}
        <button class="btn btn-primary btn-block" data-act="save-rsvp" type="button">Сохранить подтверждение</button>` : ''}`
  });

  if (canConfirm) {
    let confirmChosen = l.confirm_status || '';
    const confirmChips = m.root.querySelectorAll('[data-confirm]');
    confirmChips.forEach((button) => {
      button.onclick = () => {
        confirmChosen = button.dataset.confirm;
        confirmChips.forEach((other) => other.classList.toggle('active', other === button));
      };
    });
    const saveConfirm = m.root.querySelector('[data-act="save-confirm"]');
    saveConfirm.onclick = async () => {
      if (!confirmChosen) return toast('Выберите вариант', 'bad');
      const comment = m.root.querySelector('textarea[name="confirm_comment"]').value;
      saveConfirm.disabled = true;
      saveConfirm.textContent = 'Сохраняем…';
      try {
        await api.post(`/api/me/lessons/${l.id}/attendance-confirm`, { studentId, status: confirmChosen, comment });
        toast('Подтверждение отправлено', 'good');
        m.close();
        if (onSaved) onSaved();
      } catch (e) {
        toast(e.message, 'bad');
        saveConfirm.disabled = false;
        saveConfirm.textContent = 'Отправить подтверждение';
      }
    };
    return;
  }

  if (!upcoming) return;

  let chosen = l.rsvp_status || '';
  const chips = m.root.querySelectorAll('[data-rsvp]');
  chips.forEach((button) => {
    button.onclick = () => {
      chosen = button.dataset.rsvp;
      chips.forEach((other) => other.classList.toggle('active', other === button));
    };
  });

  const save = m.root.querySelector('[data-act="save-rsvp"]');
  save.onclick = async () => {
    if (!chosen) return toast('Выберите вариант', 'bad');
    const comment = m.root.querySelector('textarea[name="rsvp_comment"]').value;
    save.disabled = true;
    save.textContent = 'Сохраняем…';
    try {
      await api.post(`/api/me/lessons/${l.id}/rsvp`, { studentId, status: chosen, comment });
      toast('Подтверждение сохранено', 'good');
      m.close();
      if (onSaved) onSaved();
    } catch (e) {
      toast(e.message, 'bad');
      save.disabled = false;
      save.textContent = 'Сохранить подтверждение';
    }
  };
}

/* ================= расписание ученика ================= */
export async function MeSchedulePage(root) {
  const children = await api.get('/api/me/children');
  if (!children.length) {
    root.innerHTML = `<div class="page-head"><h1>Расписание</h1></div>
      ${emptyState('Нет привязанных учеников. Обратитесь к администратору школы.')}`;
    return;
  }
  let current = pickChild(children);
  let month = new Date();
  let selected = todayISO();
  let lessons = [];
  // По умолчанию список: на телефоне он читается лучше плиток.
  let view = 'list';
  try { view = localStorage.getItem('triada.calview') === 'grid' ? 'grid' : 'list'; } catch (e) { view = 'list'; }

  root.innerHTML = `<div class="page-head">
      <div><h1>Расписание</h1><div class="desc">Личные занятия: предстоящие и прошедшие</div></div>
    </div>
    <div id="child-slot"></div>
    <div class="chips" id="view-switch" style="margin-bottom:12px">
      <button class="chip" data-view="grid" type="button">Календарь</button>
      <button class="chip" data-view="list" type="button">Список</button>
    </div>
    <div class="card tight" id="cal-card"><div id="cal"></div></div>
    <div class="card tight" id="list"></div>
    <div id="day"></div>
    <div id="pay-hint"></div>`;

  const calHost = root.querySelector('#cal');
  let cal = null;

  async function load() {
    const from = isoDate(new Date(month.getFullYear(), month.getMonth(), 1 - 7));
    const to = isoDate(new Date(month.getFullYear(), month.getMonth() + 1, 7));
    try {
      lessons = await api.get(`/api/me/lessons?studentId=${current.id}&from=${from}&to=${to}`);
      if (cal) cal.setLessons(lessons);
      renderDay();
      if (view === 'list') renderList();
    } catch (e) { toast(e.message, 'bad'); }
  }

  function renderDay() {
    const list = lessons.filter((l) => String(l.starts_at).slice(0, 10) === selected)
      .sort((a, b) => String(a.starts_at).localeCompare(String(b.starts_at)));
    const box = root.querySelector('#day');
    box.innerHTML = `
      <div class="card-head" style="margin-top:18px"><h3>${esc(fmtDate(selected))}</h3>
        <span class="badge">${list.length} ${plural(list.length, ['занятие', 'занятия', 'занятий'])}</span></div>
      ${list.length === 0 ? emptyState('В этот день занятий нет') : list.map((l) => `
        <div class="lesson-row" data-l="${l.id}">
          <div class="lesson-time">${esc(fmtTime(l.starts_at))}<small>${l.duration_min} мин</small></div>
          <div class="lesson-main">
            <div class="nm">${esc(l.group_name)}</div>
            <div class="meta">${esc(l.direction_name || '')} · ${esc(l.trainer_names || l.trainer_name || '')}${l.location_name ? ' · ' + esc(l.location_name) : ''}</div>
          </div>
          <div class="lesson-side">
            ${l.status === 'cancelled' ? '<span class="badge bad">Отменено</span>'
              : new Date(l.starts_at) > new Date()
                ? (Number(l.paid) ? '<span class="badge good">Оплачено</span>' : '<span class="badge warn">Оплата нужна</span>')
                : attendanceBadge(l.attendance)}
            ${confirmBadge(l)}
            <span class="badge info">Записались: ${Number(l.rsvp_count) || 0}</span>
            ${l.rsvp_status ? `<span class="badge">${esc(RSVP_LABELS[l.rsvp_status] || l.rsvp_status)}</span>` : ''}
            ${l.notice ? '<span class="badge warn">Комментарий школы</span>' : ''}
          </div>
        </div>`).join('')}`;

    box.querySelectorAll('[data-l]').forEach((el) => {
      el.onclick = () => {
        const l = list.find((x) => Number(x.id) === Number(el.dataset.l));
        if (l) showLesson(l);
      };
    });
  }

  // Список по дням: все занятия месяца строками, без плиток.
  // Сверху сегодняшний день, затем будущие, затем прошедшие.
  let scrollToday = false;
  function renderList() {
    const box = root.querySelector('#list');
    const shown = cal?.month || month;
    const ym = `${shown.getFullYear()}-${String(shown.getMonth() + 1).padStart(2, '0')}`;
    const today = todayISO();
    const byDay = new Map();
    for (const l of lessons) {
      const day = String(l.starts_at).slice(0, 10);
      if (!day.startsWith(ym)) continue; // только показанный месяц
      if (!byDay.has(day)) byDay.set(day, []);
      byDay.get(day).push(l);
    }
    const order = daysTodayFirst([...byDay.keys()].sort(), today);
    box.innerHTML = listToolbar(shown) + (order.length === 0 ? emptyState('В этом месяце занятий нет') : order.map((day) => {
      const list = byDay.get(day).sort((a, b) => String(a.starts_at).localeCompare(String(b.starts_at)));
      return `<div class="card-head" style="margin:14px 0 6px" data-day="${day}"><h3>${esc(day === today ? 'Сегодня · ' + fmtDate(day) : fmtDate(day))}</h3>
          <span class="badge">${list.length} ${plural(list.length, ['занятие', 'занятия', 'занятий'])}</span></div>
        ${list.map((l) => `
          <div class="lesson-row" data-l="${l.id}">
            <div class="lesson-time">${esc(fmtTime(l.starts_at))}<small>${l.duration_min} мин</small></div>
            <div class="lesson-main">
              <div class="nm">${esc(l.group_name)}</div>
              <div class="meta">${esc(l.direction_name || '')} · ${esc(l.trainer_names || l.trainer_name || '')}${l.location_name ? ' · ' + esc(l.location_name) : ''}</div>
            </div>
            <div class="lesson-side">
              ${l.status === 'cancelled' ? '<span class="badge bad">Отменено</span>'
                : new Date(l.starts_at) > new Date()
                  ? (Number(l.paid) ? '<span class="badge good">Оплачено</span>' : '<span class="badge warn">Оплата нужна</span>')
                  : attendanceBadge(l.attendance)}
              ${confirmBadge(l)}
              <span class="badge info">Записались: ${Number(l.rsvp_count) || 0}</span>
            </div>
          </div>`).join('')}`;
    }).join(''));

    box.querySelectorAll('[data-l]').forEach((el) => {
      el.onclick = () => {
        const l = lessons.find((x) => Number(x.id) === Number(el.dataset.l));
        if (l) showLesson(l);
      };
    });
    bindListToolbar(box, {
      onPrev: () => cal.setMonth(new Date(shown.getFullYear(), shown.getMonth() - 1, 1)),
      onNext: () => cal.setMonth(new Date(shown.getFullYear(), shown.getMonth() + 1, 1)),
      onToday: () => {
        selected = todayISO();
        scrollToday = true;
        const now = new Date();
        cal.setMonth(new Date(now.getFullYear(), now.getMonth(), 1));
      }
    });
    if (scrollToday) {
      scrollToday = false;
      scrollToDay(box);
    }
  }

  // Открыть занятие: детали и подтверждение посещения.
  const showLesson = (l) => openMeLesson(l, current.id, load);

  // Вид запоминается в браузере и общий с расписанием сотрудников.
  function setView(next) {
    view = next === 'list' ? 'list' : 'grid';
    try { localStorage.setItem('triada.calview', view); } catch (e) { /* приватный режим */ }
    root.querySelectorAll('[data-view]').forEach((b) => b.classList.toggle('active', b.dataset.view === view));
    root.querySelector('#cal-card').style.display = view === 'list' ? 'none' : '';
    root.querySelector('#list').style.display = view === 'list' ? '' : 'none';
    root.querySelector('#day').style.display = view === 'list' ? 'none' : '';
    if (view === 'list') renderList();
  }

  root.querySelectorAll('[data-view]').forEach((b) => { b.onclick = () => setView(b.dataset.view); });
  setView(view);

  function mountChild() {
    root.querySelector('#child-slot').innerHTML = childSelector(children, current.id);
    bindChildSelector(root, children, current.id, (child) => {
      current = child;
      calHost.innerHTML = '';
      cal = new Calendar(calHost, {
        selected,
        onMonthChange: (m) => { month = m; load(); },
        onDaySelect: (iso) => { selected = iso; renderDay(); },
        onLessonClick: (id) => {
          const l = lessons.find((x) => Number(x.id) === id);
          if (l) showLesson(l);
        }
      });
      mountChild();
      load();
    });
  }

  cal = new Calendar(calHost, {
    selected,
    onMonthChange: (m) => { month = m; load(); },
    onDaySelect: (iso) => { selected = iso; renderDay(); },
    onLessonClick: (id) => {
      const l = lessons.find((x) => Number(x.id) === id);
      if (l) showLesson(l);
    }
  });

  mountChild();
  await load();
}

/* Заявка на заморозку абонемента: администратор подтверждает её в разделе «Заявки». */
function openFreezeDialog(sub, studentId, onDone) {
  if (!sub) return;
  const left = Math.max(0, Number(sub.freeze_left) || 0);
  const m = openModal({
    title: 'Заявка на заморозку абонемента',
    content: `
      <div class="small muted" style="margin-bottom:12px">${esc(sub.tariff_name || 'Абонемент')} · остаток ${Number(sub.lessons_total) === 0 ? 'безлимит' : `${sub.lessons_left}/${sub.lessons_total}`} зан.</div>
      ${field({ name: 'days', label: 'На сколько дней', type: 'number', min: 1, max: left, value: left, required: true })}
      ${field({ name: 'reason', label: 'Причина', type: 'textarea', rows: 3, placeholder: 'Болезнь, поездка…', required: true })}
      <div class="form-hint">Заявка уйдёт администратору школы. После подтверждения абонемент встанет на паузу: остаток занятий сохранится, а срок сдвинется на число дней паузы. По тарифу доступно ${left} дн.</div>`,
    footer: `<button class="btn" data-act="close" type="button">Отмена</button><button class="btn btn-primary" data-act="save" type="button">Отправить заявку</button>`
  });
  const r = m.root;
  r.querySelector('[data-act="close"]').onclick = () => m.close();
  r.querySelector('[data-act="save"]').onclick = async () => {
    const v = formValues(r);
    const days = Number(v.days) || 0;
    const reason = String(v.reason || '').trim();
    if (days < 1) return toast('Укажите срок заморозки', 'bad');
    if (left > 0 && days > left) return toast(`По тарифу доступно ${left} дн.`, 'bad');
    if (reason.length < 3) return toast('Укажите причину заморозки', 'bad');
    try {
      await api.post(`/api/me/subscriptions/${sub.id}/freeze`, { studentId, days, reason });
      toast('Заявка на заморозку отправлена. Администратор подтвердит её.', 'good');
      m.close();
      onDone();
    } catch (e) { toast(e.message, 'bad'); }
  };
}

/* Общее тело абонемента: остаток, срок, заморозки, оплата.
   Кнопки заморозки и возобновления включаются флагом buttons. */
function subscriptionDetails(s, { buttons = false } = {}) {
  const unlimited = Number(s.lessons_total) === 0;
  const total = Number(s.lessons_total) || 0;
  const left = Number(s.lessons_left) || 0;
  const pct = unlimited ? 100 : Math.round(((total - left) / Math.max(total, 1)) * 100);
  const frozen = s.status === 'frozen';
  return `
    <div class="kv"><span class="k">Осталось занятий</span><span class="strong">${unlimited ? 'безлимит' : `${left} из ${total}`}</span></div>
    <div class="progress" style="margin:10px 0 4px"><i style="width:${Math.min(100, Math.max(4, pct))}%"></i></div>
    <div class="small muted">${Number(s.days_left) >= 0 ? `до окончания ${s.days_left} ${plural(s.days_left, ['день', 'дня', 'дней'])}` : 'срок истёк'}</div>
    ${frozen ? `<div class="notice" style="margin-top:10px">Абонемент на паузе${s.frozen_until ? ` до ${esc(fmtDate(s.frozen_until))}` : ''}. Остаток занятий сохранён — после возобновления срок сдвинется на дни паузы.${buttons ? `
      <div style="margin-top:8px"><button class="btn btn-sm" data-resume="${s.id}" type="button">Возобновить</button></div>` : ''}</div>` : ''}
    ${s.pending_freeze ? `<div class="notice" style="margin-top:10px">Заявка на заморозку на ${Number(s.pending_freeze.days)} дн. отправлена ${esc(fmtDate(s.pending_freeze.created_at))} и ждёт подтверждения администратора.${s.pending_freeze.reason ? ` Причина: ${esc(s.pending_freeze.reason)}` : ''}${buttons ? `
      <div style="margin-top:8px"><button class="btn btn-sm" data-cancel-freeze="${s.pending_freeze.id}" type="button">Отменить заявку</button></div>` : ''}</div>` : ''}
    ${!frozen && !s.pending_freeze && Number(s.freeze_days) > 0 ? `<div class="small muted" style="margin-top:8px;display:flex;align-items:center;gap:8px;flex-wrap:wrap">
      Заморозка: доступно ${Number(s.freeze_left)} из ${s.freeze_days} дн.
      ${buttons && Number(s.can_freeze) ? `<button class="btn btn-sm" data-freeze="${s.id}" type="button">Заморозить</button>` : ''}
    </div>` : ''}
    ${(s.freezes || []).length ? `<div class="small muted" style="margin-top:8px">Заморозки: ${(s.freezes || []).map((f) => `${fmtDate(f.starts_on)} — ${f.ends_on ? fmtDate(f.ends_on) : 'сейчас'}${Number(f.days) ? ` (${f.days} дн.)` : ''}`).join('; ')}</div>` : ''}
    ${(s.freeze_requests || []).length ? `<div class="small muted" style="margin-top:8px">Заявки на заморозку: ${(s.freeze_requests || []).map((q) => `${fmtDate(q.created_at)} · ${Number(q.days)} дн. · ${q.status === 'confirmed' ? 'подтверждена' : q.status === 'rejected' ? `отклонена${q.comment ? ` (${esc(q.comment)})` : ''}` : q.status === 'cancelled' ? 'отменена' : 'ждёт решения'}${q.processed_by_name ? ` · ${esc(q.processed_by_name)}` : ''}`).join('; ')}</div>` : ''}
    <div class="kv" style="margin-top:8px"><span class="k">Стоимость</span><span>${money(s.price)}</span></div>
    ${Number(s.discount_percent) > 0 ? `<div class="kv"><span class="k">Скидка</span><span>−${Number(s.discount_percent)}% · ${s.discount_type === 'automatic' ? 'автоматическая' : 'индивидуальная'}</span></div>` : ''}
    <div class="kv"><span class="k">Оплачено</span><span class="${Number(s.debt) > 0 ? 'strong' : ''}">${money(s.amount_paid)}${Number(s.debt) > 0 ? ` · долг ${money(s.debt)}` : ''}</span></div>`;
}

/* Карточка абонемента: открывается по клику на главной и в списке абонементов. */
export async function openMeSubscription(sub, studentId, onChanged) {
  const id = Number(sub?.id || sub);
  if (!id || !studentId) return;
  let items;
  try { items = await api.get(`/api/me/subscriptions?studentId=${studentId}`); }
  catch (e) { toast(e.message, 'bad'); return; }
  const s = (items || []).find((x) => Number(x.id) === id);
  if (!s) { toast('Абонемент не найден', 'bad'); return; }
  const frozen = s.status === 'frozen';
  const canFreeze = !frozen && Number(s.freeze_days) > 0 && Number(s.can_freeze) && !s.pending_freeze;
  const m = openModal({
    title: s.tariff_name || 'Абонемент',
    content: `
      <div class="small muted" style="margin-bottom:12px">${s.group_name ? esc(s.group_name) + ' · ' : ''}${esc(fmtDate(s.starts_on))} — ${esc(fmtDate(s.ends_on))} ${subscriptionBadge(s.status)}</div>
      ${subscriptionDetails(s)}`,
    footer: `<button class="btn" data-act="close" type="button">Закрыть</button>
      ${s.pending_freeze ? '<button class="btn" data-act="cancel-freeze" type="button">Отменить заявку</button>' : ''}
      ${canFreeze ? '<button class="btn" data-act="freeze" type="button">Заморозить</button>' : ''}
      ${frozen ? '<button class="btn btn-primary" data-act="resume" type="button">Возобновить</button>' : ''}`
  });
  const r = m.root;
  r.querySelector('[data-act="close"]').onclick = () => m.close();
  const cancelBtn = r.querySelector('[data-act="cancel-freeze"]');
  if (cancelBtn) cancelBtn.onclick = async () => {
    if (!(await confirmBox('Отменить заявку на заморозку? Абонемент останется действующим.'))) return;
    try {
      await api.post(`/api/me/freeze-requests/${s.pending_freeze.id}/cancel`, { studentId });
      toast('Заявка на заморозку отменена', 'good');
      m.close();
      onChanged?.();
    } catch (e) { toast(e.message, 'bad'); }
  };
  const freezeBtn = r.querySelector('[data-act="freeze"]');
  if (freezeBtn) freezeBtn.onclick = () => {
    m.close();
    openFreezeDialog(s, studentId, () => onChanged?.());
  };
  const resumeBtn = r.querySelector('[data-act="resume"]');
  if (resumeBtn) resumeBtn.onclick = async () => {
    if (!(await confirmBox('Возобновить занятия? Срок абонемента продлится на число дней паузы, остаток занятий не изменится.'))) return;
    try {
      const res = await api.post(`/api/me/subscriptions/${s.id}/resume`, { studentId });
      toast(`Занятия возобновлены: срок продлён на ${res.days} дн. до ${fmtDate(res.ends_on)}`, 'good');
      m.close();
      onChanged?.();
    } catch (e) { toast(e.message, 'bad'); }
  };
}

/* ================= абонементы ================= */
export async function MeSubscriptionsPage(root) {
  const children = await api.get('/api/me/children');
  if (!children.length) {
    root.innerHTML = `${emptyState('Нет привязанных учеников. Обратитесь к администратору школы.')}`;
    return;
  }
  let current = pickChild(children);

  root.innerHTML = `<div class="page-head">
      <div><h1>Абонементы</h1><div class="desc">Сколько занятий осталось, до какой даты действует, что оплачено</div></div>
      ${state.user?.role === 'student' && !state.user.canPay ? ''
        : '<div class="actions"><a class="btn btn-primary" href="#/me-payments">Оплатить</a></div>'}
    </div>
    <div id="child-slot"></div>
    <div id="sub-body"><div class="empty">Загрузка…</div></div>`;

  async function load() {
    const body = root.querySelector('#sub-body');
    try {
      const [subs, groups, invoices, tariffs] = await Promise.all([
        api.get(`/api/me/subscriptions?studentId=${current.id}`),
        api.get(`/api/me/groups?studentId=${current.id}`),
        api.get(`/api/me/invoices?studentId=${current.id}`),
        api.get(`/api/me/tariffs?studentId=${current.id}`)
      ]);
      const active = subs.filter((s) => s.status === 'active' || s.status === 'frozen');
      const history = subs.filter((s) => s.status !== 'active' && s.status !== 'frozen');
      const openInvoices = invoices.filter((i) => i.status === 'open' && !i.subscription_id);
      const debt = sumMoney(active, 'debt', openInvoices, 'left_amount');

      body.innerHTML = `
        ${debt > 0 ? `<div class="notice">Задолженность по абонементам и счетам: <b>${money(debt)}</b>
          <a href="#/me-payments" style="text-decoration:underline;margin-left:6px">Как оплатить</a></div>` : ''}

        <div class="grid grid-2">
          ${active.length === 0 ? emptyState('Активного абонемента нет. Оплатите новый в разделе «Оплата».') : active.map((s) => `
            <div class="card" data-sub="${s.id}" role="button" tabindex="0" style="cursor:pointer">
              <div class="card-head">
                <div>
                  <h3>${esc(s.tariff_name || 'Абонемент')}</h3>
                  <div class="small muted">${s.group_name ? esc(s.group_name) + ' · ' : ''}${esc(fmtDate(s.starts_on))} — ${esc(fmtDate(s.ends_on))}</div>
                </div>
                <div class="more">${subscriptionBadge(s.status)}</div>
              </div>
              ${subscriptionDetails(s, { buttons: true })}
            </div>`).join('')}
        </div>

        ${groups.length ? `<div class="section-title">Группы и преподаватели</div>
        <div class="grid grid-2">${groups.map((g) => `
          <div class="card tight">
            <div class="strong">${esc(g.name)}</div>
            <div class="small muted">${esc(g.direction_name || '')} · ${esc(g.trainer_names || g.trainer_name || 'преподаватель не назначен')}</div>
            <div class="small muted">${esc(g.location_name || '')}${g.location_address ? ' · ' + esc(g.location_address) : ''}</div>
          </div>`).join('')}</div>` : ''}

        ${tariffs.length ? `<div class="section-title">Доступные тарифы</div>
          <div class="table-wrap"><table>
            <thead><tr><th>Группа</th><th>Тариф</th><th>Тип</th><th class="num">Занятий</th><th>Срок</th><th class="num">Цена</th></tr></thead>
            <tbody>${tariffs.map((t) => `<tr>
              <td>${esc(t.group_name)}${t.direction_name ? `<div class="small muted">${esc(t.direction_name)}</div>` : ''}</td>
              <td><b>${esc(t.tariff_name)}</b>${t.description ? `<div class="small muted">${esc(t.description)}</div>` : ''}</td>
              <td class="small">${({ single: 'Разовое', lessons: 'По количеству', monthly: 'Безлимит' })[t.kind] || t.kind}</td>
              <td class="num">${Number(t.lessons_count) === 0 ? '∞' : t.lessons_count}</td>
              <td class="small">${t.duration_days} дн.</td>
              <td class="num strong">${money(t.price)}</td>
            </tr>`).join('')}</tbody>
          </table></div>` : ''}

        ${openInvoices.length ? `<div class="section-title">Счета к оплате</div>
          <div class="table-wrap"><table style="min-width:0">
            <thead><tr><th>Назначение</th><th>Оплатить до</th><th class="num">Сумма</th></tr></thead>
            <tbody>${openInvoices.map((i) => `<tr><td>${esc(i.title)}</td><td>${esc(fmtDate(i.due_on))}</td>
              <td class="num strong">${money(i.left_amount)}</td></tr>`).join('')}</tbody>
          </table></div>` : ''}

        ${history.length ? `<div class="section-title">История абонементов</div>
          <div class="table-wrap"><table>
            <thead><tr><th>Период</th><th>Абонемент</th><th class="num">Занятий</th><th class="num">Оплачено</th><th>Статус</th></tr></thead>
            <tbody>${history.map((s) => `<tr data-sub="${s.id}" role="button" tabindex="0" style="cursor:pointer">
              <td class="nowrap">${esc(fmtDate(s.starts_on))} — ${esc(fmtDate(s.ends_on))}</td>
              <td>${esc(s.tariff_name || '—')}</td>
              <td class="num">${Number(s.lessons_total) === 0 ? '∞' : `${s.lessons_left}/${s.lessons_total}`}</td>
              <td class="num">${money(s.amount_paid)}</td>
              <td>${subscriptionBadge(s.status)}</td>
            </tr>`).join('')}</tbody>
          </table></div>` : ''}`;

      body.querySelectorAll('[data-sub]').forEach((el) => {
        bindActivate(el, () => openMeSubscription(Number(el.dataset.sub), current.id, load));
      });
      body.querySelectorAll('[data-freeze]').forEach((b) => {
        b.onclick = (e) => {
          e.stopPropagation();
          openFreezeDialog(active.find((x) => Number(x.id) === Number(b.dataset.freeze)), current.id, load);
        };
      });
      body.querySelectorAll('[data-cancel-freeze]').forEach((b) => {
        b.onclick = async (e) => {
          e.stopPropagation();
          if (!(await confirmBox('Отменить заявку на заморозку? Абонемент останется действующим.'))) return;
          try {
            await api.post(`/api/me/freeze-requests/${b.dataset.cancelFreeze}/cancel`, { studentId: current.id });
            toast('Заявка на заморозку отменена', 'good');
            load();
          } catch (err) { toast(err.message, 'bad'); }
        };
      });
      body.querySelectorAll('[data-resume]').forEach((b) => {
        b.onclick = async () => {
          if (!(await confirmBox('Возобновить занятия? Срок абонемента продлится на число дней паузы, остаток занятий не изменится.'))) return;
          try {
            const r = await api.post(`/api/me/subscriptions/${b.dataset.resume}/resume`, { studentId: current.id });
            toast(`Занятия возобновлены: срок продлён на ${r.days} дн. до ${fmtDate(r.ends_on)}`, 'good');
            load();
          } catch (e) { toast(e.message, 'bad'); }
        };
      });
    } catch (e) {
      body.innerHTML = `${errorNotice(e)}`;
    }
  }

  function mountChild() {
    root.querySelector('#child-slot').innerHTML = childSelector(children, current.id);
    bindChildSelector(root, children, current.id, (c) => { current = c; mountChild(); load(); });
  }

  mountChild();
  await load();
}

/* ================= оплата ================= */
export async function MePaymentsPage(root) {
  // ученику с родителем оплата закрыта: платит родитель
  if (state.user?.role === 'student' && !state.user.canPay) {
    root.innerHTML = `<div class="page-head"><h1>Оплата</h1></div>
      ${emptyState('Оплату вносит родитель. Если вы платите сами, попросите администратора школы включить оплату в вашей карточке.')}`;
    return;
  }
  const children = await api.get('/api/me/children');
  if (!children.length) {
    root.innerHTML = emptyState('Нет привязанных учеников. Обратитесь к администратору школы.');
    return;
  }
  let current = pickChild(children);
  const details = setting('payment_details', '');
  const sbpUrl = sbpPaymentUrl();
  const onlineReady = !!state.meta?.online_payments;
  const autopayReady = onlineReady && !!state.meta?.online_autopay;
  let onlineAutoSynced = false;

  root.innerHTML = `<div class="page-head">
      <div><h1>Оплата</h1><div class="desc">Абонементы, счета и история платежей</div></div>
    </div>
    <div id="child-slot"></div>
    <div class="grid grid-2" style="align-items:start">
      <div id="debt-box"></div>
      <div class="card">
        <div class="card-head"><h3>${onlineReady ? 'Другие способы оплаты' : 'Как оплатить'}</h3></div>
        <div class="small" style="white-space:pre-line;color:#c9c8d2">${esc(details || 'Реквизиты уточните у администратора школы.')}</div>
        <div class="kv" style="margin-top:14px"><span class="k">Телефон школы</span><span>${esc(setting('phone', ''))}</span></div>
        ${sbpUrl ? `<a class="btn ${onlineReady ? '' : 'btn-primary '}btn-block" href="${esc(sbpUrl)}" target="_blank" rel="noopener noreferrer" style="margin-top:14px">Оплатить онлайн по СБП</a>` : ''}
        <div class="small muted" style="margin-top:8px">${onlineReady
          ? 'Если вы оплатили переводом или наличными, нажмите «Сообщить об оплате» — школа зачтёт платёж.'
          : 'После оплаты нажмите «Сообщить об оплате», чтобы школа зачла платёж.'}</div>
        <button class="btn btn-block" data-act="report" type="button" style="margin-top:10px">Сообщить об оплате</button>
      </div>
    </div>
    <div id="data-box"></div>`;

  async function load() {
    const debtBox = root.querySelector('#debt-box');
    const dataBox = root.querySelector('#data-box');
    try {
      const [subs, invoices, payments, requests, online, methods] = await Promise.all([
        api.get(`/api/me/subscriptions?studentId=${current.id}`),
        api.get(`/api/me/invoices?studentId=${current.id}`),
        api.get(`/api/me/payments?studentId=${current.id}`),
        api.get(`/api/me/payment-requests?studentId=${current.id}`),
        api.get(`/api/me/online-payments?studentId=${current.id}`),
        autopayReady ? api.get(`/api/me/payment-methods?studentId=${current.id}`) : Promise.resolve([])
      ]);
      const active = subs.filter((s) => s.status === 'active' || s.status === 'frozen');
      const open = invoices.filter((i) => i.status === 'open' && !i.subscription_id);
      const debt = sumMoney(active, 'debt', open, 'left_amount');
      // незавершённая онлайн-оплата: можно вернуться на страницу ЮKassa и закончить,
      // но только свежая — старые ссылки могут быть уже недействительны
      const pendingOnline = online.find((p) => p.status === 'waiting' && p.confirmation_url
        && isRecentOnlinePayment(p.created_at) && isLinkFresh(p.expires_at));

      debtBox.innerHTML = `<div class="card">
        <div class="card-head"><h3>К оплате сейчас</h3>${debt > 0 ? '<span class="badge bad more">есть долг</span>' : '<span class="badge good more">всё оплачено</span>'}</div>
        <div class="stat ${debt > 0 ? 'bad' : 'good'}" style="background:transparent;border:0;padding:0">
          <div class="value">${money(debt)}</div>
        </div>
        ${open.map((i) => {
          // в режиме разработчика сумма скрыта («•••») — тогда кнопку не показываем
          const canPay = onlineReady && Number.isFinite(Number(i.left_amount));
          return `<div class="kv"><span class="k">${esc(i.title)} · до ${esc(fmtDate(i.due_on))}</span>
            <span class="nowrap">${money(i.left_amount)}${canPay ? ` <button class="btn btn-sm" data-pay-invoice="${i.id}" type="button">Оплатить онлайн</button>` : ''}</span></div>`;
        }).join('')}
        ${active.filter((s) => Number(s.debt) > 0).map((s) => `
          <div class="kv"><span class="k">${esc(s.tariff_name)} · остаток по абонементу</span>
            <span class="nowrap">${money(s.debt)}${onlineReady && Number(s.debt) > 0 ? ` <button class="btn btn-sm" data-pay-sub="${s.id}" type="button">Оплатить онлайн</button>` : ''}</span></div>`).join('')}
        ${debt === 0 ? '<div class="small muted">Задолженности нет. Спасибо, что вы с нами!</div>' : ''}
        ${pendingOnline ? `<div class="notice" style="margin-top:12px">Онлайн-оплата на ${money(pendingOnline.amount)} не завершена.
          <a href="${esc(pendingOnline.confirmation_url)}" style="text-decoration:underline;margin-left:6px">Продолжить оплату</a></div>` : ''}
        ${autopayReady && methods.length > 0 ? `<div class="notice" style="margin-top:12px">Сохранённая карта: ${esc(methods[0].title || 'Банковская карта')}
          <button class="btn btn-sm" data-remove-card="${methods[0].id}" type="button" style="margin-left:8px">Удалить</button></div>` : ''}
        ${autopayReady ? active.filter((s) => Number(s.debt) > 0).map((s) => `
          <div class="kv"><span class="k">Автоплатёж · ${esc(s.tariff_name)}</span>
            <span class="nowrap"><button class="btn btn-sm" data-autopay="${s.id}" data-on="${Number(s.autopay) ? 1 : 0}" type="button">${Number(s.autopay) ? 'Выключить' : 'Включить'}</button></span></div>`).join('') : ''}
        ${autopayReady ? `<div class="small muted" style="margin-top:6px">Автоплатёж раз в день списывает долг по абонементу с сохранённой карты. Карта сохраняется, если отметить её при онлайн-оплате.</div>` : ''}
        ${onlineReady ? `<button class="btn btn-primary btn-block" data-act="online-pay" type="button" style="margin-top:14px">Оплатить онлайн картой или СБП</button>
          <div class="small muted" style="margin-top:8px">Оплата на защищённой странице ЮKassa. Платёж зачтётся в абонемент автоматически.</div>` : ''}
      </div>`;
      const onlineBtn = debtBox.querySelector('[data-act="online-pay"]');
      if (onlineBtn) onlineBtn.onclick = openOnlinePay;
      // кнопки «Оплатить онлайн» у счёта и у долга по абонементу
      debtBox.querySelectorAll('[data-pay-invoice]').forEach((b) => {
        const inv = open.find((i) => String(i.id) === b.dataset.payInvoice);
        b.onclick = () => openDebtPay({
          invoiceId: inv.id, title: `Счёт: ${inv.title}`, due: Number(inv.left_amount)
        });
      });
      debtBox.querySelectorAll('[data-pay-sub]').forEach((b) => {
        const sub = active.find((s) => String(s.id) === b.dataset.paySub);
        b.onclick = () => openDebtPay({
          subscriptionId: sub.id, title: `Абонемент: ${sub.tariff_name}`, due: Number(sub.debt)
        });
      });
      // сохранённая карта и автоплатежи по абонементам
      debtBox.querySelectorAll('[data-autopay]').forEach((b) => {
        b.onclick = async () => {
          const on = Number(b.dataset.on) === 1;
          b.disabled = true;
          try {
            await api.post(`/api/me/subscriptions/${b.dataset.autopay}/autopay`, { enabled: !on, studentId: current.id });
            toast(on ? 'Автоплатёж выключен' : 'Автоплатёж включён', 'good');
            await load();
          } catch (e) { toast(e.message, 'bad'); b.disabled = false; }
        };
      });
      debtBox.querySelectorAll('[data-remove-card]').forEach((b) => {
        b.onclick = async () => {
          if (!(await confirmBox('Удалить сохранённую карту? Автоплатёж по абонементам выключится.'))) return;
          b.disabled = true;
          try {
            await api.post(`/api/me/payment-methods/${b.dataset.removeCard}/remove`, { studentId: current.id });
            toast('Карта удалена', 'good');
            await load();
          } catch (e) { toast(e.message, 'bad'); b.disabled = false; }
        };
      });

      dataBox.innerHTML = `
        <div class="section-title">История платежей</div>
        ${payments.length === 0 ? emptyState('Платежей пока нет') : `
        <div class="table-wrap"><table>
          <thead><tr><th>Дата</th><th>Назначение</th><th>Способ</th><th class="num">Сумма</th></tr></thead>
          <tbody>${payments.map((p) => `<tr>
            <td class="nowrap">${esc(fmtDate(p.paid_on))}</td>
            <td>${esc(p.purpose || p.tariff_name || '—')}${p.comment ? `<div class="small muted">${esc(p.comment)}</div>` : ''}</td>
            <td>${methodBadge(p.method)}</td>
            <td class="num strong">${money(p.amount)}</td>
          </tr>`).join('')}</tbody>
        </table></div>`}

        <div class="section-title">Заявки на оплату</div>
        ${requests.length === 0 ? emptyState('Заявок нет') : `
        <div class="table-wrap"><table>
          <thead><tr><th>Дата</th><th class="num">Сумма</th><th>Способ</th><th>Статус</th><th>Комментарий</th></tr></thead>
          <tbody>${requests.map((r) => `<tr>
            <td class="nowrap">${esc(fmtDate(r.created_at))}</td>
            <td class="num">${money(r.amount)}</td>
            <td>${methodBadge(r.method)}</td>
            <td>${r.status === 'confirmed' ? '<span class="badge good">Подтверждена</span>'
              : r.status === 'rejected' ? '<span class="badge bad">Отклонена</span>'
              : '<span class="badge warn">Ждёт подтверждения</span>'}</td>
            <td class="small muted">${esc(r.comment || '')}</td>
          </tr>`).join('')}</tbody>
        </table></div>`}

        <div class="section-title">Онлайн-платежи</div>
        ${online.length === 0 ? emptyState('Онлайн-платежей нет') : `
        <div class="table-wrap"><table class="online-pay-table">
          <thead><tr><th>Дата</th><th>Назначение</th><th class="num">Сумма</th><th>Статус</th><th></th></tr></thead>
          <tbody>${online.map((p) => {
            const [label, tone] = ONLINE_PAYMENT_LABELS[p.status] || [p.status, ''];
            const canSync = ['pending', 'waiting', 'processing'].includes(p.status);
            return `<tr>
              <td class="nowrap">${esc(fmtDate(p.created_at))}</td>
              <td>${esc(p.description || 'Онлайн-оплата')}${Number(p.autopay) ? ' <span class="badge info">Автоплатёж</span>' : ''}${p.status === 'succeeded' && p.receipt_state ? `<div class="small muted">${p.receipt_state === 'canceled' ? 'Чек не зарегистрирован — обратитесь в школу' : p.receipt_state === 'succeeded' ? 'Чек отправлен' + (p.receipt_contact ? ' на ' + esc(p.receipt_contact) : '') : ''}</div>` : ''}${p.error && p.status !== 'succeeded' ? `<div class="small muted">${esc(p.error)}</div>` : ''}</td>
              <td class="num strong">${money(p.amount)}</td>
              <td><span class="badge ${tone}">${esc(label)}</span></td>
              <td class="num">${canSync ? `<button class="btn btn-sm" data-online-sync="${p.id}" type="button">Проверить оплату</button>` : ''}</td>
            </tr>`;
          }).join('')}</tbody>
        </table></div>`}`;

      dataBox.querySelectorAll('[data-online-sync]').forEach((b) => bindOnlineSync(b, async () => {
        const res = await api.post(`/api/me/online-payments/${b.dataset.onlineSync}/sync`, { studentId: current.id });
        if (res.status === 'succeeded') toast('Оплата получена. Платёж зачтён.', 'good');
        else if (res.status === 'canceled') toast('Оплата не завершена.', 'bad');
        else toast('Оплата пока не поступила. Попробуйте позже.', '');
        await load();
      }));

      // после возврата с ЮKassa один раз проверяем ожидающие платежи
      const waiting = online.filter((p) => ['pending', 'waiting', 'processing'].includes(p.status));
      if (waiting.length > 0 && !onlineAutoSynced) {
        onlineAutoSynced = true;
        const ids = waiting.slice(0, 3).map((p) => String(p.id));
        ids.forEach(pauseOnlineSync);
        const results = await Promise.all(ids.map((id) =>
          api.post(`/api/me/online-payments/${id}/sync`, { studentId: current.id }).catch(() => null)));
        if (results.some((r) => r && (r.status === 'succeeded' || r.status === 'canceled'))) await load();
        else dataBox.querySelectorAll('[data-online-sync]').forEach((b) => lockSyncButton(b, b.dataset.onlineSync));
      }
    } catch (e) {
      debtBox.innerHTML = `${errorNotice(e)}`;
    }
  }

  // Общая форма выбора группы и абонемента: заявка на оплату и онлайн-оплата.
  async function openPlanPicker({ title, intro, extra = '', submitLabel, busyLabel = 'Отправляем…', submit }) {
    const [groups, tariffs] = await Promise.all([
      api.get(`/api/me/groups?studentId=${current.id}`),
      api.get(`/api/me/tariffs?studentId=${current.id}`)
    ]);
    const canPay = (state.meta?.tariffs || []).some((t) => t.active && (t.kind === 'lessons' || t.kind === 'monthly'));
    const hasPlans = canPay && groups.length > 0;
    const m = openModal({
      title,
      content: `
        <p class="small muted">${intro}</p>
        ${!hasPlans
          ? '<div class="notice bad">Нет доступных тарифов или групп. Обратитесь к администратору школы.</div>'
          : `${field({ name: 'group_id', label: 'Группа', type: 'select', required: true,
              options: [{ value: '', label: '— выберите группу —' }, ...groups.map((g) => ({ value: g.id, label: g.name }))] })}
            ${field({ name: 'tariff_id', label: 'Абонемент', type: 'select', required: true,
              options: [{ value: '', label: '— сначала выберите группу —' }] })}
            <div id="offer-box" class="notice" style="margin-bottom:14px">Выберите группу и абонемент, чтобы увидеть цену.</div>
            ${extra}`}`,
      footer: `<button class="btn" data-act="close" type="button">Отмена</button>
        ${hasPlans ? `<button class="btn btn-primary" data-act="submit" type="button">${esc(submitLabel)}</button>` : ''}`
    });
    const r = m.root;
    r.querySelector('[data-act="close"]').onclick = () => m.close();
    const planSel = r.querySelector('select[name="tariff_id"]');
    const groupSel = r.querySelector('select[name="group_id"]');
    const offerBox = r.querySelector('#offer-box');
    let offer = null;

    async function loadOffer() {
      offer = null;
      if (!planSel?.value || !groupSel?.value) {
        if (offerBox) offerBox.textContent = 'Выберите абонемент и группу, чтобы увидеть цену.';
        return;
      }
      try {
        offer = await api.get(`/api/me/subscription-offer?studentId=${current.id}&tariffId=${planSel.value}&groupId=${groupSel.value}`);
        offerBox.innerHTML = `<b>${esc(offer.tariff_name)}</b> · ${esc(offer.group_name)}<br>
          К оплате: <b>${money(offer.price)}</b>${Number(offer.discount_percent) > 0 ? ` · скидка −${offer.discount_percent}%` : ''}<br>
          Начало: ${esc(fmtDate(offer.starts_on))}${Number(offer.renewal) ? ` · продление после ${esc(fmtDate(offer.current_ends_on))}` : ''}`;
      } catch (e) {
        offer = null;
        offerBox.innerHTML = `<span class="bad" style="color:#ff9c9c">${esc(e.message)}</span>`;
      }
    }
    function rebuildPlans() {
      if (!planSel || !groupSel) return;
      const gid = Number(groupSel.value) || 0;
      const list = tariffs.filter((t) => Number(t.group_id) === gid
        && (t.kind === 'lessons' || t.kind === 'monthly'));
      planSel.innerHTML = `<option value="">— выберите абонемент —</option>` + list.map((t) =>
        `<option value="${t.tariff_id}">${esc(t.tariff_name)} · ${money(t.price)}</option>`).join('');
      if (list.length === 1) planSel.value = String(list[0].tariff_id);
    }
    if (planSel && groupSel) {
      rebuildPlans();
      groupSel.onchange = () => { rebuildPlans(); loadOffer(); };
      planSel.onchange = loadOffer;
    }

    const btn = r.querySelector('[data-act="submit"]');
    if (btn) btn.onclick = async () => {
      if (!planSel || !groupSel || !planSel.value || !groupSel.value)
        return toast('Выберите абонемент и группу', 'bad');
      btn.disabled = true;
      btn.textContent = busyLabel;
      try {
        await submit({ groupId: Number(groupSel.value), tariffId: Number(planSel.value), root: r, close: m.close });
      } catch (e) {
        toast(e.message, 'bad');
        btn.disabled = false;
        btn.textContent = submitLabel;
      }
    };
  }

  async function openReport() {
    await openPlanPicker({
      title: 'Выбрать абонемент и сообщить об оплате',
      intro: 'Выберите абонемент и группу. Если по группе уже действует абонемент, новый начнётся после его окончания.',
      submitLabel: 'Отправить заявку',
      extra: `${field({ name: 'method', label: 'Способ оплаты', type: 'select', options: [
          { value: 'transfer', label: 'Перевод (СБП / карта)' }, { value: 'cash', label: 'Наличные в зале' }
        ] })}
        ${field({ name: 'comment', label: 'Комментарий', type: 'textarea', rows: 2, placeholder: 'Например: перевёл 4800, плательщик Агеева О.' })}
        <div class="notice" style="margin-top:6px">Реквизиты: ${esc(setting('payment_details', 'уточните у администратора'))}</div>`,
      submit: async ({ groupId, tariffId, root, close }) => {
        const v = formValues(root);
        await api.post('/api/me/payment-requests', {
          studentId: current.id, tariffId, groupId, method: v.method, comment: v.comment || ''
        });
        toast('Заявка отправлена. Администратор подтвердит оплату.', 'good');
        close();
        load();
      }
    });
  }

  // Общее для всех окон онлайн-оплаты: поле для чека, напоминание про ЮKassa, ключ повтора.
  const contactField = () => field({ name: 'contact', label: 'Email или телефон для чека', required: true,
    value: state.user?.email || state.user?.phone || '',
    placeholder: 'например, ivan@mail.ru или +7 900 000-00-00' });
  const onlineNotice = (receipts) => `Оплата пройдёт на защищённой странице ЮKassa: банковская карта, СБП или другой способ. После оплаты платёж зачтётся автоматически.${receipts ? ' Чек придёт на email или телефон, который вы укажете.' : ''}`;
  const saveCardField = () => autopayReady
    ? field({ name: 'save_method', label: 'Запомнить карту для автоплатежей', type: 'checkbox' }) : '';
  // один ключ на открытую форму: повторная отправка не создаст второй платёж
  const requestKey = () => `online-${Date.now()}-${Math.random().toString(36).slice(2)}`;

  async function openOnlinePay() {
    const receipts = !!state.meta?.online_receipts;
    const key = requestKey();
    await openPlanPicker({
      title: 'Оплатить онлайн',
      intro: `Выберите абонемент и группу. ${onlineNotice(receipts)}`,
      extra: `${receipts ? contactField() : ''}${saveCardField()}`,
      submitLabel: 'Перейти к оплате',
      busyLabel: 'Готовим оплату…',
      submit: async ({ groupId, tariffId, root }) => {
        const v = formValues(root);
        const contact = receipts ? String(v.contact || '').trim() : '';
        if (receipts && !contact) throw new Error('Укажите email или телефон для чека');
        const res = await api.postOnce('/api/me/online-payments', {
          studentId: current.id, tariffId, groupId, contact, save_method: !!v.save_method
        }, key);
        if (!res.confirmation_url) throw new Error('Не удалось получить ссылку на оплату');
        window.location.href = res.confirmation_url;
      }
    });
  }

  // Онлайн-оплата открытого счёта или долга по абонементу: сумма по умолчанию — весь остаток,
  // её можно уменьшить, но не больше остатка.
  async function openDebtPay({ invoiceId = null, subscriptionId = null, title, due }) {
    const receipts = !!state.meta?.online_receipts;
    const key = requestKey();
    const m = openModal({
      title: 'Оплатить онлайн',
      content: `
        <p class="small muted">${esc(title)}</p>
        ${field({ name: 'amount', label: 'Сумма, ₽', type: 'number', required: true, min: 0.01, step: '0.01', value: due,
          hint: `Можно оплатить часть суммы, но не больше остатка: ${money(due)}` })}
        ${receipts ? contactField() : ''}
        ${saveCardField()}
        <div class="notice">${onlineNotice(receipts)}</div>`,
      footer: `<button class="btn" data-act="close" type="button">Отмена</button>
        <button class="btn btn-primary" data-act="submit" type="button">Перейти к оплате</button>`
    });
    const r = m.root;
    r.querySelector('[data-act="close"]').onclick = m.close;
    const btn = r.querySelector('[data-act="submit"]');
    btn.onclick = async () => {
      const v = formValues(r);
      const amount = Math.round(Number(v.amount) * 100) / 100;
      if (!Number.isFinite(amount) || amount <= 0) return toast('Укажите сумму', 'bad');
      if (amount > due + 0.005) return toast(`Сумма больше остатка: ${money(due)}`, 'bad');
      const contact = receipts ? String(v.contact || '').trim() : '';
      if (receipts && !contact) return toast('Укажите email или телефон для чека', 'bad');
      btn.disabled = true;
      btn.textContent = 'Готовим оплату…';
      try {
        const res = await api.postOnce('/api/me/online-payments', {
          studentId: current.id, invoiceId, subscriptionId, amount, contact, save_method: !!v.save_method
        }, key);
        if (!res.confirmation_url) throw new Error('Не удалось получить ссылку на оплату');
        window.location.href = res.confirmation_url;
      } catch (e) {
        toast(e.message, 'bad');
        btn.disabled = false;
        btn.textContent = 'Перейти к оплате';
      }
    };
  }

  function mountChild() {
    root.querySelector('#child-slot').innerHTML = childSelector(children, current.id);
    bindChildSelector(root, children, current.id, (c) => { current = c; mountChild(); load(); });
  }

  root.querySelector('[data-act="report"]').onclick = openReport;
  mountChild();
  await load();
}

/* ================= домашние задания ================= */
export async function MeHomeworkPage(root) {
  const children = await api.get('/api/me/children');
  if (!children.length) {
    root.innerHTML = `<div class="page-head"><h1>Домашние задания</h1></div>
      ${emptyState('Нет привязанных учеников. Обратитесь к администратору школы.')}`;
    return;
  }
  let current = pickChild(children);
  root.innerHTML = `<div class="page-head">
      <div><h1>Домашние задания</h1><div class="desc">Задания преподавателей: что сделать и что уже сделано</div></div>
    </div>
    <div id="child-slot"></div>
    <div id="hw-body"><div class="empty">Загрузка…</div></div>`;

  const mark = async (id, done, btn, savedText) => {
    const ta = root.querySelector(`[data-hw-comment="${id}"]`);
    const comment = ta ? String(ta.value || '').trim() : '';
    btn.disabled = true;
    try {
      await api.post(`/api/me/homework/${id}/done`, { studentId: current.id, done, comment });
      toast(savedText || (done ? 'Отмечено: сделано' : 'Отметка снята'), 'good');
      await load();
    } catch (e) { toast(e.message, 'bad'); btn.disabled = false; }
  };

  const load = async () => {
    const box = root.querySelector('#hw-body');
    try {
      const rows = await api.get(`/api/me/homework?studentId=${current.id}`);
      const today = todayISO();
      box.innerHTML = rows.length === 0 ? emptyState('Заданий пока нет') : rows.map((h) => {
        const done = Number(h.done) === 1;
        const overdue = h.due_on && h.due_on < today && !done;
        return `<div class="card" style="margin-bottom:12px">
          <div class="card-head">
            <div>
              <h3>${esc(h.title)}</h3>
              <div class="small muted">${esc(h.group_name || 'Личное задание')}${h.created_by_name ? ' · ' + esc(h.created_by_name) : ''}${h.created_at ? ' · ' + esc(fmtDate(h.created_at)) : ''}</div>
            </div>
            <div class="more">${done ? '<span class="badge good">Сделано</span>'
              : overdue ? `<span class="badge bad">Срок был ${esc(fmtDate(h.due_on))}</span>`
                : h.due_on ? `<span class="badge warn">до ${esc(fmtDate(h.due_on))}</span>` : ''}</div>
          </div>
          ${h.description ? `<div class="small" style="white-space:pre-line;color:#c9c8d2">${esc(h.description)}</div>` : ''}
          <textarea class="textarea" rows="2" data-hw-comment="${h.id}" maxlength="500" placeholder="Комментарий к выполнению (необязательно)" style="margin-top:10px">${esc(h.comment || '')}</textarea>
          <div style="margin-top:12px;display:flex;gap:8px;flex-wrap:wrap;align-items:center">
            ${done
              ? `<button class="btn btn-sm" data-undone="${h.id}" type="button">Отменить отметку</button>
                 <button class="btn btn-sm" data-save-comment="${h.id}" type="button">Сохранить комментарий</button>`
              : `<button class="btn btn-primary btn-sm" data-done="${h.id}" type="button">Сделано</button>`}
            ${done && h.marked_by_name ? `<span class="small muted">Отметил(а): ${esc(h.marked_by_name)}${h.marked_at ? ' · ' + esc(fmtDate(h.marked_at)) : ''}</span>` : ''}
          </div>
        </div>`;
      }).join('');
      box.querySelectorAll('[data-done]').forEach((b) => { b.onclick = () => mark(b.dataset.done, true, b); });
      box.querySelectorAll('[data-undone]').forEach((b) => { b.onclick = () => mark(b.dataset.undone, false, b); });
      box.querySelectorAll('[data-save-comment]').forEach((b) => { b.onclick = () => mark(b.dataset.saveComment, true, b, 'Комментарий сохранён'); });
    } catch (e) { box.innerHTML = `${errorNotice(e)}`; }
  };

  function mountChild() {
    root.querySelector('#child-slot').innerHTML = childSelector(children, current.id);
    bindChildSelector(root, children, current.id, (c) => { current = c; mountChild(); load(); });
  }

  mountChild();
  await load();
}
