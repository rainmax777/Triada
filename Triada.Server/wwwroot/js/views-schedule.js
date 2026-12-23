import { api } from './api.js';
import { state, groupOptions, trainerOptions, locationOptions } from './store.js';
import { openStudentCard } from './views-search.js';
import {
  esc, money, fmtDate, fmtTime, fmtDateFull, fmtDateTime, isoDate, todayISO, Calendar, openModal, confirmBox,
  field, formValues, toast, table, lessonStatusBadge, emptyState, plural, ATT_LABELS, errorNotice,
  listToolbar, bindListToolbar, scrollToDay, daysTodayFirst, bindActivate, openSectionModal,
  actionButton, bindAction
} from './ui.js';

const ATT_ORDER = ['present', 'late', 'absent', 'excused'];
const RSVP_LABELS = { will: 'Буду', no: 'Не буду', late: 'Возможно опоздаю', sick: 'Болею' };
const trainerIds = (row) => String(row?.trainer_ids || row?.trainer_id || '')
  .split(',').map((x) => x.trim()).filter(Boolean);
const trainerNames = (row) => row?.trainer_names || row?.trainer_name || '';
const trainerNameById = (id) => (state.meta?.trainers || [])
  .find((t) => Number(t.id) === Number(id))?.full_name || '';

// Расхождение: ученик подтвердил «не был», а преподаватель поставил «был» или «опоздал».
const isConflict = (attendance, confirmStatus) =>
  confirmStatus === 'no' && (attendance === 'present' || attendance === 'late');

// Строка занятия — одна и та же в списке месяца и в выбранном дне.
const lessonRowHtml = (l, { next = false } = {}) => {
  const people = Number(l.students_count) || 0;
  const cancelled = l.status === 'cancelled';
  return `<div class="lesson-row${next ? ' next' : ''}" data-open="${l.id}" role="button" tabindex="0"
      aria-label="${esc(l.group_name || 'Занятие')}, ${esc(fmtTime(l.starts_at))}">
  <div class="lesson-time">${esc(fmtTime(l.starts_at))}<small>${l.duration_min} мин</small></div>
  <div class="lesson-main">
    <div class="nm">${esc(l.group_name || 'Занятие')} ${lessonStatusBadge(l.status)}${next ? ' <span class="badge accent">следующее</span>' : ''}</div>
    <div class="meta">${esc(trainerNames(l))}${l.location_name ? ' · ' + esc(l.location_name) : ''}${l.topic ? ' · ' + esc(l.topic) : ''}</div>
    ${cancelled && l.notice ? `<div class="meta">Причина: ${esc(l.notice)}</div>` : ''}
  </div>
  <div class="lesson-side">
    ${Number(l.confirm_mismatch) > 0 ? `<span class="badge bad">расхождение: ${Number(l.confirm_mismatch)}</span>` : ''}
    <span class="badge ${Number(l.marked_count) > 0 ? 'good' : ''}">${Number(l.marked_count) > 0 ? 'отмечено' : 'нет отметок'}</span>
    <span class="badge">${people} уч.</span>
    ${cancelled ? '' : `<span class="badge info">${Number(l.rsvp_count) || 0} записались</span>`}
  </div>
</div>`;
};

// Липкий заголовок дня и прокрутка к нему: отступы считаем по реальной высоте
// шапки и панели месяца, а не по числу в стилях.
function syncListOffsets(box) {
  const top = (document.querySelector('.topbar')?.offsetHeight || 0) + 1;
  const barHeight = box.querySelector('.list-toolbar')?.offsetHeight || 0;
  box.style.setProperty('--day-top', `${top + barHeight}px`);
}

/* ================= календарь ================= */
export function TrainerCalendarPage(root) {
  return calendarPage(root, 'trainer');
}

export function OwnerCalendarPage(root) {
  return calendarPage(root, 'owner');
}

// Администратор видит расписание всей школы, но не создаёт и не меняет занятия.
export function AdminCalendarPage(root) {
  return calendarPage(root, 'admin');
}

