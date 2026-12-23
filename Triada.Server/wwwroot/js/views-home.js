import { api } from './api.js';
import { state } from './store.js';
import {
  esc, money, fmtDate, fmtTime, fmtDateTime, announcementCard, emptyState,
  avatar, plural, methodBadge, bindActivate, actionButton, bindAction
} from './ui.js';
import { openLessonForm, openLessonModal, openGenerateModal } from './views-schedule.js';
import { openMeLesson, openMeSubscription } from './views-me.js';
import { openPaymentForm } from './views-admin.js';
import { openAnalyticsModal } from './views-sections.js';

// Плитка-показатель. С href становится ссылкой: на неё видно, что можно нажать.
function stat(label, value, hint = '', cls = '', href = '') {
  const body = `
    <div class="label">${esc(label)}</div>
    <div class="value">${value}</div>
    ${hint ? `<div class="hint">${esc(hint)}</div>` : ''}`;
  if (!href) return `<div class="stat ${cls}">${body}</div>`;
  return `<a class="stat stat-link ${cls}" href="${esc(href)}" title="${esc(label)}">${body}
    <span class="stat-go" aria-hidden="true">→</span></a>`;
}

// Плашка-ссылка: вся плашка открывает раздел. cls приглушает цвет, например 'bad'.
function noticeLink(href, body, cls = '') {
  return `<a class="notice notice-link ${cls}" href="${esc(href)}">${body}
    <span class="notice-go" aria-hidden="true">→</span></a>`;
}

// Плашки на главной владельца и администратора.
function dashboardNotices(s) {
  return `${s.requests_new > 0 ? noticeLink('#/requests', `Новых заявок на оплату: <b>${s.requests_new}</b>. Перейти к заявкам`) : ''}
    ${s.freezes_new > 0 ? noticeLink('#/requests', `Новых заявок на заморозку: <b>${s.freezes_new}</b>. Перейти к заявкам`) : ''}
    ${s.unmarked > 0 ? noticeLink('#/calendar', `Не отмечено посещений в прошедших занятиях: <b>${s.unmarked}</b>. Открыть расписание`, 'bad') : ''}`;
}

function lessonRow(l, onClick, extra = '') {
  return `<div class="lesson-row" data-lesson="${l.id}">
    <div class="lesson-time">${esc(fmtTime(l.starts_at))}<small>${esc(fmtDate(l.starts_at))}</small></div>
    <div class="lesson-main">
      <div class="nm">${esc(l.group_name || 'Занятие')}</div>
      <div class="meta">${esc(l.trainer_names || l.trainer_name || '')}${l.location_name ? ' · ' + esc(l.location_name) : ''}</div>
    </div>
    <div class="lesson-side">${extra}</div>
  </div>`;
}

function bindLessons(root, onOpen) {
  root.querySelectorAll('[data-lesson]').forEach((el) => {
    el.addEventListener('click', () => onOpen(Number(el.dataset.lesson)));
  });
}

