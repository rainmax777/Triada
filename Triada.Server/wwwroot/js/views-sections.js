import { api } from './api.js';
import { groupOptions, studentOptions, directionOptions, locationOptions } from './store.js';
import {
  esc, money, fmtDate, fmtDateTime, todayISO, isoDate, openModal, confirmBox, field, formValues,
  toast, table, DOW, errorNotice, openSectionModal
} from './ui.js';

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
const metric = (label, value, hint = '') => `
  <div class="card" style="padding:14px">
    <div class="small muted">${esc(label)}</div>
    <div style="font-size:22px;font-weight:700;margin-top:4px">${esc(value)}</div>
    ${hint ? `<div class="small muted" style="margin-top:2px">${esc(hint)}</div>` : ''}
  </div>`;

/* ---------- пробные: кнопка в разделе «Ученики» ---------- */
export function openTrialsModal() {
  openSectionModal('Пробные занятия', renderTrials);
}

async function renderTrials(body) {
  const t = await api.get('/api/ops/trials');
  body.innerHTML = `
    <div class="grid" style="display:grid;grid-template-columns:repeat(auto-fit,minmax(150px,1fr));gap:10px;margin-bottom:12px">
      ${metric('Всего пробных', t.total, `конверсия ${t.conversion_percent}%`)}
      ${(t.funnel || []).map((f) => metric(statusLabels[f.status] || f.status, f.count)).join('')}
    </div>
    <div class="card">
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
            ${r.status === 'attended' ? '<button class="btn btn-sm btn-primary" data-act="trial-offer" type="button">Оформить абонемент</button>' : ''}
            <button class="btn btn-sm" data-act="edit-trial" type="button">Изменить</button>
          </div></td>
        </tr>`, 'Пробных пока нет')}
    </div>`;

  body.querySelector('[data-act="add-trial"]').onclick = () => trialForm(null, () => renderTrials(body));

  body.querySelectorAll('tr[data-trial]').forEach((tr) => {
    const row = (t.items || []).find((x) => String(x.id) === tr.dataset.trial);
    tr.querySelectorAll('[data-act="trial-status"]').forEach((btn) => {
      btn.onclick = async () => {
        try {
          const res = await api.put(`/api/ops/trials/${row.id}`, { status: btn.dataset.status });
          toast('Статус обновлён', 'good');
          await renderTrials(body);
          if (res?.offer_subscription) openTrialOffer(row);
        } catch (e) { toast(e.message, 'bad'); }
      };
    });
    tr.querySelector('[data-act="trial-offer"]')?.addEventListener('click', () => openTrialOffer(row));
    tr.querySelector('[data-act="edit-trial"]').onclick = () => trialForm(row, () => renderTrials(body));
  });
}

// После отметки «Пришёл» помощник сразу предлагает оформить абонемент.
function openTrialOffer(trial) {
  const m = openModal({
    title: 'Предложите абонемент',
    content: `
      <div class="kv"><span class="k">Контакт</span><span>${esc(trial.name)}${trial.phone ? ' · ' + esc(trial.phone) : ''}</span></div>
      <p class="small muted">Человек был на пробном занятии. Оформите его в ученики и подберите абонемент, пока впечатление свежее.</p>
      <div class="notice">Если абонемент не оформлен за 2 дня, владельцу придёт напоминание.</div>`,
    footer: '<a class="btn btn-primary" href="#/students">Открыть учеников</a><button class="btn" data-act="close" type="button">Закрыть</button>'
  });
  m.root.querySelector('[data-act="close"]').onclick = () => m.close();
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

/* ---------- лист ожидания: кнопка в разделе «Группы» ---------- */
export function openWaitlistModal() {
  openSectionModal('Лист ожидания', renderWaitlist);
}

async function renderWaitlist(body) {
  const w = await api.get('/api/ops/waitlist');
  body.innerHTML = `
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

  body.querySelector('[data-act="add-wait"]').onclick = () => waitForm(() => renderWaitlist(body));

  body.querySelectorAll('tr[data-wait]').forEach((tr) => {
    const row = (w || []).find((x) => String(x.id) === tr.dataset.wait);
    tr.querySelectorAll('[data-act="wait-status"]').forEach((btn) => {
      btn.onclick = async () => {
        try {
          await api.put(`/api/ops/waitlist/${row.id}`, { status: btn.dataset.status });
          toast(btn.dataset.status === 'enrolled' ? 'Ученик зачислен в группу' : 'Статус обновлён', 'good');
          await renderWaitlist(body);
        } catch (e) { toast(e.message, 'bad'); }
      };
    });
    tr.querySelector('[data-act="wait-del"]').onclick = async () => {
      if (!(await confirmBox('Удалить запись из листа ожидания?', { okText: 'Удалить' }))) return;
      try { await api.del(`/api/ops/waitlist/${row.id}`); await renderWaitlist(body); }
      catch (e) { toast(e.message, 'bad'); }
    };
  });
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

/* ---------- сверка оплат: кнопка в разделе «Платежи» ---------- */
export function openReconciliationModal() {
  openSectionModal('Сверка оплат', renderReconciliation);
}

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

/* ---------- аналитика: кнопка в панели владельца ---------- */
export function openAnalyticsModal() {
  openSectionModal('Аналитика', renderAnalytics);
}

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