async function calendarPage(root, mode) {
  const isOwnerMode = mode === 'owner';
  const isAdminMode = mode === 'admin';
  let filters = { trainerId: '', groupId: '' };
  let selectedDay = todayISO();
  let rows = [];
  // «Только будущие» скрывает прошедшие дни; выбор запоминается в браузере.
  let onlyUpcoming = false;
  try { onlyUpcoming = localStorage.getItem('triada.callist.upcoming') === '1'; } catch (e) { onlyUpcoming = false; }
  // По умолчанию список: на телефоне он читается лучше плиток.
  let view = 'list';
  try { view = localStorage.getItem('triada.calview') === 'grid' ? 'grid' : 'list'; } catch (e) { view = 'list'; }

  const actions = isOwnerMode
    ? actionButton('+ Занятие', 'new', 'btn btn-primary')
      + actionButton('Сгенерировать по шаблону', 'generate')
      + actionButton('Недоступность', 'absences')
      + actionButton('Проверить конфликты', 'conflicts')
      + actionButton('Импорт Excel', 'import')
      + actionButton('Очистить комментарии', 'clear-comments', 'btn btn-danger')
    : isAdminMode
      ? actionButton('Недоступность', 'absences') + actionButton('Проверить конфликты', 'conflicts')
      : actionButton('Недоступность', 'absences');

  root.innerHTML = `
    <div class="page-head">
      <div>
        <h1>${isOwnerMode || isAdminMode ? 'Расписание школы' : 'Мои занятия'}</h1>
        <div class="desc">${isOwnerMode ? 'Все группы и преподаватели. Нажмите на занятие, чтобы отметить посещения или изменить его.'
          : isAdminMode ? 'Все группы и преподаватели. Нажмите на занятие, чтобы отметить посещения.'
          : 'Нажмите на занятие, чтобы отметить посещения.'}</div>
      </div>
      ${actions ? `<div class="actions">${actions}</div>` : ''}
    </div>

    <div class="card tight" id="schedule-filters" style="margin-bottom:14px">
      <div class="chips">
        ${isOwnerMode ? field({ name: 'f-trainer', label: 'Преподаватель', type: 'select', options: [{ value: '', label: 'Все преподаватели' }, ...trainerOptions()] }) : ''}
        ${field({ name: 'f-group', label: 'Группа', type: 'select', options: [{ value: '', label: 'Все группы' }, ...groupOptions()] })}
      </div>
    </div>

    <div class="chips" id="view-switch" style="margin-bottom:12px">
      <button class="chip" data-view="grid" type="button">Календарь</button>
      <button class="chip" data-view="list" type="button">Список</button>
    </div>
    <div class="card tight" id="cal-card"><div id="cal"></div></div>
    <div class="card tight" id="list"></div>
    <div class="day-panel" id="day"></div>`;

  const fGroup = root.querySelector('select[name="f-group"]');
  if (fGroup) fGroup.onchange = () => { filters.groupId = fGroup.value; load(); };
  bindAction(root, 'conflicts', () => openConflictsModal());
  bindAction(root, 'absences', () => openAbsencesModal());
  if (isOwnerMode) {
    bindAction(root, 'import', () => openImportModal());
    const fTrainer = root.querySelector('select[name="f-trainer"]');
    fTrainer.onchange = () => { filters.trainerId = fTrainer.value; load(); };
    bindAction(root, 'new', () => openLessonForm({
      date: selectedDay,
      onSaved: () => load()
    }));
    bindAction(root, 'generate', () => openGenerateModal(() => load()));
    bindAction(root, 'clear-comments', async () => {
      if (!(await confirmBox('Очистить комментарии для учеников и родителей у всех занятий? Тема, заметка и история посещений не изменятся.', {
        title: 'Очистка комментариев', okText: 'Очистить'
      }))) return;
      try {
        const res = await api.post('/api/admin/lessons/clear-comments');
        toast(`Комментарии очищены: ${res.cleared}`, 'good');
        await load();
      } catch (e) { toast(e.message, 'bad'); }
    });
  }

  // После закрытия окна занятия возвращаемся на то же место списка.
  const reloadAtPosition = () => {
    const y = window.scrollY;
    return load().then(() => window.scrollTo(0, y));
  };
  const openAt = (id) => openLessonModal(id, reloadAtPosition);
  // Строки занятия в списке и в выбранном дне открываются одинаково.
  const bindRows = (box) => box.querySelectorAll('[data-open]').forEach((el) => {
    bindActivate(el, () => openAt(Number(el.dataset.open)));
  });

  const cal = new Calendar(root.querySelector('#cal'), {
    selected: selectedDay,
    onMonthChange: () => load(),
    onDaySelect: (iso) => { selectedDay = iso; renderDay(); },
    onLessonClick: (id) => openAt(id)
  });

  async function load() {
    const m = cal.month;
    const from = isoDate(new Date(m.getFullYear(), m.getMonth(), 1 - 7));
    const to = isoDate(new Date(m.getFullYear(), m.getMonth() + 1, 7));
    try {
      if (isOwnerMode) {
        const q = new URLSearchParams({ from, to });
        if (filters.trainerId) q.set('trainerId', filters.trainerId);
        if (filters.groupId) q.set('groupId', filters.groupId);
        rows = await api.get(`/api/admin/res/lessons?${q}`);
      } else {
        // администратор получает все занятия школы, преподаватель — только свои
        rows = await api.get(`/api/trainer/lessons?from=${from}&to=${to}`);
        // фильтр группы у этих ролей работает на клиенте: сервер отдаёт весь месяц
        if (filters.groupId) rows = rows.filter((l) => String(l.group_id) === String(filters.groupId));
      }
      cal.setLessons(rows);
      renderDay();
      if (view === 'list') renderList();
    } catch (e) {
      toast(e.message, 'bad');
    }
  }

  // Список по дням: тот же состав занятий, что и в плитках, но строками.
  // Сверху сегодняшний день, затем будущие, затем прошедшие.
  let scrollTargetDay = '';
  function renderList() {
    const box = root.querySelector('#list');
    const m = cal.month;
    const from = isoDate(new Date(m.getFullYear(), m.getMonth(), 1));
    const to = isoDate(new Date(m.getFullYear(), m.getMonth() + 1, 0));
    const today = todayISO();
    const nowLocal = `${today}T${new Date().toTimeString().slice(0, 5)}`;
    const inMonth = rows
      .filter((l) => { const d = String(l.starts_at).slice(0, 10); return d >= from && d <= to; })
      .sort((a, b) => String(a.starts_at).localeCompare(String(b.starts_at)));
    // Ближайшее занятие месяца: первое незавершённое в будущем.
    const nextId = inMonth.find((l) => l.status !== 'cancelled' && String(l.starts_at) >= nowLocal)?.id;
    const visible = onlyUpcoming ? inMonth.filter((l) => String(l.starts_at).slice(0, 10) >= today) : inMonth;

    const headHtml = `
      <div class="card-head">
        <h3>Занятия месяца</h3>
        <span class="badge">${visible.length} ${plural(visible.length, ['занятие', 'занятия', 'занятий'])}</span>
        <div class="list-actions">
          <button class="chip${onlyUpcoming ? ' active' : ''}" data-act="upcoming" type="button"
            aria-pressed="${onlyUpcoming}">${onlyUpcoming ? 'Показать прошедшие' : 'Только будущие'}</button>
          <button class="btn btn-sm" data-act="print" type="button">Печать</button>
        </div>
      </div>`;
    let body = emptyState(onlyUpcoming ? 'В этом месяце больше нет занятий' : 'В этом месяце занятий нет');
    if (visible.length > 0) {
      const byDay = new Map();
      for (const l of visible) {
        const d = String(l.starts_at).slice(0, 10);
        if (!byDay.has(d)) byDay.set(d, []);
        byDay.get(d).push(l);
      }
      body = daysTodayFirst([...byDay.keys()].sort(), today).map((d) => `
        <div class="section-title day-head" data-day="${d}">${esc(d === today ? 'Сегодня · ' + fmtDateFull(d) : fmtDateFull(d))}</div>
        ${byDay.get(d).map((l) => lessonRowHtml(l, { next: l.id === nextId })).join('')}`).join('');
    }
    box.innerHTML = listToolbar(m) + headHtml + body;

    bindListToolbar(box, {
      onPrev: () => cal.setMonth(new Date(m.getFullYear(), m.getMonth() - 1, 1)),
      onNext: () => cal.setMonth(new Date(m.getFullYear(), m.getMonth() + 1, 1)),
      onToday: () => {
        selectedDay = todayISO();
        scrollTargetDay = selectedDay;
        const now = new Date();
        cal.setMonth(new Date(now.getFullYear(), now.getMonth(), 1));
      }
    });
    bindRows(box);
    box.querySelector('[data-act="upcoming"]')?.addEventListener('click', () => {
      onlyUpcoming = !onlyUpcoming;
      try { localStorage.setItem('triada.callist.upcoming', onlyUpcoming ? '1' : '0'); } catch (e) { /* приватный режим */ }
      renderList();
    });
    box.querySelector('[data-act="print"]')?.addEventListener('click', () => window.print());
    syncListOffsets(box);
    if (scrollTargetDay) {
      scrollToDay(box, scrollTargetDay);
      scrollTargetDay = '';
    }
  }

  // Переключение вида запоминается в браузере.
  function setView(next) {
    view = next === 'list' ? 'list' : 'grid';
    try { localStorage.setItem('triada.calview', view); } catch (e) { /* приватный режим */ }
    root.querySelectorAll('[data-view]').forEach((b) => b.classList.toggle('active', b.dataset.view === view));
    root.querySelector('#cal-card').style.display = view === 'list' ? 'none' : '';
    root.querySelector('#list').style.display = view === 'list' ? '' : 'none';
    root.querySelector('#day').style.display = view === 'list' ? 'none' : '';
    if (view === 'list') {
      // Из календаря открываем месяц выбранного дня и прокручиваем к ближайшему занятию.
      const d = new Date(`${selectedDay}T00:00:00`);
      if (d.getFullYear() !== cal.month.getFullYear() || d.getMonth() !== cal.month.getMonth()) {
        scrollTargetDay = selectedDay;
        cal.setMonth(new Date(d.getFullYear(), d.getMonth(), 1));
      } else {
        renderList();
      }
    }
  }

  root.querySelectorAll('[data-view]').forEach((b) => { b.onclick = () => setView(b.dataset.view); });
  setView(view);

  function renderDay() {
    const list = rows.filter((l) => String(l.starts_at).slice(0, 10) === selectedDay)
      .sort((a, b) => String(a.starts_at).localeCompare(String(b.starts_at)));
    const box = root.querySelector('#day');
    box.innerHTML = `
      <div class="card-head" style="margin-top:18px">
        <h3>${esc(fmtDateFull(selectedDay))}</h3>
        <span class="badge">${list.length} ${plural(list.length, ['занятие', 'занятия', 'занятий'])}</span>
        ${isOwnerMode ? '<button class="btn btn-sm more" data-act="new-day" type="button">+ Занятие в этот день</button>' : ''}
      </div>
      ${list.length === 0 ? emptyState('На этот день занятий нет') : list.map(lessonRowHtml).join('')}`;

    bindRows(box);
    const addBtn = box.querySelector('[data-act="new-day"]');
    if (addBtn) addBtn.onclick = () => openLessonForm({ date: selectedDay, onSaved: () => load() });
  }

  await load();
}