/* ================= владелец ================= */
export async function OwnerDashboard(root) {
  const [data, anns] = await Promise.all([api.get('/api/dashboard'), api.get('/api/announcements')]);
  const s = data.stats;

  root.innerHTML = `
    <div class="page-head">
      <div>
        <h1>Панель владельца</h1>
        <div class="desc">${esc(fmtDateTime(new Date().toISOString()))} · всё по школе в одном месте</div>
      </div>
      <div class="actions">
        ${actionButton('Аналитика', 'analytics')}
        <button class="btn btn-primary" data-act="new-lesson" type="button">+ Занятие</button>
        <button class="btn" data-act="pay" type="button">+ Оплата</button>
        <a class="btn" href="/api/admin/export/finance.xlsx" download>Финансы в Excel</a>
        <button class="btn" data-act="generate" type="button">Расписание на месяц</button>
      </div>
    </div>

    <div class="grid grid-4">
      ${stat('Ученики', s.students, `${s.groups} групп · ${s.lessons_week} занятий на неделе`, '', '#/students')}
      ${stat('Доход за месяц', money(s.income_month), `Расходы: ${money(s.expenses_month)}`, 'accent', '#/payments')}
      ${stat('Прибыль за месяц', money(s.profit_month), s.profit_month >= 0 ? 'Плюс' : 'Минус', s.profit_month >= 0 ? 'good' : 'bad')}
      ${stat('Долги', money(s.debt_total), `${s.debtors_count} ${plural(s.debtors_count, ['ученик', 'ученика', 'учеников'])}`, 'bad', '#/debtors')}
    </div>

    ${dashboardNotices(s)}

    <div class="grid grid-2" style="margin-top:18px">
      <div class="card">
        <div class="card-head"><h3>Занятия сегодня</h3><span class="badge">${data.today_lessons.length}</span>
          <a class="btn btn-sm more" href="#/calendar">Календарь</a></div>
        <div id="today-lessons">
          ${data.today_lessons.length === 0 ? emptyState('Сегодня занятий нет') : data.today_lessons.map((l) => lessonRow(l, () => {},
            `<span class="badge info">${Number(l.rsvp_count) || 0} записались</span>
             <span class="badge ${l.marked_count > 0 ? 'good' : ''}">${l.marked_count > 0 ? 'отмечено' : 'без отметок'}</span>
             <span class="badge">${l.students_count} уч.</span>`)).join('')}
        </div>
      </div>

      <div class="card">
        <div class="card-head"><h3>Должники</h3><a class="btn btn-sm more" href="#/debtors">Все</a></div>
        ${data.debtors.length === 0 ? emptyState('Долгов нет — отлично') : `
          <div class="table-wrap"><table style="min-width:0">
            <thead><tr><th>Ученик</th><th class="num">Долг</th><th></th></tr></thead>
            <tbody>${data.debtors.map((d) => `
              <tr>
                <td>${esc(d.full_name)}<div class="small muted">${esc(d.phone || '')}</div></td>
                <td class="num strong" style="color:#ff9c9c">${money(d.total_debt)}</td>
                <td class="num"><button class="btn btn-sm" data-pay="${d.id}" data-amount="${d.total_debt}" type="button">Оплата</button></td>
              </tr>`).join('')}
            </tbody>
          </table></div>`}
      </div>
    </div>

    <div class="grid grid-2" style="margin-top:18px">
      <div class="card">
        <div class="card-head"><h3>Последние поступления</h3><a class="btn btn-sm more" href="#/payments">Все платежи</a></div>
        ${data.recent_payments.length === 0 ? emptyState('Платежей ещё не было') : `
          <div class="table-wrap"><table style="min-width:0">
            <thead><tr><th>Дата</th><th>Ученик</th><th>Способ</th><th class="num">Сумма</th></tr></thead>
            <tbody>${data.recent_payments.map((p) => `
              <tr><td class="nowrap">${esc(fmtDate(p.paid_on))}</td><td>${esc(p.student_name)}</td>
              <td>${methodBadge(p.method)}</td><td class="num strong">${money(p.amount)}</td></tr>`).join('')}
            </tbody>
          </table></div>`}
      </div>
      <div class="card">
        <div class="card-head"><h3>Объявления</h3><a class="btn btn-sm more" href="#/announcements">Изменить</a></div>
        ${anns.length === 0 ? emptyState('Объявлений нет') : anns.slice(0, 3).map(announcementCard).join('')}
      </div>
    </div>`;

  bindLessons(root, (id) => openLessonModal(id, () => OwnerDashboard(root)));
  bindAction(root, 'analytics', () => openAnalyticsModal());
  root.querySelector('[data-act="new-lesson"]').onclick = () => openLessonForm({ onSaved: () => OwnerDashboard(root) });
  root.querySelector('[data-act="pay"]').onclick = () => openPaymentForm({ onSaved: () => OwnerDashboard(root) });
  root.querySelector('[data-act="generate"]').onclick = () => openGenerateModal(() => OwnerDashboard(root));
  root.querySelectorAll('[data-pay]').forEach((b) => {
    b.onclick = (e) => {
      e.stopPropagation();
      openPaymentForm({ studentId: Number(b.dataset.pay), amount: Number(b.dataset.amount), onSaved: () => OwnerDashboard(root) });
    };
  });
}

