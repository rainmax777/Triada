import { api } from './api.js';
import {
  state, loadMeta, groupOptions, studentOptions, parentOptions, trainerOptions, tariffOptions,
  locationOptions, directionOptions, isOwner
} from './store.js';
import {
  esc, money, fmtDate, fmtDateFull, fmtDateTime, todayISO, isoDate, openModal, confirmBox, field, formValues,
  toast, table, emptyState, avatar, roleLabel, methodBadge, subscriptionBadge, lessonStatusBadge, plural,
  isHidden, sumOf, bindActivate, actionButton, bindAction,
  METHOD_LABELS, ONLINE_PAYMENT_LABELS, ONLINE_REFUND_LABELS, PAY_TYPE_LABELS, EXPENSE_LABELS, AUDIENCE_LABELS, DOW_FULL, attendanceBadge, head, errorNotice, bindOnlineSync
} from './ui.js';
import {
  openTrialsModal, openWaitlistModal, openReconciliationModal
} from './views-sections.js';

const btn = (label, act, cls = '') => actionButton(label, act, cls ? 'btn ' + cls : 'btn');
const trainerIdsOf = (row) => String(row?.trainer_ids || row?.trainer_id || '')
  .split(',').map((x) => x.trim()).filter(Boolean);
const iconBtn = (label, act, title, cls = '') => `<button class="btn btn-sm ${cls}" data-act="${act}" type="button" title="${esc(title)}">${label}</button>`;
const badgeActive = (v) => Number(v) ? '<span class="badge good">Активен</span>' : '<span class="badge">Отключён</span>';

function exportLink(type, params = {}, label = 'CSV') {
  if (!isOwner()) return '';
  const q = new URLSearchParams({ type, ...params });
  return `<a class="btn" href="/api/admin/export?${q}" download>${label}</a>`;
}

function toNum(v) {
  return v === '' || v === null || v === undefined ? null : Number(v);
}

/* ================= ученики / родители / преподаватели ================= */
export function StudentsPage(root) { return usersPage(root, 'student'); }
export function ParentsPage(root) { return usersPage(root, 'parent'); }
export function TrainersPage(root) { return usersPage(root, 'trainer'); }

async function usersPage(root, role) {
  const titles = {
    student: ['Ученики', 'Карточки учеников, родители, группы и долги'],
    parent: ['Родители', 'Родитель видит расписание, абонементы и оплату своих детей'],
    trainer: ['Преподаватели', 'Ставки, специализация и расчёт зарплаты']
  };
  const [students, parents] = await Promise.all([api.get('/api/admin/users?role=' + role), api.get('/api/meta')]);

  const rows = students;
  const columns = role === 'trainer'
    ? [{ label: 'Преподаватель' }, { label: 'Специализация' }, { label: 'Оплата' }, { label: 'Телефон' }, { label: 'Статус' }, { label: '', num: true }]
    : role === 'parent'
      ? [{ label: 'Родитель' }, { label: 'Дети' }, { label: 'Телефон' }, { label: 'Статус' }, { label: '', num: true }]
      : [{ label: 'Ученик' }, { label: 'Площадка' }, { label: 'Родители' }, { label: 'Группы' }, { label: 'Долг' }, { label: 'Статус' }, { label: '', num: true }];

  const bulkPasswords = role === 'student' ? btn('Пароли учеников', 'passwords') : '';
  const trialsBtn = role === 'student' && isOwner() ? actionButton('Пробные', 'trials') : '';
  root.innerHTML = head(titles[role][0], titles[role][1],
    `${role === 'student' ? exportLink('students', {}, 'Экспорт') : ''}${trialsBtn}${bulkPasswords}${btn('+ Добавить', 'add', 'btn-primary')}`)
    + table(columns, rows, (u) => {
      const actions = `<div class="row-actions">
        ${iconBtn('Изменить', 'edit', 'Редактировать')}
        ${role === 'trainer' && isOwner() ? iconBtn(u.role === 'admin' ? 'Админ ✓' : 'Админ', 'admin',
          u.role === 'admin' ? 'Доступ администратора выдан. Нажмите, чтобы снять его и оставить преподавателем' : 'Выдать доступ администратора (профиль преподавателя сохранится)',
          u.role === 'admin' ? 'btn-danger' : '') : ''}
        ${iconBtn('Пароль', 'pass', 'Сбросить пароль')}
        ${iconBtn('Удалить', 'del', 'Удалить', 'btn-danger')}
      </div>`;
      if (role === 'trainer') {
        return `<tr data-id="${u.id}">
          <td><b>${esc(u.full_name)}</b><div class="small muted mono">${esc(u.login)}</div></td>
          <td>${esc(u.specialization || '—')}</td>
          <td class="small">${esc(PAY_TYPE_LABELS[u.pay_type] || '—')}<div class="muted">${u.pay_type === 'fixed' ? money(u.pay_value) : u.pay_type === 'per_lesson' ? money(u.pay_value) + ' / зан.' : u.pay_value + '%'}</div></td>
          <td class="nowrap">${esc(u.phone || '—')}</td>
          <td>${badgeActive(u.active)}</td>
          <td>${actions}</td></tr>`;
      }
      if (role === 'parent') {
        return `<tr data-id="${u.id}">
          <td><b>${esc(u.full_name)}</b><div class="small muted mono">${esc(u.login)}</div></td>
          <td>${esc(u.children || '—')}</td>
          <td class="nowrap">${esc(u.phone || '—')}</td>
          <td>${badgeActive(u.active)}</td>
          <td>${actions}</td></tr>`;
      }
      return `<tr data-id="${u.id}">
        <td><b>${esc(u.full_name)}</b><div class="small muted mono">${esc(u.login)}</div></td>
        <td class="small">${esc(u.location_name || '—')}</td>
        <td class="small">${esc(u.parents || '—')}</td>
        <td class="small">${esc(u.groups || '—')}</td>
        <td class="num ${Number(u.debt) > 0 ? 'strong' : ''}" ${Number(u.debt) > 0 ? 'style="color:#ff9c9c"' : ''}>${Number(u.debt) > 0 ? money(u.debt) : '—'}</td>
        <td>${badgeActive(u.active)}</td>
        <td>${actions}</td></tr>`;
    }, 'Список пуст');

  root.querySelector('[data-act="add"]').onclick = () => openUserForm(role, null, () => usersPage(root, role));
  if (bulkPasswords) root.querySelector('[data-act="passwords"]').onclick = () => openBulkPasswords(rows);
  bindAction(root, 'trials', () => openTrialsModal());

  root.querySelectorAll('tr[data-id]').forEach((tr) => {
    const user = rows.find((x) => Number(x.id) === Number(tr.dataset.id));
    tr.querySelector('[data-act="edit"]').onclick = () => openUserForm(role, user, () => usersPage(root, role));
    tr.querySelector('[data-act="pass"]').onclick = () => openPasswordForm(user);
    const adminBtn = tr.querySelector('[data-act="admin"]');
    if (adminBtn) adminBtn.onclick = async () => {
      const wasAdmin = user.role === 'admin';
      if (!(await confirmBox(wasAdmin
        ? `Снять с ${user.full_name} доступ администратора? Профиль преподавателя, группы и занятия сохранятся.`
        : `Выдать ${user.full_name} доступ администратора? Профиль преподавателя, группы и занятия сохранятся; откроются ученики, оплаты и расписание всей школы.`, {
        title: 'Права администратора', okText: wasAdmin ? 'Снять доступ' : 'Выдать доступ'
      }))) return;
      try {
        await api.post(`/api/admin/users/${user.id}/role`, { role: wasAdmin ? 'trainer' : 'admin' });
        toast(wasAdmin ? 'Доступ администратора снят' : 'Доступ администратора выдан', 'good');
        await loadMeta();
        usersPage(root, role);
      } catch (e) { toast(e.message, 'bad'); }
    };
    tr.querySelector('[data-act="del"]').onclick = async () => {
      if (!(await confirmBox(`Удалить ${user.full_name}? Вместе с ним удалятся его абонементы, платежи и отметки.`))) return;
      try { await api.del(`/api/admin/users/${user.id}`); toast('Удалено', 'good'); usersPage(root, role); }
      catch (e) { toast(e.message, 'bad'); }
    };
  });
}

function openUserForm(role, user, onSaved) {
  const isNew = !user;
  const common = `
    ${field({ name: 'full_name', label: 'ФИО', required: true, value: user?.full_name || '', wide: true })}
    <div class="form-row">
      ${field({ name: 'login', label: 'Логин', required: true, value: user?.login || '', placeholder: 'латиница, без пробелов' })}
      ${field({ name: 'phone', label: 'Телефон', value: user?.phone || '' })}
    </div>
    ${isNew ? field({ name: 'password', label: 'Пароль', type: 'text', required: true, value: 'triada2026', hint: 'Минимум 6 символов. Передайте ученику или родителю.' }) : ''}
    <div class="form-row">
      ${field({ name: 'email', label: 'Email', type: 'email', value: user?.email || '' })}
      ${field({ name: 'active', label: 'Доступ активен', type: 'checkbox', checked: isNew ? true : Number(user.active) === 1 })}
    </div>`;

  const specific = role === 'student' ? `
    <div class="form-row">
      ${field({ name: 'birth_date', label: 'Дата рождения', type: 'date', value: user?.birth_date || '' })}
      ${field({ name: 'status', label: 'Статус', type: 'select', value: user?.student_status || 'active', options: [
        { value: 'active', label: 'Занимается' }, { value: 'paused', label: 'Приостановил' }, { value: 'left', label: 'Ушёл' }
      ] })}
    </div>
    <div class="form-row">
      ${field({ name: 'source', label: 'Откуда узнали', value: user?.source || '' })}
      ${field({ name: 'trial_date', label: 'Пробное занятие', type: 'date', value: user?.trial_date || '' })}
    </div>
    ${field({ name: 'payment_promise_on', label: 'Обещали оплатить до', type: 'date', value: user?.payment_promise_on || '', hint: 'Дата, когда родитель обещал оплатить. В этот день семье уйдёт напоминание, а после срока — владельцу.' })}
    ${field({ name: 'location_id', label: 'Площадка', type: 'select', value: user?.location_id || '', options: [{ value: '', label: '— не указана —' }, ...locationOptions()] })}
    ${field({ name: 'parent_ids', label: 'Родители (для доступа к оплате)', type: 'multiselect',
      options: parentOptions(), value: (user?.parents || '').split('; ').map((p) => {
        const found = (state.meta.parents || []).find((x) => x.full_name === p);
        return found ? found.id : '';
      }).filter(Boolean) })}
    ${field({ name: 'can_pay', label: 'Ученик оплачивает сам', type: 'checkbox', checked: Number(user?.can_pay) === 1,
      hint: 'Без родителя оплата включена всегда. Если указан родитель, оплата по умолчанию отключена — флажок включает её этому ученику.' })}
    ${field({ name: 'medical_note', label: 'Особенности здоровья / заметки', type: 'textarea', rows: 2, value: user?.medical_note || '' })}
    ${field({ name: 'address', label: 'Адрес', value: user?.address || '' })}`
    : role === 'parent' ? `
    ${field({ name: 'student_ids', label: 'Дети', type: 'multiselect', options: studentOptions(),
      value: (user?.children || '').split('; ').map((p) => {
        const found = (state.meta.students || []).find((x) => x.full_name === p);
        return found ? found.id : '';
      }).filter(Boolean) })}
    ${field({ name: 'note', label: 'Заметка', type: 'textarea', rows: 2, value: user?.note || '' })}`
    : `
    <div class="form-row">
      ${field({ name: 'specialization', label: 'Специализация', value: user?.specialization || '' })}
      ${field({ name: 'hired_on', label: 'Дата приёма', type: 'date', value: user?.hired_on || '' })}
    </div>
    <div class="form-row">
      ${field({ name: 'pay_type', label: 'Тип оплаты', type: 'select', value: user?.pay_type || 'percent', options: [
        { value: 'percent', label: 'Процент от платежей' },
        { value: 'per_lesson', label: 'За проведённое занятие' },
        { value: 'fixed', label: 'Фиксированный оклад' }
      ] })}
      ${field({ name: 'pay_value', label: 'Ставка (% или ₽)', type: 'number', min: 0, step: 50, value: user?.pay_value || 0 })}
    </div>
    ${field({ name: 'bio', label: 'О преподавателе', type: 'textarea', rows: 2, value: user?.bio || '' })}`;

  const m = openModal({
    title: `${isNew ? 'Новый' : 'Изменить'}: ${role === 'student' ? 'ученик' : role === 'parent' ? 'родитель' : 'преподаватель'}`,
    content: common + specific,
    wide: true,
    footer: `${isNew ? '' : '<button class="btn" data-act="export" type="button">Выгрузить данные</button>'}
      ${!isNew && isOwner() ? '<button class="btn btn-danger" data-act="anonymize" type="button">Обезличить</button>' : ''}
      ${btn('Отмена', 'close')}${btn('Сохранить', 'save', 'btn-primary')}`
  });
  const r = m.root;

  // Без родителя ученик платит сам: флажок включён и не снимается.
  if (role === 'student') {
    const parentSelect = r.querySelector('select[name="parent_ids"]');
    const canPay = r.querySelector('input[name="can_pay"]');
    const syncCanPay = () => {
      if (!parentSelect || !canPay) return;
      const noParents = parentSelect.selectedOptions.length === 0;
      if (noParents) canPay.checked = true;
      canPay.disabled = noParents;
    };
    parentSelect?.addEventListener('change', syncCanPay);
    syncCanPay();
  }

  r.querySelector('[data-act="close"]').onclick = () => m.close();
  const exportBtn = r.querySelector('[data-act="export"]');
  if (exportBtn) exportBtn.onclick = () => {
    window.location.href = `/api/admin/users/${user.id}/personal-export`;
  };
  const anonymizeBtn = r.querySelector('[data-act="anonymize"]');
  if (anonymizeBtn) anonymizeBtn.onclick = async () => {
    if (!(await confirmBox(`Обезличить ${user.full_name}? Имя, телефон, почта, адрес, заметки и профиль будут стёрты, вход отключён. История платежей, абонементов и посещений останется для бухгалтерии. Действие необратимо.`, {
      title: 'Обезличивание данных', okText: 'Обезличить'
    }))) return;
    anonymizeBtn.disabled = true;
    try {
      const res = await api.post(`/api/admin/users/${user.id}/anonymize`, { confirm: true });
      toast(res.message || 'Персональные данные удалены', 'good');
      m.close();
      await loadMeta();
      onSaved();
    } catch (e) {
      toast(e.message, 'bad');
      anonymizeBtn.disabled = false;
    }
  };
  r.querySelector('[data-act="save"]').onclick = async () => {
    const v = formValues(r);
    if (!v.full_name.trim()) return toast('Укажите ФИО', 'bad');
    if (!v.login.trim()) return toast('Укажите логин', 'bad');
    const payload = { ...v };
    if (v.parent_ids) payload.parent_ids = v.parent_ids.map(Number).filter(Boolean);
    if (v.student_ids) payload.student_ids = v.student_ids.map(Number).filter(Boolean);
    const saveBtn = r.querySelector('[data-act="save"]');
    saveBtn.disabled = true;
    try {
      if (isNew) await api.post('/api/admin/users', { ...payload, role });
      else await api.put(`/api/admin/users/${user.id}`, payload);
      toast('Сохранено', 'good');
      m.close();
      await loadMeta();
      onSaved();
    } catch (e) {
      toast(e.message, 'bad');
      saveBtn.disabled = false;
    }
  };
}