/* ================= подробности и посещения ================= */
export async function openLessonModal(id, onSaved) {
  let data;
  try {
    data = await api.get(`/api/trainer/lessons/${id}`);
  } catch (e) {
    toast(e.message, 'bad');
    return;
  }
  const { lesson, students } = data;
  const marks = {};
  for (const s of students) if (s.attendance) marks[s.id] = s.attendance;

  const content = `
    <div class="kv"><span class="k">Группа</span><span>${esc(lesson.group_name || '—')}</span></div>
    <div class="kv"><span class="k">Когда</span><span>${esc(fmtDateFull(lesson.starts_at))}, ${esc(fmtTime(lesson.starts_at))} · ${lesson.duration_min} мин</span></div>
    <div class="kv"><span class="k">Преподаватели</span><span>${esc(trainerNames(lesson) || '—')}</span></div>
    ${lesson.substituted_at ? `<div class="kv"><span class="k">Замена</span><span class="small">${esc(trainerNameById(lesson.original_trainer_id) || 'прежний преподаватель')} → ${esc(trainerNames(lesson))} · ${esc(fmtDate(lesson.substituted_at))}</span></div>` : ''}
    <div class="kv"><span class="k">Место</span><span>${esc(lesson.location_name || '—')}${lesson.location_address ? ` · ${esc(lesson.location_address)}` : ''}</span></div>
    <div class="kv"><span class="k">Статус</span><span>${lessonStatusBadge(lesson.status)}</span></div>
    ${lesson.notice ? `<div class="notice" style="margin:10px 0">${esc(lesson.notice)}</div>` : ''}
    <div class="kv"><span class="k">Подтвердили</span><span>${Number(lesson.rsvp_count) || 0} · буду: ${Number(lesson.rsvp_will) || 0}, опоздают: ${Number(lesson.rsvp_late) || 0}, не будут: ${Number(lesson.rsvp_no) || 0}, болеют: ${Number(lesson.rsvp_sick) || 0}</span></div>
    <div class="form-row" style="margin-top:16px">
      ${field({ name: 'status', label: 'Статус занятия', type: 'select', value: lesson.status, options: [
        { value: 'planned', label: 'Занятие будет' }, { value: 'done', label: 'Проведено' }, { value: 'cancelled', label: 'Отменено' }
      ] })}
      ${field({ name: 'topic', label: 'Тема занятия', value: lesson.topic || '', placeholder: 'например, связка + баттл' })}
    </div>
    <div class="card-head" style="margin-bottom:8px">
      <h3>Посещения</h3>
      <span class="badge">${students.length} ${plural(students.length, ['ученик', 'ученика', 'учеников'])}</span>
      <button class="btn btn-sm more" data-act="all-present" type="button">Все были</button>
    </div>
    <div class="small muted" style="margin-bottom:10px">Списание с абонемента идёт за «Был» и «Опоздал». «Уважительная» не списывает.</div>
    <div id="att-list"></div>
    <div id="att-warn"></div>`;

  const m = openModal({
    title: `${lesson.group_name || 'Занятие'} · ${fmtDate(lesson.starts_at)}`,
    content,
    wide: true,
    footer: `
      <button class="btn" data-act="close" type="button">Закрыть</button>
      ${['owner', 'admin'].includes(state.user?.role) && lesson.status !== 'cancelled'
        ? '<button class="btn" data-act="substitute" type="button">Заменить тренера</button>' : ''}
      ${state.user?.role === 'owner' ? '<button class="btn" data-act="edit" type="button">Изменить занятие</button>' : ''}
      <button class="btn btn-primary" data-act="save" type="button">Сохранить</button>`
  });
  const r = m.root;
  const list = r.querySelector('#att-list');

  function renderList() {
    if (students.length === 0) {
      list.innerHTML = emptyState('В группе пока нет учеников');
      return;
    }
    // Считаем расхождения по текущим отметкам: после правки их видно сразу.
    const conflicts = students.filter((s) =>
      isConflict(marks[s.id] || s.attendance, s.confirm_status));
    list.innerHTML = (conflicts.length > 0
      ? `<div class="notice bad" style="margin-bottom:10px">Расхождения с подтверждением: <b>${conflicts.length}</b>. Ученик подтвердил «Не был», а отметка «Был» или «Опоздал». Проверьте и поменяйте отметку.</div>`
      : '') + students.map((s) => {
      const conflict = isConflict(marks[s.id] || s.attendance, s.confirm_status);
      const subInfo = s.subscription_id
        ? `<span class="badge ${Number(s.debt) > 0 ? 'warn' : 'good'}">абонемент до ${esc(fmtDate(s.sub_ends_on))}${Number(s.lessons_total) === 0 ? ' · безлимит' : ` · ${s.lessons_left} зан.`}</span>`
        : '<span class="badge bad">нет абонемента</span>';
      return `<div class="att-row${conflict ? ' conflict' : ''}" data-row="${s.id}">
        <div class="att-name">${esc(s.full_name)}<small>${s.phone ? esc(s.phone) : 'телефон не указан'}${s.parents ? ' · ' + esc(s.parents) : ''}</small>
          <small>${s.rsvp_status ? `Подтверждение: ${esc(RSVP_LABELS[s.rsvp_status] || s.rsvp_status)}${s.rsvp_comment ? ' · ' + esc(s.rsvp_comment) : ''}` : 'Подтверждение: нет'}</small>
          ${s.confirm_status ? `<small${conflict ? ' style="color:#ff9c9c"' : ''}>Ученик подтвердил: ${s.confirm_status === 'yes' ? 'был' : 'не был'}${conflict ? ` — расхождение с отметкой «${esc(ATT_LABELS[marks[s.id] || s.attendance] || '')}»` : ''}${s.confirm_comment ? ' · ' + esc(s.confirm_comment) : ''}</small>` : ''}</div>
        ${subInfo}
        <div class="seg">
          ${ATT_ORDER.map((st) => `<button type="button" data-student="${s.id}" data-status="${st}"
            class="${marks[s.id] === st ? 'on' : ''}" data-v="${st}">${ATT_LABELS[st]}</button>`).join('')}
        </div>
      </div>`;
    }).join('');

    list.querySelectorAll('button[data-status]').forEach((b) => {
      b.onclick = () => {
        const sid = b.dataset.student;
        if (marks[sid] === b.dataset.status) delete marks[sid];
        else marks[sid] = b.dataset.status;
        renderList();
      };
    });
  }

  renderList();

  r.querySelector('[data-act="all-present"]').onclick = () => {
    for (const s of students) marks[s.id] = 'present';
    renderList();
  };
  r.querySelector('[data-act="close"]').onclick = () => m.close();
  const editBtn = r.querySelector('[data-act="edit"]');
  if (editBtn) editBtn.onclick = () => {
    m.close();
    openLessonForm({ lesson, onSaved });
  };
  const subBtn = r.querySelector('[data-act="substitute"]');
  if (subBtn) subBtn.onclick = () => openSubstituteForm(lesson, () => {
    m.close();
    if (onSaved) onSaved();
  });

  r.querySelector('[data-act="save"]').onclick = async () => {
    const btn = r.querySelector('[data-act="save"]');
    btn.disabled = true;
    btn.textContent = 'Сохраняем…';
    try {
      const payload = Object.entries(marks).map(([student_id, status]) => ({ student_id: Number(student_id), status }));
      let unpaid = 0;
      let unpaidAmount = 0;
      if (payload.length > 0) {
        const res = await api.post(`/api/trainer/lessons/${id}/attendance`, { marks: payload });
        unpaid = res.unpaid || 0;
        unpaidAmount = Number(res.unpaid_amount) || 0;
      }
      const v = formValues(r);
      await api.put(`/api/trainer/lessons/${id}`, { status: v.status, topic: v.topic });
      toast(unpaid > 0
        ? `Сохранено. Без абонемента: ${unpaid}${unpaidAmount > 0 ? ` · разовое ${money(unpaidAmount)}` : ''}`
        : 'Посещения сохранены', unpaid > 0 ? '' : 'good');
      m.close();
      if (onSaved) onSaved();
    } catch (e) {
      toast(e.message, 'bad');
      btn.disabled = false;
      btn.textContent = 'Сохранить';
    }
  };
}

