import { api } from './api.js';
import { esc, head, errorNotice, openModal, confirmBox, field, formValues, fmtDateTime, toast, emptyState, roleLabel } from './ui.js';

const statusBadge = (status) => status === 'resolved'
  ? '<span class="badge good">Решено</span>'
  : status === 'answered'
    ? '<span class="badge warn">Отвечено</span>'
    : '<span class="badge">Новое</span>';

const reportBody = (r, showAuthor = false, trash = false) => `
  <div class="card tight" style="margin-bottom:12px">
    <div class="card-head">
      <div>
        <div class="strong">${esc(r.page || 'Без указания страницы')}</div>
        <div class="small muted">
          ${showAuthor ? `${esc(r.user_name || 'Пользователь')} · ${esc(roleLabel(r.user_role))} · ` : ''}
          ${esc(fmtDateTime(r.created_at))}${r.app_version ? ` · версия ${esc(r.app_version)}` : ''}
        </div>
      </div>
      <div class="more">${trash ? '<span class="badge bad">Корзина</span>' : statusBadge(r.status)}</div>
    </div>
    <div class="small" style="white-space:pre-line">${esc(r.message)}</div>
    ${r.has_screenshot ? `<div style="margin-top:10px"><a class="btn btn-sm" href="/api/feedback/${r.id}/screenshot" target="_blank" rel="noopener">Открыть скриншот</a></div>` : ''}
    ${r.reply ? `<div class="notice good" style="margin-top:12px"><b>Ответ разработчика:</b><div style="white-space:pre-line;margin-top:4px">${esc(r.reply)}</div>
      <div class="small muted" style="margin-top:6px">${esc(r.reply_author || 'Разработчик')} · ${esc(fmtDateTime(r.replied_at))}</div></div>` : ''}
    ${r.resolved_at ? `<div class="small muted" style="margin-top:8px">Решено: ${esc(r.resolved_by_name || 'разработчик')} · ${esc(fmtDateTime(r.resolved_at))}</div>` : ''}
    ${trash && r.deleted_at ? `<div class="small muted" style="margin-top:8px">В корзине с ${esc(fmtDateTime(r.deleted_at))}${r.deleted_by_name ? ` · ${esc(r.deleted_by_name)}` : ''}</div>` : ''}
  </div>`;

/* удаление в корзину: доступно разработчику, владельцу и автору обращения */
async function deleteReport(id, onDone) {
  if (!(await confirmBox('Переместить обращение в корзину? Его можно будет восстановить.', {
    title: 'Удаление обращения', okText: 'В корзину'
  }))) return;
  try {
    await api.del(`/api/feedback/${id}`);
    toast('Обращение в корзине', 'good');
    await onDone();
  } catch (e) {
    toast(e.message, 'bad');
  }
}

/* ================= форма для пользователя ================= */
export function openBugReport() {
  const m = openModal({
    title: 'Сообщить об ошибке',
    wide: true,
    content: `
      <p class="small muted">Опишите, что произошло. Можно приложить скриншот — разработчик увидит обращение и ответит здесь.</p>
      ${field({ name: 'message', label: 'Что случилось', type: 'textarea', rows: 4, required: true,
        placeholder: 'Например: на странице оплаты не открывается ссылка СБП' })}
      <div class="field">
        <label>Скриншот</label>
        <input class="input" type="file" name="screenshot" accept="image/png,image/jpeg,image/webp">
        <div class="form-hint">PNG, JPEG или WebP до 5 МБ. Необязательно.</div>
      </div>
      <div id="my-feedback" style="margin-top:18px"><div class="empty">Загрузка обращений…</div></div>`,
    footer: `<button class="btn" data-act="close" type="button">Закрыть</button>
      <button class="btn btn-primary" data-act="send" type="button">Отправить</button>`
  });

  const root = m.root;
  const mine = root.querySelector('#my-feedback');
  root.querySelector('[data-act="close"]').onclick = () => m.close();

  async function loadMine() {
    try {
      const rows = await api.get('/api/feedback?mine=1');
      mine.innerHTML = `<div class="section-title">Мои обращения</div>
        ${rows.length === 0 ? emptyState('Обращений пока нет') : rows.map((r) => `
          ${reportBody(r)}
          <div class="row-actions" style="margin:-6px 0 12px">
            <button class="btn btn-sm btn-danger" data-bug-del="${r.id}" type="button">Удалить</button>
          </div>`).join('')}`;
      mine.querySelectorAll('[data-bug-del]').forEach((btn) => {
        btn.onclick = () => deleteReport(Number(btn.dataset.bugDel), loadMine);
      });
    } catch (e) {
      mine.innerHTML = `${errorNotice(e)}`;
    }
  }

  root.querySelector('[data-act="send"]').onclick = async () => {
    const v = formValues(root);
    if (!v.message.trim()) return toast('Опишите ошибку', 'bad');
    const file = root.querySelector('input[name="screenshot"]')?.files?.[0];
    if (file && file.size > 5 * 1024 * 1024) return toast('Скриншот больше 5 МБ', 'bad');

    const fd = new FormData();
    fd.append('message', v.message.trim());
    fd.append('page', `${location.pathname}${location.hash || ''}`);
    if (file) fd.append('screenshot', file);

    const btn = root.querySelector('[data-act="send"]');
    btn.disabled = true;
    try {
      await api.postForm('/api/feedback', fd);
      toast('Сообщение отправлено разработчику', 'good');
      root.querySelector('textarea[name="message"]').value = '';
      const input = root.querySelector('input[name="screenshot"]');
      if (input) input.value = '';
      await loadMine();
    } catch (e) {
      toast(e.message, 'bad');
    } finally {
      btn.disabled = false;
    }
  };

  loadMine();
}