function csvCell(v) {
  return '"' + String(v ?? '').replace(/"/g, '""') + '"';
}

function downloadCsv(filename, header, rows) {
  const text = '\uFEFF' + [header, ...rows].map((r) => r.map(csvCell).join(';')).join('\r\n');
  const url = URL.createObjectURL(new Blob([text], { type: 'text/csv;charset=utf-8' }));
  const a = document.createElement('a');
  a.href = url;
  a.download = filename;
  document.body.appendChild(a);
  a.click();
  a.remove();
  setTimeout(() => URL.revokeObjectURL(url), 2000);
}

function openBulkPasswords(students) {
  const count = students.length;
  const m = openModal({
    title: 'Пароли учеников',
    wide: true,
    content: `<p class="small muted">Пароль изменится у всех учеников в списке (${count}).
        Их активные сеансы завершатся, а пароли покажутся только один раз — сохраните список и передайте ученикам.
        При первом входе каждый ученик обязан будет сменить временный пароль на свой — если в настройках школы включено «Требовать смену пароля при входе».</p>
      ${field({ name: 'mode', label: 'Как задать пароли', type: 'select', value: 'common', options: [
        { value: 'common', label: 'Один общий пароль для всех' },
        { value: 'random', label: 'Сгенерировать каждому свой' }
      ] })}
      <div data-part="common">${field({ name: 'password', label: 'Общий пароль', value: 'student2026', hint: `Минимум 6 символов.` })}</div>`,
    footer: `${btn('Отмена', 'close')}${btn('Сбросить пароли', 'save', 'btn-primary')}`
  });
  const r = m.root;
  const commonBox = r.querySelector('[data-part="common"]');
  const modeSelect = r.querySelector('[name="mode"]');
  const syncMode = () => { commonBox.style.display = modeSelect.value === 'random' ? 'none' : ''; };
  modeSelect.onchange = syncMode;
  syncMode();

  r.querySelector('[data-act="close"]').onclick = () => m.close();
  r.querySelector('[data-act="save"]').onclick = async () => {
    const v = formValues(r);
    if (v.mode === 'common' && String(v.password || '').length < 6)
      return toast('Пароль должен быть не короче 6 символов', 'bad');
    if (!(await confirmBox(`Сменить пароли у ${count} учеников? Все их активные сеансы завершатся.`))) return;
    const saveBtn = r.querySelector('[data-act="save"]');
    saveBtn.disabled = true;
    try {
      const data = await api.post('/api/admin/users/passwords/reset', {
        mode: v.mode, password: v.mode === 'common' ? v.password : ''
      });
      toast('Пароли изменены', 'good');
      const list = data.students || [];
      r.querySelector('.modal-body').innerHTML = `
        <p class="small muted">Пароли изменены у ${list.length} учеников, прежние сеансы завершены.
          Пароли не сохраняются в открытом виде — скачайте список сейчас.</p>
        ${table([{ label: 'Ученик' }, { label: 'Логин' }, { label: 'Пароль' }], list, (s) => `<tr>
          <td><b>${esc(s.fullName)}</b></td>
          <td class="mono">${esc(s.login)}</td>
          <td class="mono">${esc(s.password)}</td></tr>`, 'Список пуст')}`;
      r.querySelector('.modal-foot').innerHTML = `${btn('Закрыть', 'close')}${btn('Скачать CSV', 'csv', 'btn-primary')}`;
      r.querySelector('[data-act="close"]').onclick = () => m.close();
      r.querySelector('[data-act="csv"]').onclick = () => downloadCsv(
        `triada-paroli-${todayISO()}.csv`,
        ['ФИО', 'Логин', 'Пароль'],
        list.map((s) => [s.fullName, s.login, s.password]));
    } catch (e) {
      toast(e.message, 'bad');
      saveBtn.disabled = false;
    }
  };
}

function openPasswordForm(user) {
  const m = openModal({
    title: 'Новый пароль',
    content: `<p class="small muted">Для ${esc(user.full_name)}. Все активные сеансы будут завершены.</p>
      ${field({ name: 'password', label: 'Пароль', required: true, value: '' })}
      <div class="form-hint" style="margin-top:-6px">Минимум 6 символов. Если в настройках школы включена смена пароля при входе, пользователь обязан будет сменить его на свой.</div>`,
    footer: `${btn('Отмена', 'close')}${btn('Сменить пароль', 'save', 'btn-primary')}`
  });
  m.root.querySelector('[data-act="close"]').onclick = () => m.close();
  m.root.querySelector('[data-act="save"]').onclick = async () => {
    const v = formValues(m.root);
    try {
      await api.post(`/api/admin/users/${user.id}/password`, { password: v.password });
      toast('Пароль изменён', 'good');
      m.close();
    } catch (e) { toast(e.message, 'bad'); }
  };
}

/* ================= администраторы ================= */
export async function AdminsPage(root) {
  const admins = await api.get('/api/admin/users?role=admin');
  // Учётная запись разработчика — отдельная карточка со своими правами.
  const developers = isOwner()
    ? await api.get('/api/admin/users?role=developer').catch(() => [])
    : [];
  const devBlock = developers.length === 0 ? '' : `
    <h2 style="margin:26px 0 10px;font-size:18px">Разработчик</h2>
    ${table([{ label: 'Разработчик' }, { label: 'Логин' }, { label: 'Статус' }, { label: '', num: true }],
      developers, (d) => `<tr data-dev-id="${d.id}">
        <td><b>${esc(d.full_name)}</b></td>
        <td class="mono small">${esc(d.login)}</td>
        <td>${badgeActive(d.active)}</td>
        <td><div class="row-actions">
          ${iconBtn('Права', 'rights', 'Точечные права разработчика')}
          ${iconBtn('Пароль', 'pass', 'Сменить пароль разработчика')}
        </div></td>
      </tr>`, 'Разработчика нет')}`;
  root.innerHTML = head('Администраторы', 'Доступ к ученикам, оплатам и счетам выбранных площадок',
    btn('+ Добавить администратора', 'add', 'btn-primary'))
    + table([
      { label: 'Администратор' }, { label: 'Площадки' }, { label: 'Зарплата' }, { label: 'Телефон' }, { label: 'Статус' }, { label: '', num: true }
    ], admins, (a) => `<tr data-id="${a.id}">
      <td><b>${esc(a.full_name)}</b><div class="small muted mono">${esc(a.login)}</div></td>
      <td class="small">${esc(a.admin_locations || 'Все площадки')}</td>
      <td class="num">${Number(a.admin_salary) > 0 ? money(a.admin_salary) : '—'}</td>
      <td class="nowrap">${esc(a.phone || '—')}</td>
      <td>${badgeActive(a.active)}</td>
      <td><div class="row-actions">
        ${iconBtn('Изменить', 'edit', 'Редактировать')}
        ${isOwner() ? iconBtn('Права', 'rights', 'Точечные права администратора') : ''}
        ${a.specialization !== null && a.specialization !== undefined ? iconBtn('Препод', 'trainer', 'Вернуть роль преподавателя (доступ администратора снимется)') : ''}
        ${iconBtn('Пароль', 'pass', 'Сбросить пароль')}
        ${iconBtn('Удалить', 'del', 'Удалить', 'btn-danger')}
      </div></td></tr>`, 'Администраторов пока нет')
    + devBlock;

  root.querySelector('[data-act="add"]').onclick = () => openAdminForm(null, () => AdminsPage(root));
  root.querySelectorAll('tr[data-id]').forEach((tr) => {
    const admin = admins.find((x) => Number(x.id) === Number(tr.dataset.id));
    tr.querySelector('[data-act="edit"]').onclick = () => openAdminForm(admin, () => AdminsPage(root));
    const rightsBtn = tr.querySelector('[data-act="rights"]');
    if (rightsBtn) rightsBtn.onclick = () => openPermissions(admin);
    tr.querySelector('[data-act="pass"]').onclick = () => openPasswordForm(admin);
    const trainerBtn = tr.querySelector('[data-act="trainer"]');
    if (trainerBtn) trainerBtn.onclick = async () => {
      if (!(await confirmBox(`Снять с ${admin.full_name} доступ администратора и оставить роль преподавателя? Профиль преподавателя и занятия сохранятся.`, {
        title: 'Смена роли', okText: 'Оставить преподавателем'
      }))) return;
      try {
        await api.post(`/api/admin/users/${admin.id}/role`, { role: 'trainer' });
        toast('Роль изменена на преподавателя', 'good');
        await loadMeta();
        AdminsPage(root);
      } catch (e) { toast(e.message, 'bad'); }
    };
    tr.querySelector('[data-act="del"]').onclick = async () => {
      if (!(await confirmBox(`Удалить администратора ${admin.full_name}?`))) return;
      try { await api.del(`/api/admin/users/${admin.id}`); toast('Удалено', 'good'); AdminsPage(root); }
      catch (e) { toast(e.message, 'bad'); }
    };
  });

  root.querySelectorAll('tr[data-dev-id]').forEach((tr) => {
    const dev = developers.find((x) => Number(x.id) === Number(tr.dataset.devId));
    const rightsBtn = tr.querySelector('[data-act="rights"]');
    if (rightsBtn) rightsBtn.onclick = () => openPermissions(dev);
    tr.querySelector('[data-act="pass"]').onclick = () => openPasswordForm(dev);
  });
}

/* Точечные права сотрудника: владелец снимает и ставит галочки разделов. */
async function openPermissions(user) {
  let data;
  try {
    data = await api.get(`/api/admin/users/${user.id}/permissions`);
  } catch (e) {
    toast(e.message, 'bad');
    return;
  }
  const groups = [];
  for (const item of data.permissions) {
    let group = groups.find((g) => g.group === item.group);
    if (!group) groups.push(group = { group: item.group, items: [] });
    group.items.push(item);
  }
  const m = openModal({
    title: 'Права · ' + data.name,
    wide: true,
    content: `<p class="small muted">Права настраиваются точечно для этой учётной записи.
        Снятая галочка закрывает раздел на сервере, а не только в меню.</p>
      ${groups.map((group) => `<div style="border:1px solid rgba(255,255,255,.12);border-radius:12px;padding:12px;margin-bottom:10px">
        <div class="small muted" style="margin-bottom:6px">${esc(group.group)}</div>
        ${group.items.map((item) => `<label style="display:flex;gap:10px;align-items:flex-start;margin:6px 0">
          <input type="checkbox" data-key="${esc(item.key)}"${item.allowed ? ' checked' : ''}>
          <span>${esc(item.label)}${item.overridden ? ' <span class="small muted">· изменено</span>' : ''}</span>
        </label>`).join('')}
      </div>`).join('')}
      ${data.role === 'developer' ? '<p class="small muted">Разработчик открывает школу только для чтения: запись данных и выгрузки по умолчанию запрещены.</p>' : ''}`,
    footer: `${btn('Отмена', 'close')}${btn('Сохранить права', 'save', 'btn-primary')}`
  });
  const r = m.root;
  r.querySelector('[data-act="close"]').onclick = () => m.close();
  r.querySelector('[data-act="save"]').onclick = async () => {
    const permissions = {};
    r.querySelectorAll('input[type="checkbox"][data-key]').forEach((box) => {
      permissions[box.dataset.key] = box.checked;
    });
    const saveBtn = r.querySelector('[data-act="save"]');
    saveBtn.disabled = true;
    try {
      await api.put(`/api/admin/users/${user.id}/permissions`, { permissions });
      toast('Права сохранены', 'good');
      m.close();
    } catch (e) {
      toast(e.message, 'bad');
      saveBtn.disabled = false;
    }
  };
}

function openAdminForm(admin, onSaved) {
  const isNew = !admin;
  const selectedLocations = String(admin?.location_ids || '').split(',').filter(Boolean);
  const m = openModal({
    title: isNew ? 'Новый администратор' : 'Изменить администратора',
    wide: true,
    content: `
      ${field({ name: 'full_name', label: 'ФИО', required: true, value: admin?.full_name || '', wide: true })}
      <div class="form-row">
        ${field({ name: 'login', label: 'Логин', required: true, value: admin?.login || '', placeholder: 'латиница, без пробелов' })}
        ${field({ name: 'phone', label: 'Телефон', value: admin?.phone || '' })}
      </div>
      ${isNew ? field({ name: 'password', label: 'Пароль', type: 'text', required: true, value: 'triada2026', hint: 'Минимум 6 символов. Передайте администратору и попросите сменить.' }) : ''}
      <div class="form-row">
        ${field({ name: 'email', label: 'Email', type: 'email', value: admin?.email || '' })}
        ${field({ name: 'active', label: 'Доступ активен', type: 'checkbox', checked: isNew ? true : Number(admin.active) === 1 })}
      </div>
      <div class="form-row">
        ${field({ name: 'salary', label: 'Зарплата, ₽/мес', type: 'number', min: 0, step: 1000, value: admin?.admin_salary || 0 })}
        ${field({ name: 'hired_on', label: 'Дата приёма', type: 'date', value: admin?.admin_hired_on || '' })}
      </div>
      ${field({ name: 'location_ids', label: 'Площадки', type: 'multiselect', options: locationOptions(), value: selectedLocations,
        hint: 'Можно выбрать несколько площадок. Если ничего не выбрано — доступ ко всей школе.' })}
      <div class="form-hint">На одной площадке может работать несколько администраторов.</div>`,
    footer: `${btn('Отмена', 'close')}${btn('Сохранить', 'save', 'btn-primary')}`
  });
  const r = m.root;
  r.querySelector('[data-act="close"]').onclick = () => m.close();
  r.querySelector('[data-act="save"]').onclick = async () => {
    const v = formValues(r);
    if (!v.full_name.trim()) return toast('Укажите ФИО', 'bad');
    if (!v.login.trim()) return toast('Укажите логин', 'bad');
    const payload = {
      full_name: v.full_name,
      login: v.login,
      phone: v.phone || '',
      email: v.email || '',
      active: !!v.active,
      salary: Number(v.salary) || 0,
      hired_on: v.hired_on || '',
      location_ids: (v.location_ids || []).map(Number).filter(Boolean)
    };
    const saveBtn = r.querySelector('[data-act="save"]');
    saveBtn.disabled = true;
    try {
      if (isNew) await api.post('/api/admin/users', { ...payload, role: 'admin', password: v.password });
      else await api.put(`/api/admin/users/${admin.id}`, payload);
      toast('Сохранено', 'good');
      m.close();
      await loadMeta();
      onSaved();
    } catch (e) {
      toast(e.message, 'bad');
      saveBtn.disabled = false;
    }
  };
}

/* ================= универсальные разделы ================= */
async function crudPage(root, cfg) {
  let rows = [];
  try {
    rows = await api.get(`/api/admin/res/${cfg.resource}`);
  } catch (e) {
    root.innerHTML = head(cfg.title, cfg.desc) + `${errorNotice(e)}`;
    return;
  }

  root.innerHTML = head(cfg.title, cfg.desc, `${cfg.actions || ''}${cfg.hideAdd ? '' : btn('+ Добавить', 'add', 'btn-primary')}`)
    + table(cfg.columns, rows, (row) => `
      <tr data-id="${row.id}">
        ${cfg.row(row)}
        <td><div class="row-actions">
          ${cfg.rowActions ? cfg.rowActions(row) : ''}
          ${iconBtn('Изменить', 'edit', 'Редактировать')}
          ${iconBtn('Удалить', 'del', 'Удалить', 'btn-danger')}
        </div></td>
      </tr>`, cfg.empty || 'Пока пусто');

  const addBtn = root.querySelector('[data-act="add"]');
  if (addBtn) addBtn.onclick = () => openResourceForm(cfg, null, () => crudPage(root, cfg));

  root.querySelectorAll('tr[data-id]').forEach((tr) => {
    const row = rows.find((x) => Number(x.id) === Number(tr.dataset.id));
    const edit = tr.querySelector('[data-act="edit"]');
    if (edit) edit.onclick = () => openResourceForm(cfg, row, () => crudPage(root, cfg));
    const del = tr.querySelector('[data-act="del"]');
    if (del) del.onclick = async () => {
      if (!(await confirmBox(cfg.deleteText ? cfg.deleteText(row) : 'Удалить запись?'))) return;
      try {
        await api.del(`/api/admin/res/${cfg.resource}/${row.id}`);
        toast('Удалено', 'good');
        await loadMeta();
        crudPage(root, cfg);
      } catch (e) { toast(e.message, 'bad'); }
    };
    const extra = cfg.bindExtra ? cfg.bindExtra(tr, row, () => crudPage(root, cfg)) : null;
    void extra;
  });
  if (cfg.onReady) cfg.onReady(root);
}

async function openResourceForm(cfg, row, onSaved) {
  const fields = cfg.fields(row).map((f) => field({ ...f, value: f.value !== undefined ? f.value : (row?.[f.name] ?? f.default ?? '') }));
  const m = openModal({
    title: `${row ? 'Изменить' : 'Новая запись'} · ${cfg.short || cfg.title}`,
    content: fields.join(''),
    wide: true,
    footer: `${btn('Отмена', 'close')}${btn('Сохранить', 'save', 'btn-primary')}`
  });
  const r = m.root;
  if (cfg.onOpen) cfg.onOpen(r, row);
  r.querySelector('[data-act="close"]').onclick = () => m.close();
  r.querySelector('[data-act="save"]').onclick = async () => {
    const v = formValues(r);
    const payload = {};
    for (const f of cfg.fields(row)) {
      if (!(f.name in v)) continue;
      let value = v[f.name];
      if (f.type === 'number') value = Number(value) || 0;
      if (f.type === 'select' && f.fk) value = value === '' ? null : Number(value);
      payload[f.name] = value;
    }
    try {
      if (row) await api.put(`/api/admin/res/${cfg.resource}/${row.id}`, payload);
      else await api.post(`/api/admin/res/${cfg.resource}`, payload);
      toast('Сохранено', 'good');
      m.close();
      await loadMeta();
      onSaved();
    } catch (e) { toast(e.message, 'bad'); }
  };
}

/* ---------- группы ---------- */
export function GroupsPage(root) {
  return crudPage(root, {
    title: 'Группы',
    short: 'группа',
    desc: 'Направления, преподаватели, площадки и состав групп',
    resource: 'groups',
    columns: [{ label: 'Группа' }, { label: 'Преподаватели' }, { label: 'Площадка' }, { label: 'Уровень' }, { label: 'Учеников', num: true }, { label: 'Статус' }, { label: '', num: true }],
    row: (g) => `
      <td><b>${esc(g.name)}</b><div class="small muted">${esc(g.direction_name || '')}</div></td>
      <td>${esc(g.trainer_names || g.trainer_name || '—')}</td>
      <td class="small">${esc(g.location_name || '—')}</td>
      <td class="small">${esc(g.level || '—')}</td>
      <td class="num">${g.students_count}</td>
      <td>${badgeActive(g.active)}</td>`,
    actions: isOwner() ? actionButton('Лист ожидания', 'waitlist') : '',
    rowActions: (g) => iconBtn('Ученики', 'members', 'Состав группы'),
    bindExtra: (tr, row, refresh) => {
      const b = tr.querySelector('[data-act="members"]');
      b.onclick = () => openGroupMembers(row, refresh);
    },
    onReady: (root) => {
      const w = root.querySelector('[data-act="waitlist"]');
      if (w) w.onclick = () => openWaitlistModal();
    },
    fields: (g) => [
      { name: 'name', label: 'Название группы', required: true, wide: true },
      { name: 'direction_id', label: 'Направление', type: 'select', options: directionOptions(), fk: true },
      { name: 'trainer_ids', label: 'Преподаватели', type: 'multiselect', options: trainerOptions(),
        value: trainerIdsOf(g), hint: 'Можно выбрать нескольких преподавателей' },
      { name: 'location_id', label: 'Площадка', type: 'select', options: locationOptions(), fk: true },
      { name: 'level', label: 'Уровень', default: 'Все уровни' },
      { name: 'capacity', label: 'Мест в группе', type: 'number', min: 1, default: 15 },
      { name: 'note', label: 'Заметка', type: 'textarea', rows: 2 },
      { name: 'active', label: 'Группа активна', type: 'checkbox', checked: g ? Number(g.active) === 1 : true }
    ],
    deleteText: (g) => `Удалить группу «${g.name}»? Записи учеников в группе будут удалены.`
  });
}

async function openGroupMembers(group, refresh) {
  const m = openModal({ title: `Состав группы · ${group.name}`, wide: true, content: '<div class="empty">Загрузка…</div>' });
  const r = m.root;
  async function load() {
    const rows = await api.get(`/api/admin/res/enrollments?groupId=${group.id}`);
    const used = rows.map((x) => Number(x.student_id));
    const free = studentOptions().filter((s) => !used.includes(Number(s.value)));
    r.querySelector('.modal-body').innerHTML = `
      ${rows.length === 0 ? emptyState('В группе пока никого нет') : `
        <div class="table-wrap"><table style="min-width:0">
          <thead><tr><th>Ученик</th><th>С даты</th><th></th></tr></thead>
          <tbody>${rows.map((e) => `<tr data-eid="${e.id}">
            <td><b>${esc(e.student_name)}</b></td>
            <td>${esc(fmtDate(e.started_on))}</td>
            <td class="num"><button class="btn btn-sm btn-danger" data-remove="${e.id}" type="button">Убрать</button></td>
          </tr>`).join('')}</tbody>
        </table></div>`}
      <div class="section-title">Добавить ученика</div>
      <div class="form-row">
        ${field({ name: 'student_id', label: 'Ученик', type: 'select', options: free })}
        ${field({ name: 'started_on', label: 'С даты', type: 'date', value: todayISO() })}
      </div>
      <button class="btn btn-primary" data-act="add-member" type="button">Добавить в группу</button>`;

    r.querySelectorAll('[data-remove]').forEach((b) => {
      b.onclick = async () => {
        if (!(await confirmBox('Убрать ученика из группы?'))) return;
        try { await api.del(`/api/admin/res/enrollments/${b.dataset.remove}`); toast('Убрано', 'good'); load(); }
        catch (e) { toast(e.message, 'bad'); }
      };
    });
    const addBtn = r.querySelector('[data-act="add-member"]');
    addBtn.onclick = async () => {
      const v = formValues(r);
      if (!v.student_id) return toast('Выберите ученика', 'bad');
      try {
        await api.post('/api/admin/res/enrollments', {
          student_id: Number(v.student_id), group_id: group.id, started_on: v.started_on, active: 1
        });
        toast('Ученик добавлен', 'good');
        load();
      } catch (e) { toast(e.message, 'bad'); }
    };
  }
  await load();
  m.onCloseRefresh = refresh;
}

/* ---------- тарифы ---------- */
export function TariffsPage(root) {
  return crudPage(root, {
    title: 'Тарифы и абонементы',
    short: 'тариф',
    desc: 'Стоимость, количество занятий и срок действия',
    resource: 'tariffs',
    columns: [{ label: 'Название' }, { label: 'Тип' }, { label: 'Занятие' }, { label: 'Занятий', num: true }, { label: 'Срок' }, { label: 'Цена', num: true }, { label: 'Группы', num: true }, { label: 'Статус' }, { label: '', num: true }],
    row: (t) => `
      <td><b>${esc(t.name)}</b><div class="small muted">${esc(t.description || '')}</div></td>
      <td class="small">${({ trial: 'Пробное', single: 'Разовое', lessons: 'По количеству', monthly: 'Безлимит' })[t.kind] || t.kind}</td>
      <td class="small">${Number(t.duration_min) === 90 ? '1,5 ч' : '1 ч'}</td>
      <td class="num">${Number(t.lessons_count) === 0 ? '∞' : t.lessons_count}</td>
      <td class="small">${t.duration_days} дн.</td>
      <td class="num strong">${money(t.price)}</td>
      <td class="num">${Number(t.groups_count) || 0}</td>
      <td>${badgeActive(t.active)}</td>`,
    fields: (row) => [
      { name: 'name', label: 'Название', required: true, wide: true },
      { name: 'kind', label: 'Тип тарифа', type: 'select', options: [
        { value: 'lessons', label: 'Абонемент на количество занятий' },
        { value: 'monthly', label: 'Безлимит на срок' },
        { value: 'single', label: 'Разовое занятие' },
        { value: 'trial', label: 'Пробное занятие' }
      ] },
      { name: 'direction_id', label: 'Направление (необязательно)', type: 'select', options: [{ value: '', label: 'Любое' }, ...directionOptions()], fk: true },
      { name: 'duration_min', label: 'Время занятия', type: 'select',
        options: [{ value: '60', label: '1 ч (60 мин)' }, { value: '90', label: '1,5 ч (90 мин)' }],
        value: row?.duration_min ?? 60 },
      { name: 'price', label: 'Цена, ₽', type: 'number', min: 0, step: 50, default: 0 },
      { name: 'lessons_count', label: 'Количество занятий (0 = безлимит)', type: 'number', min: 0, default: 8 },
      { name: 'duration_days', label: 'Срок действия, дней', type: 'number', min: 1, default: 60 },
      { name: 'freeze_days', label: 'Дней заморозки', type: 'number', min: 0, default: 0 },
      { name: 'auto_groups', label: 'Подбирать группы автоматически', type: 'checkbox',
        checked: row ? Number(row.auto_groups ?? 1) === 1 : true },
      { name: 'group_ids', label: 'Группы (вручную)', type: 'multiselect', options: groupOptions(false),
        value: String(row?.group_ids || '').split(',').filter(Boolean),
        hint: 'Автоматически подбираются группы этого направления, у которых занятие идёт столько же времени.' },
      { name: 'description', label: 'Описание', type: 'textarea', rows: 2 },
      { name: 'active', label: 'Тариф доступен', type: 'checkbox', checked: true }
    ],
    onOpen: (r) => {
      const auto = r.querySelector('input[name="auto_groups"]');
      const groups = r.querySelector('select[name="group_ids"]');
      if (!auto || !groups) return;
      const sync = () => { groups.closest('.field').style.display = auto.checked ? 'none' : ''; };
      auto.onchange = sync;
      sync();
    }
  });
}

/* ---------- справочники ---------- */
export function CatalogsPage(root) {
  root.innerHTML = `<div class="page-head"><div><h1>Справочники</h1>
    <div class="desc">Направления и площадки школы</div></div></div>
    <div class="grid grid-2" style="align-items:start">
      <div class="card">
        <div class="card-head"><h3>Направления</h3><button class="btn btn-sm more" data-act="add-dir" type="button">+ Добавить</button></div>
        <div id="dir-list"></div>
      </div>
      <div class="card">
        <div class="card-head"><h3>Площадки</h3><button class="btn btn-sm more" data-act="add-loc" type="button">+ Добавить</button></div>
        <div id="loc-list"></div>
      </div>
    </div>`;

  async function load() {
    const [dirs, locs] = await Promise.all([
      api.get('/api/admin/res/directions'),
      api.get('/api/admin/res/locations')
    ]);
    root.querySelector('#dir-list').innerHTML = dirs.length === 0 ? emptyState('Нет направлений') : dirs.map((d) => `
      <div class="lesson-row" data-dir="${d.id}">
        <span style="width:10px;height:10px;border-radius:50%;background:${esc(d.color)}"></span>
        <div class="lesson-main"><div class="nm">${esc(d.name)}</div><div class="meta">${esc(d.description || '')}</div></div>
        <div class="lesson-side">${badgeActive(d.active)}</div>
      </div>`).join('');
    root.querySelector('#loc-list').innerHTML = locs.length === 0 ? emptyState('Нет площадок') : locs.map((l) => `
      <div class="lesson-row" data-loc="${l.id}">
        <div class="lesson-main"><div class="nm">${esc(l.name)}</div><div class="meta">${esc(l.city || '')}${l.address ? ' · ' + esc(l.address) : ''}</div></div>
        <div class="lesson-side">${badgeActive(l.active)}</div>
      </div>`).join('');

    for (const d of dirs) {
      const el = root.querySelector(`[data-dir="${d.id}"]`);
      el.onclick = () => openSimple('directions', d, load, [
        { name: 'name', label: 'Название', required: true },
        { name: 'color', label: 'Цвет', type: 'color', value: d.color },
        { name: 'description', label: 'Описание', type: 'textarea', rows: 2 },
        { name: 'active', label: 'Активно', type: 'checkbox', checked: Number(d.active) === 1 }
      ]);
    }
    for (const l of locs) {
      const el = root.querySelector(`[data-loc="${l.id}"]`);
      el.onclick = () => openSimple('locations', l, load, [
        { name: 'name', label: 'Название', required: true },
        { name: 'city', label: 'Город' },
        { name: 'address', label: 'Адрес' },
        { name: 'note', label: 'Заметка', type: 'textarea', rows: 2 },
        { name: 'active', label: 'Активна', type: 'checkbox', checked: Number(l.active) === 1 }
      ]);
    }
  }

  root.querySelector('[data-act="add-dir"]').onclick = () => openSimple('directions', null, load, [
    { name: 'name', label: 'Название', required: true },
    { name: 'color', label: 'Цвет', type: 'color', default: '#FF4B2B' },
    { name: 'description', label: 'Описание', type: 'textarea', rows: 2 },
    { name: 'active', label: 'Активно', type: 'checkbox', checked: true }
  ]);
  root.querySelector('[data-act="add-loc"]').onclick = () => openSimple('locations', null, load, [
    { name: 'name', label: 'Название', required: true },
    { name: 'city', label: 'Город' },
    { name: 'address', label: 'Адрес' },
    { name: 'note', label: 'Заметка', type: 'textarea', rows: 2 },
    { name: 'active', label: 'Активна', type: 'checkbox', checked: true }
  ]);

  load();
}

function openSimple(resource, row, onSaved, fields) {
  const m = openModal({
    title: row ? 'Изменить запись' : 'Новая запись',
    content: fields.map((f) => field({ ...f, value: f.value !== undefined ? f.value : (row?.[f.name] ?? f.default ?? '') })).join(''),
    footer: `${btn('Отмена', 'close')}${row ? btn('Удалить', 'del', 'btn-danger') : ''}${btn('Сохранить', 'save', 'btn-primary')}`
  });
  const r = m.root;
  r.querySelector('[data-act="close"]').onclick = () => m.close();
  const del = r.querySelector('[data-act="del"]');
  if (del) del.onclick = async () => {
    if (!(await confirmBox('Удалить запись?'))) return;
    try { await api.del(`/api/admin/res/${resource}/${row.id}`); toast('Удалено', 'good'); m.close(); await loadMeta(); onSaved(); }
    catch (e) { toast(e.message, 'bad'); }
  };
  r.querySelector('[data-act="save"]').onclick = async () => {
    const v = formValues(r);
    const payload = { ...v };
    try {
      if (row) await api.put(`/api/admin/res/${resource}/${row.id}`, payload);
      else await api.post(`/api/admin/res/${resource}`, payload);
      toast('Сохранено', 'good');
      m.close();
      await loadMeta();
      onSaved();
    } catch (e) { toast(e.message, 'bad'); }
  };
}

/* ---------- шаблоны расписания ---------- */
export function WeekdayPage(root) {
  return crudPage(root, {
    title: 'Шаблоны расписания',
    short: 'слот',
    desc: 'Регулярные занятия по дням недели — из них создаётся расписание на месяц',
    resource: 'schedule_slots',
    actions: '<a class="btn" href="#/calendar">Расписание</a>',
    columns: [{ label: 'Группа' }, { label: 'День' }, { label: 'Время' }, { label: 'Длит.' }, { label: 'Преподаватели' }, { label: 'Площадка' }, { label: 'Статус' }, { label: '', num: true }],
    row: (s) => `
      <td><b>${esc(s.group_name || '—')}</b></td>
      <td>${esc(DOW_FULL[Number(s.weekday)] || '—')}</td>
      <td class="nowrap strong">${esc(s.start_time)}</td>
      <td>${s.duration_min} мин</td>
      <td class="small">${esc(s.trainer_names || s.trainer_name || '—')}</td>
      <td class="small">${esc(s.location_name || '—')}</td>
      <td>${badgeActive(s.active)}</td>`,
    fields: (s) => [
      { name: 'group_id', label: 'Группа', type: 'select', options: groupOptions(), fk: true },
      { name: 'weekday', label: 'День недели', type: 'select', options: DOW_FULL.map((d, i) => ({ value: i, label: d })) },
      { name: 'start_time', label: 'Начало', type: 'time', default: '18:00' },
      { name: 'duration_min', label: 'Длительность, мин', type: 'number', min: 15, step: 5, default: 60 },
      { name: 'trainer_ids', label: 'Преподаватели', type: 'multiselect', options: trainerOptions(),
        value: trainerIdsOf(s), hint: 'Можно выбрать нескольких преподавателей' },
      { name: 'location_id', label: 'Площадка', type: 'select', options: locationOptions(), fk: true },
      { name: 'room', label: 'Зал / кабинет' },
      { name: 'active', label: 'Слот активен', type: 'checkbox', checked: true }
    ],
    deleteText: () => 'Удалить регулярный слот? Уже созданные занятия останутся.'
  });
}

/* ================= платежи ================= */
export async function PaymentsPage(root) {
  const from = isoDate(new Date(new Date().getFullYear(), new Date().getMonth(), 1));
  const to = todayISO();
  const reconBtn = isOwner() ? actionButton('Сверка оплат', 'reconcile') : '';
  root.innerHTML = head('Платежи', 'Поступления за период',
    `${reconBtn}${exportLink('payments', { from, to })}${btn('+ Принять оплату', 'add', 'btn-primary')}`)
    + `<div class="card tight" style="margin-bottom:14px"><div class="chips">
        ${field({ name: 'from', label: 'С даты', type: 'date', value: from })}
        ${field({ name: 'to', label: 'По дату', type: 'date', value: to })}
        <div style="align-self:end;margin-bottom:14px"><button class="btn" data-act="reload" type="button">Показать</button></div>
      </div></div>
      <div id="pay-box"><div class="empty">Загрузка…</div></div>`;

  const load = async () => {
    const f = root.querySelector('input[name="from"]').value;
    const t = root.querySelector('input[name="to"]').value;
    const box = root.querySelector('#pay-box');
    try {
      const rows = await api.get(`/api/admin/payments?from=${f}&to=${t}`);
      const total = sumOf(rows, 'amount');
      box.innerHTML = `
        <div class="grid grid-3" style="margin-bottom:14px">
          <div class="stat accent"><div class="label">Поступило за период</div><div class="value">${money(total)}</div></div>
          <div class="stat"><div class="label">Платежей</div><div class="value">${rows.length}</div></div>
          <div class="stat"><div class="label">Средний платёж</div><div class="value">${isHidden(total) ? money(total) : money(rows.length ? total / rows.length : 0)}</div></div>
        </div>
        ${rows.length === 0 ? emptyState('Платежей за период нет') : `
        <div class="table-wrap"><table>
          <thead><tr><th>Дата</th><th>Ученик</th><th>Назначение</th><th>Способ</th><th class="num">Сумма</th><th></th></tr></thead>
          <tbody>${rows.map((p) => `<tr data-id="${p.id}">
            <td class="nowrap">${esc(fmtDate(p.paid_on))}</td>
            <td><b>${esc(p.student_name)}</b>${p.received_by_name ? `<div class="small muted">принял: ${esc(p.received_by_name)}</div>` : ''}</td>
            <td>${esc(p.purpose || p.tariff_name || '—')}${p.comment ? `<div class="small muted">${esc(p.comment)}</div>` : ''}</td>
            <td>${methodBadge(p.method)}</td>
            <td class="num strong">${money(p.amount)}</td>
            <td class="num"><button class="btn btn-sm btn-danger" data-del="${p.id}" type="button">Удалить</button></td>
          </tr>`).join('')}</tbody>
        </table></div>`}`;

      box.querySelectorAll('[data-del]').forEach((b) => {
        b.onclick = async () => {
          if (!(await confirmBox('Удалить платёж? Сумма вернётся в долг, абонемент пересчитается.'))) return;
          try { await api.del(`/api/admin/payments/${b.dataset.del}`); toast('Платёж удалён', 'good'); load(); }
          catch (e) { toast(e.message, 'bad'); }
        };
      });
    } catch (e) { box.innerHTML = `${errorNotice(e)}`; }
  };

  root.querySelector('[data-act="reload"]').onclick = load;
  root.querySelector('[data-act="add"]').onclick = () => openPaymentForm({ onSaved: load });
  bindAction(root, 'reconcile', () => openReconciliationModal());
  await load();
}

export function openPaymentForm({ studentId = null, amount = null, subscriptionId = null, invoiceId = null, onSaved } = {}) {
  const m = openModal({
    title: 'Принять оплату',
    content: `
      ${field({ name: 'student_id', label: 'Ученик', type: 'select', required: true, options: [{ value: '', label: '— выберите —' }, ...studentOptions()], value: studentId || '' })}
      <div class="form-row">
        ${field({ name: 'amount', label: 'Сумма, ₽', type: 'number', min: 1, step: 50, required: true, value: amount ?? '' })}
        ${field({ name: 'paid_on', label: 'Дата', type: 'date', value: todayISO() })}
      </div>
      <div class="form-row">
        ${field({ name: 'method', label: 'Способ', type: 'select', options: [
          { value: 'cash', label: 'Наличные' }, { value: 'card', label: 'Карта' }, { value: 'transfer', label: 'Перевод (СБП)' }, { value: 'online', label: 'Онлайн' }
        ] })}
        ${field({ name: 'purpose', label: 'Назначение', placeholder: 'Абонемент 8 занятий' })}
      </div>
      <div id="sub-slot"></div>
      <div class="form-hint" style="margin:-6px 0 14px">Без привязки к абонементу или счёту сумма сама закроет долги: сначала открытые счета, затем абонементы. Остаток станет предоплатой.</div>
      ${invoiceId ? `<input type="hidden" name="invoice_id" value="${esc(invoiceId)}">` : ''}
      ${field({ name: 'comment', label: 'Комментарий', type: 'textarea', rows: 2 })}`,
    footer: `${btn('Отмена', 'close')}${btn('Сохранить', 'save', 'btn-primary')}`
  });
  const r = m.root;
  r.querySelector('[data-act="close"]').onclick = () => m.close();
  const studentSel = r.querySelector('select[name="student_id"]');
  const subSlot = r.querySelector('#sub-slot');

  async function loadSubs() {
    if (!studentSel.value) { subSlot.innerHTML = ''; return; }
    try {
      const subs = await api.get(`/api/admin/subscriptions?studentId=${studentSel.value}`);
      const options = [{ value: '', label: 'Без привязки к абонементу' },
        ...subs.filter((s) => s.status === 'active' || s.status === 'frozen').map((s) => ({
          value: s.id, label: `${s.tariff_name} · до ${fmtDate(s.ends_on)} · долг ${money(s.debt)}`
        }))];
      subSlot.innerHTML = field({ name: 'subscription_id', label: 'Абонемент', type: 'select', options, value: subscriptionId || '' });
      if (subscriptionId) subSlot.querySelector('select').value = subscriptionId;
    } catch { subSlot.innerHTML = ''; }
  }
  studentSel.onchange = loadSubs;
  if (studentId) loadSubs();

  // Один ключ на открытую форму: повторная отправка вернёт тот же платёж, а не создаст второй.
  const requestKey = `pay-${Date.now()}-${Math.random().toString(36).slice(2)}`;
  let saving = false;
  r.querySelector('[data-act="save"]').onclick = async () => {
    if (saving) return;
    const v = formValues(r);
    if (!v.student_id) return toast('Выберите ученика', 'bad');
    if (!Number(v.amount)) return toast('Укажите сумму', 'bad');
    const saveBtn = r.querySelector('[data-act="save"]');
    saving = true;
    saveBtn.disabled = true;
    try {
      await api.postOnce('/api/admin/payments', {
        student_id: Number(v.student_id),
        amount: Number(v.amount),
        method: v.method,
        paid_on: v.paid_on,
        purpose: v.purpose || '',
        comment: v.comment || '',
        subscription_id: v.subscription_id ? Number(v.subscription_id) : null,
        invoice_id: v.invoice_id ? Number(v.invoice_id) : null
      }, requestKey);
      toast('Оплата принята', 'good');
      m.close();
      if (onSaved) onSaved();
    } catch (e) {
      toast(e.message, 'bad');
      saveBtn.disabled = false;
      saving = false;
    }
  };
}

/* ================= абонементы ================= */
export async function SubscriptionsPage(root) {
  let statusFilter = '';
  let search = '';
  let sort = 'default';
  let allRows = [];
  let page = 1;
  let total = 0;
  const pageSize = 100;
  root.innerHTML = head('Абонементы', 'Проданные абонементы, остатки занятий и долги',
    `${exportLink('students')}${btn('+ Оформить абонемент', 'add', 'btn-primary')}`)
    + `<div class="chips" id="sub-filters" style="margin-bottom:14px">
        <button class="chip active" data-status="" type="button">Все</button>
        <button class="chip" data-status="active" type="button">Активные</button>
        <button class="chip" data-status="frozen" type="button">Замороженные</button>
        <button class="chip" data-status="finished" type="button">Завершённые</button>
      </div>
      <div class="row-actions" style="margin-bottom:14px;align-items:center;gap:10px;flex-wrap:wrap">
        <input class="input" id="sub-search" type="search" autocomplete="off" placeholder="Поиск по ученику: имя или телефон" style="max-width:320px">
        <select class="input" id="sub-sort" style="max-width:270px">
          <option value="default">Сортировка: как в списке</option>
          <option value="student_asc">Ученик: А–Я</option>
          <option value="student_desc">Ученик: Я–А</option>
          <option value="ends_asc">Окончание: раньше</option>
          <option value="ends_desc">Окончание: позже</option>
          <option value="debt_desc">Долг: больше</option>
          <option value="price_desc">Цена: больше</option>
          <option value="status">Статус</option>
        </select>
      </div>
      <div id="sub-box"><div class="empty">Загрузка…</div></div>
      <div id="sub-pager" class="row-actions" style="margin-top:12px;align-items:center;justify-content:space-between"></div>`;

  const render = () => {
    const box = root.querySelector('#sub-box');
    const rows = allRows;
    box.innerHTML = table([
        { label: 'Ученик' }, { label: 'Абонемент' }, { label: 'Период' }, { label: 'Занятий', num: true }, { label: 'Цена', num: true }, { label: 'Оплачено', num: true }, { label: 'Долг', num: true }, { label: 'Статус' }, { label: '', num: true }
      ], rows, (s) => {
        const left = Number(s.lessons_total) === 0 ? '∞' : `${s.lessons_left}/${s.lessons_total}`;
        const discount = Number(s.discount_percent) || 0;
        // скрытая цена остаётся «•••», а не превращается в 0
        const baseHidden = isHidden(s.base_price) || isHidden(s.price);
        const basePrice = baseHidden ? s.price : (Number(s.base_price) || Number(s.price) || 0);
        const debtHidden = isHidden(s.debt);
        return `<tr data-id="${s.id}">
          <td><b>${esc(s.student_name)}</b><div class="small muted">${esc(s.student_phone || '')}</div></td>
          <td class="small">${esc(s.tariff_name || '—')}${s.group_name ? `<div class="small muted">${esc(s.group_name)}</div>` : ''}${discount > 0 ? `<div class="small muted">${s.discount_type === 'automatic' ? 'авто' : 'инд.'} −${discount}% · было ${money(basePrice)}</div>` : ''}</td>
          <td class="small nowrap">${esc(fmtDate(s.starts_on))} — ${esc(fmtDate(s.ends_on))}${s.status === 'frozen' && s.frozen_until ? `<div class="small muted">пауза до ${esc(fmtDate(s.frozen_until))}</div>` : ''}</td>
          <td class="num">${left}</td>
          <td class="num">${money(s.price)}</td>
          <td class="num">${money(s.amount_paid)}</td>
          <td class="num ${debtHidden || Number(s.debt) > 0 ? 'strong' : ''}" ${debtHidden || Number(s.debt) > 0 ? 'style="color:#ff9c9c"' : ''}>${debtHidden ? money(s.debt) : (Number(s.debt) > 0 ? money(s.debt) : '—')}</td>
          <td>${subscriptionBadge(s.status)}</td>
          <td><div class="row-actions">
            ${!debtHidden && Number(s.debt) > 0 ? `<button class="btn btn-sm" data-pay="${s.student_id}" data-sub="${s.id}" data-amount="${s.debt}" type="button">Оплата</button>` : ''}
            <button class="btn btn-sm" data-edit="${s.id}" type="button">Изменить</button>
            ${s.status === 'active' ? `<button class="btn btn-sm" data-freeze="${s.id}" type="button">Заморозить</button>` : ''}
            ${s.status === 'frozen' ? `<button class="btn btn-sm btn-primary" data-resume="${s.id}" type="button">Возобновить</button>` : ''}
            <button class="btn btn-sm btn-danger" data-del="${s.id}" type="button">Удалить</button>
          </div></td>
        </tr>`;
      }, search.trim() ? 'Ученик не найден' : 'Абонементов нет');
    bindRows(rows, box);
    renderPager();
  };

  function renderPager() {
    const pager = root.querySelector('#sub-pager');
    if (!pager) return;
    if (total <= pageSize) { pager.innerHTML = total > 0 ? `<div class="small muted">Всего: ${total}</div>` : ''; return; }
    const from = (page - 1) * pageSize + 1;
    const to = Math.min(page * pageSize, total);
    pager.innerHTML = `<div class="small muted">Показаны ${from}–${to} из ${total}</div>
      <div class="row-actions">
        <button class="btn btn-sm" data-page="prev" type="button" ${page <= 1 ? 'disabled' : ''}>Назад</button>
        <button class="btn btn-sm" data-page="next" type="button" ${page * pageSize >= total ? 'disabled' : ''}>Вперёд</button>
      </div>`;
    pager.querySelector('[data-page="prev"]').onclick = () => { if (page > 1) { page -= 1; load(); } };
    pager.querySelector('[data-page="next"]').onclick = () => { if (page * pageSize < total) { page += 1; load(); } };
  }

  let loadSeq = 0;
  let searchTimer = null;
  const load = async () => {
    const box = root.querySelector('#sub-box');
    const seq = ++loadSeq;
    box.innerHTML = '<div class="empty">Загрузка…</div>';
    const params = new URLSearchParams();
    if (statusFilter) params.set('status', statusFilter);
    if (search.trim()) params.set('q', search.trim());
    if (sort && sort !== 'default') params.set('sort', sort);
    params.set('page', page);
    params.set('pageSize', pageSize);
    const query = params.toString();
    try {
      const data = await api.get(`/api/admin/subscriptions?${query}`);
      if (seq !== loadSeq) return;
      allRows = data.items || [];
      total = Number(data.total) || 0;
      page = Number(data.page) || 1;
      render();
    } catch (e) { if (seq === loadSeq) box.innerHTML = `${errorNotice(e)}`; }
  };

  function bindRows(rows, box) {
    // Клик по строке открывает абонемент; кнопки внутри строки работают как раньше.
    box.querySelectorAll('tr[data-id]').forEach((tr) => {
      tr.style.cursor = 'pointer';
      tr.tabIndex = 0;
      bindActivate(tr, () => {
        const row = rows.find((x) => Number(x.id) === Number(tr.dataset.id));
        if (row) openSubscriptionForm(row, load);
      });
    });
    box.querySelectorAll('[data-edit]').forEach((b) => {
      const row = rows.find((x) => Number(x.id) === Number(b.dataset.edit));
      b.onclick = () => openSubscriptionForm(row, load);
    });
    box.querySelectorAll('[data-pay]').forEach((b) => {
      b.onclick = () => openPaymentForm({
        studentId: Number(b.dataset.pay), subscriptionId: Number(b.dataset.sub), amount: Number(b.dataset.amount), onSaved: load
      });
    });
    box.querySelectorAll('[data-freeze]').forEach((b) => {
      const row = rows.find((x) => Number(x.id) === Number(b.dataset.freeze));
      b.onclick = () => openFreezeForm(row, load);
    });
    box.querySelectorAll('[data-resume]').forEach((b) => {
      b.onclick = async () => {
        if (!(await confirmBox('Возобновить занятия? Срок абонемента продлится на число дней паузы, остаток занятий не изменится.'))) return;
        try {
          const r = await api.post(`/api/admin/subscriptions/${b.dataset.resume}/resume`, {});
          toast(`Абонемент возобновлён: срок продлён на ${r.days} дн. до ${fmtDate(r.ends_on)}`, 'good');
          load();
        } catch (e) { toast(e.message, 'bad'); }
      };
    });
    box.querySelectorAll('[data-del]').forEach((b) => {
      b.onclick = async () => {
        if (!(await confirmBox('Удалить абонемент? Платежи останутся в кассе, но отвяжутся от абонемента.'))) return;
        try { await api.del(`/api/admin/subscriptions/${b.dataset.del}`); toast('Удалено', 'good'); load(); }
        catch (e) { toast(e.message, 'bad'); }
      };
    });
  }

  root.querySelectorAll('[data-status]').forEach((chip) => {
    chip.onclick = () => {
      root.querySelectorAll('[data-status]').forEach((c) => c.classList.remove('active'));
      chip.classList.add('active');
      statusFilter = chip.dataset.status;
      page = 1;
      load();
    };
  });
  const searchInput = root.querySelector('#sub-search');
  if (searchInput) searchInput.oninput = () => {
    search = searchInput.value || '';
    page = 1;
    clearTimeout(searchTimer);
    searchTimer = setTimeout(load, 250);
  };
  const sortSelect = root.querySelector('#sub-sort');
  if (sortSelect) sortSelect.onchange = () => { sort = sortSelect.value; page = 1; load(); };
  root.querySelector('[data-act="add"]').onclick = () => openSubscriptionForm(null, load);
  await load();
}

function openSubscriptionForm(row, onSaved) {
  const isNew = !row;
  const currentDiscount = Number(row?.discount_percent) || 0;
  const selectedDiscount = row?.discount_type === 'individual' ? currentDiscount : 0;
  const discountOptions = [{ value: 0, label: 'Нет индивидуальной скидки' }];
  for (let p = 5; p <= 100; p += 5) discountOptions.push({ value: p, label: `−${p}%` });
  const m = openModal({
    title: isNew ? 'Новый абонемент' : 'Абонемент ученика',
    wide: true,
    content: `
      ${isNew ? field({ name: 'student_id', label: 'Ученик', type: 'select', required: true, options: [{ value: '', label: '— выберите —' }, ...studentOptions()] }) : ''}
      ${isNew ? '<div id="sub-student-info"></div>' : ''}
      <div class="form-row">
        ${field({ name: 'tariff_id', label: 'Тариф', type: 'select', options: [{ value: '', label: 'Без тарифа' }, ...tariffOptions()], value: row?.tariff_id || '' })}
        ${field({ name: 'group_id', label: 'Группа', type: 'select', options: isNew ? [{ value: '', label: 'Без привязки' }] : [{ value: '', label: 'Без привязки' }, ...groupOptions()], value: row?.group_id || '' })}
      </div>
      <div class="form-row">
        ${field({ name: 'starts_on', label: 'Начало', type: 'date', value: row?.starts_on || todayISO() })}
        ${field({ name: 'ends_on', label: 'Окончание', type: 'date', value: row?.ends_on || '' })}
      </div>
      <div class="form-row">
        ${field({ name: 'base_price', label: 'Цена до скидки, ₽', type: 'number', min: 0, step: 50, value: row?.base_price || row?.price || 0 })}
        ${field({ name: 'discount_percent', label: 'Индивидуальная скидка', type: 'select', options: discountOptions, value: selectedDiscount })}
      </div>
      <div id="sub-price-preview" class="notice" style="margin:0 0 14px"></div>
      <div class="small muted" style="margin:-6px 0 14px">Автоматическая скидка ${esc(state.meta?.settings?.auto_discount_percent || '5')}% начисляется сервером при своевременном продлении, если за последние ${esc(state.meta?.settings?.auto_discount_window_days || '180')} дней было не менее ${esc(state.meta?.settings?.auto_discount_min_paid || '2')} полностью оплаченных абонементов. При выбранной индивидуальной скидке автоматическая не применяется.</div>
      <div class="form-row">
        ${field({ name: 'amount_paid', label: 'Оплачено, ₽', type: 'number', min: 0, step: 50, value: row?.amount_paid ?? 0 })}
        ${field({ name: 'lessons_total', label: 'Всего занятий (0 = безлимит)', type: 'number', min: 0, value: row?.lessons_total ?? 8 })}
      </div>
      <div class="form-row">
        ${field({ name: 'lessons_left', label: 'Осталось занятий', type: 'number', min: 0, value: row?.lessons_left ?? 8 })}
        ${row?.status === 'frozen'
          ? '<input type="hidden" name="status" value="frozen"><div class="form-hint">Абонемент на паузе. Срок и историю меняют кнопки «Возобновить».</div>'
          : field({ name: 'status', label: 'Статус', type: 'select', value: row?.status || 'active', options: [
              { value: 'active', label: 'Активен' }, { value: 'finished', label: 'Завершён' }, { value: 'cancelled', label: 'Отменён' }
            ] })}
      </div>
      ${isNew ? '<label class="check"><input type="checkbox" name="create_invoice"> Создать счёт на неоплаченную сумму</label>' : ''}
      ${field({ name: 'comment', label: 'Комментарий', type: 'textarea', rows: 2, value: row?.comment || '' })}
      ${!isNew ? '<div class="section-title" style="margin-top:16px">История заморозок</div><div id="freeze-history"><div class="small muted">Загрузка…</div></div>' : ''}`,
    footer: `${btn('Отмена', 'close')}${btn('Сохранить', 'save', 'btn-primary')}`
  });
  const r = m.root;
  r.querySelector('[data-act="close"]').onclick = () => m.close();
  if (!isNew) loadFreezeHistory(r, row);

  const baseInput = r.querySelector('input[name="base_price"]');
  const discountSel = r.querySelector('select[name="discount_percent"]');
  const preview = r.querySelector('#sub-price-preview');
  const updatePreview = () => {
    const base = Number(baseInput.value) || 0;
    const percent = Number(discountSel.value) || 0;
    const finalPrice = Math.round(base * (1 - percent / 100) * 100) / 100;
    preview.innerHTML = `Итоговая цена: <b>${money(finalPrice)}</b>` +
      (percent > 0
        ? ` · индивидуальная скидка ${percent}%`
        : row?.discount_type === 'automatic'
          ? ` · действует автоматическая скидка ${currentDiscount}% (при сохранении условия проверяются заново)`
          : ' · автоматические 5% сервер применит, если выполнены условия');
  };
  baseInput.oninput = updatePreview;
  discountSel.onchange = updatePreview;
  updatePreview();

  const groupSel = r.querySelector('select[name="group_id"]');
  const tariffSel = r.querySelector('select[name="tariff_id"]');
  const studentSel = r.querySelector('select[name="student_id"]');
  const infoBox = r.querySelector('#sub-student-info');
  const metaTariffs = state.meta?.tariffs || [];
  let allTariffs = metaTariffs.filter((t) => Number(t.active) === 1);
  let studentGroups = isNew ? [] : (state.meta?.groups || []);

  function rebuildGroupOptions() {
    if (!isNew) return;
    groupSel.innerHTML = '<option value="">Без привязки</option>' + studentGroups.map((g) =>
      `<option value="${g.id}">${esc(g.name)}</option>`).join('');
  }

  function groupTariffs(groupId) {
    if (!groupId) return allTariffs;
    const group = studentGroups.find((g) => Number(g.id) === Number(groupId));
    const ids = String(group?.available_tariff_ids || '').split(',').filter(Boolean).map(Number);
    return ids.length ? allTariffs.filter((t) => ids.includes(Number(t.id))) : allTariffs;
  }

  function refreshTariffOptions(keep) {
    const list = [...groupTariffs(groupSel.value)];
    const current = keep ?? tariffSel.value;
    if (current && !list.some((t) => String(t.id) === String(current))) {
      const extra = metaTariffs.find((t) => String(t.id) === String(current));
      if (extra) list.push(extra);
    }
    tariffSel.innerHTML = `<option value="">Без тарифа</option>` + list.map((t) =>
      `<option value="${t.id}"${String(t.id) === String(current) ? ' selected' : ''}>${esc(t.name)} · ${money(t.price)}</option>`).join('');
  }
  refreshTariffOptions(row?.tariff_id || '');
  groupSel.onchange = () => refreshTariffOptions('');

  async function loadStudentGroups() {
    if (!isNew || !studentSel) return;
    const studentId = studentSel.value;
    studentGroups = [];
    allTariffs = metaTariffs.filter((t) => Number(t.active) === 1);
    let info = '';
    if (studentId) {
      try {
        const data = await api.get(`/api/admin/subscriptions/form-data?studentId=${studentId}`);
        if (studentSel.value !== studentId) return;
        studentGroups = data.groups || [];
        allTariffs = data.tariffs || [];
        const subs = data.subscriptions || [];
        if (!studentGroups.length) info += '<div class="notice bad" style="margin-bottom:12px">У ученика нет активных групп. Запишите его в группу или выберите «Без привязки».</div>';
        if (subs.length) {
          info += `<div class="notice" style="margin-bottom:12px">У ученика уже есть действующий абонемент: ${subs.map((s) => `${esc(s.tariff_name || 'Абонемент')}${s.group_name ? ' · ' + esc(s.group_name) : ''} · ${s.status === 'frozen' ? 'заморожен' : 'активен'} до ${esc(fmtDate(s.ends_on))}`).join('; ')}. На ту же группу и на те же даты второй абонемент не создаётся — укажите дату начала после окончания или выберите другое направление.</div>`;
        }
      } catch (e) {
        if (studentSel.value !== studentId) return;
        info += `<div class="notice bad" style="margin-bottom:12px">Не удалось загрузить данные ученика: ${esc(e.message)}</div>`;
      }
    }
    if (infoBox) infoBox.innerHTML = info;
    rebuildGroupOptions();
    refreshTariffOptions('');
  }
  if (isNew && studentSel) studentSel.onchange = loadStudentGroups;

  tariffSel.onchange = () => {
    const t = metaTariffs.find((x) => Number(x.id) === Number(tariffSel.value));
    if (!t) return;
    baseInput.value = t.price;
    updatePreview();
    if (isNew) {
      r.querySelector('input[name="lessons_total"]').value = t.lessons_count;
      r.querySelector('input[name="lessons_left"]').value = t.lessons_count;
      const start = r.querySelector('input[name="starts_on"]').value || todayISO();
      const end = new Date(new Date(start).getTime() + Number(t.duration_days) * 864e5);
      r.querySelector('input[name="ends_on"]').value = isoDate(end);
    }
  };

  r.querySelector('[data-act="save"]').onclick = async () => {
    const v = formValues(r);
    if (isNew && !v.student_id) return toast('Выберите ученика', 'bad');
    const payload = {
      tariff_id: v.tariff_id ? Number(v.tariff_id) : null,
      group_id: v.group_id ? Number(v.group_id) : null,
      starts_on: v.starts_on,
      ends_on: v.ends_on,
      lessons_total: Number(v.lessons_total) || 0,
      lessons_left: Number(v.lessons_left) || 0,
      base_price: Number(v.base_price) || 0,
      discount_percent: Number(v.discount_percent) || 0,
      amount_paid: Number(v.amount_paid) || 0,
      status: v.status,
      comment: v.comment || ''
    };
    try {
      if (isNew) {
        await api.post('/api/admin/subscriptions', {
          ...payload, student_id: Number(v.student_id), create_invoice: !!v.create_invoice
        });
      } else {
        await api.put(`/api/admin/subscriptions/${row.id}`, payload);
      }
      toast('Абонемент сохранён', 'good');
      m.close();
      onSaved();
    } catch (e) { toast(e.message, 'bad'); }
  };
}

/* ================= заморозка абонемента ================= */
function openFreezeForm(sub, onSaved) {
  const limit = Number(sub.freeze_days) || 0;
  const used = Number(sub.freeze_used) || 0;
  const left = Math.max(0, limit - used);
  const m = openModal({
    title: 'Заморозка абонемента',
    content: `
      <div class="small muted" style="margin-bottom:12px">${esc(sub.student_name || '')} · ${esc(sub.tariff_name || 'Абонемент')} · срок до ${esc(fmtDate(sub.ends_on))}</div>
      <div class="form-hint" style="margin-bottom:12px">Тариф разрешает ${limit} дн. заморозки, использовано ${used}, доступно ${left}. Остаток занятий (${Number(sub.lessons_total) === 0 ? 'безлимит' : sub.lessons_left + '/' + sub.lessons_total}) сохранится, дата окончания сдвинется на дни паузы при возобновлении.</div>
      ${field({ name: 'days', label: 'Срок заморозки, дней', type: 'number', min: 1, max: left, value: left, required: true })}
      ${field({ name: 'reason', label: 'Причина', type: 'textarea', rows: 2, placeholder: 'Болезнь, поездка…' })}
      ${field({ name: 'starts_on', label: 'Начало паузы', type: 'date', value: todayISO() })}`,
    footer: `${btn('Отмена', 'close')}${btn('Заморозить', 'save', 'btn-primary')}`
  });
  const r = m.root;
  r.querySelector('[data-act="close"]').onclick = () => m.close();
  r.querySelector('[data-act="save"]').onclick = async () => {
    const v = formValues(r);
    const days = Number(v.days) || 0;
    if (days < 1) return toast('Укажите срок заморозки', 'bad');
    if (left > 0 && days > left) return toast(`По тарифу доступно ${left} дн.`, 'bad');
    try {
      await api.post(`/api/admin/subscriptions/${sub.id}/freeze`, {
        days, reason: v.reason || '', starts_on: v.starts_on || ''
      });
      toast('Абонемент заморожен', 'good');
      m.close();
      onSaved();
    } catch (e) { toast(e.message, 'bad'); }
  };
}

async function loadFreezeHistory(r, row) {
  const box = r.querySelector('#freeze-history');
  if (!box) return;
  try {
    const data = await api.get(`/api/admin/subscriptions/${row.id}/freezes`);
    const items = data.items || [];
    const summary = `<div class="small muted" style="margin-bottom:6px">Тариф разрешает ${data.freeze_days} дн. заморозки, использовано ${data.freeze_used}.</div>`;
    box.innerHTML = summary + (items.length === 0
      ? '<div class="small muted">Заморозок не было.</div>'
      : items.map((f) => `<div class="small" style="padding:6px 0;border-top:1px solid rgba(255,255,255,.06)">
          <b>${esc(fmtDate(f.starts_on))} — ${f.ends_on ? esc(fmtDate(f.ends_on)) : 'сейчас'}</b>
          ${Number(f.days) > 0 ? ` · ${f.days} дн.` : ` · план ${f.planned_days} дн.`}
          ${f.reason ? `<div class="muted">${esc(f.reason)}</div>` : ''}
          <div class="muted">${f.created_by_name ? 'Оформил: ' + esc(f.created_by_name) : ''}${f.resumed_by_name ? ' · возобновил: ' + esc(f.resumed_by_name) : ''}</div>
        </div>`).join(''));
  } catch (e) { box.innerHTML = `<div class="small muted">${esc(e.message)}</div>`; }
}

/* ================= должники ================= */
export async function DebtorsPage(root) {
  const rows = await api.get('/api/admin/debtors');
  const total = sumOf(rows, 'total_debt');
  // средний долг нельзя считать из скрытых цифр: режим разработчика показывает «•••»
  const average = isHidden(total) ? money(total) : money(rows.length ? total / rows.length : 0);
  root.innerHTML = head('Должники', 'Ученики с неоплаченными абонементами, счетами и занятиями',
    exportLink('debtors', {}, 'Экспорт'))
    + `<div class="grid grid-3" style="margin-bottom:14px">
        <div class="stat bad"><div class="label">Общий долг</div><div class="value">${money(total)}</div></div>
        <div class="stat"><div class="label">Должников</div><div class="value">${rows.length}</div></div>
        <div class="stat"><div class="label">Средний долг</div><div class="value">${average}</div></div>
      </div>`
    + table([
      { label: 'Ученик' }, { label: 'Абонементы', num: true }, { label: 'Счета', num: true },
      { label: 'Занятия без оплаты', num: true }, { label: 'Обещали оплатить' }, { label: 'Итого', num: true }, { label: '', num: true }
    ], rows, (d) => `<tr>
      <td><b>${esc(d.full_name)}</b><div class="small muted">${esc(d.phone || '')}${d.sub_ends ? ' · абонемент до ' + esc(fmtDate(d.sub_ends)) : ''}</div></td>
      <td class="num">${money(d.sub_debt)}</td>
      <td class="num">${money(d.invoice_debt)}</td>
      <td class="num">${d.unpaid_lessons} шт.${Number(d.unpaid_lessons_amount) ? `<div class="small muted">${money(d.unpaid_lessons_amount)}</div>` : ''}</td>
      <td class="nowrap">${d.promise_on ? `<span class="badge ${d.promise_on < todayISO() ? 'bad' : 'info'}">${esc(fmtDate(d.promise_on))}</span>` : '—'}</td>
      <td class="num strong" style="color:#ff9c9c">${money(d.total_debt)}</td>
      <td class="num">        <div class="row-actions">
        <button class="btn btn-sm" data-pay="${d.id}" data-amount="${d.total_debt}" type="button">Принять оплату</button>
        <button class="btn btn-sm" data-remind="${d.id}" type="button">Напомнить</button>
        ${state.meta?.online_payments ? `<button class="btn btn-sm" data-remind-link="${d.id}" type="button">Напомнить со ссылкой</button>` : ''}
      </div></td>
    </tr>`, 'Должников нет — отличная работа');

  root.querySelectorAll('[data-pay]').forEach((b) => {
    b.onclick = () => openPaymentForm({ studentId: Number(b.dataset.pay), amount: Number(b.dataset.amount), onSaved: () => DebtorsPage(root) });
  });
  root.querySelectorAll('[data-remind]').forEach((b) => {
    b.onclick = () => {
      const d = rows.find((x) => Number(x.id) === Number(b.dataset.remind));
      openModal({
        title: 'Напоминание об оплате',
        content: `<p class="small muted">Скопируйте текст и отправьте ученику или родителю в мессенджер.</p>
          <textarea class="textarea" rows="5" readonly>${esc(`Здравствуйте! Напоминаем об оплате занятий в школе ТриадА. Задолженность: ${money(d.total_debt)}.${d.promise_on ? ` Вы обещали оплатить до ${fmtDate(d.promise_on)}.` : ''} Пожалуйста, оплатите абонемент. Телефон школы: ${state.meta?.school?.phone || ''}`)}</textarea>`,
        footer: `${btn('Закрыть', 'close')}`
      }).root.querySelector('[data-act="close"]').onclick = function () { this.closest('.modal-backdrop').remove(); };
    };
  });
  // Напоминание со ссылкой на онлайн-оплату: ссылка на весь долг уходит семье ученика
  root.querySelectorAll('[data-remind-link]').forEach((b) => {
    b.onclick = async () => {
      const d = rows.find((x) => Number(x.id) === Number(b.dataset.remindLink));
      b.disabled = true;
      try {
        const res = await api.post('/api/admin/online-payments/remind', { student_id: Number(b.dataset.remindLink) });
        const url = res.confirmation_url || '';
        toast('Напоминание со ссылкой отправлено семье ученика', 'good');
        const m = openModal({
          title: 'Ссылка на оплату',
          content: `<p class="small muted">${esc(d?.full_name || 'Ученик')} · ${money(res.amount)}</p>
            <input class="input" id="remind-link-url" readonly value="${esc(url)}">`,
          footer: `${btn('Скопировать ссылку', 'copy', 'btn-primary')}${btn('Закрыть', 'close')}`
        });
        m.root.querySelector('[data-act="close"]').onclick = () => m.close();
        m.root.querySelector('[data-act="copy"]').onclick = () => copyPaymentLink(url);
      } catch (e) { toast(e.message, 'bad'); b.disabled = false; }
    };
  });
}

/* ================= заявки ================= */
export async function RequestsPage(root) {
  let filter = 'new';
  let onlineStatus = '';
  let onlineSearch = '';
  let onlineTimer = 0;
  root.innerHTML = `<div class="page-head"><div><h1>Заявки</h1>
    <div class="desc">Оплаты и заморозки от учеников и родителей — подтвердите или отклоните</div></div></div>
    <div class="chips" id="req-filters" style="margin-bottom:14px">
      <button class="chip active" data-f="new" type="button">Новые</button>
      <button class="chip" data-f="confirmed" type="button">Подтверждённые</button>
      <button class="chip" data-f="rejected" type="button">Отклонённые</button>
      <button class="chip" data-f="" type="button">Все</button>
    </div>
    <div id="req-box"><div class="empty">Загрузка…</div></div>
    <div class="section-title" style="margin-top:24px">Онлайн-платежи</div>
    <div class="row-actions" style="margin-bottom:14px;align-items:center;gap:10px;flex-wrap:wrap">
      <div class="chips" id="online-status" style="margin:0">
        <button class="chip active" data-os="" type="button">Все</button>
        <button class="chip" data-os="active" type="button">Ожидают оплаты</button>
        <button class="chip" data-os="failed" type="button">С ошибкой</button>
        <button class="chip" data-os="succeeded" type="button">Оплачено</button>
        <button class="chip" data-os="canceled" type="button">Отменён</button>
      </div>
      <input class="input" id="online-search" type="search" autocomplete="off" placeholder="Поиск по ученику: имя или телефон" style="max-width:320px">
      <button class="btn btn-primary btn-sm" id="online-link-btn" type="button">Ссылка на оплату</button>
      <button class="btn btn-sm" id="online-reconcile-btn" type="button">Сверка с ЮKassa</button>
    </div>
    <div id="online-report-box" class="card" style="margin-bottom:14px"><div class="small muted">Отчёт по онлайн-оплате загружается…</div></div>
    <div id="online-box"><div class="empty">Загрузка…</div></div>
    <div class="section-title" style="margin-top:24px">Заявки на заморозку</div>
    <div id="freeze-box"><div class="empty">Загрузка…</div></div>
    <div class="section-title" style="margin-top:24px">История заявок на заморозку</div>
    <div id="freeze-history"><div class="empty">Загрузка…</div></div>`;

  const load = async () => {
    const box = root.querySelector('#req-box');
    try {
      const rows = await api.get(`/api/admin/requests${filter ? '?status=' + filter : ''}`);
      box.innerHTML = rows.length === 0 ? emptyState('Заявок нет') : rows.map((r) => `
        <div class="card" style="margin-bottom:12px">
          <div class="card-head">
            <div>
              <h3>${esc(r.student_name)} · ${money(r.amount)}</h3>
              <div class="small muted">${esc(fmtDateTime(r.created_at))} · ${esc(METHOD_LABELS[r.method] || r.method)}${r.tariff_name ? ' · ' + esc(r.tariff_name) : ''}${r.group_name ? ' · ' + esc(r.group_name) : ''}</div>
            </div>
            <div class="more">${r.status === 'new' ? '<span class="badge warn">Новая</span>'
              : r.status === 'confirmed' ? '<span class="badge good">Подтверждена</span>'
              : '<span class="badge bad">Отклонена</span>'}</div>
          </div>
          ${r.comment ? `<div class="small" style="color:#c9c8d2">«${esc(r.comment)}»</div>` : ''}
          <div class="small muted" style="margin-top:6px">${esc(r.student_phone || '')}</div>
          ${r.status === 'new' ? `<div style="margin-top:12px;display:flex;gap:8px;flex-wrap:wrap">
            <button class="btn btn-primary btn-sm" data-confirm="${r.id}" data-amount="${r.amount}" type="button">Подтвердить оплату</button>
            <button class="btn btn-danger btn-sm" data-reject="${r.id}" type="button">Отклонить</button>
          </div>` : ''}
        </div>`).join('');

      box.querySelectorAll('[data-confirm]').forEach((b) => {
        b.onclick = () => openConfirmRequest(rows.find((x) => Number(x.id) === Number(b.dataset.confirm)), load);
      });
      box.querySelectorAll('[data-reject]').forEach((b) => {
        b.onclick = async () => {
          if (!(await confirmBox('Отклонить заявку? Ученик увидит отказ.'))) return;
          try { await api.post(`/api/admin/requests/${b.dataset.reject}/reject`, { comment: 'Оплата не найдена' }); toast('Заявка отклонена'); load(); }
          catch (e) { toast(e.message, 'bad'); }
        };
      });
    } catch (e) { box.innerHTML = `${errorNotice(e)}`; }
  };

  const loadOnline = async () => {
    const box = root.querySelector('#online-box');
    if (!box) return;
    try {
      const params = new URLSearchParams();
      if (onlineStatus) params.set('status', onlineStatus);
      if (onlineSearch.trim()) params.set('q', onlineSearch.trim());
      const query = params.toString();
      const rows = await api.get('/api/admin/online-payments' + (query ? '?' + query : ''));
      const filtered = onlineStatus !== '' || onlineSearch.trim() !== '';
      box.innerHTML = rows.length === 0 ? emptyState(filtered ? 'Платежи не найдены' : 'Онлайн-платежей нет') : rows.map((p) => {
        const [label, tone] = ONLINE_PAYMENT_LABELS[p.status] || [p.status, ''];
        const canSync = ['pending', 'waiting', 'processing'].includes(p.status);
        const refunded = Number(p.refunded_amount || 0);
        const left = Math.round((Number(p.amount) - refunded) * 100) / 100;
        const canRefund = p.status === 'succeeded' && Number.isFinite(left) && left > 0.005;
        const refunds = Array.isArray(p.refunds) ? p.refunds : [];
        return `<div class="card" style="margin-bottom:12px">
          <div class="card-head">
            <div>
              <h3>${esc(p.student_name)} · ${money(p.amount)}</h3>
              <div class="small muted">${esc(fmtDateTime(p.created_at))}${p.description ? ' · ' + esc(p.description) : ''}${canSync && p.expires_at ? ' · ссылка до ' + esc(fmtDateTime(p.expires_at)) : ''}</div>
            </div>
            <div class="more"><span class="badge ${tone}">${esc(label)}</span></div>
          </div>
          ${p.error && p.status !== 'succeeded' ? `<div class="small" style="color:#ff9c9c">${esc(p.error)}</div>` : ''}
          ${p.paid_at ? `<div class="small muted" style="margin-top:6px">Зачтён: ${esc(fmtDateTime(p.paid_at))}</div>` : ''}
          ${p.status === 'succeeded' && p.receipt_state ? `<div class="small muted" style="margin-top:4px">${p.receipt_state === 'canceled' ? '<span style="color:#ff9c9c">Чек не зарегистрирован</span>' : p.receipt_state === 'succeeded' ? 'Чек отправлен' + (p.receipt_contact ? ' на ' + esc(p.receipt_contact) : '') : 'Чек: ' + esc(p.receipt_state)}</div>` : ''}
          ${Number.isFinite(refunded) && refunded > 0 ? `<div class="small muted" style="margin-top:4px">Возвращено: ${money(refunded)}</div>` : ''}
          ${refunds.length ? `<div style="margin-top:8px;display:flex;flex-direction:column;gap:6px">${refunds.map((r) => {
            const [rLabel, rTone] = ONLINE_REFUND_LABELS[r.status] || [r.status, ''];
            const rActive = ['pending', 'processing'].includes(r.status);
            return `<div class="small" style="display:flex;gap:8px;flex-wrap:wrap;align-items:center">
              <span class="badge ${rTone}">${esc(rLabel)}</span>
              <span>Возврат ${money(r.amount)}</span>
              <span class="muted">${esc(fmtDateTime(r.created_at))}${r.created_by_name ? ' · ' + esc(r.created_by_name) : ''}${r.reason ? ' · ' + esc(r.reason) : ''}</span>
              ${r.error && rActive ? `<span style="color:#ff9c9c">${esc(r.error)}</span>` : ''}
              ${rActive ? `<button class="btn btn-sm" data-refund-sync="${r.id}" type="button">Проверить возврат</button>` : ''}
            </div>`;
          }).join('')}</div>` : ''}
          ${(canSync || canRefund) ? `<div style="margin-top:12px;display:flex;gap:8px;flex-wrap:wrap">
            ${canSync ? `<button class="btn btn-sm" data-online-sync="${p.id}" type="button">Проверить оплату</button>` : ''}
            ${p.status === 'waiting' && p.confirmation_url ? `<button class="btn btn-sm" data-copy-link="${esc(p.confirmation_url)}" type="button">Скопировать ссылку</button>` : ''}
            ${p.status === 'waiting' && p.confirmation_url ? `<button class="btn btn-primary btn-sm" data-notify-link="${p.id}" type="button">Отправить родителю</button>` : ''}
            ${canSync ? `<button class="btn btn-sm" data-cancel-link="${p.id}" type="button">Отменить ссылку</button>` : ''}
            ${canRefund ? `<button class="btn btn-danger btn-sm" data-online-refund="${p.id}" type="button">Вернуть деньги</button>` : ''}
          </div>` : ''}
        </div>`;
      }).join('');

      box.querySelectorAll('[data-online-refund]').forEach((b) => {
        b.onclick = () => openOnlineRefund(rows.find((x) => Number(x.id) === Number(b.dataset.onlineRefund)), async () => {
          await Promise.all([loadOnline(), load()]);
        });
      });
      box.querySelectorAll('[data-refund-sync]').forEach((b) => {
        b.onclick = async () => {
          b.disabled = true;
          b.textContent = 'Проверяем…';
          try {
            const res = await api.post(`/api/admin/online-payments/refunds/${b.dataset.refundSync}/sync`);
            if (res.status === 'succeeded') toast('Возврат оформлен', 'good');
            else if (['canceled', 'failed'].includes(res.status)) toast(res.error || 'Возврат не оформлен', 'bad');
            else toast('Возврат ещё в обработке. Попробуйте позже.', '');
            await loadOnline();
          } catch (e) {
            toast(e.message, 'bad');
            await loadOnline();
          }
        };
      });

      box.querySelectorAll('[data-copy-link]').forEach((b) => {
        b.onclick = () => copyPaymentLink(b.dataset.copyLink);
      });
      box.querySelectorAll('[data-notify-link]').forEach((b) => {
        b.onclick = async () => {
          b.disabled = true;
          try {
            await api.post(`/api/admin/online-payments/${b.dataset.notifyLink}/notify`);
            toast('Уведомление со ссылкой отправлено родителю', 'good');
          } catch (e) { toast(e.message, 'bad'); b.disabled = false; }
        };
      });
      box.querySelectorAll('[data-cancel-link]').forEach((b) => {
        b.onclick = async () => {
          if (!(await confirmBox('Отменить ссылку? Родитель больше не сможет по ней заплатить.'))) return;
          b.disabled = true;
          try {
            await api.post(`/api/admin/online-payments/${b.dataset.cancelLink}/cancel`);
            toast('Ссылка отменена', 'good');
          } catch (e) { toast(e.message, 'bad'); }
          await Promise.all([loadOnline(), load()]);
        };
      });

      box.querySelectorAll('[data-online-sync]').forEach((b) => bindOnlineSync(b, async () => {
        const res = await api.post(`/api/admin/online-payments/${b.dataset.onlineSync}/sync`);
        if (res.status === 'succeeded') toast('Оплата получена. Платёж зачтён.', 'good');
        else if (res.status === 'canceled') toast('Оплата не завершена.', 'bad');
        else toast('Оплата пока не поступила. Попробуйте позже.', '');
        await Promise.all([loadOnline(), load()]);
      }));
    } catch (e) { box.innerHTML = `${errorNotice(e)}`; }
  };

  const loadFreezes = async () => {
    const box = root.querySelector('#freeze-box');
    try {
      const rows = await api.get('/api/admin/freeze-requests?status=new');
      box.innerHTML = rows.length === 0 ? emptyState('Новых заявок на заморозку нет') : rows.map((r) => `
        <div class="card" style="margin-bottom:12px">
          <div class="card-head">
            <div>
              <h3>${esc(r.student_name)} · ${Number(r.days)} ${plural(Number(r.days), ['день', 'дня', 'дней'])}</h3>
              <div class="small muted">${esc(fmtDateTime(r.created_at))}${r.tariff_name ? ' · ' + esc(r.tariff_name) : ''}${r.group_name ? ' · ' + esc(r.group_name) : ''}${r.sub_ends_on ? ' · абонемент до ' + esc(fmtDate(r.sub_ends_on)) : ''}</div>
            </div>
            <div class="more"><span class="badge warn">Ждёт решения</span></div>
          </div>
          ${r.reason ? `<div class="small" style="color:#c9c8d2">Причина: ${esc(r.reason)}</div>` : ''}
          <div class="small muted" style="margin-top:6px">${esc(r.student_phone || '')}${r.created_by_name ? ' · заявку оставил(а): ' + esc(r.created_by_name) : ''}</div>
          <div style="margin-top:12px;display:flex;gap:8px;flex-wrap:wrap">
            <button class="btn btn-primary btn-sm" data-freeze-ok="${r.id}" type="button">Подтвердить заморозку</button>
            <button class="btn btn-danger btn-sm" data-freeze-no="${r.id}" type="button">Отклонить</button>
          </div>
        </div>`).join('');

      box.querySelectorAll('[data-freeze-ok]').forEach((b) => {
        b.onclick = async () => {
          if (!(await confirmBox('Подтвердить заморозку? Абонемент встанет на паузу, срок продлится на дни паузы.'))) return;
          b.disabled = true;
          try {
            await api.post(`/api/admin/freeze-requests/${b.dataset.freezeOk}/confirm`);
            toast('Заморозка подтверждена', 'good');
            await loadFreezes();
            await loadFreezeHistory();
          } catch (e) { toast(e.message, 'bad'); b.disabled = false; }
        };
      });
      box.querySelectorAll('[data-freeze-no]').forEach((b) => {
        b.onclick = () => {
          const m = openModal({
            title: 'Отклонить заявку на заморозку',
            content: `${field({ name: 'comment', label: 'Причина отказа', type: 'textarea', rows: 3, value: 'Заморозка не согласована', required: true })}`,
            footer: `${btn('Отмена', 'close')}${btn('Отклонить', 'save', 'btn-danger')}`
          });
          m.root.querySelector('[data-act="close"]').onclick = () => m.close();
          m.root.querySelector('[data-act="save"]').onclick = async () => {
            const comment = String(formValues(m.root).comment || '').trim();
            if (comment.length < 3) return toast('Укажите причину отказа', 'bad');
            const saveBtn = m.root.querySelector('[data-act="save"]');
            saveBtn.disabled = true;
            try {
              await api.post(`/api/admin/freeze-requests/${b.dataset.freezeNo}/reject`, { comment });
              toast('Заявка отклонена');
              m.close();
              await loadFreezes();
              await loadFreezeHistory();
            } catch (e) { toast(e.message, 'bad'); saveBtn.disabled = false; }
          };
        };
      });
    } catch (e) { box.innerHTML = `${errorNotice(e)}`; }
  };

  const loadFreezeHistory = async () => {
    const box = root.querySelector('#freeze-history');
    if (!box) return;
    try {
      const rows = (await api.get('/api/admin/freeze-requests')).filter((r) => r.status !== 'new');
      box.innerHTML = rows.length === 0 ? emptyState('История заявок на заморозку пуста') : `<div class="table-wrap"><table>
        <thead><tr><th>Ученик</th><th>Срок</th><th>Статус</th><th>Кто решил</th><th>Причина и ответ</th></tr></thead>
        <tbody>${rows.map((r) => `<tr>
          <td><b>${esc(r.student_name)}</b><div class="small muted">${esc(fmtDateTime(r.created_at))}</div></td>
          <td class="nowrap">${Number(r.days)} дн.</td>
          <td>${r.status === 'confirmed' ? '<span class="badge good">Подтверждена</span>'
            : r.status === 'cancelled' ? '<span class="badge">Отменена учеником</span>'
            : '<span class="badge bad">Отклонена</span>'}</td>
          <td class="small">${esc(r.processed_by_name || '—')}${r.processed_at ? `<div class="small muted">${esc(fmtDateTime(r.processed_at))}</div>` : ''}</td>
          <td class="small">${r.reason ? `Причина: ${esc(r.reason)}` : ''}${r.comment ? `<div class="muted">${esc(r.comment)}</div>` : ''}</td>
        </tr>`).join('')}</tbody>
      </table></div>`;
    } catch (e) { box.innerHTML = errorNotice(e); }
  };

  root.querySelectorAll('[data-f]').forEach((c) => {
    c.onclick = () => {
      root.querySelectorAll('[data-f]').forEach((x) => x.classList.remove('active'));
      c.classList.add('active');
      filter = c.dataset.f;
      load();
    };
  });
  root.querySelectorAll('[data-os]').forEach((c) => {
    c.onclick = () => {
      root.querySelectorAll('[data-os]').forEach((x) => x.classList.remove('active'));
      c.classList.add('active');
      onlineStatus = c.dataset.os;
      loadOnline();
    };
  });
  const onlineSearchInput = root.querySelector('#online-search');
  if (onlineSearchInput) onlineSearchInput.oninput = () => {
    onlineSearch = onlineSearchInput.value || '';
    clearTimeout(onlineTimer);
    onlineTimer = setTimeout(loadOnline, 250);
  };
  const linkBtn = root.querySelector('#online-link-btn');
  if (linkBtn) linkBtn.onclick = () => openPaymentLink(() => loadOnline());
  const reconcileBtn = root.querySelector('#online-reconcile-btn');
  const reportBox = root.querySelector('#online-report-box');
  const reportMonth = () => {
    const d = new Date();
    return `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}`;
  };
  const loadOnlineReport = async (month) => {
    if (!reportBox) return;
    try {
      const r = await api.get(`/api/admin/online-payments/report?month=${encodeURIComponent(month || reportMonth())}`);
      const value = r.month || reportMonth();
      reportBox.innerHTML = `<div class="card-head" style="margin-bottom:10px">
          <h3>Онлайн-оплата за месяц</h3>
          <input class="input" id="online-report-month" type="month" style="max-width:170px" value="${esc(value)}">
        </div>
        <div class="grid grid-4" style="gap:10px">
          <div class="stat"><div class="label">Оплачено онлайн</div><div class="value">${money(r.succeeded_amount)}</div><div class="small muted">платежей: ${Number(r.succeeded_count) || 0}</div></div>
          <div class="stat"><div class="label">Ждут оплаты</div><div class="value">${money(r.waiting_amount)}</div><div class="small muted">платежей: ${Number(r.waiting_count) || 0}</div></div>
          <div class="stat"><div class="label">Ссылки от администратора</div><div class="value">${Number(r.links_paid) || 0} из ${Number(r.links_count) || 0}</div><div class="small muted">оплачено из созданных, ждут: ${Number(r.links_waiting) || 0}</div></div>
          <div class="stat"><div class="label">Возвращено</div><div class="value">${money(r.refunded_amount)}</div><div class="small muted">отменено: ${Number(r.canceled_count) || 0}, с ошибкой: ${Number(r.failed_count) || 0}</div></div>
        </div>`;
      const monthInput = reportBox.querySelector('#online-report-month');
      if (monthInput) monthInput.onchange = () => loadOnlineReport(monthInput.value);
    } catch (e) {
      reportBox.innerHTML = `<div class="small muted">${esc(e.message)}</div>`;
    }
  };
  if (reconcileBtn) reconcileBtn.onclick = () => openOnlineReconcile(() => {
    loadOnline();
    load();
  });
  await Promise.all([load(), loadOnline(), loadOnlineReport(reportMonth()), loadFreezes(), loadFreezeHistory()]);
}

/* Ссылка на оплату от администратора: ученик, назначение и сумма — ссылка на страницу ЮKassa для родителя. */
async function copyPaymentLink(url) {
  let ok = false;
  try {
    if (navigator.clipboard?.writeText) { await navigator.clipboard.writeText(url); ok = true; }
  } catch { ok = false; }
  if (!ok) {
    try {
      const ta = document.createElement('textarea');
      ta.value = url;
      ta.style.position = 'fixed';
      ta.style.opacity = '0';
      document.body.appendChild(ta);
      ta.select();
      ok = document.execCommand('copy');
      ta.remove();
    } catch { ok = false; }
  }
  if (ok) toast('Ссылка скопирована', 'good');
  else toast('Не удалось скопировать. Выделите ссылку и нажмите Ctrl+C.', 'bad');
  return ok;
}

export function openPaymentLink(onCreated) {
  const receipts = !!state.meta?.online_receipts;
  const m = openModal({
    title: 'Ссылка на оплату',
    content: `
      ${field({ name: 'student_id', label: 'Ученик', type: 'select', required: true, options: [{ value: '', label: '— выберите —' }, ...studentOptions()] })}
      ${field({ name: 'target', label: 'За что', type: 'select', options: [{ value: '', label: 'Без привязки — закроет долги сама' }] })}
      <div class="form-row">
        ${field({ name: 'amount', label: 'Сумма, ₽', type: 'number', min: 1, step: 50, required: true })}
        ${field({ name: 'purpose', label: 'Назначение', placeholder: 'Абонемент 8 занятий' })}
      </div>
      <div class="form-row">
        ${field({ name: 'expires_hours', label: 'Срок ссылки', type: 'select', value: '48', options: [
          { value: '24', label: '24 часа' }, { value: '48', label: '2 дня' }, { value: '72', label: '3 дня' }, { value: '168', label: '7 дней' }
        ] })}
        ${receipts ? field({ name: 'contact', label: 'Email или телефон для чека', placeholder: 'если пусто — контакт родителя' }) : ''}
      </div>
      <div class="form-hint" style="margin:-6px 0 14px">Родитель откроет ссылку и оплатит картой или через СБП. После оплаты платёж зачтётся сам. Когда срок ссылки кончится, она перестанет действовать.</div>
      <div id="pay-link-box"></div>`,
    footer: `${btn('Закрыть', 'close')}${btn('Создать ссылку', 'create', 'btn-primary')}`
  });
  const r = m.root;
  r.querySelector('[data-act="close"]').onclick = () => m.close();
  const createBtn = r.querySelector('[data-act="create"]');
  const box = r.querySelector('#pay-link-box');
  const studentSel = r.querySelector('select[name="student_id"]');
  const targetSel = r.querySelector('select[name="target"]');
  const amountInput = r.querySelector('input[name="amount"]');
  const purposeInput = r.querySelector('input[name="purpose"]');
  let targets = {};
  const loadTargets = async () => {
    targets = {};
    targetSel.innerHTML = '<option value="">Без привязки — закроет долги сама</option>';
    if (!studentSel.value) return;
    try {
      const d = await api.get(`/api/admin/students/${studentSel.value}/online-link-options`);
      (d.invoices || []).forEach((i) => {
        targets[`invoice:${i.id}`] = { invoiceId: i.id, due: i.left_amount, purpose: `Оплата счёта: ${i.title}` };
        targetSel.insertAdjacentHTML('beforeend', `<option value="invoice:${i.id}">Счёт: ${esc(i.title)} · остаток ${money(i.left_amount)}</option>`);
      });
      (d.subscriptions || []).forEach((s) => {
        targets[`sub:${s.id}`] = { subscriptionId: s.id, due: s.debt, purpose: `Оплата абонемента: ${s.title}` };
        targetSel.insertAdjacentHTML('beforeend', `<option value="sub:${s.id}">Абонемент: ${esc(s.title)} · долг ${money(s.debt)}</option>`);
      });
    } catch (e) { toast(e.message, 'bad'); }
  };
  studentSel.onchange = loadTargets;
  targetSel.onchange = () => {
    const t = targets[targetSel.value];
    if (!t) return;
    if (!isHidden(t.due)) amountInput.value = t.due;
    purposeInput.value = t.purpose;
  };
  // Один ключ на попытку: повтор после обрыва связи вернёт ту же ссылку, а не создаст вторую.
  let requestKey = `paylink-${Date.now()}-${Math.random().toString(36).slice(2)}`;
  let saving = false;
  createBtn.onclick = async () => {
    if (saving) return;
    const v = formValues(r);
    if (!v.student_id) return toast('Выберите ученика', 'bad');
    const t = targets[v.target] || {};
    if (!Number(v.amount) || Number(v.amount) <= 0) return toast('Укажите сумму', 'bad');
    saving = true;
    createBtn.disabled = true;
    try {
      const res = await api.postOnce('/api/admin/online-payments/link', {
        student_id: Number(v.student_id),
        amount: Number(v.amount),
        purpose: v.purpose || '',
        contact: v.contact || '',
        invoice_id: t.invoiceId || null,
        subscription_id: t.subscriptionId || null,
        expires_hours: Number(v.expires_hours) || 48
      }, requestKey);
      const url = res.confirmation_url || '';
      if (!url) { toast('ЮKassa не вернула ссылку на оплату', 'bad'); return; }
      requestKey = `paylink-${Date.now()}-${Math.random().toString(36).slice(2)}`;
      const student = studentOptions().find((s) => Number(s.value) === Number(v.student_id));
      const school = state.meta?.school?.school_name || 'ТриадА';
      const desc = res.description || v.purpose || 'Оплата обучения';
      const msgText = `Здравствуйте! Просим оплатить занятия в школе «${school}»: ${desc}, ${res.amount} ₽. Ссылка на оплату: ${url}`;
      box.innerHTML = `<div class="card" style="margin-top:12px">
        <div class="small muted">Ссылка на оплату · ${esc(student ? student.label : '')} · ${money(res.amount)}${res.expires_at ? ' · до ' + esc(fmtDateTime(res.expires_at)) : ''}</div>
        <input class="input" id="pay-link-url" readonly value="${esc(url)}" style="margin-top:6px">
        <div style="margin-top:8px;display:flex;gap:8px;flex-wrap:wrap">
          <button class="btn btn-sm" data-act="copy-link" type="button">Скопировать ссылку</button>
          <button class="btn btn-sm" data-act="copy-text" type="button">Скопировать текст для WhatsApp</button>
          <button class="btn btn-primary btn-sm" data-act="notify" type="button">Отправить родителю</button>
          <a class="btn btn-sm" href="${esc(url)}" target="_blank" rel="noopener">Открыть</a>
        </div>
        <div class="form-hint" style="margin-top:8px">«Отправить родителю» — уведомление в кабинете и приложении. «Скопировать текст» — готовое сообщение для мессенджера.</div>
      </div>`;
      const urlInput = box.querySelector('#pay-link-url');
      box.querySelector('[data-act="copy-link"]').onclick = () => copyPaymentLink(url);
      box.querySelector('[data-act="copy-text"]').onclick = () => copyPaymentLink(msgText);
      const notifyBtn = box.querySelector('[data-act="notify"]');
      notifyBtn.onclick = async () => {
        notifyBtn.disabled = true;
        try {
          await api.post(`/api/admin/online-payments/${res.id}/notify`);
          toast('Уведомление со ссылкой отправлено родителю', 'good');
        } catch (e) { toast(e.message, 'bad'); notifyBtn.disabled = false; }
      };
      createBtn.textContent = 'Создать ещё ссылку';
      if (onCreated) onCreated();
      urlInput.focus();
      urlInput.select();
    } catch (e) {
      toast(e.message, 'bad');
    } finally {
      createBtn.disabled = false;
      saving = false;
    }
  };
}

/* Сверка онлайн-платежей с ЮKassa за период: расхождения и кнопка «Подтянуть оплату». */
function openOnlineReconcile(onChanged) {
  const to = todayISO();
  const fromDate = new Date();
  fromDate.setDate(fromDate.getDate() - 7);
  const from = isoDate(fromDate);
  const REASONS = {
    not_in_triada: ['Нет в Триаде', 'bad'],
    not_confirmed: ['Не подтверждён в ЮKassa', 'bad'],
    not_credited: ['Оплачен в ЮKassa, не зачтён', 'warn'],
    amount_mismatch: ['Сумма не совпадает', 'bad']
  };
  const m = openModal({
    title: 'Сверка онлайн-платежей с ЮKassa',
    wide: true,
    content: `
      <div class="form-row">
        ${field({ name: 'from', label: 'С даты', type: 'date', value: from })}
        ${field({ name: 'to', label: 'По дату', type: 'date', value: to })}
      </div>
      <div style="display:flex;gap:8px;flex-wrap:wrap;margin-bottom:10px">
        <button class="btn btn-primary" data-act="check" type="button">Проверить</button>
      </div>
      <div class="small muted" style="margin-bottom:10px">Сверка сравнивает оплаченные платежи ЮKassa с платежами в Триаде за выбранные даты. Реквизиты и суммы повторно проверяются в ЮKassa.</div>
      <div id="recon-result"><div class="empty">Выберите период и нажмите «Проверить»</div></div>`,
    footer: `${btn('Закрыть', 'close')}`
  });
  const r = m.root;
  r.querySelector('[data-act="close"]').onclick = () => m.close();
  const resultBox = r.querySelector('#recon-result');

  const renderReport = (d) => {
    const items = Array.isArray(d.items) ? d.items : [];
    const headText = `В ЮKassa за период: ${Number(d.yookassa_count) || 0} · в Триаде: ${Number(d.local_count) || 0} · сходится: ${Number(d.ok_count) || 0} · расхождений: ${Number(d.problem_count) || items.length}`;
    const warn = d.truncated ? '<div class="notice bad" style="margin-bottom:10px">ЮKassa вернула не все платежи за период. Уменьшите период сверки.</div>' : '';
    const cards = items.length === 0 ? emptyState('Расхождений нет — платежи сходятся')
      : items.map((it) => {
        const [label, tone] = REASONS[it.problem] || [it.problem, ''];
        const localLabel = it.local_status ? ((ONLINE_PAYMENT_LABELS[it.local_status] || [it.local_status])[0]) : '';
        const when = it.created_at ? fmtDateTime(it.created_at) : '';
        return `<div class="card" style="margin-bottom:10px;padding:12px">
          <div class="card-head">
            <div>
              <h3>${money(it.amount)} · ${esc(it.student_name || 'Ученик не указан')}</h3>
              <div class="small muted">ЮKassa: ${esc(it.provider_payment_id)}${it.provider_status ? ' · ' + esc(it.provider_status) : ''}${when ? ' · ' + esc(when) : ''}</div>
            </div>
            <div class="more"><span class="badge ${tone}">${esc(label)}</span></div>
          </div>
          ${it.description ? `<div class="small" style="color:#c9c8d2">${esc(it.description)}</div>` : ''}
          <div class="small muted">${it.online_payment_id ? `Платёж в Триаде №${esc(it.online_payment_id)}${localLabel ? ' · ' + esc(localLabel) : ''}` : 'В Триаде платежа нет'}</div>
          ${it.note ? `<div class="small muted">${esc(it.note)}</div>` : ''}
          ${it.can_pull ? `<div style="margin-top:10px"><button class="btn btn-primary btn-sm" data-recon-pull="${esc(it.provider_payment_id)}" type="button">Подтянуть оплату</button></div>` : ''}
        </div>`;
      }).join('');
    resultBox.innerHTML = `<div class="small" style="margin-bottom:10px">${esc(headText)}</div>${warn}${cards}`;
    resultBox.querySelectorAll('[data-recon-pull]').forEach((b) => {
      b.onclick = async () => {
        b.disabled = true;
        b.textContent = 'Зачисляем…';
        try {
          await api.post('/api/admin/online-payments/reconcile/pull', { provider_payment_id: b.dataset.reconPull });
          toast('Оплата зачтена', 'good');
          onChanged?.();
          await run();
        } catch (e) {
          toast(e.message, 'bad');
          b.disabled = false;
          b.textContent = 'Подтянуть оплату';
        }
      };
    });
  };

  const run = async () => {
    const fromVal = r.querySelector('input[name="from"]').value;
    const toVal = r.querySelector('input[name="to"]').value;
    if (!fromVal || !toVal) return toast('Укажите даты начала и конца', 'bad');
    resultBox.innerHTML = '<div class="empty">Проверяем в ЮKassa…</div>';
    try {
      const d = await api.get(`/api/admin/online-payments/reconcile?from=${encodeURIComponent(fromVal)}&to=${encodeURIComponent(toVal)}`);
      renderReport(d);
    } catch (e) {
      resultBox.innerHTML = errorNotice(e, 'Не удалось выполнить сверку');
    }
  };
  r.querySelector('[data-act="check"]').onclick = run;
}

function openOnlineRefund(p, onSaved) {
  if (!p) return;
  const refunded = Number(p.refunded_amount || 0);
  const left = Math.max(0, Math.round((Number(p.amount) - refunded) * 100) / 100);
  const m = openModal({
    title: `Возврат денег · ${p.student_name}`,
    content: `
      <div class="kv"><span class="k">Ученик</span><span>${esc(p.student_name)}</span></div>
      <div class="kv"><span class="k">Платёж</span><span>${money(p.amount)} · ${esc(fmtDateTime(p.created_at))}</span></div>
      ${Number.isFinite(refunded) && refunded > 0 ? `<div class="kv"><span class="k">Уже возвращено</span><span>${money(refunded)}</span></div>` : ''}
      <div class="kv"><span class="k">Можно вернуть</span><span>${money(left)}</span></div>
      <div class="form-row">
        ${field({ name: 'amount', label: 'Сумма возврата, ₽', type: 'number', min: 1, step: 50, value: left })}
        ${field({ name: 'reason', label: 'Причина (необязательно)' })}
      </div>
      <div class="small muted">Деньги вернутся тем же способом, которым платили. Возврат уменьшит оплаты ученика: долг по абонементу или счёту вырастет на сумму возврата.</div>`,
    footer: `${btn('Отмена', 'close')}${btn('Вернуть деньги', 'save', 'btn-danger')}`
  });
  const r = m.root;
  r.querySelector('[data-act="close"]').onclick = () => m.close();
  r.querySelector('[data-act="save"]').onclick = async () => {
    const v = formValues(r);
    const amount = Number(v.amount);
    if (!(amount > 0)) return toast('Укажите сумму возврата', 'bad');
    if (amount > left + 0.005) return toast('Сумма больше доступной к возврату', 'bad');
    const saveBtn = r.querySelector('[data-act="save"]');
    saveBtn.disabled = true;
    try {
      const res = await api.post(`/api/admin/online-payments/${p.id}/refund`, {
        amount, reason: String(v.reason || '').trim()
      });
      if (res.status === 'succeeded') toast('Возврат оформлен', 'good');
      else if (res.status === 'failed') toast(res.error || 'Не удалось оформить возврат', 'bad');
      else toast(res.error ? 'Возврат создаётся. ' + res.error : 'Возврат создаётся в ЮKassa', '');
      m.close();
      onSaved();
    } catch (e) {
      toast(e.message, 'bad');
      saveBtn.disabled = false;
      onSaved();
    }
  };
}

function openConfirmRequest(req, onSaved) {
  const m = openModal({
    title: 'Подтвердить оплату',
    content: `
      <div class="kv"><span class="k">Ученик</span><span>${esc(req.student_name)}</span></div>
      <div class="kv"><span class="k">Заявка</span><span>${money(req.amount)} · ${esc(METHOD_LABELS[req.method] || req.method)}</span></div>
      ${req.tariff_name ? `<div class="kv"><span class="k">Новый абонемент</span><span>${esc(req.tariff_name)}${req.group_name ? ' · ' + esc(req.group_name) : ''}</span></div>` : ''}
      <div class="small muted" style="margin-bottom:12px">${req.tariff_name ? 'При подтверждении будет создан новый абонемент. Если по группе уже есть действующий, он начнётся после его окончания.' : ''}</div>
      <div class="form-row">
        ${field({ name: 'amount', label: 'Фактически поступило, ₽', type: 'number', min: 0, step: 50, value: req.amount })}
        ${field({ name: 'paid_on', label: 'Дата поступления', type: 'date', value: todayISO() })}
      </div>
      ${field({ name: 'method', label: 'Способ', type: 'select', value: req.method, options: [
        { value: 'cash', label: 'Наличные' }, { value: 'card', label: 'Карта' }, { value: 'transfer', label: 'Перевод (СБП)' }, { value: 'online', label: 'Онлайн' }
      ] })}
      ${field({ name: 'comment', label: 'Комментарий', type: 'textarea', rows: 2 })}`,
    footer: `${btn('Отмена', 'close')}${btn('Подтвердить', 'save', 'btn-primary')}`
  });
  const r = m.root;
  r.querySelector('[data-act="close"]').onclick = () => m.close();
  r.querySelector('[data-act="save"]').onclick = async () => {
    const v = formValues(r);
    try {
      await api.post(`/api/admin/requests/${req.id}/confirm`, {
        amount: Number(v.amount), method: v.method, paid_on: v.paid_on, comment: v.comment || ''
      });
      toast(req.tariff_name ? 'Оплата подтверждена, абонемент оформлен' : 'Оплата подтверждена, абонемент обновлён', 'good');
      m.close();
      onSaved();
    } catch (e) { toast(e.message, 'bad'); }
  };
}

/* ================= зарплаты ================= */
export async function SalaryPage(root) {
  const month = new Date().toISOString().slice(0, 7);
  root.innerHTML = head('Зарплаты сотрудников', 'Преподаватели и администраторы: начисления по ставкам и выплаты', exportLink('salary', { month }))
    + `<div class="card tight" style="margin-bottom:14px"><div class="chips">
        ${field({ name: 'month', label: 'Месяц', type: 'month', value: month })}
        <div style="align-self:end;margin-bottom:14px"><button class="btn" data-act="reload" type="button">Показать</button></div>
      </div></div><div id="sal-box"><div class="empty">Загрузка…</div></div>`;

  const load = async () => {
    const box = root.querySelector('#sal-box');
    const m = root.querySelector('input[name="month"]').value || month;
    try {
      const data = await api.get(`/api/admin/salary?month=${m}`);
      box.innerHTML = `
        <div class="grid grid-3" style="margin-bottom:14px">
          <div class="stat accent"><div class="label">Начислено за месяц</div><div class="value">${money(data.totals.accrued)}</div></div>
          <div class="stat"><div class="label">Выплачено</div><div class="value">${money(data.totals.paid)}</div></div>
          <div class="stat ${Number(data.totals.balance) > 0 ? 'bad' : 'good'}"><div class="label">Осталось выплатить</div><div class="value">${money(data.totals.balance)}</div></div>
        </div>
        ${table([
          { label: 'Сотрудник' }, { label: 'Тип оплаты' }, { label: 'Занятий', num: true }, { label: 'База платежей', num: true },
          { label: 'Начислено', num: true }, { label: 'Выплачено', num: true }, { label: 'Остаток', num: true }, { label: '', num: true }
        ], data.rows, (r) => `<tr>
          <td><b>${esc(r.trainer_name)}</b><div class="small muted">${r.kind === 'admin' ? 'Администратор' : 'Преподаватель'} · ${esc(PAY_TYPE_LABELS[r.pay_type] || '')}${r.pay_type === 'fixed' ? '' : ' · ' + r.pay_value + (r.pay_type === 'percent' ? '%' : ' ₽')}</div></td>
          <td class="small">${esc(PAY_TYPE_LABELS[r.pay_type] || '')}</td>
          <td class="num">${r.kind === 'admin' ? '—' : r.lessons_done}</td>
          <td class="num">${money(r.payments_base)}</td>
          <td class="num strong">${money(r.accrued)}</td>
          <td class="num">${money(r.paid)}</td>
          <td class="num ${Number(r.balance) > 0 ? 'strong' : ''}">${money(r.balance)}</td>
          <td class="num"><button class="btn btn-sm" data-pay="${r.trainer_id}" data-name="${esc(r.trainer_name)}" data-kind="${esc(r.kind)}" data-amount="${Math.max(0, r.balance)}" type="button">Выплатить</button></td>
        </tr>`, 'Нет данных')}`;

      box.querySelectorAll('[data-pay]').forEach((b) => {
        b.onclick = () => openSalaryPayout({
          trainerId: Number(b.dataset.pay), name: b.dataset.name, kind: b.dataset.kind,
          amount: Number(b.dataset.amount), month: m, onSaved: load
        });
      });
    } catch (e) { box.innerHTML = `${errorNotice(e)}`; }
  };

  root.querySelector('[data-act="reload"]').onclick = load;
  await load();
}

function openSalaryPayout({ trainerId, name, kind, amount, month, onSaved }) {
  const roleLabel = kind === 'admin' ? 'администратора' : 'преподавателя';
  const m = openModal({
    title: `Выплата · ${name}`,
    content: `
      <div class="form-row">
        ${field({ name: 'amount', label: 'Сумма, ₽', type: 'number', min: 1, step: 50, value: amount })}
        ${field({ name: 'spent_on', label: 'Дата', type: 'date', value: todayISO() })}
      </div>
      ${field({ name: 'comment', label: 'Комментарий', value: `Зарплата за ${month}` })}
      <div class="small muted">Выплата попадёт в расходы по статье «Зарплата».</div>`,
    footer: `${btn('Отмена', 'close')}${btn('Выплатить', 'save', 'btn-primary')}`
  });
  const r = m.root;
  r.querySelector('[data-act="close"]').onclick = () => m.close();
  r.querySelector('[data-act="save"]').onclick = async () => {
    const v = formValues(r);
    try {
      await api.post('/api/admin/res/expenses', {
        category: 'salary',
        title: `Зарплата ${roleLabel} · ${name}`,
        amount: Number(v.amount),
        spent_on: v.spent_on,
        trainer_id: trainerId,
        comment: v.comment || ''
      });
      toast('Выплата записана', 'good');
      m.close();
      onSaved();
    } catch (e) { toast(e.message, 'bad'); }
  };
}

/* ================= расходы ================= */
export async function ExpensesPage(root) {
  const from = isoDate(new Date(new Date().getFullYear(), new Date().getMonth(), 1));
  const to = todayISO();
  root.innerHTML = head('Расходы', 'Аренда, оборудование, ремонт, реклама и зарплаты',
    `${exportLink('expenses', { from, to })}${btn('+ Расход', 'add', 'btn-primary')}`)
    + `<div class="card tight" style="margin-bottom:14px"><div class="chips">
        ${field({ name: 'from', label: 'С даты', type: 'date', value: from })}
        ${field({ name: 'to', label: 'По дату', type: 'date', value: to })}
        <div style="align-self:end;margin-bottom:14px"><button class="btn" data-act="reload" type="button">Показать</button></div>
      </div></div><div id="exp-box"><div class="empty">Загрузка…</div></div>`;

  const load = async () => {
    const f = root.querySelector('input[name="from"]').value;
    const t = root.querySelector('input[name="to"]').value;
    const box = root.querySelector('#exp-box');
    try {
      const rows = await api.get(`/api/admin/res/expenses?from=${f}&to=${t}`);
      const total = sumOf(rows, 'amount');
      const byCat = {};
      rows.forEach((r) => {
        const prev = byCat[r.category];
        byCat[r.category] = (isHidden(total) || isHidden(prev)) ? '•••' : (prev || 0) + Number(r.amount);
      });
      box.innerHTML = `
        <div class="grid grid-auto" style="margin-bottom:14px">
          <div class="stat bad"><div class="label">Всего расходов</div><div class="value">${money(total)}</div></div>
          ${Object.entries(byCat).map(([cat, sum]) => `<div class="stat"><div class="label">${esc(EXPENSE_LABELS[cat] || cat)}</div><div class="value">${money(sum)}</div></div>`).join('')}
        </div>
        ${rows.length === 0 ? emptyState('Расходов за период нет') : `
        <div class="table-wrap"><table>
          <thead><tr><th>Дата</th><th>Статья</th><th>Название</th><th>Объект</th><th class="num">Сумма</th><th></th></tr></thead>
          <tbody>${rows.map((r) => `<tr>
            <td class="nowrap">${esc(fmtDate(r.spent_on))}</td>
            <td><span class="badge">${esc(EXPENSE_LABELS[r.category] || r.category)}</span></td>
            <td>${esc(r.title)}${r.comment ? `<div class="small muted">${esc(r.comment)}</div>` : ''}</td>
            <td class="small">${esc(r.location_name || r.trainer_name || '—')}</td>
            <td class="num strong">${money(r.amount)}</td>
            <td class="num"><button class="btn btn-sm btn-danger" data-del="${r.id}" type="button">Удалить</button></td>
          </tr>`).join('')}</tbody>
        </table></div>`}`;

      box.querySelectorAll('[data-del]').forEach((b) => {
        b.onclick = async () => {
          if (!(await confirmBox('Удалить расход?'))) return;
          try { await api.del(`/api/admin/res/expenses/${b.dataset.del}`); toast('Удалено', 'good'); load(); }
          catch (e) { toast(e.message, 'bad'); }
        };
      });
    } catch (e) { box.innerHTML = `${errorNotice(e)}`; }
  };

  root.querySelector('[data-act="reload"]').onclick = load;
  root.querySelector('[data-act="add"]').onclick = () => {
    const m = openModal({
      title: 'Новый расход',
      content: `
        ${field({ name: 'category', label: 'Статья', type: 'select', options: Object.entries(EXPENSE_LABELS).map(([v, l]) => ({ value: v, label: l })) })}
        ${field({ name: 'title', label: 'Название', required: true, placeholder: 'Аренда зала, палочки, ремонт…' })}
        <div class="form-row">
          ${field({ name: 'amount', label: 'Сумма, ₽', type: 'number', min: 1, step: 100 })}
          ${field({ name: 'spent_on', label: 'Дата', type: 'date', value: todayISO() })}
        </div>
        <div class="form-row">
          ${field({ name: 'location_id', label: 'Площадка', type: 'select', options: [{ value: '', label: '—' }, ...locationOptions()] })}
          ${field({ name: 'trainer_id', label: 'Преподаватель (для зарплаты)', type: 'select', options: [{ value: '', label: '—' }, ...trainerOptions()] })}
        </div>
        ${field({ name: 'comment', label: 'Комментарий', type: 'textarea', rows: 2 })}`,
      footer: `${btn('Отмена', 'close')}${btn('Сохранить', 'save', 'btn-primary')}`
    });
    const r = m.root;
    r.querySelector('[data-act="close"]').onclick = () => m.close();
    r.querySelector('[data-act="save"]').onclick = async () => {
      const v = formValues(r);
      if (!v.title.trim()) return toast('Укажите название', 'bad');
      try {
        await api.post('/api/admin/res/expenses', {
          category: v.category, title: v.title, amount: Number(v.amount) || 0,
          spent_on: v.spent_on, location_id: v.location_id ? Number(v.location_id) : null,
          trainer_id: v.trainer_id ? Number(v.trainer_id) : null, comment: v.comment || ''
        });
        toast('Расход добавлен', 'good');
        m.close();
        load();
      } catch (e) { toast(e.message, 'bad'); }
    };
  };
  await load();
}

/* ================= счета ================= */
export async function InvoicesPage(root) {
  const load = async () => {
    const rows = (await api.get('/api/admin/res/invoices')).filter((r) => !r.subscription_id);
    const open = rows.filter((r) => r.status === 'open');
    const openSum = sumOf(open, 'amount');

    root.innerHTML = head('Счета и начисления', 'Дополнительные начисления: форма, репетиции, индивидуальные занятия',
      btn('+ Счёт', 'add', 'btn-primary'))
      + `<div class="grid grid-3" style="margin-bottom:14px">
          <div class="stat ${openSum > 0 ? 'bad' : 'good'}"><div class="label">К оплате по счетам</div><div class="value">${money(openSum)}</div></div>
          <div class="stat"><div class="label">Открытых счетов</div><div class="value">${open.length}</div></div>
          <div class="stat"><div class="label">Всего счетов</div><div class="value">${rows.length}</div></div>
        </div>`
      + table([
        { label: 'Ученик' }, { label: 'Назначение' }, { label: 'Оплатить до' }, { label: 'Сумма', num: true }, { label: 'Статус' }, { label: '', num: true }
      ], rows, (r) => `<tr data-id="${r.id}">
        <td><b>${esc(r.student_name)}</b><div class="small muted">${esc(r.student_phone || '')}</div></td>
        <td>${esc(r.title)}${r.comment ? `<div class="small muted">${esc(r.comment)}</div>` : ''}</td>
        <td class="nowrap">${esc(fmtDate(r.due_on))}</td>
        <td class="num strong">${money(r.amount)}</td>
        <td>${r.status === 'paid' ? '<span class="badge good">Оплачен</span>'
          : r.status === 'cancelled' ? '<span class="badge">Отменён</span>'
          : '<span class="badge warn">К оплате</span>'}</td>
        <td><div class="row-actions">
          ${r.status === 'open' ? `<button class="btn btn-sm btn-good" data-pay="${r.id}" type="button">Оплатить</button>
            <button class="btn btn-sm" data-cancel="${r.id}" type="button">Отменить</button>` : ''}
          ${r.status === 'cancelled' ? `<button class="btn btn-sm" data-restore="${r.id}" type="button">Вернуть</button>` : ''}
          <button class="btn btn-sm btn-danger" data-del="${r.id}" type="button">Удалить</button>
        </div></td>
      </tr>`, 'Счетов нет');

    root.querySelector('[data-act="add"]').onclick = () => {
      const m = openModal({
        title: 'Новый счёт',
        content: `
          ${field({ name: 'student_id', label: 'Ученик', type: 'select', required: true, options: [{ value: '', label: '— выберите —' }, ...studentOptions()] })}
          ${field({ name: 'title', label: 'Назначение', required: true, placeholder: 'Форма школы, репетиция, индивидуальное занятие' })}
          <div class="form-row">
            ${field({ name: 'amount', label: 'Сумма, ₽', type: 'number', min: 1, step: 50 })}
            ${field({ name: 'due_on', label: 'Оплатить до', type: 'date', value: isoDate(new Date(Date.now() + 7 * 864e5)) })}
          </div>
          ${field({ name: 'comment', label: 'Комментарий', type: 'textarea', rows: 2 })}`,
        footer: `${btn('Отмена', 'close')}${btn('Создать', 'save', 'btn-primary')}`
      });
      const mr = m.root;
      mr.querySelector('[data-act="close"]').onclick = () => m.close();
      mr.querySelector('[data-act="save"]').onclick = async () => {
        const v = formValues(mr);
        if (!v.student_id) return toast('Выберите ученика', 'bad');
        if (!v.title.trim()) return toast('Укажите назначение', 'bad');
        try {
          await api.post('/api/admin/res/invoices', {
            student_id: Number(v.student_id), title: v.title, amount: Number(v.amount) || 0,
            due_on: v.due_on, status: 'open', comment: v.comment || ''
          });
          toast('Счёт создан', 'good');
          m.close();
          load();
        } catch (e) { toast(e.message, 'bad'); }
      };
    };

    root.querySelectorAll('[data-pay]').forEach((b) => {
      const r = rows.find((x) => Number(x.id) === Number(b.dataset.pay));
      b.onclick = () => openPaymentForm({
        studentId: Number(r.student_id), amount: Number(r.amount), invoiceId: Number(r.id),
        onSaved: load
      });
    });
    root.querySelectorAll('[data-cancel]').forEach((b) => {
      b.onclick = async () => {
        if (!(await confirmBox('Отменить счёт? Он останется в истории.'))) return;
        try { await api.put(`/api/admin/res/invoices/${b.dataset.cancel}`, { status: 'cancelled' }); toast('Счёт отменён'); load(); }
        catch (e) { toast(e.message, 'bad'); }
      };
    });
    root.querySelectorAll('[data-restore]').forEach((b) => {
      b.onclick = async () => {
        try { await api.put(`/api/admin/res/invoices/${b.dataset.restore}`, { status: 'open' }); toast('Счёт снова активен', 'good'); load(); }
        catch (e) { toast(e.message, 'bad'); }
      };
    });
    root.querySelectorAll('[data-del]').forEach((b) => {
      b.onclick = async () => {
        if (!(await confirmBox('Удалить счёт?'))) return;
        try { await api.del(`/api/admin/res/invoices/${b.dataset.del}`); toast('Удалено', 'good'); load(); }
        catch (e) { toast(e.message, 'bad'); }
      };
    });
  };
  await load();
}

/* ================= объявления ================= */
export async function AnnouncementsPage(root) {
  const load = async () => {
    const rows = await api.get('/api/admin/res/announcements');
    root.innerHTML = head('Объявления', 'Новости и важная информация для учеников, родителей и преподавателей',
      btn('+ Объявление', 'add', 'btn-primary'))
      + (rows.length === 0 ? emptyState('Объявлений нет') : rows.map((a) => `
        <div class="card" style="margin-bottom:12px">
          <div class="card-head">
            <div><h3>${esc(a.title)} ${a.pinned ? '<span class="badge accent">важное</span>' : ''}</h3>
              <div class="small muted">${esc(AUDIENCE_LABELS[a.audience] || a.audience)}${a.location_name ? ' · ' + esc(a.location_name) : ''}${a.group_name ? ' · ' + esc(a.group_name) : ''} · ${esc(fmtDate(a.created_at))}</div></div>
            <div class="row-actions more">
              <button class="btn btn-sm" data-edit="${a.id}" type="button">Изменить</button>
              <button class="btn btn-sm btn-danger" data-del="${a.id}" type="button">Удалить</button>
            </div>
          </div>
          <div class="small" style="white-space:pre-line;color:#c9c8d2">${esc(a.body)}</div>
        </div>`).join(''));

    root.querySelector('[data-act="add"]').onclick = () => openAnnouncementForm(null, load);
    root.querySelectorAll('[data-edit]').forEach((b) => {
      b.onclick = () => openAnnouncementForm(rows.find((x) => Number(x.id) === Number(b.dataset.edit)), load);
    });
    root.querySelectorAll('[data-del]').forEach((b) => {
      b.onclick = async () => {
        if (!(await confirmBox('Удалить объявление?'))) return;
        try { await api.del(`/api/admin/res/announcements/${b.dataset.del}`); toast('Удалено', 'good'); load(); }
        catch (e) { toast(e.message, 'bad'); }
      };
    });
  };
  await load();
}

function openAnnouncementForm(row, onSaved) {
  const m = openModal({
    title: row ? 'Изменить объявление' : 'Новое объявление',
    wide: true,
    content: `
      ${field({ name: 'title', label: 'Заголовок', required: true, value: row?.title || '' })}
      ${field({ name: 'body', label: 'Текст', type: 'textarea', rows: 5, value: row?.body || '' })}
      <div class="form-row">
        ${field({ name: 'audience', label: 'Кому', type: 'select', value: row?.audience || 'all',
          options: Object.entries(AUDIENCE_LABELS).map(([v, l]) => ({ value: v, label: l })) })}
        ${field({ name: 'group_id', label: 'Группа (если «Группа»)', type: 'select', value: row?.group_id || '',
          options: [{ value: '', label: '—' }, ...groupOptions()] })}
      </div>
      ${field({ name: 'location_id', label: 'Площадка', type: 'select', value: row?.location_id || '',
        options: [{ value: '', label: isOwner() ? 'Вся школа' : '— выберите площадку —' }, ...locationOptions()] })}
      ${field({ name: 'pinned', label: 'Закрепить как важное', type: 'checkbox', checked: row ? Number(row.pinned) === 1 : false })}`,
    footer: `${btn('Отмена', 'close')}${btn('Сохранить', 'save', 'btn-primary')}`
  });
  const r = m.root;
  r.querySelector('[data-act="close"]').onclick = () => m.close();
  r.querySelector('[data-act="save"]').onclick = async () => {
    const v = formValues(r);
    const payload = {
      title: v.title, body: v.body, audience: v.audience,
      group_id: v.group_id ? Number(v.group_id) : null,
      location_id: v.location_id ? Number(v.location_id) : null,
      pinned: v.pinned ? 1 : 0
    };
    try {
      if (row) await api.put(`/api/admin/res/announcements/${row.id}`, payload);
      else await api.post('/api/admin/res/announcements', payload);
      toast('Сохранено', 'good');
      m.close();
      onSaved();
    } catch (e) { toast(e.message, 'bad'); }
  };
}

/* ================= форс-мажор ================= */
export async function ClosuresPage(root) {
  const load = async () => {
    const rows = await api.get('/api/admin/closures');
    const active = rows.filter((r) => r.status === 'active');
    const activeHtml = active.length === 0 ? '' : `
      <div class="section-title">Текущие приостановки</div>
      ${active.map((a) => `<div class="notice bad" style="margin-bottom:10px">
        <b>${esc(a.location_name || 'Вся школа')}</b> — занятия приостановлены с ${esc(fmtDate(a.starts_on))}.
        <div style="margin-top:4px">Причина: ${esc(a.reason)}</div>
        <div style="margin-top:4px">Отменено будущих занятий: <b>${a.lessons_cancelled}</b>. Сроки абонементов учеников этой площадки будут пересчитаны после возобновления. Объявление опубликовано для всех пользователей.</div>
        <button class="btn btn-primary" data-resume="${a.id}" type="button" style="margin-top:10px">Возобновить занятия</button>
      </div>`).join('')}`;
    const form = `<p class="small muted">Пауза действует только на выбранной площадке: её будущие занятия блокируются, абонементы её учеников пересчитываются после возобновления. Прошедшие занятия останутся отменёнными, будущие вернутся в расписание.</p>
      ${field({ name: 'location_id', label: 'Площадка', type: 'select', required: true, options: [{ value: '', label: '— выберите площадку —' }, ...locationOptions()] })}
      ${field({ name: 'reason', label: 'Причина', type: 'textarea', rows: 3, required: true, placeholder: 'Например: карантин, авария в здании, погодные условия' })}
      <button class="btn btn-primary" data-act="start" type="button">Приостановить занятия</button>`;

    const completed = rows.filter((r) => r.status !== 'active');
    const actions = (rows.length > 0 ? '<a class="btn" href="/api/admin/closures/export" download>Экспорт CSV</a>' : '')
      + (completed.length > 0 ? `<button class="btn btn-danger" data-act="clear-history" type="button">Очистить историю</button>` : '');
    root.innerHTML = head('Форс-мажор', 'Пауза занятий по площадкам, пересчёт абонементов и оповещение всех пользователей', actions)
      + `<div class="card" style="margin-bottom:18px">
          <div class="card-head"><h3>${active.length > 0 ? 'Приостановить ещё одну площадку' : 'Новая приостановка'}</h3></div>
          ${activeHtml}
          <div ${active.length > 0 ? 'style="margin-top:18px"' : ''}>${form}</div>
        </div>`
      + `<div class="section-title">История приостановок</div>
        ${table([
          { label: 'Площадка' }, { label: 'Начало' }, { label: 'Возобновлено' }, { label: 'Причина' }, { label: 'Отменено занятий', num: true },
          { label: 'Абонементов', num: true }, { label: 'Сдвиг', num: true }, { label: 'Статус' }
        ], rows, (r) => `<tr>
          <td class="small">${esc(r.location_name || 'Вся школа')}</td>
          <td class="nowrap">${esc(fmtDate(r.starts_on))}</td>
          <td class="nowrap">${r.ends_on ? esc(fmtDate(r.ends_on)) : '—'}</td>
          <td class="small">${esc(r.reason)}</td>
          <td class="num">${r.lessons_cancelled}</td>
          <td class="num">${r.subscriptions_extended}</td>
          <td class="num">${Number(r.days_shifted) || 0} дн.</td>
          <td>${r.status === 'active' ? '<span class="badge bad">Приостановлено</span>' : '<span class="badge good">Возобновлено</span>'}</td>
        </tr>`, 'Приостановок ещё не было')}`;

    const startBtn = root.querySelector('[data-act="start"]');
    if (startBtn) startBtn.onclick = async () => {
      const v = formValues(root);
      if (!v.location_id) return toast('Выберите площадку', 'bad');
      if (!String(v.reason || '').trim()) return toast('Укажите причину', 'bad');
      const locationId = Number(v.location_id);
      const locationName = root.querySelector('select[name="location_id"] option:checked')?.textContent?.trim() || '';
      const ok = await confirmBox(`Приостановить занятия на площадке «${locationName}»? Все будущие занятия этой площадки будут заблокированы.`);
      if (!ok) return;
      try {
        const res = await api.post('/api/admin/closures', { location_id: locationId, reason: v.reason });
        toast(`Занятия на площадке «${res.location_name}» приостановлены. Заблокировано занятий: ${res.lessons_cancelled}`, 'good');
        await load();
      } catch (e) { toast(e.message, 'bad'); }
    };

    const clearHistoryBtn = root.querySelector('[data-act="clear-history"]');
    if (clearHistoryBtn) clearHistoryBtn.onclick = async () => {
      if (!(await confirmBox(`Удалить ${completed.length} завершённых записей истории приостановок? Активные приостановки останутся.`, {
        title: 'Очистка истории', okText: 'Очистить'
      }))) return;
      try {
        const res = await api.del('/api/admin/closures/history');
        toast(`Удалено записей: ${res.deleted}`, 'good');
        await load();
      } catch (e) { toast(e.message, 'bad'); }
    };

    root.querySelectorAll('[data-resume]').forEach((resumeBtn) => {
      resumeBtn.onclick = async () => {
        const row = active.find((a) => String(a.id) === resumeBtn.dataset.resume);
        if (!row) return;
        const where = row.location_name ? ` на площадке «${row.location_name}»` : '';
        if (!(await confirmBox(`Возобновить занятия${where}? Прошедшие занятия останутся отменёнными, будущие откроются, абонементы будут продлены.`))) return;
        try {
          const res = await api.post(`/api/admin/closures/${row.id}/resume`);
          toast(`Занятия возобновлены. Абонементы продлены на ${res.days_shifted} дн.`, 'good');
          await load();
        } catch (e) { toast(e.message, 'bad'); }
      };
    });
  };

  await load();
}

/* ================= настройки ================= */
export async function SettingsPage(root) {
  const s = await api.get('/api/admin/settings');
  const excelFrom = isoDate(new Date(new Date().getFullYear(), new Date().getMonth(), 1));
  const excelTo = todayISO();
  root.innerHTML = head('Настройки школы', 'Название, контакты и правила оплаты')
    + `<div class="grid grid-2" style="align-items:start">
        <div class="card">
          <div class="card-head"><h3>Основное</h3></div>
          ${field({ name: 'school_name', label: 'Название школы', value: s.school_name || '' })}
          ${field({ name: 'school_tagline', label: 'Подзаголовок', value: s.school_tagline || '' })}
          <div class="form-row">
            ${field({ name: 'phone', label: 'Телефон', value: s.phone || '' })}
            ${field({ name: 'site', label: 'Сайт', value: s.site || '' })}
          </div>
          ${field({ name: 'payment_details', label: 'Реквизиты для оплаты (видят ученики и родители)', type: 'textarea', rows: 5, value: s.payment_details || '' })}
          ${field({ name: 'sbp_payment_url', label: 'Ссылка для оплаты по СБП', value: s.sbp_payment_url || '', placeholder: 'https://...', hint: 'Кнопка «Оплатить онлайн по СБП» в кабинете ученика и родителя. Если оставить поле пустым, используется стандартная ссылка школы.' })}
          <div class="section-title">Онлайн-оплата через ЮKassa</div>
          <label class="check"><input type="checkbox" name="online_payments_enabled" ${s.online_payments_enabled === '1' ? 'checked' : ''}> Включить онлайн-оплату в кабинете ученика и родителя</label>
          <label class="check"><input type="checkbox" name="online_reminders_enabled" ${s.online_reminders_enabled === '1' ? 'checked' : ''}> Напоминать о долге со ссылкой на онлайн-оплату</label>
          ${field({ name: 'online_reminder_days', label: 'Напоминать о долге не чаще, чем раз в N дней', type: 'number', min: 1, max: 60, value: s.online_reminder_days || 5, hint: 'Напоминание уходит семье ученика с долгом. Если ссылку не получить, семья получит просьбу оплатить в кабинете.' })}
          <label class="check"><input type="checkbox" name="online_autopay_enabled" ${s.online_autopay_enabled === '1' ? 'checked' : ''}> Разрешить автоплатежи и сохранение карт</label>
          <div class="form-hint" style="margin:-8px 0 12px">Ученик или родитель отмечает «Запомнить карту» при онлайн-оплате. Потом он включает автоплатёж по абонементу: раз в день школа списывает долг с карты.</div>
          <label class="check"><input type="checkbox" name="yookassa_receipt_enabled" ${s.yookassa_receipt_enabled === '1' ? 'checked' : ''}> Отправлять чеки 54-ФЗ</label>
          <div class="form-hint" style="margin:-8px 0 12px">Нужна включённая фискализация в кабинете ЮKassa. В чеке: услуга «Оплата обучения», полный расчёт. Email или телефон для чека ученик или родитель укажет в форме оплаты.</div>
          ${field({ name: 'yookassa_vat_code', label: 'Ставка НДС в чеке', type: 'select', value: s.yookassa_vat_code || '1', options: [
            { value: '1', label: 'Без НДС' },
            { value: '2', label: 'НДС 0%' },
            { value: '3', label: 'НДС 10%' },
            { value: '4', label: 'НДС 20%' },
            { value: '5', label: 'НДС 10/110 (расчётная)' },
            { value: '6', label: 'НДС 20/120 (расчётная)' },
            { value: '7', label: 'НДС 5%' },
            { value: '8', label: 'НДС 7%' },
            { value: '9', label: 'НДС 5/105 (расчётная)' },
            { value: '10', label: 'НДС 7/107 (расчётная)' },
            { value: '11', label: 'НДС 22%' },
            { value: '12', label: 'НДС 22/122 (расчётная)' }
          ], hint: 'Выберите ставку из своего налогового режима. Если не уверены, оставьте «Без НДС» и уточните у бухгалтера.' })}
          <div class="form-row">
            ${field({ name: 'yookassa_shop_id', label: 'shopId магазина ЮKassa', value: s.yookassa_shop_id || '', placeholder: 'например, 123456' })}
            ${field({ name: 'yookassa_secret_key', label: 'Секретный ключ ЮKassa', type: 'password', value: '', placeholder: s.yookassa_secret_set === '1' ? 'сохранён — оставьте пустым' : 'live_… или test_…' })}
          </div>
          ${field({ name: 'online_payments_return_url', label: 'Адрес возврата после оплаты (необязательно)', value: s.online_payments_return_url || '', placeholder: location.origin + '/#/me-payments', hint: 'Куда вернуть ученика после оплаты. Если поле пустое, используется адрес, по которому открыт кабинет.' })}
          <div class="form-hint" style="margin:-4px 0 12px">Ключ хранится только на сервере и не показывается. Адрес для уведомлений (webhook) в кабинете ЮKassa: <span class="mono" style="overflow-wrap:anywhere">${esc(location.origin)}/api/payments/yookassa/webhook</span>, события payment.succeeded и payment.canceled. Если сервер не доступен из интернета, оплату можно подтвердить кнопкой «Проверить оплату» в кабинете.</div>
          ${field({ name: 'subscription_warning_days', label: 'За сколько дней предупреждать об окончании абонемента', type: 'number', min: 1, value: s.subscription_warning_days || 7 })}
          <div class="section-title">Оповещения о состоянии ПК</div>
          <div class="form-row">
            ${field({ name: 'alert_disk_free_gb', label: 'Мало места на диске, ГБ', type: 'number', min: 1, value: s.alert_disk_free_gb || 5, hint: 'Уведомление, когда свободно меньше' })}
            ${field({ name: 'alert_memory_percent', label: 'Загрузка памяти, %', type: 'number', min: 50, max: 100, value: s.alert_memory_percent || 90 })}
          </div>
          <div class="form-row">
            ${field({ name: 'alert_cpu_percent', label: 'Загрузка процессора, %', type: 'number', min: 50, max: 100, value: s.alert_cpu_percent || 90 })}
            ${field({ name: 'backup_alert_hours', label: 'Копия не создана дольше, ч', type: 'number', min: 1, value: s.backup_alert_hours || 36 })}
          </div>
          <div class="form-hint" style="margin:-4px 0 12px">Проверка идёт каждые 10 минут; повторные уведомления за день не дублируются. Состояние всегда видно в разделе «Мониторинг».</div>
          <div class="section-title">Приватность (152-ФЗ)</div>
          ${field({ name: 'privacy_screenshot_days', label: 'Хранить скриншоты обращений, дней', type: 'number', min: 1, max: 3650, value: s.privacy_screenshot_days || 180, hint: 'Старые скриншоты удаляются автоматически; текст обращений и ответы остаются' })}
          <div class="section-title">Фото и видео учеников</div>
          <div class="form-row">
            ${field({ name: 'media_max_files', label: 'Файлов на ученика', type: 'number', min: 0, value: s.media_max_files ?? 50, hint: '0 — без ограничения' })}
            ${field({ name: 'media_max_mb', label: 'Объём на ученика, МБ', type: 'number', min: 0, value: s.media_max_mb ?? 500, hint: '0 — без ограничения' })}
          </div>
          <span class="small muted">Выгрузка персональных данных и обезличивание — в карточке пользователя.</span>
          <label class="check"><input type="checkbox" name="absent_deducts_lesson" ${s.absent_deducts_lesson === '1' ? 'checked' : ''}> Списывать занятие за прогул без предупреждения</label>
          <div class="section-title">Подтверждение посещений</div>
          <label class="check"><input type="checkbox" name="attendance_confirm_enabled" ${s.attendance_confirm_enabled !== '0' ? 'checked' : ''}> Ученик и родитель могут подтверждать посещение прошедших занятий</label>
          <div class="form-hint" style="margin:-4px 0 12px">Если выключить, блок подтверждения в кабинете и напоминания о нём пропадут у учеников и родителей.</div>
          <div class="section-title">Пароли</div>
          <label class="check"><input type="checkbox" name="force_password_change" ${s.force_password_change !== '0' ? 'checked' : ''}> Требовать смену пароля при входе</label>
          <div class="form-hint" style="margin:-4px 0 12px">Пароль, выданный администратором или массовым сбросом, ученик должен будет заменить своим при первом входе. Если выключить, ученик сможет работать с выданным паролем.</div>
          <div class="section-title">Автоматическая скидка</div>
          <label class="check"><input type="checkbox" name="auto_discount_enabled" ${s.auto_discount_enabled !== '0' ? 'checked' : ''}> Включить автоматическую скидку при продлении</label>
          <div class="form-row">
            ${field({ name: 'auto_discount_percent', label: 'Размер скидки, %', type: 'number', min: 1, max: 100, value: s.auto_discount_percent || 5 })}
            ${field({ name: 'auto_discount_min_paid', label: 'Оплаченных абонементов для скидки', type: 'number', min: 1, value: s.auto_discount_min_paid || 2 })}
          </div>
          <div class="form-row">
            ${field({ name: 'auto_discount_window_days', label: 'Период истории, дней', type: 'number', min: 1, value: s.auto_discount_window_days || 180 })}
            ${field({ name: 'auto_discount_grace_days', label: 'Льготный срок продления, дней', type: 'number', min: 0, value: s.auto_discount_grace_days ?? 7 })}
          </div>
          <div class="form-hint" style="margin:-4px 0 12px">Скидка применяется к новому абонементу, если предыдущий полностью оплачен и новый начинается не позже льготного срока после его окончания.</div>
          <div style="display:flex;gap:8px;flex-wrap:wrap">
            <button class="btn btn-primary" data-act="save" type="button">Сохранить настройки</button>
            <button class="btn" data-act="defaults" type="button">Вернуть по умолчанию</button>
          </div>
        </div>
        <div class="card">
          <div class="card-head"><h3>Обслуживание</h3></div>
          <p class="small muted">База данных хранится на этом компьютере. Делайте резервную копию перед крупными изменениями и переносите её на флешку или в облако.</p>
          <div style="display:flex;flex-direction:column;gap:8px">
            <a class="btn" href="/api/admin/backup">Скачать базу</a>
            <label class="btn" style="display:inline-flex;align-items:center;justify-content:center;cursor:pointer">
              Восстановить с ПК
              <input id="db-upload" type="file" accept=".db,application/octet-stream,application/x-sqlite3" style="display:none">
            </label>
            ${exportLink('students', {}, 'Экспорт учеников в CSV')}
            ${exportLink('payments', {}, 'Экспорт всех платежей в CSV')}
            ${exportLink('attendance', {}, 'Экспорт посещений в CSV')}
          </div>
          <div class="section-title">Автоматические копии</div>
          <p class="small muted">Ежедневные проверенные копии базы вместе с фото и видео. Скачайте нужную версию или восстановите базу — текущая база перед этим сохранится автоматически. При восстановлении фото и видео из копии заменят текущие файлы; если в копии архива нет, файлы не меняются.</p>
          <div id="backup-status"></div>
          <div style="margin:8px 0 12px;display:flex;gap:8px;flex-wrap:wrap">
            <button class="btn btn-sm" data-act="backup-now" type="button">Создать копию сейчас</button>
            <button class="btn btn-sm" data-act="privacy-cleanup" type="button">Очистить старые скриншоты</button>
          </div>
          <div id="backup-list"><div class="empty">Загрузка…</div></div>
          <div id="restore-note"></div>
          <div class="section-title">Экспорт в Excel</div>
          <div class="form-row">
            ${field({ name: 'excel_from', label: 'С даты', type: 'date', value: excelFrom })}
            ${field({ name: 'excel_to', label: 'По дату', type: 'date', value: excelTo })}
          </div>
          <div style="display:flex;flex-direction:column;gap:8px">
            <a class="btn btn-primary" id="finance-xlsx" href="/api/admin/export/finance.xlsx" download>Финансовый отчёт в Excel</a>
            <a class="btn" href="/api/admin/export/database.xlsx" download>Сводный отчёт по школе в Excel</a>
          </div>
          <p class="small muted">Финансовый отчёт содержит доходы, расходы, зарплаты, долги и разбивку по месяцам. Сводный отчёт объединяет финансы, учеников, преподавателей, администраторов и группы в читаемые таблицы.</p>
          <div class="section-title">Доступ с телефонов</div>
          <p class="small muted">Откройте адрес компьютера в Wi-Fi сети (показан в окне сервера, например http://192.168.0.10:5080) и выберите «Добавить на главный экран» — приложение появится как иконка на iPhone или Android.</p>
          <div class="section-title">Демо-данные</div>
          <p class="small muted">В базе есть демонстрационные ученики и занятия. Для чистой базы остановите сервер, удалите файл <span class="mono">db/triada.db</span> и запустите приложение с переменной <span class="mono">TRIADA_SEED=none</span>.</p>
        </div>
      </div>`;

  const financeLink = root.querySelector('#finance-xlsx');
  const syncFinanceLink = () => {
    const f = root.querySelector('input[name="excel_from"]').value;
    const t = root.querySelector('input[name="excel_to"]').value;
    financeLink.href = '/api/admin/export/finance.xlsx?' + new URLSearchParams({ from: f, to: t });
  };
  root.querySelectorAll('input[name="excel_from"], input[name="excel_to"]').forEach((el) => {
    el.addEventListener('change', syncFinanceLink);
  });
  syncFinanceLink();

  await loadBackupList(root);

  root.querySelector('[data-act="backup-now"]').onclick = async () => {
    const btn = root.querySelector('[data-act="backup-now"]');
    btn.disabled = true;
    try {
      const r = await api.post('/api/admin/backups/run');
      if (r.ok) toast(`Копия создана${r.external_file ? ' и скопирована наружу' : ''}`, 'good');
      else toast(r.error || 'Копия не создана', 'bad');
      await loadBackupList(root);
    } catch (e) { toast(e.message, 'bad'); }
    btn.disabled = false;
  };

  root.querySelector('[data-act="privacy-cleanup"]').onclick = async () => {
    if (!(await confirmBox('Удалить скриншоты обращений старше срока хранения? Тексты обращений и ответы останутся.', {
      title: 'Очистка скриншотов', okText: 'Очистить'
    }))) return;
    try {
      const res = await api.post('/api/admin/privacy/cleanup');
      toast(res.removed ? `Удалено файлов: ${res.removed}` : 'Старых скриншотов нет', 'good');
    } catch (e) { toast(e.message, 'bad'); }
  };

  const upload = root.querySelector('#db-upload');
  if (upload) upload.onchange = async () => {
    const file = upload.files && upload.files[0];
    if (!file) return;
    if (!file.name.toLowerCase().endsWith('.db')) {
      upload.value = '';
      return toast('Выберите файл базы данных с расширением .db', 'bad');
    }
    if (!(await confirmBox(`Восстановить базу из файла ${file.name}? Все текущие данные будут заменены. Текущая база сохранится автоматически, сервер перезапустится.`, {
      title: 'Восстановление с компьютера', okText: 'Загрузить и восстановить'
    }))) { upload.value = ''; return; }
    const formData = new FormData();
    formData.append('file', file);
    try {
      await api.postForm('/api/admin/backups/upload', formData);
      toast('Файл проверен. Сервер перезапускается…', 'good');
      waitForServerReload();
    } catch (e) {
      upload.value = '';
      toast(e.message, 'bad');
    }
  };

  root.querySelector('[data-act="defaults"]').onclick = async () => {
    if (!(await confirmBox('Вернуть название, контакты, реквизиты и правила оплаты к значениям по умолчанию? Остальные настройки не изменятся.', {
      title: 'Восстановление настроек', okText: 'Вернуть по умолчанию'
    }))) return;
    try {
      await api.post('/api/admin/settings/defaults');
      toast('Основные настройки восстановлены', 'good');
      await loadMeta();
      await SettingsPage(root);
    } catch (e) { toast(e.message, 'bad'); }
  };

  root.querySelector('[data-act="save"]').onclick = async () => {
    const v = formValues(root);
    try {
      const payload = {
        school_name: v.school_name,
        school_tagline: v.school_tagline,
        phone: v.phone,
        site: v.site,
        payment_details: v.payment_details,
        sbp_payment_url: v.sbp_payment_url,
        online_payments_enabled: v.online_payments_enabled ? '1' : '0',
        online_reminders_enabled: v.online_reminders_enabled ? '1' : '0',
        online_reminder_days: String(v.online_reminder_days || 5),
        online_autopay_enabled: v.online_autopay_enabled ? '1' : '0',
        yookassa_receipt_enabled: v.yookassa_receipt_enabled ? '1' : '0',
        yookassa_vat_code: String(v.yookassa_vat_code || '1'),
        yookassa_shop_id: v.yookassa_shop_id || '',
        online_payments_return_url: v.online_payments_return_url || '',
        subscription_warning_days: String(v.subscription_warning_days || 7),
        absent_deducts_lesson: v.absent_deducts_lesson ? '1' : '0',
        attendance_confirm_enabled: v.attendance_confirm_enabled ? '1' : '0',
        force_password_change: v.force_password_change ? '1' : '0',
        auto_discount_enabled: v.auto_discount_enabled ? '1' : '0',
        auto_discount_percent: String(v.auto_discount_percent || 5),
        auto_discount_min_paid: String(v.auto_discount_min_paid || 2),
        auto_discount_window_days: String(v.auto_discount_window_days || 180),
        auto_discount_grace_days: String(v.auto_discount_grace_days ?? 7),
        alert_disk_free_gb: String(v.alert_disk_free_gb || 5),
        alert_memory_percent: String(v.alert_memory_percent || 90),
        alert_cpu_percent: String(v.alert_cpu_percent || 90),
        backup_alert_hours: String(v.backup_alert_hours || 36),
        privacy_screenshot_days: String(v.privacy_screenshot_days || 180),
        media_max_files: String(v.media_max_files === '' || v.media_max_files == null ? 50 : v.media_max_files),
        media_max_mb: String(v.media_max_mb === '' || v.media_max_mb == null ? 500 : v.media_max_mb)
      };
      // секретный ключ отправляем, только когда владелец ввёл новый
      if (String(v.yookassa_secret_key || '').trim()) payload.yookassa_secret_key = String(v.yookassa_secret_key).trim();
      await api.post('/api/admin/settings', payload);
      toast('Настройки сохранены', 'good');
      await loadMeta();
    } catch (e) { toast(e.message, 'bad'); }
  };
}

/* ================= отчёт владельца ================= */
export async function ReportPage(root) {
  const now = new Date();
  const month = `${now.getFullYear()}-${String(now.getMonth() + 1).padStart(2, '0')}`;
  root.innerHTML = head('Отчёт за месяц', 'Доход, долги, заморозки, абонементы и заполняемость групп')
    + `<div class="card tight" style="margin-bottom:14px;max-width:260px">
         ${field({ name: 'month', label: 'Месяц', type: 'month', value: month })}
       </div>
       <div id="report-box"><div class="empty">Загрузка…</div></div>`;
  const input = root.querySelector('input[name="month"]');
  const load = async () => {
    const box = root.querySelector('#report-box');
    try {
      const d = await api.get(`/api/admin/report?month=${encodeURIComponent(input.value || month)}`);
      box.innerHTML = `
        <div class="grid grid-4" style="margin-bottom:16px">
          <div class="stat"><div class="label">Доход за месяц</div><div class="value">${money(d.income)}</div><div class="hint">Расходы: ${money(d.expenses)}</div></div>
          <div class="stat ${Number(d.profit) >= 0 ? 'good' : 'bad'}"><div class="label">Прибыль</div><div class="value">${money(d.profit)}</div></div>
          <div class="stat bad"><div class="label">Долги</div><div class="value">${money(d.debt_total)}</div><div class="hint">${Number(d.debtors_count)} ${plural(Number(d.debtors_count), ['должник', 'должника', 'должников'])}</div></div>
          <div class="stat"><div class="label">Дни заморозок</div><div class="value">${Number(d.freeze_days) || 0}</div><div class="hint">${Number(d.freeze_count) || 0} ${plural(Number(d.freeze_count) || 0, ['заморозка', 'заморозки', 'заморозок'])} начато в месяце</div></div>
        </div>
        <div class="grid grid-3" style="margin-bottom:16px">
          <div class="stat"><div class="label">Активные абонементы</div><div class="value">${Number(d.active_subscriptions) || 0}</div></div>
          <div class="stat"><div class="label">Замороженные</div><div class="value">${Number(d.frozen_subscriptions) || 0}</div></div>
          <div class="stat"><div class="label">Продано за месяц</div><div class="value">${Number(d.sold_subscriptions) || 0}</div></div>
        </div>
        <div class="card" style="margin-bottom:16px">
          <div class="card-head"><h3>Выручка по тарифам</h3></div>
          ${(d.revenue_by_tariff || []).length === 0 ? emptyState('За месяц оплат по абонементам нет') : `<div class="table-wrap"><table>
            <thead><tr><th>Тариф</th><th class="num">Выручка</th></tr></thead>
            <tbody>${d.revenue_by_tariff.map((r) => `<tr>
              <td><b>${esc(r.tariff_name)}</b></td>
              <td class="num strong">${money(r.revenue)}</td>
            </tr>`).join('')}</tbody>
          </table></div>`}
        </div>
        <div class="card">
          <div class="card-head"><h3>Заполняемость групп</h3><span class="badge">${Number(d.students_total) || 0} из ${Number(d.capacity_total) || 0} мест · ${Number(d.fill_percent) || 0}%</span></div>
          ${(d.groups || []).length === 0 ? emptyState('Активных групп нет') : `<div class="table-wrap"><table>
            <thead><tr><th>Группа</th><th class="num">Ученики</th><th class="num">Мест</th><th class="num">Свободно</th><th>Заполнено</th></tr></thead>
            <tbody>${d.groups.map((g) => `<tr>
              <td><b>${esc(g.name)}</b><div class="small muted">${esc(g.direction_name || '')}${g.location_name ? ' · ' + esc(g.location_name) : ''}</div></td>
              <td class="num">${Number(g.students) || 0}</td>
              <td class="num">${Number(g.capacity) || 0}</td>
              <td class="num">${Number(g.free_seats) || 0}</td>
              <td style="min-width:140px"><div class="progress"><i style="width:${Math.min(100, Math.max(0, Number(g.fill_percent) || 0))}%"></i></div><div class="small muted">${Number(g.fill_percent) || 0}%</div></td>
            </tr>`).join('')}</tbody>
          </table></div>`}
        </div>`;
    } catch (e) { box.innerHTML = errorNotice(e); }
  };
  input.addEventListener('change', load);
  await load();
}

async function loadBackupList(root) {
  const box = root.querySelector('#backup-list');
  if (!box) return;
  try {
    const d = await api.get('/api/admin/backups');
    const items = d.items || [];
    const statusBox = root.querySelector('#backup-status');
    if (statusBox) {
      const external = d.external_dir
        ? `<div class="small" style="margin-top:4px">Внешняя копия: ${d.external_at ? `${esc(fmtDateTime(d.external_at))}${d.external_encrypted ? ' · зашифрована' : ' · без шифрования'}` : 'ещё не создавалась'}</div>`
          + (d.external_file ? `<a class="btn btn-sm" style="margin-top:6px" href="/api/admin/backups/external/download?name=${encodeURIComponent(d.external_file)}" download>Скачать внешнюю копию</a>` : '')
          + (d.external_error ? `<div class="small" style="color:#ff9c9c">${esc(d.external_error)}</div>` : '')
        : '<div class="small muted" style="margin-top:4px">Внешняя папка не настроена (TRIADA_BACKUP_EXTERNAL_DIR)</div>';
      statusBox.innerHTML = (d.alert
        ? `<div class="notice bad" style="margin-bottom:8px">${esc(d.alert)}</div>`
        : '<div class="notice good" style="margin-bottom:8px">Копии создаются и проверяются</div>') + external;
    }
    if (!items.length) {
      box.innerHTML = '<div class="empty">Автоматических копий пока нет</div>';
      return;
    }
    const formatSize = (n) => n >= 1024 * 1024
      ? (n / 1024 / 1024).toFixed(1) + ' МБ'
      : Math.max(1, Math.round(n / 1024)) + ' КБ';
    box.innerHTML = items.map((i) => `
      <div style="display:flex;gap:10px;align-items:center;justify-content:space-between;padding:8px 0;border-bottom:1px solid var(--border)">
        <div style="min-width:0">
          <div class="mono small" style="overflow-wrap:anywhere">${esc(i.name)}</div>
          <div class="small muted">${esc(fmtDateTime(i.created_at))} · ${formatSize(Number(i.size_bytes) || 0)}${i.has_media ? ' · фото и видео ' + formatSize(Number(i.media_size_bytes) || 0) : ' · без фото и видео'}</div>
        </div>
        <div style="display:flex;gap:6px;flex-shrink:0">
          <a class="btn btn-sm" href="/api/admin/backups/download?name=${encodeURIComponent(i.name)}" download>Скачать</a>
          ${i.has_media ? `<a class="btn btn-sm" href="/api/admin/backups/download-media?name=${encodeURIComponent(i.name)}" download>Фото и видео</a>` : ''}
          <button class="btn btn-sm" data-backup="${esc(i.name)}" type="button">Восстановить</button>
        </div>
      </div>`).join('');

    box.querySelectorAll('[data-backup]').forEach((b) => {
      b.onclick = async () => {
        const name = b.dataset.backup;
        const item = items.find((x) => x.name === name);
        const hasMedia = !!(item && item.has_media);
        if (!(await confirmBox(
          `Восстановить базу из копии ${name}? Все данные, внесённые после неё, будут заменены.${hasMedia ? ' Фото и видео из копии заменят текущие.' : ''} Текущая база сохранится автоматически, сервер перезапустится.`,
          { title: 'Восстановление базы', okText: 'Восстановить и перезапустить' }))) return;
        b.disabled = true;
        try {
          const res = await api.post('/api/admin/backups/restore', { name });
          const note = root.querySelector('#restore-note');
          if (note) note.innerHTML = `<div class="notice" style="margin-top:10px">Копия ${esc(name)} выбрана. Сервер перезапускается…</div>`;
          toast('Восстановление запущено. Сервер перезапускается…', 'good');
          waitForServerReload();
        } catch (e) {
          b.disabled = false;
          toast(e.message, 'bad');
        }
      };
    });
  } catch (e) {
    box.innerHTML = errorNotice(e, 'Не удалось загрузить список копий');
  }
}

function waitForServerReload() {
  let tries = 0;
  setTimeout(function poll() {
    tries += 1;
    fetch('/api/health', { cache: 'no-store' })
      .then((r) => { if (r.ok) location.reload(); else throw new Error(); })
      .catch(() => { if (tries < 60) setTimeout(poll, 2000); });
  }, 3000);
}

/* ================= журнал ================= */
export async function AuditPage(root) {
  const rows = await api.get('/api/admin/audit');
  const actions = {
    login: 'Вход', logout: 'Выход', create: 'Создание', update: 'Изменение', delete: 'Удаление',
    payment: 'Платёж', payment_delete: 'Удаление платежа', payment_update: 'Изменение платежа',
    attendance: 'Посещения', lesson_update: 'Изменение занятия', user_create: 'Новый пользователь',
    user_update: 'Изменение пользователя', user_delete: 'Удаление пользователя',
    password_reset: 'Сброс пароля', password_change: 'Смена пароля', settings_update: 'Настройки',
    subscription_create: 'Новый абонемент', subscription_update: 'Абонемент', subscription_delete: 'Удаление абонемента',
    request_confirm: 'Заявка подтверждена', request_reject: 'Заявка отклонена', payment_request: 'Заявка на оплату',
    lessons_generate: 'Генерация расписания', profile_update: 'Профиль',
    closure_start: 'Приостановка занятий', closure_resume: 'Возобновление занятий',
    closure_auto_resume: 'Автовозобновление занятий', closure_history_clear: 'Очистка истории форс-мажора',
    settings_restore: 'Восстановление настроек',
    waitlist_add: 'Лист ожидания', waitlist_update: 'Лист ожидания', waitlist_delete: 'Лист ожидания',
    trial_add: 'Пробное занятие', trial_update: 'Пробное занятие', trial_delete: 'Пробное занятие',
    excel_import: 'Импорт из Excel',
    backup_create: 'Резервная копия', backup_restore: 'Восстановление базы',
    update_install: 'Установка обновления', update_rollback: 'Откат обновления',
    update_cancel: 'Снятие зависшего задания'
  };
  root.innerHTML = head('Журнал действий', 'Кто и что менял в системе')
    + table([{ label: 'Когда' }, { label: 'Кто' }, { label: 'Действие' }, { label: 'Объект' }, { label: 'Детали' }],
      rows, (r) => `<tr>
        <td class="nowrap small">${esc(fmtDateTime(r.at))}</td>
        <td>${esc(r.user_name || '—')}</td>
        <td><span class="badge">${esc(actions[r.action] || r.action)}</span></td>
        <td class="small mono">${esc(r.entity || '')}${r.entity_id ? ' #' + r.entity_id : ''}</td>
        <td class="small muted">${esc(r.details || '')}</td>
      </tr>`, 'Журнал пуст');
}

/* ================= обновления сервера ================= */
/* ================= настройка сообщений ================= */
export async function MessagesPage(root) {
  let overview;
  let users;
  try {
    [overview, users] = await Promise.all([
      api.get('/api/admin/notifications/overview'),
      api.get('/api/admin/users')
    ]);
  } catch (e) {
    root.innerHTML = head('Настройка сообщений', 'Кому приходят уведомления и проверка отправки') + errorNotice(e);
    return;
  }

  const ROLE_ORDER = { owner: 0, admin: 1, developer: 2, trainer: 3, student: 4, parent: 5 };
  const people = users.filter((u) => u.active)
    .map((u) => ({ value: u.id, name: u.full_name || '', role: u.role }));
  // Жёсткий порядок: сначала по роли, потом по имени.
  const peopleSorted = people.slice().sort((a, b) => {
    const d = (ROLE_ORDER[a.role] ?? 9) - (ROLE_ORDER[b.role] ?? 9);
    if (d !== 0) return d;
    return a.name.localeCompare(b.name, 'ru', { sensitivity: 'base' });
  });
  const ROLE_NAMES = {
    owner: 'Владелец', admin: 'Администратор', developer: 'Разработчик',
    trainer: 'Преподаватель', student: 'Ученик', parent: 'Родитель'
  };
  const pushState = {
    sent: ['доставлено', 'good'], partial: ['частично', 'info'], failed: ['ошибка', 'bad'],
    nodevices: ['нет устройств', ''], queued: ['в очереди', '']
  };
  const quiet = overview.quiet || { from: 22, to: 8 };

  const matrix = overview.events.map((e) => `
    <div style="padding:8px 0;border-bottom:1px solid var(--border)">
      <div class="strong small">${esc(e.title)}</div>
      <div class="small muted">${esc(e.hint)}</div>
      <div style="display:flex;gap:14px;flex-wrap:wrap;margin-top:5px">
        ${(e.defaults || []).map((role) => `<label class="small" style="display:flex;gap:5px;align-items:center">
          <input type="checkbox" data-evt="${esc(e.key)}" value="${esc(role)}" ${e.enabled.includes(role) ? 'checked' : ''}>
          <span>${esc(ROLE_NAMES[role] || role)}</span></label>`).join('')}
      </div>
    </div>`).join('');

  const recipients = table([{ label: 'Роль' }, { label: 'Человек' }, { label: 'С устройствами' }],
    overview.roles.filter((r) => r.users > 0),
    (r) => `<tr>
      <td>${esc(ROLE_NAMES[r.role] || r.role)}</td>
      <td class="small">${r.users}</td>
      <td class="small">${r.ready}${r.ready < r.users ? ` <span class="muted">из ${r.users}</span>` : ''}</td>
    </tr>`);

  const recent = table([{ label: 'Сообщение' }, { label: 'Доставка' }, { label: '' }],
    overview.recent || [],
    (n) => {
      const [label, tone] = pushState[n.push_state] || ['—', ''];
      const canRetry = n.push_state === 'failed' || n.push_state === 'partial';
      return `<tr>
        <td class="small"><b>${esc(n.title)}</b>
          <div class="muted">${esc(n.user_name || '')} · ${esc(fmtDateTime(n.created_at))}</div>
          ${n.last_error ? `<div class="small muted">${esc(n.last_error)}</div>` : ''}</td>
        <td class="small"><span class="badge ${tone}">${esc(label)}</span>
          ${Number(n.deliveries) > 0 ? `<div class="muted">${n.delivered} из ${n.deliveries}${Number(n.shown) ? ` · показано ${n.shown}` : ''}${n.failed ? ` · ошибок ${n.failed}` : ''}</div>` : ''}</td>
        <td>${canRetry ? `<button class="btn btn-sm" data-resend="${n.id}" type="button">Повторить</button>` : ''}</td>
      </tr>`;
    }, 'Сообщений пока нет');

  root.innerHTML = head('Настройка сообщений', 'Кому приходят уведомления и проверка отправки')
    + `<div class="grid grid-2" style="align-items:start">
        <div class="card">
          <div class="card-head"><h3>Кому приходят уведомления</h3></div>
          <p class="small muted" style="margin-top:0">Отметьте события для каждой роли. Снятая галочка выключает событие для всей роли;
            отдельный человек может отключить его у себя в профиле.</p>
          ${matrix}
          <label class="small" style="display:flex;gap:8px;align-items:center;margin-top:12px">
            <input type="checkbox" data-act="notify-enabled" ${overview.enabled ? 'checked' : ''}>
            <span>Уведомления включены</span></label>
        </div>
        <div style="display:flex;flex-direction:column;gap:12px">
          <div class="card">
            <div class="card-head"><h3>Тихие часы</h3></div>
            <p class="small muted" style="margin-top:0">В это окно обычные сообщения не будят: они накопятся и придут одной сводкой
              после его окончания. Тревоги о диске, памяти и копиях приходят всегда.</p>
            <div class="form-row">
              ${field({ name: 'quiet_from', label: 'С часа', type: 'number', value: quiet.from })}
              ${field({ name: 'quiet_to', label: 'До часа', type: 'number', value: quiet.to })}
            </div>
            <button class="btn" data-act="save-quiet" type="button">Сохранить тихие часы</button>
          </div>
          <div class="card">
            <div class="card-head"><h3>Хранение уведомлений</h3></div>
            <p class="small muted" style="margin-top:0">Старые уведомления удаляются сами, когда их становится больше лимита.
              Новые записи остаются. Человек может очистить свои уведомления кнопкой на странице «Уведомления».</p>
            ${field({ name: 'keep', label: 'Хранить уведомлений у человека', type: 'number',
              value: overview.keep ?? 200, min: 0, hint: '0 — хранить все, без ограничения' })}
            <button class="btn" data-act="save-keep" type="button">Сохранить лимит</button>
          </div>
          <div class="card">
            <div class="card-head"><h3>Доставка</h3></div>
            <div class="kv"><span class="k">Устройств подключено</span><span>${overview.push.devices}</span></div>
            <div class="kv"><span class="k">Отправлено за сутки</span><span>${overview.push.sent24}</span></div>
            <div class="kv"><span class="k">Показано на устройствах</span><span>${overview.push.shown24 ?? 0}</span></div>
            <div class="kv"><span class="k">Ошибок за сутки</span><span>${overview.push.failed24}</span></div>
            <div class="kv"><span class="k">Ждут повтора</span><span>${overview.push.retry ?? 0}</span></div>
            <div class="kv"><span class="k">Ждут отправки</span><span>${overview.push.pending}</span></div>
            <label class="small" style="display:flex;gap:8px;align-items:center;margin-top:10px">
              <input type="checkbox" data-act="notify-generic" ${overview.generic ? 'checked' : ''}>
              <span>Без цифр в плашке: в push только «Новое уведомление»</span></label>
            <p class="small muted" style="margin:6px 0 0">Включите, если на экране блокировки не должно быть текста
              (сумм, имён). Само сообщение останется в кабинете.</p>
            ${overview.push.devices === 0
              ? '<div class="notice bad" style="margin-top:10px">Ни одно устройство не подключено к уведомлениям — push не уходит. Включите уведомления в «Пароль и профиль» на телефоне или ПК.</div>' : ''}
            <div class="section-title">Получатели</div>
            ${recipients}
          </div>
          <div class="card">
            <div class="card-head"><h3>Тестовое сообщение</h3></div>
            <div class="field" style="position:relative">
              <label>Кому</label>
              <input class="input" id="test-user-search" name="user_search" type="search" autocomplete="off"
                placeholder="Начните вводить имя или роль" aria-label="Поиск и выбор пользователя">
              <input type="hidden" name="user_id" value="">
              <div id="user-results" class="search-results" hidden
                style="position:absolute;left:0;right:0;top:100%;z-index:20;margin:4px 0 0;padding:6px;max-height:240px;overflow:auto;background:var(--surface);border:1px solid var(--border);border-radius:10px"></div>
              <div class="form-hint" id="user-count"></div>
            </div>
            ${field({ name: 'text', label: 'Текст сообщения', type: 'textarea', rows: 3, value: 'Проверка уведомлений ТриадА.' })}
            <button class="btn btn-primary" data-act="send" type="button">Отправить тестовое сообщение</button>
            <div id="msg-result" style="margin-top:10px"></div>
          </div>
        </div>
      </div>
      <div class="card" style="margin-top:12px">
        <div class="card-head"><h3>Последние сообщения</h3></div>
        ${recent}
      </div>`;

  // матрица «событие × роль»
  root.querySelectorAll('[data-evt]').forEach((cb) => {
    cb.onchange = async () => {
      const key = cb.dataset.evt;
      const roles = [...root.querySelectorAll(`[data-evt="${key}"]:checked`)].map((el) => el.value);
      try {
        await api.post('/api/admin/notifications/settings', { events: [{ key, roles }] });
        toast('Настройка сохранена', 'good');
      } catch (e) { cb.checked = !cb.checked; toast(e.message, 'bad'); }
    };
  });

  root.querySelector('[data-act="notify-generic"]').onchange = async (event) => {
    const cb = event.currentTarget;
    try {
      await api.post('/api/admin/notifications/settings', { generic: cb.checked });
      toast(cb.checked ? 'Плашки без текста включены' : 'Плашки с текстом включены', 'good');
    } catch (e) { cb.checked = !cb.checked; toast(e.message, 'bad'); }
  };

  root.querySelector('[data-act="notify-enabled"]').onchange = async (event) => {
    const cb = event.currentTarget;
    try {
      await api.post('/api/admin/notifications/settings', { enabled: cb.checked });
      toast(cb.checked ? 'Уведомления включены' : 'Уведомления выключены', 'good');
    } catch (e) { cb.checked = !cb.checked; toast(e.message, 'bad'); }
  };

  root.querySelector('[data-act="save-quiet"]').onclick = async () => {
    const v = formValues(root);
    try {
      await api.post('/api/admin/notifications/settings', {
        quiet_from: Number(v.quiet_from), quiet_to: Number(v.quiet_to)
      });
      toast('Тихие часы сохранены', 'good');
    } catch (e) { toast(e.message, 'bad'); }
  };

  root.querySelector('[data-act="save-keep"]').onclick = async () => {
    const v = formValues(root);
    const keep = Math.max(0, Math.min(3650, Number(v.keep) || 0));
    try {
      await api.post('/api/admin/notifications/settings', { keep });
      toast(keep > 0 ? `Храним последние ${keep} уведомлений` : 'Ограничение снято', 'good');
      await MessagesPage(root);
    } catch (e) { toast(e.message, 'bad'); }
  };

  root.querySelectorAll('[data-resend]').forEach((b) => {
    b.onclick = async () => {
      b.disabled = true;
      try {
        await api.post('/api/admin/notifications/resend', { id: Number(b.dataset.resend) });
        toast('Повторная отправка запущена', 'good');
        await MessagesPage(root);
      } catch (e) { toast(e.message, 'bad'); b.disabled = false; }
    };
  });

  // Единое поле: поиск и выбор человека. Список показывает найденных сразу при наборе.
  const userSearch = root.querySelector('#test-user-search');
  const userInput = root.querySelector('input[name="user_id"]');
  const userResults = root.querySelector('#user-results');
  const userCount = root.querySelector('#user-count');
  const labelOf = (p) => `${p.name} · ${roleLabel(p.role)}`;

  const showList = () => {
    const q = userSearch.value.trim().toLowerCase();
    const list = peopleSorted.filter((p) => !q
      || `${p.name} ${roleLabel(p.role)}`.toLowerCase().includes(q));
    userResults.hidden = false;
    userResults.innerHTML = list.length
      ? list.map((p, i) => `<button class="search-row" type="button" data-index="${i}">
          <span class="strong">${esc(p.name)}</span>
          <span class="small muted">${esc(roleLabel(p.role))}</span></button>`).join('')
      : '<div class="empty" style="padding:10px">Никого не найдено</div>';
    userResults.querySelectorAll('button').forEach((btn) => {
      btn.onmousedown = (e) => e.preventDefault();
      btn.onclick = () => {
        const p = list[Number(btn.dataset.index)];
        userInput.value = String(p.value);
        userSearch.value = labelOf(p);
        userResults.hidden = true;
        userCount.textContent = `Выбран: ${labelOf(p)}`;
      };
    });
    userCount.textContent = q ? `Найдено: ${list.length} из ${people.length}` : `Всего: ${people.length}`;
  };

  userSearch.oninput = () => { userInput.value = ''; showList(); };
  userSearch.onfocus = showList;
  userSearch.onblur = () => { userResults.hidden = true; };
  userSearch.onkeydown = (e) => {
    if (e.key === 'Escape') { userResults.hidden = true; return; }
    if (e.key !== 'Enter') return;
    e.preventDefault();
    const first = userResults.querySelector('button');
    if (first) first.click();
  };
  userCount.textContent = `Всего: ${people.length}. Введите имя или роль.`;

  const btnSend = root.querySelector('[data-act="send"]');
  btnSend.onclick = async () => {
    const v = formValues(root);
    if (!v.user_id) return toast('Выберите пользователя из списка', 'bad');
    const box = root.querySelector('#msg-result');
    btnSend.disabled = true;
    btnSend.textContent = 'Отправляем…';
    try {
      const res = await api.post('/api/admin/notifications/test', {
        user_id: Number(v.user_id), text: v.text
      });
      const where = '«Уведомления»';
      box.innerHTML = `<div class="notice">
        ${res.devices > 0
          ? `Сообщение для «${esc(res.name)}» добавлено в ${where} и уходит в push на устройств: ${res.devices}.`
          : `Сообщение для «${esc(res.name)}» добавлено в ${where}. Подключённых к push устройств нет — push не уйдёт, пока пользователь не включит уведомления в профиле.`}
      </div>`;
    } catch (e) {
      box.innerHTML = errorNotice(e, 'Не удалось отправить сообщение');
    }
    btnSend.disabled = false;
    btnSend.textContent = 'Отправить тестовое сообщение';
  };
}

export async function UpdatesPage(root) {
  let d;
  try {
    d = await api.get('/api/admin/update');
  } catch (e) {
    root.innerHTML = head('Обновления', 'Установка новой сборки сервера')
      + `${errorNotice(e)}`;
    return;
  }

  const size = (n) => {
    const v = Number(n) || 0;
    if (v >= 1024 * 1024 * 1024) return (v / 1024 / 1024 / 1024).toFixed(1) + ' ГБ';
    if (v >= 1024 * 1024) return Math.round(v / 1024 / 1024) + ' МБ';
    return Math.max(1, Math.round(v / 1024)) + ' КБ';
  };
  const shortHash = (h) => (h ? String(h).slice(0, 12).toLowerCase() : '—');
  const states = {
    installed: ['Установлено', 'good'],
    rolled_back: ['Откат выполнен', ''],
    auto_rolled_back: ['Откат автоматически', 'bad'],
    failed: ['Ошибка установки', 'bad'],
    ready: ['Готово к установке', 'good'],
    staged: ['Проверено', ''],
    empty: ['Нет пакета', '']
  };
  const badgeOf = (s) => {
    const [label, tone] = states[s] || ['—', ''];
    return `<span class="badge ${tone}">${esc(label)}</span>`;
  };

  const current = d.running || {};
  const items = d.items || [];
  const job = d.job;
  const jobKinds = { install: 'Установка', rollback: 'Откат' };
  const jobCard = !job ? '' : `<div class="card" style="margin-bottom:14px">
      <div class="card-head"><h3>Задание службе обновления</h3></div>
      <div class="small">${esc(jobKinds[job.kind] || job.kind)} · <span class="mono">${esc(job.stamp)}</span></div>
      <div class="small muted" style="margin-top:4px">
        Запрошено ${esc(job.requestedAt ? fmtDateTime(job.requestedAt) : '—')}
        ${job.requestedBy ? ' · ' + esc(job.requestedBy) : ''}
        · назад ${job.ageMinutes < 1 ? 'меньше минуты' : Math.round(job.ageMinutes) + ' мин'}
      </div>
      <div class="small muted" style="margin-top:4px">
        Версия задания: <b>${esc(job.targetVersion || '—')}</b>
        · работает сервер: <b>${esc(job.runningVersion || '—')}</b>
        · результат: ${job.hasResult ? esc(job.resultVersion || 'записан') : 'ещё не записан'}
      </div>
      <div style="margin-top:8px;display:flex;gap:10px;align-items:center;flex-wrap:wrap">
        ${job.canCancel
          ? `<button class="btn btn-sm" data-act="cancel-job" data-stamp="${esc(job.stamp)}" type="button">Снять задание</button>
             <span class="small muted">Сервер уже работает на этой версии — снимается только файл задания, пакет и копия остаются.</span>`
          : `<span class="small" style="color:#ffcf7a">Снять нельзя: ${esc(job.cancelReason || 'задание ещё выполняется')}.</span>`}
      </div>
    </div>`;

  const rows = items.map((i) => {
    const actions = [];
    if (i.hasPackage && i.state !== 'installed') {
      actions.push(`<button class="btn btn-sm btn-primary" data-install="${esc(i.stamp)}" type="button">Установить</button>`);
    }
    if (i.hasBackup) {
      actions.push(`<button class="btn btn-sm" data-rollback="${esc(i.stamp)}" type="button">Откатить</button>`);
    }
    actions.push(`<button class="btn btn-sm" data-delete="${esc(i.stamp)}" type="button">Удалить</button>`);
    const log = i.logTail
      ? `<details style="margin-top:6px"><summary class="small muted">Журнал установки</summary>
          <pre class="small mono" style="white-space:pre-wrap;max-height:220px;overflow:auto;margin:6px 0 0">${esc(i.logTail)}</pre></details>`
      : '';
    return `<div style="padding:10px 0;border-bottom:1px solid var(--border)">
      <div style="display:flex;gap:10px;justify-content:space-between;align-items:flex-start;flex-wrap:wrap">
        <div style="min-width:0">
          <div class="mono small" style="overflow-wrap:anywhere">${esc(i.stamp)}${i.version ? ` · версия ${esc(i.version)}` : ''}</div>
          <div class="small muted">${esc(i.createdAt ? fmtDateTime(i.createdAt) : '')} · пакет ${size(i.packageBytes)}${i.hasBackup ? ` · копия ${size(i.backupBytes)}` : ''}</div>
          <div style="margin-top:4px">${badgeOf(i.state)}</div>
          ${i.result && i.result.error ? `<div class="small" style="color:#ff9c9c;margin-top:4px">${esc(i.result.error)}</div>` : ''}
        </div>
        <div style="display:flex;gap:6px;flex-wrap:wrap">${actions.join('')}</div>
      </div>${log}</div>`;
  }).join('');

  root.innerHTML = head('Обновления', 'Новая сборка сервера с проверкой, резервной копией и откатом',
    `<button class="btn btn-primary" data-act="upload" type="button">Загрузить ZIP</button>
     <input id="update-file" type="file" accept=".zip,application/zip" style="display:none">`)
    + jobCard
    + `<div class="grid grid-2" style="align-items:start">
      <div class="card">
        <div class="card-head"><h3>Текущая сборка</h3></div>
        <div class="small muted">Версия</div>
        <div class="small" style="margin-bottom:8px">${esc(current.version || '—')}</div>
        <div class="small muted">Собрана</div>
        <div class="small" style="margin-bottom:8px">${esc(current.built_at || '—')}</div>
        <div class="small muted">SHA256 сборки</div>
        <div class="mono small" style="overflow-wrap:anywhere;margin-bottom:8px">${esc(shortHash(current.sha256))}</div>
        <div class="small muted">Папка сервера</div>
        <div class="mono small" style="overflow-wrap:anywhere;margin-bottom:8px">${esc(d.app_dir)}</div>
        <div class="small muted">Диск</div>
        <div class="small" style="margin-bottom:8px">свободно ${size(d.free_bytes)} из ${size(d.total_bytes)} · обновления занимают ${size(d.updates_bytes)}</div>
        <p class="small muted">Хранятся последние ${esc(d.keep)} завершённых обновления; каждое содержит копию кода и базы и может быть возвращено кнопкой «Откатить».</p>
      </div>
      <div class="card">
        <div class="card-head"><h3>Как обновлять</h3></div>
        <ol class="small muted" style="margin:0 0 10px 18px;padding:0">
          <li>Соберите сервер: <span class="mono">dotnet publish -c Release -r win-x64 --self-contained true</span>.</li>
          <li>Заархивируйте содержимое папки публикации в ZIP (допустима вложенная корневая папка).</li>
          <li>Загрузите ZIP: структура проверяется до установки, сервер не меняется.</li>
          <li>Нажмите «Установить»: проверяется свободное место, код и база сохраняются в копию, сервер перезапускается.</li>
        </ol>
        <p class="small muted">Если копирование файлов сорвётся или новая сборка не ответит на проверку здоровья, служба сама вернёт прежнюю сборку и базу из копии. Файлы данных школы из пакета не берутся никогда.</p>
      </div>
    </div>
    <div class="card" style="margin-top:14px">
      <div class="card-head"><h3>Пакеты и резервные копии</h3></div>
      ${items.length ? rows : '<div class="empty">Обновлений ещё не было</div>'}
    </div>`;

  await ReleaseServerCard(root);

  const fileInput = root.querySelector('#update-file');
  root.querySelector('[data-act="upload"]').onclick = () => fileInput.click();

  const cancelJob = root.querySelector('[data-act="cancel-job"]');
  if (cancelJob) {
    cancelJob.onclick = async () => {
      const stamp = cancelJob.dataset.stamp;
      if (!(await confirmBox(
        `Снять зависшее задание ${stamp}? Сервер уже работает на версии ${job.runningVersion}, поэтому менять файлы нечего: удалится только update-job.json. Пакет и резервная копия останутся на месте.`,
        { title: 'Снятие задания обновления', okText: 'Снять задание' }))) return;
      cancelJob.disabled = true;
      try {
        await api.post('/api/admin/update/cancel', { stamp, confirm: 'CANCEL' });
        toast('Зависшее задание снято, установка снова доступна', 'good');
        await UpdatesPage(root);
      } catch (e) {
        cancelJob.disabled = false;
        toast(e.message, 'bad');
      }
    };
  }

  fileInput.onchange = async () => {
    const file = fileInput.files && fileInput.files[0];
    if (!file) return;
    if (!file.name.toLowerCase().endsWith('.zip')) {
      fileInput.value = '';
      return toast('Нужен ZIP-пакет со сборкой', 'bad');
    }
    if (!(await confirmBox(`Загрузить пакет ${file.name} (${size(file.size)})? Он будет проверен, сервер не изменится.`, {
      title: 'Загрузка обновления', okText: 'Загрузить', danger: false
    }))) {
      fileInput.value = '';
      return;
    }
    const uploadBtn = root.querySelector('[data-act="upload"]');
    uploadBtn.disabled = true;
    uploadBtn.textContent = 'Загрузка…';
    try {
      const formData = new FormData();
      formData.append('file', file);
      const res = await api.postForm('/api/admin/update/upload', formData);
      toast(`Пакет проверен${res.version ? ' · версия ' + res.version : ''}`, 'good');
      await UpdatesPage(root);
    } catch (e) {
      uploadBtn.disabled = false;
      uploadBtn.textContent = 'Загрузить ZIP';
      fileInput.value = '';
      toast(e.message, 'bad');
    }
  };

  root.querySelectorAll('[data-install]').forEach((b) => {
    b.onclick = async () => {
      const stamp = b.dataset.install;
      if (!(await confirmBox(
        'Установить эту сборку? Сервер остановится на несколько секунд. Сначала будут сохранены резервные копии кода и базы, при сбое запуска прежняя версия вернётся автоматически.',
        { title: 'Установка обновления', okText: 'Установить' }))) return;
      b.disabled = true;
      try {
        await api.post('/api/admin/update/install', { stamp, confirm: 'UPDATE' });
        toast('Установка началась, сервер перезапускается…', 'good');
        waitForServerReload();
      } catch (e) {
        b.disabled = false;
        toast(e.message, 'bad');
      }
    };
  });

  root.querySelectorAll('[data-rollback]').forEach((b) => {
    b.onclick = async () => {
      const stamp = b.dataset.rollback;
      if (!(await confirmBox(
        `Вернуть сборку и базу из копии ${stamp}? Данные, внесённые после этой копии, будут заменены. Сервер перезапустится.`,
        { title: 'Откат обновления', okText: 'Откатить' }))) return;
      b.disabled = true;
      try {
        await api.post('/api/admin/update/rollback', { stamp, confirm: 'ROLLBACK' });
        toast('Откат запущен, сервер перезапускается…', 'good');
        waitForServerReload();
      } catch (e) {
        b.disabled = false;
        toast(e.message, 'bad');
      }
    };
  });

  root.querySelectorAll('[data-delete]').forEach((b) => {
    b.onclick = async () => {
      const stamp = b.dataset.delete;
      if (!(await confirmBox(
        `Удалить пакет и резервную копию ${stamp}? После этого откатиться к этой версии будет нельзя.`,
        { title: 'Удаление обновления', okText: 'Удалить' }))) return;
      b.disabled = true;
      try {
        await api.post('/api/admin/update/delete', { stamp, confirm: 'DELETE' });
        toast('Пакет удалён', 'good');
        await UpdatesPage(root);
      } catch (e) {
        b.disabled = false;
        toast(e.message, 'bad');
      }
    };
  });
}

// Сервер обновлений: удалённые серверы Триады проверяют фид и ставят сборки.
// Настройки и результаты проверки хранятся на сервере (release-settings.json).
async function ReleaseServerCard(root) {
  let data = null;
  try {
    data = await api.get('/api/admin/releases');
  } catch {
    return;
  }

  const s = data.settings || {};
  const items = data.items || [];
  const results = {
    update_available: ['есть новая версия', 'good'],
    up_to_date: ['обновлений нет', ''],
    check_failed: ['проверка не удалась', 'bad'],
    install_failed: ['ошибка установки', 'bad'],
    installing: ['устанавливается…', 'good']
  };
  const [stateLabel, stateTone] = results[s.last_result] || ['проверка ещё не выполнялась', ''];

  const rows = items.length
    ? items.map((r) => {
      const canInstall = r.version === data.latest && r.version !== data.current_version;
      return `<div style="padding:10px 0;border-bottom:1px solid var(--border)">
        <div style="display:flex;gap:10px;justify-content:space-between;align-items:flex-start;flex-wrap:wrap">
          <div style="min-width:0">
            <div><b>Версия ${esc(r.version)}</b> <span class="small muted">${esc(r.released_at || '')}</span></div>
            <pre class="small" style="white-space:pre-wrap;margin:6px 0 0;font:inherit">${esc(r.notes || 'Изменения не указаны')}</pre>
          </div>
          ${canInstall ? `<button class="btn btn-sm btn-primary" data-rel-install="${esc(r.version)}" type="button">Установить</button>` : ''}
        </div>
      </div>`;
    }).join('')
    : '<div class="empty">Список пуст — проверьте адрес и ключ доступа.</div>';

  const card = document.createElement('div');
  card.className = 'card';
  card.style.marginTop = '14px';
  card.innerHTML = `
    <div class="card-head"><h3>Обновления с сервера обновлений</h3></div>
    <p class="small muted">Сервер проверяет ленту релизов и скачивает пакеты по https. Пакет принимается
      только при совпадении SHA256 из ленты, затем идёт обычная установка с резервной копией и откатом.</p>
    <div class="grid grid-2" style="gap:10px">
      <label class="small">Адреса ленты (по одному в строке)
        <textarea class="input" id="rel-feed" rows="3"
          placeholder="https://p1.tail300d9b.ts.net/releases/feed.json&#10;http://127.0.0.1:5081/releases/feed.json">${esc(s.feed_urls || s.feed_url || '')}</textarea></label>
      <label class="small">Ключ доступа
        <input class="input" id="rel-token" type="text" value="${esc(s.token || '')}"
          placeholder="ключ с сервера обновлений"></label>
    </div>
    <div style="display:flex;gap:16px;flex-wrap:wrap;align-items:center;margin:10px 0">
      <label class="small"><input type="checkbox" id="rel-auto" ${s.auto_check ? 'checked' : ''}> Проверять автоматически</label>
      <label class="small"><input type="checkbox" id="rel-install" ${s.auto_install ? 'checked' : ''}> Устанавливать автоматически</label>
      <label class="small">каждые <input class="input" id="rel-hours" type="number" min="1" max="168"
        value="${Number(s.check_hours) || 6}" style="width:70px;display:inline-block"> ч</label>
    </div>
    <div style="display:flex;gap:8px;flex-wrap:wrap">
      <button class="btn btn-primary" id="rel-save" type="button">Сохранить</button>
      <button class="btn" id="rel-check" type="button">Проверить обновления</button>
    </div>
    <div class="small" style="margin-top:10px">
      Текущая версия: <b>${esc(data.current_version || '—')}</b> ·
      <span class="badge ${stateTone}">${esc(stateLabel)}</span>
      ${s.available_version ? ` · на сервере обновлений: <b>${esc(s.available_version)}</b>` : ''}
      ${s.last_checked_at ? ` · проверено ${esc(fmtDateTime(s.last_checked_at))}` : ''}
      ${s.last_error ? `<div style="color:#ff9c9c;margin-top:4px">${esc(s.last_error)}</div>` : ''}
    </div>
    <div style="margin-top:8px">${rows}</div>
    <details style="margin-top:12px">
      <summary class="small muted">Полный список изменений по всем релизам</summary>
      <pre class="small mono" style="white-space:pre-wrap;max-height:340px;overflow:auto;margin:8px 0 0">${esc(data.changelog || 'Пока пусто')}</pre>
    </details>`;
  root.appendChild(card);

  const save = card.querySelector('#rel-save');
  save.onclick = async () => {
    save.disabled = true;
    try {
      await api.post('/api/admin/releases/settings', {
        feed_urls: card.querySelector('#rel-feed').value.trim(),
        token: card.querySelector('#rel-token').value.trim(),
        auto_check: card.querySelector('#rel-auto').checked,
        auto_install: card.querySelector('#rel-install').checked,
        check_hours: Number(card.querySelector('#rel-hours').value) || 6
      });
      toast('Настройки сервера обновлений сохранены', 'good');
      await UpdatesPage(root);
    } catch (e) {
      save.disabled = false;
      toast(e.message, 'bad');
    }
  };

  const check = card.querySelector('#rel-check');
  check.onclick = async () => {
    check.disabled = true;
    check.textContent = 'Проверка…';
    try {
      const res = await api.post('/api/admin/releases/check', {});
      if (!res.ok) toast(res.error || 'Проверка не удалась', 'bad');
      else if (res.update_available) toast('Доступна версия ' + res.latest, 'good');
      else toast('Обновлений нет', 'good');
      await UpdatesPage(root);
    } catch (e) {
      check.disabled = false;
      check.textContent = 'Проверить обновления';
      toast(e.message, 'bad');
    }
  };

  card.querySelectorAll('[data-rel-install]').forEach((b) => {
    b.onclick = async () => {
      const version = b.dataset.relInstall;
      if (!(await confirmBox(
        `Скачать версию ${version} с сервера обновлений и установить? Сервер ненадолго остановится. ` +
        'Пакет будет проверен по SHA256, код и база сохранены в резервную копию, при сбое прежняя версия вернётся автоматически.',
        { title: 'Установка с сервера обновлений', okText: 'Установить' }))) return;
      b.disabled = true;
      try {
        await api.post('/api/admin/releases/install', { version, confirm: 'UPDATE' });
        toast('Установка началась, сервер перезапускается…', 'good');
        waitForServerReload();
      } catch (e) {
        b.disabled = false;
        toast(e.message, 'bad');
      }
    };
  });
}