/* ================= создание и редактирование занятия ================= */
export function openLessonForm({ lesson = null, date = todayISO(), onSaved } = {}) {
  const groups = state.meta?.groups || [];
  const groupField = field({
    name: 'group_id', label: 'Группа', type: 'select', required: true,
    options: groups.filter((g) => g.active || Number(g.id) === Number(lesson?.group_id))
      .map((g) => ({ value: g.id, label: g.name })),
    value: lesson?.group_id || groups[0]?.id || ''
  });
  const content = `
    ${groupField}
    <div class="form-row">
      ${field({ name: 'date', label: 'Дата', type: 'date', required: true, value: String(lesson?.starts_at || date).slice(0, 10) })}
      ${field({ name: 'time', label: 'Начало', type: 'time', required: true, value: String(lesson?.starts_at || '18:00').slice(11, 16) || '18:00' })}
    </div>
    <div class="form-row">
      ${field({ name: 'duration_min', label: 'Длительность, мин', type: 'number', min: 15, step: 5, value: lesson?.duration_min || 60 })}
      ${field({ name: 'topic', label: 'Тема', value: lesson?.topic || '' })}
    </div>
    <div class="form-row">
      ${field({ name: 'trainer_ids', label: 'Преподаватели', type: 'multiselect', options: trainerOptions(),
        value: trainerIds(lesson), hint: 'Можно выбрать нескольких преподавателей' })}
      ${field({ name: 'location_id', label: 'Площадка', type: 'select', options: locationOptions(), value: lesson?.location_id || '' })}
    </div>
    <div class="form-row">
      ${field({ name: 'status', label: 'Статус', type: 'select', value: lesson?.status || 'planned', options: [
        { value: 'planned', label: 'Занятие будет' }, { value: 'done', label: 'Проведено' }, { value: 'cancelled', label: 'Отменено' }
      ] })}
      ${field({ name: 'price_single', label: 'Цена разового, ₽', type: 'number', min: 0, value: lesson?.price_single || 0 })}
    </div>
    ${field({ name: 'note', label: 'Заметка', type: 'textarea', rows: 2, value: lesson?.note || '' })}
    ${field({ name: 'notice', label: 'Комментарий для учеников и родителей', type: 'textarea', rows: 2, value: lesson?.notice || '', placeholder: 'Например: занятие перенесено на 19:00, зал тот же' })}`;

  const m = openModal({
    title: lesson ? 'Изменить занятие' : 'Новое занятие',
    content,
    footer: `${lesson ? '<button class="btn btn-danger" data-act="delete" type="button">Удалить</button>' : ''}
      <button class="btn" data-act="close" type="button">Отмена</button>
      <button class="btn btn-primary" data-act="save" type="button">Сохранить</button>`
  });
  const r = m.root;

  const gSel = r.querySelector('select[name="group_id"]');
  gSel.onchange = () => {
    const g = groups.find((x) => Number(x.id) === Number(gSel.value));
    if (!g) return;
    const trainers = r.querySelector('select[name="trainer_ids"]');
    const ids = trainerIds(g);
    Array.from(trainers.options).forEach((o) => { o.selected = ids.includes(String(o.value)); });
    r.querySelector('select[name="location_id"]').value = g.location_id || '';
  };

  r.querySelector('[data-act="close"]').onclick = () => m.close();
  const delBtn = r.querySelector('[data-act="delete"]');
  if (delBtn) delBtn.onclick = async () => {
    if (!(await confirmBox('Удалить занятие? Отметки посещений тоже удалятся.'))) return;
    try {
      await api.del(`/api/admin/res/lessons/${lesson.id}`);
      toast('Занятие удалено', 'good');
      m.close();
      if (onSaved) onSaved();
    } catch (e) { toast(e.message, 'bad'); }
  };

  r.querySelector('[data-act="save"]').onclick = async () => {
    const v = formValues(r);
    if (!v.group_id) return toast('Выберите группу', 'bad');
    const startsAt = `${v.date}T${v.time}`;
    const selectedTrainers = Array.isArray(v.trainer_ids) ? v.trainer_ids.map(Number).filter(Boolean) : [];
    const payload = {
      group_id: Number(v.group_id),
      trainer_id: selectedTrainers[0] || null,
      trainer_ids: selectedTrainers,
      location_id: v.location_id ? Number(v.location_id) : null,
      starts_at: startsAt,
      duration_min: Number(v.duration_min) || 60,
      topic: v.topic || '',
      status: v.status,
      price_single: Number(v.price_single) || 0,
      note: v.note || '',
      notice: v.notice || ''
    };
    const btn = r.querySelector('[data-act="save"]');
    btn.disabled = true;
    try {
      if (lesson) await api.put(`/api/admin/res/lessons/${lesson.id}`, payload);
      else await api.post('/api/admin/res/lessons', payload);
      toast('Занятие сохранено', 'good');
      m.close();
      if (onSaved) onSaved();
    } catch (e) {
      toast(e.message, 'bad');
      btn.disabled = false;
    }
  };
}

