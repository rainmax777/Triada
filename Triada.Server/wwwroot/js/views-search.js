import { api } from './api.js';
import { openModal, esc, money, isHidden, fmtDate, fmtDateTime, toast, emptyState, METHOD_LABELS, errorNotice } from './ui.js';
import { openPaymentForm } from './views-admin.js';

const STATUS_LABELS = { present: 'был', late: 'опоздал', absent: 'прогул', excused: 'уважительная' };

/* Глобальный поиск: ученики, родители, преподаватели. Открывается по Ctrl+K. */
export function openSearch() {
  const m = openModal({
    title: 'Поиск по школе',
    wide: true,
    content: `
      <input class="input" data-search-input type="search" autocomplete="off"
             placeholder="Имя, фамилия, телефон или логин" aria-label="Поиск по школе">
      <div class="small muted" style="margin:6px 0 12px">Ctrl+K в любом разделе. Enter — открыть первого ученика.</div>
      <div data-search-results><div class="empty">Начните вводить имя или телефон</div></div>`,
    footer: '<button class="btn" data-act="close" type="button">Закрыть</button>'
  });
  const root = m.root;
  const input = root.querySelector('[data-search-input]');
  const box = root.querySelector('[data-search-results]');
  let timer = null;
  let lastRows = null;

  root.querySelector('[data-act="close"]').onclick = () => m.close();
  input.focus();

  const search = async () => {
    const q = input.value.trim();
    if (q.length < 2) {
      lastRows = null;
      box.innerHTML = '<div class="empty">Введите минимум 2 символа</div>';
      return;
    }
    box.innerHTML = '<div class="empty">Ищем…</div>';
    try {
      const data = await api.get('/api/search?q=' + encodeURIComponent(q));
      lastRows = data;
      box.innerHTML = renderResults(data);
      bindRows();
    } catch (e) {
      box.innerHTML = `${errorNotice(e)}`;
    }
  };

  const renderResults = (data) => {
    const groups = [
      ['Ученики', data.students || [], 'student'],
      ['Родители', data.parents || [], 'parent'],
      ['Преподаватели', data.trainers || [], 'trainer']
    ].filter(([, rows]) => rows.length);
    if (!groups.length) return '<div class="empty">Ничего не найдено</div>';
    return groups.map(([label, rows, kind]) => `
      <div class="section-title">${esc(label)}</div>
      <div class="search-results">
        ${rows.map((row) => `
          <button class="search-row" type="button" data-kind="${kind}" data-id="${Number(row.id)}">
            <span class="search-main">
              <span class="strong">${esc(row.full_name)}</span>
              <span class="small muted">${esc(kind === 'parent'
                ? (row.children || 'дети не привязаны')
                : kind === 'trainer'
                  ? (row.specialization || row.groups || 'преподаватель')
                  : (row.groups || 'без групп'))}</span>
            </span>
            <span class="search-meta">
              ${kind === 'student'
                ? `${Number(row.debt) > 0 ? `<span class="badge bad">${money(row.debt)}</span>` : '<span class="badge good">без долга</span>'}`
                : ''}
              <span class="small muted">${esc(row.phone || '')}</span>
            </span>
          </button>`).join('')}
      </div>`).join('');
  };

  const bindRows = () => {
    box.querySelectorAll('[data-kind="student"]').forEach((el) => {
      el.onclick = () => {
        const row = (lastRows?.students || []).find((x) => Number(x.id) === Number(el.dataset.id));
        if (!row) return;
        m.close();
        openStudentCard(row.id, row.full_name);
      };
    });
    box.querySelectorAll('[data-kind="trainer"]').forEach((el) => {
      el.onclick = () => { m.close(); location.hash = '#/trainers'; };
    });
    box.querySelectorAll('[data-kind="parent"]').forEach((el) => {
      el.onclick = () => { m.close(); location.hash = '#/parents'; };
    });
  };

  input.addEventListener('input', () => {
    if (timer) clearTimeout(timer);
    timer = setTimeout(search, 250);
  });
  input.addEventListener('keydown', (e) => {
    if (e.key !== 'Enter') return;
    e.preventDefault();
    const first = box.querySelector('[data-kind="student"]');
    if (first) first.click();
    else search();
  });
}

