import { api } from './api.js';
import { isOwner } from './store.js';
import {
  esc, fmtDateTime, openModal, confirmBox, toast, emptyState, head, errorNotice
} from './ui.js';

/* состояние списка уведомлений */
let unreadOnly = false;
let notifySearch = '';
let notifyLimit = 30;

const notificationCard = (n, withDelivery = false) => `
  <div class="card" style="padding:12px;${n.read_at ? 'opacity:.65' : 'border-left:3px solid var(--accent)'}">
    <div style="display:flex;flex-wrap:wrap;gap:10px;justify-content:space-between;align-items:flex-start">
      <div style="flex:1;min-width:180px">
        <div class="strong">${esc(n.title)}</div>
        <div class="small" style="margin-top:3px">${esc(n.body)}</div>
        <div class="small muted" style="margin-top:5px">${esc(fmtDateTime(n.created_at))}</div>
        ${withDelivery && isOwner() && Number(n.deliveries) > 0
          ? `<div class="small muted" style="margin-top:3px">push: доставлено ${Number(n.delivered) || 0} из ${Number(n.deliveries)}${Number(n.shown) ? ` · показано на устройстве ${Number(n.shown)}` : ''}</div>` : ''}
      </div>
      <div style="display:flex;gap:6px;flex-shrink:0;margin-left:auto">
        ${n.link ? `<a class="btn btn-sm" href="${esc(n.link)}">Открыть</a>` : ''}
        ${n.read_at ? '' : `<button class="btn btn-sm" data-read="${n.id}" type="button">Прочитано</button>`}
      </div>
    </div>
  </div>`;

/* Общий код кнопок «Прочитано», «Отметить все», «Очистить все» для страницы и окна. */
function bindNotificationActions({ root, base, reload, onCleared }) {
  const changed = () => window.dispatchEvent(new Event('triada:unread'));
  root.querySelectorAll('[data-read]').forEach((btn) => {
    btn.onclick = async () => {
      try {
        await api.post(`${base}/read`, { id: Number(btn.dataset.read) });
        changed();
        await reload();
      } catch (e) { toast(e.message, 'bad'); }
    };
  });
  const readAll = root.querySelector('[data-act="read-all"]');
  if (readAll) readAll.onclick = async () => {
    try {
      await api.post(`${base}/read`, { all: true });
      changed();
      await reload();
    } catch (e) { toast(e.message, 'bad'); }
  };
  const clearAll = root.querySelector('[data-act="clear"]');
  if (clearAll) clearAll.onclick = async () => {
    if (!(await confirmBox('Удалить все уведомления? Это действие нельзя отменить.', { okText: 'Очистить' }))) return;
    try {
      await api.post(`${base}/clear`, {});
      onCleared?.();
      changed();
      toast('Уведомления очищены', 'good');
      await reload();
    } catch (e) { toast(e.message, 'bad'); }
  };
}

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

  bindNotificationActions({
    root: body,
    base: '/api/ops/notifications',
    reload: () => renderNotifications(body),
    onCleared: () => { notifyLimit = 30; }
  });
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

      bindNotificationActions({ root, base: '/api/me/notifications', reload: load });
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