/* Замена преподавателя в конкретном занятии: группа и время не меняются. */
function openSubstituteForm(lesson, onDone) {
  const current = trainerIds(lesson);
  const options = trainerOptions().filter((o) => !current.includes(String(o.value)));
  if (!options.length) {
    toast('Нет других преподавателей для замены', 'bad');
    return;
  }
  const m = openModal({
    title: 'Замена преподавателя',
    content: `
      <div class="small muted" style="margin-bottom:12px">
        ${esc(lesson.group_name || 'Занятие')} · ${esc(fmtDateFull(lesson.starts_at))}, ${esc(fmtTime(lesson.starts_at))}<br>
        Сейчас: ${esc(trainerNames(lesson) || 'не указан')}
      </div>
      ${field({ name: 'trainer_id', label: 'Кто проведёт занятие', type: 'select', required: true,
        options: [{ value: '', label: '— выберите —' }, ...options],
        hint: 'Группа, время и ученики не меняются. Новый преподаватель получит уведомление.' })}
      <div class="notice">Если у преподавателя уже есть занятие в это время, сервер не даст сохранить замену — как и при создании занятия.</div>`,
    footer: `<button class="btn" data-act="close" type="button">Отмена</button>
      <button class="btn btn-primary" data-act="save" type="button">Заменить</button>`
  });
  const r = m.root;
  r.querySelector('[data-act="close"]').onclick = () => m.close();
  r.querySelector('[data-act="save"]').onclick = async () => {
    const v = formValues(r);
    if (!v.trainer_id) return toast('Выберите преподавателя', 'bad');
    const btn = r.querySelector('[data-act="save"]');
    btn.disabled = true;
    try {
      const res = await api.post(`/api/admin/lessons/${lesson.id}/substitute`, { trainer_id: Number(v.trainer_id) });
      toast(`Занятие передано: ${res.trainer_names || 'преподаватель'}`, 'good');
      m.close();
      if (onDone) onDone();
    } catch (e) {
      toast(e.message, 'bad');
      btn.disabled = false;
    }
  };
}