/* Карточка ученика: абонементы, долг, посещения и быстрые действия. */
export async function openStudentCard(studentId, fallbackName = '') {
  const m = openModal({
    title: fallbackName || 'Карточка ученика',
    wide: true,
    content: '<div class="empty">Загрузка карточки…</div>',
    footer: '<button class="btn" data-act="close" type="button">Закрыть</button>'
  });
  const root = m.root;
  root.querySelector('[data-act="close"]').onclick = () => m.close();

  let data;
  try {
    data = await api.get(`/api/search/student/${studentId}`);
  } catch (e) {
    root.querySelector('.modal-body').innerHTML = `${errorNotice(e)}`;
    return;
  }

  const s = data.student || {};
  const subs = data.subscriptions || [];
  const visits = data.visits || [];
  const payments = data.payments || [];
  root.querySelector('.modal-head h3').textContent = s.full_name || fallbackName || 'Карточка ученика';
  root.querySelector('.modal-body').innerHTML = `
    <div class="card tight" style="margin-bottom:12px">
      <div class="kv"><span class="k">Телефон</span><span>${esc(s.phone || '—')}</span></div>
      <div class="kv"><span class="k">Площадка</span><span>${esc(s.location_name || '—')}</span></div>
      <div class="kv"><span class="k">Группы</span><span>${esc((data.groups || []).map((g) => g.name).join(' · ') || '—')}</span></div>
      <div class="kv"><span class="k">Долг</span><span>${isHidden(data.debt) ? money(data.debt)
        : Number(data.debt) > 0 ? `<b style="color:#ff9c9c">${money(data.debt)}</b>`
        : '<span class="badge good">нет</span>'}</span></div>
      ${isHidden(data.prepaid) || Number(data.prepaid) > 0 ? `<div class="kv"><span class="k">Предоплата</span><span>${money(data.prepaid)}</span></div>` : ''}
      ${s.medical_note ? `<div class="notice" style="margin-top:10px">Здоровье: ${esc(s.medical_note)}</div>` : ''}
    </div>

    <div class="row-actions" style="margin-bottom:14px">
      <button class="btn btn-primary" data-act="pay" type="button">Принять оплату</button>
      ${s.phone ? `<a class="btn" href="tel:${esc(s.phone)}">Позвонить</a>` : ''}
      <button class="btn" data-act="students" type="button">Открыть в учениках</button>
    </div>

    <div class="section-title">Абонементы</div>
    ${subs.length ? `<div class="table-wrap"><table><tbody>${subs.map((x) => `
      <tr>
        <td><b>${esc(x.tariff_name || 'Абонемент')}</b><div class="small muted">${esc(x.group_name || '')}</div></td>
        <td class="small nowrap">до ${esc(fmtDate(x.ends_on))}</td>
        <td class="num">${Number(x.lessons_total) === 0 ? '∞' : `${x.lessons_left}/${x.lessons_total}`}</td>
        <td class="num">${isHidden(x.debt) ? money(x.debt) : Number(x.debt) > 0 ? `<b style="color:#ff9c9c">${money(x.debt)}</b>` : '—'}</td>
        <td>${x.status === 'frozen' ? '<span class="badge warn">заморожен</span>' : '<span class="badge good">активен</span>'}</td>
      </tr>`).join('')}</tbody></table></div>`
      : emptyState('Действующих абонементов нет')}

    <div class="section-title">Последние посещения</div>
    ${visits.length ? `<div class="table-wrap"><table><tbody>${visits.map((v) => `
      <tr>
        <td class="small nowrap">${esc(fmtDateTime(v.starts_at))}</td>
        <td>${esc(v.group_name || '')}${v.topic ? `<div class="small muted">${esc(v.topic)}</div>` : ''}</td>
        <td><span class="badge ${v.status === 'present' || v.status === 'late' ? 'good' : 'warn'}">${esc(STATUS_LABELS[v.status] || v.status)}</span></td>
      </tr>`).join('')}</tbody></table></div>`
      : emptyState('Посещений пока нет')}

    <div class="section-title">Последние оплаты</div>
    ${payments.length ? `<div class="table-wrap"><table><tbody>${payments.map((p) => `
      <tr>
        <td class="small nowrap">${esc(fmtDate(p.paid_on))}</td>
        <td class="num strong">${money(p.amount)}</td>
        <td class="small">${esc(METHOD_LABELS[p.method] || p.method || '')}${p.purpose ? ` · ${esc(p.purpose)}` : ''}</td>
      </tr>`).join('')}</tbody></table></div>`
      : emptyState('Оплат пока нет')}`;

  const payBtn = m.root.querySelector('[data-act="pay"]');
  if (payBtn) payBtn.onclick = () => {
    m.close();
    openPaymentForm({ studentId: Number(studentId), amount: Number(data.debt) > 0 ? Number(data.debt) : null, onSaved: () => toast('Оплата сохранена', 'good') });
  };
  m.root.querySelector('[data-act="students"]').onclick = () => {
    m.close();
    location.hash = '#/students';
  };
}