/* ================= администратор ================= */
export async function AdminDashboard(root) {
  const [data, anns] = await Promise.all([api.get('/api/dashboard'), api.get('/api/announcements')]);
  const s = data.stats;

  root.innerHTML = `
    <div class="page-head">
      <div>
        <h1>Панель администратора</h1>
        <div class="desc">${esc(fmtDateTime(new Date().toISOString()))} · ученики, занятия и заявки школы</div>
      </div>
      <div class="actions">
        <a class="btn btn-primary" href="#/calendar">Расписание</a>
        <a class="btn" href="#/students">Ученики</a>
        <a class="btn" href="#/requests">Заявки</a>
      </div>
    </div>

    <div class="grid grid-4">
      ${stat('Ученики', s.students, `${s.groups} групп · ${s.lessons_week} занятий на неделе`)}
      ${stat('Занятия сегодня', s.lessons_today, 'нажмите на занятие в списке ниже', 'accent')}
      ${stat('Новые заявки', s.requests_new, s.requests_new > 0 ? 'ждут решения' : 'нет новых', s.requests_new > 0 ? 'bad' : 'good')}
      ${stat('Без отметок', s.unmarked, 'прошедших занятий', s.unmarked > 0 ? 'bad' : 'good')}
    </div>

    ${dashboardNotices(s)}

    <div class="grid grid-2" style="margin-top:18px">
      <div class="card">
        <div class="card-head"><h3>Занятия сегодня</h3><span class="badge">${data.today_lessons.length}</span>
          <a class="btn btn-sm more" href="#/calendar">Календарь</a></div>
        <div id="today-lessons">
          ${data.today_lessons.length === 0 ? emptyState('Сегодня занятий нет') : data.today_lessons.map((l) => lessonRow(l, () => {},
            `<span class="badge info">${Number(l.rsvp_count) || 0} записались</span>
             <span class="badge ${l.marked_count > 0 ? 'good' : ''}">${l.marked_count > 0 ? 'отмечено' : 'без отметок'}</span>
             <span class="badge">${l.students_count} уч.</span>`)).join('')}
        </div>
      </div>

      <div class="card">
        <div class="card-head"><h3>Объявления</h3><a class="btn btn-sm more" href="#/announcements">Изменить</a></div>
        ${anns.length === 0 ? emptyState('Объявлений нет') : anns.slice(0, 3).map(announcementCard).join('')}
      </div>
    </div>`;

  bindLessons(root, (id) => openLessonModal(id, () => AdminDashboard(root)));
}