/* ================= генерация расписания ================= */
export function openGenerateModal(onSaved) {
  const today = todayISO();
  const later = isoDate(new Date(Date.now() + 30 * 864e5));
  const m = openModal({
    title: 'Расписание по шаблону',
    content: `
      <p class="muted">Занятия создаются для всех активных групп по регулярным слотам. Уже существующие занятия не дублируются.</p>
      ${field({ name: 'from', label: 'С даты', type: 'date', value: today, required: true })}
      ${field({ name: 'to', label: 'По дату', type: 'date', value: later, required: true })}
      ${field({ name: 'group_id', label: 'Группа', type: 'select', options: [{ value: 0, label: 'Все группы' }, ...groupOptions()] })}`,
    footer: `<button class="btn" data-act="close" type="button">Отмена</button>
      <button class="btn btn-primary" data-act="save" type="button">Сгенерировать</button>`
  });
  const r = m.root;
  r.querySelector('[data-act="close"]').onclick = () => m.close();
  r.querySelector('[data-act="save"]').onclick = async () => {
    const v = formValues(r);
    try {
      const res = await api.post('/api/admin/lessons/generate', {
        from: v.from, to: v.to, group_id: Number(v.group_id) || null
      });
      toast(`Создано занятий: ${res.created}${res.skipped ? `, пропущено дублей: ${res.skipped}` : ''}`, 'good');
      m.close();
      if (onSaved) onSaved();
    } catch (e) { toast(e.message, 'bad'); }
  };
}

/* ================= ученики преподавателя ================= */
export async function TrainerStudentsPage(root) {
  const rows = await api.get('/api/trainer/students');
  root.innerHTML = `
    <div class="page-head"><div><h1>Мои ученики</h1>
      <div class="desc">Телефоны для связи, статистика посещений, задания и фото</div></div>
      <div class="actions"><button class="btn btn-primary" data-act="homework" type="button">Домашние задания</button></div></div>
    ${rows.length === 0 ? emptyState('Учеников пока нет') : `
    <div class="table-wrap"><table>
      <thead><tr><th>Ученик</th><th>Группы</th><th>Контакты</th><th class="num">Посещений</th><th>Последний раз</th></tr></thead>
      <tbody>${rows.map((s) => `
        <tr data-student="${s.id}" role="button" tabindex="0" style="cursor:pointer">
          <td><b>${esc(s.full_name)}</b>${s.phone ? `<div class="small muted">${esc(s.phone)}</div>` : ''}</td>
          <td>${esc(s.groups || '—')}</td>
          <td class="small">${esc(s.parents || '—')}</td>
          <td class="num">${s.visits}</td>
          <td class="nowrap">${s.last_visit ? esc(fmtDate(s.last_visit)) : '—'}</td>
        </tr>`).join('')}
      </tbody>
    </table></div>`}`;
  root.querySelectorAll('tr[data-student]').forEach((tr) => {
    const s = rows.find((x) => Number(x.id) === Number(tr.dataset.student));
    bindActivate(tr, () => openStudentCard(Number(tr.dataset.student), s?.full_name || ''));
  });
  root.querySelector('[data-act="homework"]').onclick = () => openHomeworkModal(rows);
}