/* ================= мои сообщения в профиле разработчика ================= */
export function openMyMessages() {
  const m = openModal({
    title: 'Мои сообщения',
    wide: true,
    content: `
      <p class="small muted">Здесь ваши обращения, отправленные кнопкой «Сообщить об ошибке». Удалённое уходит в корзину и не пропадает сразу.</p>
      <div id="my-messages-actions" style="display:flex;gap:8px;flex-wrap:wrap;margin-bottom:12px"></div>
      <div id="my-messages-box"><div class="empty">Загрузка сообщений…</div></div>`,
    footer: '<button class="btn" data-act="close" type="button">Закрыть</button>'
  });

  const root = m.root;
  const box = root.querySelector('#my-messages-box');
  const actions = root.querySelector('#my-messages-actions');
  let rows = [];

  root.querySelector('[data-act="close"]').onclick = () => m.close();

  async function load() {
    box.innerHTML = '<div class="empty">Загрузка сообщений…</div>';
    try {
      rows = await api.get('/api/feedback?mine=1');
      actions.innerHTML = rows.length
        ? `<button class="btn btn-sm btn-danger" data-act="clear" type="button">Очистить все</button>`
        : '';
      box.innerHTML = rows.length === 0
        ? emptyState('Сообщений пока нет')
        : rows.map((r) => `
          ${reportBody(r)}
          <div class="row-actions" style="margin:-6px 0 12px">
            <button class="btn btn-sm btn-danger" data-msg-del="${r.id}" type="button">Удалить</button>
          </div>`).join('');
      box.querySelectorAll('[data-msg-del]').forEach((btn) => {
        btn.onclick = () => deleteReport(Number(btn.dataset.msgDel), load);
      });
      actions.querySelector('[data-act="clear"]')?.addEventListener('click', async () => {
        if (!(await confirmBox('Удалить все ваши сообщения? Они уйдут в корзину, восстановить их сможет разработчик или владелец.', {
          title: 'Очистка сообщений', okText: 'Очистить все'
        }))) return;
        const btn = actions.querySelector('[data-act="clear"]');
        btn.disabled = true;
        try {
          for (const r of rows) await api.del(`/api/feedback/${r.id}`);
          toast('Все сообщения убраны в корзину', 'good');
          await load();
        } catch (e) {
          toast(e.message, 'bad');
          await load();
        }
      });
    } catch (e) {
      actions.innerHTML = '';
      box.innerHTML = `${errorNotice(e)}`;
    }
  }

  load();
}