/* ================= преподаватель ================= */
export async function TrainerDashboard(root) {
  const [data, anns, unreadData] = await Promise.all([
    api.get('/api/dashboard'),
    api.get('/api/announcements'),
    // счётчик уведомлений не должен ломать главную, если push-раздел недоступен
    api.get('/api/me/notifications/count').catch(() => null)
  ]);
  const s = data.stats;
  const unread = Number(unreadData?.unread) || 0;

  root.innerHTML = `
    <div class="page-head">
      <div><h1>Привет, ${esc(state.user.name.split(' ')[0])}!</h1>
        <div class="desc">${esc(fmtDateTime(new Date().toISOString()))}</div></div>
      <div class="actions"><a class="btn" href="#/trainer-salary">Расчёт зарплаты</a></div>
    </div>

    <div class="grid grid-auto">
      ${stat('Занятий сегодня', s.lessons_today, `На неделе: ${s.lessons_week}`, '', '#/calendar')}
      ${stat('Моих учеников', s.students, 'активных в группах', '', '#/trainer-students')}
      ${stat('Не отмечено', s.unmarked, s.unmarked ? 'прошедших занятий' : 'всё отмечено', s.unmarked ? 'bad' : 'good', '#/calendar')}
      ${stat('Начислено за месяц', money(s.accrued), `Выплачено: ${money(s.paid)}`, 'accent', '#/trainer-salary')}
      ${stat('Уведомления', unread, unread ? 'непрочитанных' : 'всё прочитано', unread ? 'bad' : 'good', '#/notifications')}
    </div>

    <div class="grid grid-2" style="margin-top:18px">
      <div class="card">
        <div class="card-head"><h3>Сегодня по расписанию</h3><a class="btn btn-sm more" href="#/calendar">Календарь</a></div>
        ${data.today_lessons.length === 0 ? emptyState('Сегодня занятий нет') : data.today_lessons.map((l) => lessonRow(l,
          () => openLessonModal(l.id, () => TrainerDashboard(root)),
          `<span class="badge info">${Number(l.rsvp_count) || 0} записались</span>
           <span class="badge">${l.attended_count || 0}/${l.students_count} отмечено</span>`)).join('')}
      </div>
      <div class="card">
        <div class="card-head"><h3>Объявления школы</h3></div>
        ${anns.length === 0 ? emptyState('Объявлений нет') : anns.slice(0, 4).map(announcementCard).join('')}
      </div>
    </div>`;

  bindLessons(root, (id) => openLessonModal(id, () => TrainerDashboard(root)));
}