/* ---------- домашние задания преподавателя: группа или ученик ---------- */
async function openHomeworkModal(students) {
  let groups = [];
  try { groups = await api.get('/api/trainer/groups'); } catch { groups = []; }
  const m = openModal({
    title: 'Домашние задания',
    wide: true,
    content: `
      <div class="card tight" style="margin-bottom:14px">
        <div class="card-head"><h3>Новое задание</h3></div>
        <div class="form-row">
          ${field({ name: 'target', label: 'Кому', type: 'select', value: '', options: [
            { value: '', label: '— группе или ученику —' },
            ...groups.map((g) => ({ value: 'g:' + g.id, label: 'Группа · ' + g.name })),
            ...students.map((s) => ({ value: 's:' + s.id, label: 'Ученик · ' + s.full_name }))
          ] })}
          ${field({ name: 'due_on', label: 'Срок (необязательно)', type: 'date', value: '' })}
        </div>
        ${field({ name: 'title', label: 'Название', required: true, placeholder: 'Например: выучить связку' })}
        ${field({ name: 'description', label: 'Описание', type: 'textarea', rows: 3 })}
        <button class="btn btn-primary" data-act="hw-add" type="button">Дать задание</button>
        <div class="form-hint">Ученик увидит задание в разделе «Задания» и сможет отметить его сделанным.</div>
      </div>
      <div id="hw-list"><div class="empty">Загрузка…</div></div>`,
    footer: '<button class="btn" data-act="close" type="button">Закрыть</button>'
  });
  const r = m.root;
  r.querySelector('[data-act="close"]').onclick = () => m.close();
  const list = r.querySelector('#hw-list');

  const load = async () => {
    list.innerHTML = '<div class="empty">Загрузка…</div>';
    try {
      const rows = await api.get('/api/trainer/homework');
      list.innerHTML = rows.length === 0 ? emptyState('Заданий пока нет') : '<div class="section-title">Выданные задания</div>' + rows.map((h) => `
        <div class="card tight" style="margin-bottom:8px">
          <div style="display:flex;gap:8px;justify-content:space-between;align-items:flex-start">
            <div>
              <div class="strong">${esc(h.title)}</div>
              <div class="small muted">${esc(h.group_name || h.student_name || '')}${h.due_on ? ' · до ' + esc(fmtDate(h.due_on)) : ''}${h.created_at ? ' · ' + esc(fmtDate(h.created_at)) : ''}</div>
              ${h.description ? `<div class="small" style="white-space:pre-line;color:#c9c8d2">${esc(h.description)}</div>` : ''}
              <div class="small muted" style="margin-top:4px">Сделали: ${Number(h.done_count) || 0} из ${Number(h.total_count) || 0}${h.done_names ? ' · ' + esc(h.done_names) : ''}</div>
              ${h.done_notes ? `<div class="small" style="color:#c9c8d2;margin-top:4px">Комментарии: ${esc(h.done_notes)}</div>` : ''}
            </div>
            <button class="btn btn-sm" data-hw-del="${h.id}" type="button">Удалить</button>
          </div>
        </div>`).join('');
      list.querySelectorAll('[data-hw-del]').forEach((b) => {
        b.onclick = async () => {
          if (!(await confirmBox('Удалить домашнее задание?'))) return;
          try { await api.del(`/api/trainer/homework/${b.dataset.hwDel}`); toast('Задание удалено', 'good'); await load(); }
          catch (e) { toast(e.message, 'bad'); }
        };
      });
    } catch (e) { list.innerHTML = `${errorNotice(e)}`; }
  };

  r.querySelector('[data-act="hw-add"]').onclick = async () => {
    const v = formValues(r);
    const target = String(v.target || '');
    if (!target) return toast('Выберите группу или ученика', 'bad');
    if (!String(v.title || '').trim()) return toast('Укажите название задания', 'bad');
    const payload = { title: v.title, description: v.description || '', due_on: v.due_on || '' };
    if (target.startsWith('g:')) payload.groupId = Number(target.slice(2));
    else payload.studentId = Number(target.slice(2));
    try {
      await api.post('/api/trainer/homework', payload);
      toast('Задание добавлено', 'good');
      r.querySelector('input[name="title"]').value = '';
      r.querySelector('textarea[name="description"]').value = '';
      r.querySelector('select[name="target"]').value = '';
      await load();
    } catch (e) { toast(e.message, 'bad'); }
  };
  load();
}

/* ================= зарплата преподавателя ================= */
export async function TrainerSalaryPage(root) {
  const month = new Date().toISOString().slice(0, 7);
  root.innerHTML = `
    <div class="page-head"><div><h1>Расчёт зарплаты</h1>
      <div class="desc">Начисления формируются автоматически по вашей ставке</div></div>
      <div class="actions">${field({ name: 'month', label: 'Месяц', type: 'month', value: month })}</div>
    </div>
    <div id="salary-box"><div class="empty">Загрузка…</div></div>`;

  const input = root.querySelector('input[name="month"]');
  const load = async () => {
    const box = root.querySelector('#salary-box');
    try {
      const s = await api.get(`/api/trainer/salary?month=${encodeURIComponent(input.value || month)}`);
      const explain = s.pay_type === 'percent'
        ? `${s.pay_value}% от платежей учеников ваших групп (${money(s.payments_base)})`
        : s.pay_type === 'per_lesson'
          ? `${money(s.pay_value)} × ${s.lessons_done} ${plural(s.lessons_done, ['занятие', 'занятия', 'занятий'])}`
          : 'Фиксированный оклад за месяц';
      box.innerHTML = `
        <div class="grid grid-3">
          <div class="stat accent"><div class="label">Начислено</div><div class="value">${money(s.accrued)}</div><div class="hint">${esc(s.month)}</div></div>
          <div class="stat"><div class="label">Выплачено</div><div class="value">${money(s.paid)}</div></div>
          <div class="stat ${Number(s.balance) > 0 ? 'bad' : 'good'}"><div class="label">Остаток к выплате</div><div class="value">${money(s.balance)}</div></div>
        </div>
        <div class="card" style="margin-top:16px">
          <div class="kv"><span class="k">Тип оплаты</span><span>${esc(explain)}</span></div>
          <div class="kv"><span class="k">Проведено занятий</span><span>${s.lessons_done}</span></div>
          <div class="kv"><span class="k">База платежей учеников</span><span>${money(s.payments_base)}</span></div>
          <p class="small muted" style="margin-top:14px">Выплаты фиксирует владелец школы в разделе «Зарплаты». Если цифры расходятся — напишите ему.</p>
        </div>`;
    } catch (e) {
      box.innerHTML = `${errorNotice(e)}`;
    }
  };
  input.onchange = load;
  await load();
}