/* ================= журнал для разработчика/владельца ================= */
export async function FeedbackPage(root) {
  let view = 'all';
  let query = '';

  root.innerHTML = head('Ошибки', 'Обращения пользователей, версия сборки, ответы и корзина')
    + `<div style="display:flex;gap:8px;flex-wrap:wrap;align-items:center;margin-bottom:12px">
        <div class="chips" id="fb-filters">
          <button class="chip active" data-view="all" type="button">Все</button>
          <button class="chip" data-view="new" type="button">Новые</button>
          <button class="chip" data-view="answered" type="button">Отвеченные</button>
          <button class="chip" data-view="resolved" type="button">Решённые</button>
          <button class="chip" data-view="trash" type="button">Корзина</button>
        </div>
        <input class="input" id="fb-search" type="search" placeholder="Поиск по тексту, странице или автору"
               style="max-width:320px;margin-left:auto" aria-label="Поиск обращений">
      </div>
      <div id="feedback-box"><div class="empty">Загрузка…</div></div>`;
  const box = root.querySelector('#feedback-box');
  const searchInput = root.querySelector('#fb-search');
  let timer = null;

  async function load() {
    const params = new URLSearchParams();
    if (view === 'trash') params.set('deleted', '1');
    else if (view !== 'all') params.set('status', view);
    if (query) params.set('q', query);
    box.innerHTML = '<div class="empty">Загрузка…</div>';
    try {
      const rows = await api.get('/api/feedback' + (params.toString() ? '?' + params : ''));
      const trash = view === 'trash';
      box.innerHTML = rows.length === 0 ? emptyState(trash ? 'Корзина пуста' : 'Обращений нет')
        : rows.map((r) => `
          <div data-feedback="${r.id}">
            ${reportBody(r, true, trash)}
            <div class="row-actions" style="margin:-6px 0 16px">
              ${trash ? `
                <button class="btn btn-sm btn-primary" data-restore="${r.id}" type="button">Восстановить</button>
                <button class="btn btn-sm btn-danger" data-purge="${r.id}" type="button">Удалить навсегда</button>`
                : `
                <button class="btn btn-sm" data-reply="${r.id}" type="button">${r.reply ? 'Изменить ответ' : 'Ответить'}</button>
                <button class="btn btn-sm ${r.status === 'resolved' ? '' : 'btn-primary'}" data-resolve="${r.id}" data-resolved="${r.status === 'resolved' ? '1' : '0'}" type="button">
                  ${r.status === 'resolved' ? 'Вернуть в работу' : 'Решено'}
                </button>
                <button class="btn btn-sm btn-danger" data-del="${r.id}" type="button">Удалить</button>`}
            </div>
          </div>`).join('');

      box.querySelectorAll('[data-reply]').forEach((btn) => {
        const report = rows.find((r) => Number(r.id) === Number(btn.dataset.reply));
        btn.onclick = () => openReply(report, load);
      });
      box.querySelectorAll('[data-resolve]').forEach((btn) => {
        btn.onclick = async () => {
          const resolved = btn.dataset.resolved !== '1';
          btn.disabled = true;
          try {
            await api.post(`/api/feedback/${btn.dataset.resolve}/resolve`, { resolved });
            toast(resolved ? 'Отмечено решённым' : 'Возвращено в работу', 'good');
            await load();
          } catch (e) { toast(e.message, 'bad'); btn.disabled = false; }
        };
      });
      box.querySelectorAll('[data-del]').forEach((btn) => {
        btn.onclick = () => deleteReport(Number(btn.dataset.del), load);
      });
      box.querySelectorAll('[data-restore]').forEach((btn) => {
        btn.onclick = async () => {
          btn.disabled = true;
          try {
            await api.post(`/api/feedback/${btn.dataset.restore}/restore`);
            toast('Обращение восстановлено', 'good');
            await load();
          } catch (e) { toast(e.message, 'bad'); btn.disabled = false; }
        };
      });
      box.querySelectorAll('[data-purge]').forEach((btn) => {
        btn.onclick = async () => {
          if (!(await confirmBox('Удалить обращение навсегда вместе со скриншотом? Восстановить его будет нельзя.', {
            title: 'Окончательное удаление', okText: 'Удалить навсегда'
          }))) return;
          try {
            await api.del(`/api/feedback/${btn.dataset.purge}/purge`);
            toast('Удалено навсегда', 'good');
            await load();
          } catch (e) { toast(e.message, 'bad'); }
        };
      });
    } catch (e) {
      box.innerHTML = `${errorNotice(e)}`;
    }
  }

  root.querySelectorAll('[data-view]').forEach((chip) => {
    chip.onclick = () => {
      view = chip.dataset.view;
      root.querySelectorAll('[data-view]').forEach((c) => c.classList.toggle('active', c === chip));
      load();
    };
  });
  searchInput.oninput = () => {
    if (timer) clearTimeout(timer);
    timer = setTimeout(() => { query = searchInput.value.trim(); load(); }, 300);
  };

  await load();
}

function openReply(report, onSaved) {
  const m = openModal({
    title: `Ответ на обращение #${report.id}`,
    wide: true,
    content: `
      <div class="small muted" style="margin-bottom:14px">${esc(report.user_name || 'Пользователь')} · ${esc(fmtDateTime(report.created_at))}${report.app_version ? ` · версия ${esc(report.app_version)}` : ''}</div>
      <div class="notice" style="white-space:pre-line;margin-bottom:14px">${esc(report.message)}</div>
      ${field({ name: 'reply', label: 'Ответ', type: 'textarea', rows: 4, required: true, value: report.reply || '' })}`,
    footer: `<button class="btn" data-act="close" type="button">Отмена</button>
      <button class="btn btn-primary" data-act="send" type="button">Отправить ответ</button>`
  });
  const root = m.root;
  root.querySelector('[data-act="close"]').onclick = () => m.close();
  root.querySelector('[data-act="send"]').onclick = async () => {
    const v = formValues(root);
    if (!v.reply.trim()) return toast('Напишите ответ', 'bad');
    const btn = root.querySelector('[data-act="send"]');
    btn.disabled = true;
    try {
      await api.post(`/api/feedback/${report.id}/reply`, { reply: v.reply.trim() });
      toast('Ответ отправлен', 'good');
      m.close();
      await onSaved();
    } catch (e) {
      toast(e.message, 'bad');
      btn.disabled = false;
    }
  };
}