/* ================= ученик и родитель ================= */
export async function MeHome(root) {
  const [data, anns] = await Promise.all([api.get('/api/dashboard'), api.get('/api/announcements')]);
  const children = data.children || [];
  const closure = data.closure;

  const dueTotal = children.reduce((sum, ch) => sum + (Number(ch.confirm_due) || 0), 0);

  const cards = children.map((ch) => {
    const sub = ch.active_subscription;
    const unlimited = sub && Number(sub.lessons_total) === 0;
    const total = sub ? Number(sub.lessons_total) : 0;
    const left = sub ? Number(sub.lessons_left) : 0;
    const pct = sub ? (unlimited ? 100 : Math.round(((total - left) / Math.max(total, 1)) * 100)) : 0;
    const next = ch.next_lesson;

    return `<div class="card" style="margin-bottom:16px">
      <div class="card-head">
        ${avatar(ch.full_name, 42)}
        <div>
          <h3>${esc(ch.full_name)}</h3>
          <div class="small muted">${(ch.groups || []).map((g) => esc(g.name)).join(' · ') || 'Группы не назначены'}</div>
        </div>
        <a class="btn btn-sm more" href="#/me-schedule">Расписание</a>
      </div>

      <div class="grid grid-2">
        <div>
          <div class="section-title" style="margin-top:0">Ближайшее занятие</div>
          ${next ? `<div class="lesson-row" data-next="${next.id}" data-child="${ch.id}" style="margin-bottom:8px">
            <div class="lesson-time">${esc(fmtTime(next.starts_at))}<small>${esc(fmtDate(next.starts_at))}</small></div>
            <div class="lesson-main">
              <div class="nm">${esc(next.group_name || 'Занятие')}</div>
              <div class="meta">${esc(next.trainer_names || next.trainer_name || '')}${next.location_name ? ' · ' + esc(next.location_name) : ''}</div>
            </div>
            <div class="lesson-side">
              <span class="badge info">Записались: ${Number(next.rsvp_count) || 0}</span>
            </div>
          </div>
          <div class="small muted">Нажмите на занятие, чтобы открыть его и подтвердить посещение</div>`
            : '<div class="muted">Пока нет запланированных занятий</div>'}
          <div class="small muted" style="margin-top:10px">Посещений в этом месяце: <b style="color:var(--text)">${ch.attended_month}</b>${ch.missed_month ? `, пропусков: ${ch.missed_month}` : ''}</div>
        </div>
        <div>
          <div class="section-title" style="margin-top:0">Абонемент</div>
          ${sub ? `
            <div data-sub-home="${sub.id}" data-child="${ch.id}" role="button" tabindex="0" style="cursor:pointer">
              <div class="strong">${esc(sub.tariff_name || 'Абонемент')}</div>
              <div class="small muted">${unlimited ? 'Безлимит' : `${left} из ${total} ${plural(total, ['занятия', 'занятий', 'занятий'])} осталось`} · до ${esc(fmtDate(sub.ends_on))}</div>
              <div class="progress" style="margin-top:10px"><i style="width:${Math.min(100, Math.max(4, pct))}%"></i></div>
            </div>
            <div class="small muted" style="margin-top:8px">Нажмите на абонемент, чтобы открыть его</div>
            ${Number(sub.lessons_total) !== 0 && left === 0 ? '<div class="notice bad" style="margin-top:10px;padding:7px 10px">Занятия в абонементе закончились</div>' : ''}
          ` : '<div class="muted">Активного абонемента нет</div>'}
        </div>
      </div>

      ${Number(ch.debt) > 0 ? `<div class="notice" style="margin-top:14px;margin-bottom:0">
        Задолженность: <b>${money(ch.debt)}</b>
        ${state.user?.role === 'student' && !state.user.canPay ? ''
          : '<a href="#/me-payments" style="text-decoration:underline;margin-left:8px">Оплатить</a>'}</div>` : ''}
    </div>`;
  }).join('');

  root.innerHTML = `
    <div class="page-head">
      <div><h1>${children.length > 1 ? 'Мои дети' : 'Мой кабинет'}</h1>
        <div class="desc">Расписание, абонементы и оплата</div></div>
      ${state.user?.role === 'student' && !state.user.canPay ? '' : `<div class="actions">
        <a class="btn btn-primary" href="#/me-payments">Оплатить абонемент</a>
      </div>`}
    </div>

    ${closure ? `<div class="notice bad" style="margin-bottom:16px">
      <b>Занятия приостановлены${closure.location_name ? ` на площадке «${esc(closure.location_name)}»` : ''}</b> с ${esc(fmtDate(closure.starts_on))}.
      <div style="margin-top:4px">Причина: ${esc(closure.reason)}</div>
      <div style="margin-top:4px">О возобновлении занятий сообщим дополнительно.</div>
    </div>` : ''}

    ${dueTotal > 0 ? `<div class="notice" style="margin-bottom:16px">
      Подтвердите посещение прошедших занятий: <b>${dueTotal}</b>.
      <a href="#/me-schedule" style="text-decoration:underline;margin-left:6px">Открыть расписание</a>
      ${children.length > 1 ? `<div class="small" style="margin-top:4px">${children.filter((ch) => Number(ch.confirm_due) > 0).map((ch) => `${esc(ch.full_name)} — ${Number(ch.confirm_due)}`).join(' · ')}</div>` : ''}
      <div class="small muted" style="margin-top:4px">Отметьте «Был» или «Не был» в занятии — школа увидит ваш ответ.</div>
    </div>` : ''}

    ${children.length === 0 ? emptyState('Пока нет привязанных учеников — обратитесь к администратору школы') : cards}

    <div class="card" style="margin-top:6px">
      <div class="card-head"><h3>Новости школы</h3></div>
      ${anns.length === 0 ? emptyState('Объявлений нет') : anns.slice(0, 4).map(announcementCard).join('')}
    </div>`;

  // Абонемент открывается карточкой: остаток, срок, оплата, заморозка.
  root.querySelectorAll('[data-sub-home]').forEach((el) => {
    bindActivate(el, () => openMeSubscription(Number(el.dataset.subHome), Number(el.dataset.child), () => MeHome(root)));
  });

  // Ближайшее занятие открывается как обычное занятие: детали и подтверждение.
  root.querySelectorAll('[data-next]').forEach((el) => {
    el.onclick = () => {
      const ch = children.find((c) => Number(c.id) === Number(el.dataset.child));
      if (ch?.next_lesson) openMeLesson(ch.next_lesson, ch.id, () => MeHome(root));
    };
  });
}