/* ---------- недоступность преподавателя: отпуск или больничный ---------- */
function openAbsencesModal() {
  openSectionModal('Недоступность преподавателей', renderAbsences);
}

async function renderAbsences(body) {
  const isStaff = ['owner', 'admin'].includes(state.user?.role);
  const today = todayISO();
  body.innerHTML = `
    <p class="small muted">Отметьте отпуск или больничный на даты. В эти дни занятие с преподавателем не сохранится — сервер попросит выбрать замену.</p>
    <div class="form-row">
      ${isStaff ? field({ name: 'trainer_id', label: 'Преподаватель', type: 'select', required: true,
        options: [{ value: '', label: '— выберите преподавателя —' }, ...trainerOptions()] }) : ''}
      ${field({ name: 'kind', label: 'Причина', type: 'select', value: 'vacation', options: [
        { value: 'vacation', label: 'Отпуск' }, { value: 'sick', label: 'Больничный' }, { value: 'other', label: 'Другое' }
      ] })}
    </div>
    <div class="form-row">
      ${field({ name: 'from_on', label: 'С даты', type: 'date', value: today, required: true })}
      ${field({ name: 'to_on', label: 'По дату', type: 'date', value: today, required: true })}
    </div>
    ${field({ name: 'note', label: 'Комментарий', value: '', placeholder: 'Например: поездка на сборы' })}
    <button class="btn btn-primary" data-act="add-absence" type="button">Отметить</button>
    <div id="absence-list" style="margin-top:14px"><div class="empty">Загрузка…</div></div>`;

  const list = body.querySelector('#absence-list');
  const staffSel = body.querySelector('select[name="trainer_id"]');
  const kindLabels = { vacation: 'отпуск', sick: 'больничный', other: 'недоступен' };

  async function load() {
    const q = new URLSearchParams();
    if (isStaff && staffSel?.value) q.set('trainerId', staffSel.value);
    list.innerHTML = '<div class="empty">Загрузка…</div>';
    try {
      const rows = await api.get(`/api/trainer-absences${q.toString() ? '?' + q : ''}`);
      if (!rows.length) { list.innerHTML = emptyState('Недоступность не отмечена'); return; }
      list.innerHTML = rows.map((a) => `
        <div class="small" style="display:flex;gap:10px;justify-content:space-between;align-items:center;padding:6px 0;border-bottom:1px solid rgba(255,255,255,.06)">
          <span>${isStaff ? `<b>${esc(a.trainer_name || '')}</b> · ` : ''}${esc(kindLabels[a.kind] || a.kind)}
            с ${esc(fmtDate(a.from_on))} по ${esc(fmtDate(a.to_on))}${a.note ? ' · ' + esc(a.note) : ''}</span>
          <button class="btn btn-sm" data-del="${a.id}" type="button">Удалить</button>
        </div>`).join('');
      list.querySelectorAll('[data-del]').forEach((b) => {
        b.onclick = async () => {
          if (!(await confirmBox('Удалить недоступность? Занятия можно будет снова ставить на эти даты.'))) return;
          try { await api.del(`/api/trainer-absences/${b.dataset.del}`); toast('Запись удалена', 'good'); await load(); }
          catch (e) { toast(e.message, 'bad'); }
        };
      });
    } catch (e) { list.innerHTML = errorNotice(e); }
  }

  if (staffSel) staffSel.onchange = load;
  body.querySelector('[data-act="add-absence"]').onclick = async () => {
    const v = formValues(body);
    if (isStaff && !v.trainer_id) return toast('Выберите преподавателя', 'bad');
    if ((v.from_on || '') > (v.to_on || '')) return toast('Дата начала позже даты окончания', 'bad');
    const payload = { kind: v.kind, from_on: v.from_on, to_on: v.to_on, note: v.note || '' };
    if (isStaff) payload.trainer_id = Number(v.trainer_id);
    try {
      await api.post('/api/trainer-absences', payload);
      toast('Недоступность отмечена', 'good');
      await load();
    } catch (e) { toast(e.message, 'bad'); }
  };
  await load();
}

/* ---------- конфликты расписания: кнопка «Проверить конфликты» ---------- */
function openConflictsModal() {
  openSectionModal('Конфликты расписания', renderConflicts);
}

async function renderConflicts(body) {
  const from = isoDate(new Date(new Date().getFullYear(), new Date().getMonth(), 1));
  const to = isoDate(new Date(new Date().getFullYear(), new Date().getMonth() + 2, 0));
  body.innerHTML = `
    <div class="form-row">
      ${field({ name: 'from', label: 'С даты', type: 'date', value: from })}
      ${field({ name: 'to', label: 'По дату', type: 'date', value: to })}
    </div>
    <button class="btn btn-primary" data-act="load" type="button">Проверить</button>
    <p class="small muted" style="margin-top:8px">Проверяются занятия, где один преподаватель ведёт два занятия одновременно,
      а также две группы в одно время. Новые занятия с конфликтом блокируются, если в настройках включено <span class="mono">conflict_block</span>.</p>
    <div id="conflict-result" style="margin-top:10px"></div>`;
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

/* ---------- импорт занятий из Excel: кнопка «Импорт Excel» ---------- */
function openImportModal() {
  openSectionModal('Импорт занятий из Excel', renderImport);
}

async function renderImport(body) {
  body.innerHTML = `
    <div class="card">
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
