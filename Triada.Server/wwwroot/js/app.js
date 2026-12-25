import { api } from './api.js';
import { state, loadMeta, isOwner, isAdmin, canManage, isDeveloper, can } from './store.js';
import { esc, toast, openModal, field, formValues, avatar, roleLabel, fmtDateFull, todayISO, errorNotice, confirmBox } from './ui.js';
import { UI_ICONS, UI_THEMES, UI_EXTRA_COLORS, normalizePrefs, applyUiPrefs, iconMarkup, brandLogo } from './ui-theme.js';

// Короткая дата для шапки на телефоне: «сб, 12.12». День недели помогает не смотреть год.
const DOW_SHORT = ['вс', 'пн', 'вт', 'ср', 'чт', 'пт', 'сб'];
function fmtDateShort(value) {
  const d = new Date(`${String(value).slice(0, 10)}T00:00`);
  if (isNaN(d)) return '';
  const day = String(d.getDate()).padStart(2, '0');
  const month = String(d.getMonth() + 1).padStart(2, '0');
  return `${DOW_SHORT[d.getDay()]}, ${day}.${month}`;
}

// Тестовый стенд виден сразу: метка в шапке и в заголовке вкладки.
function applyTestStand() {
  if (!state.meta?.test_stand) return;
  document.body.classList.add('test-stand');
  if (!document.title.startsWith('ТЕСТ')) document.title = 'ТЕСТ · ' + document.title;
}
import { OwnerDashboard, AdminDashboard, TrainerDashboard, MeHome } from './views-home.js';
import { OwnerCalendarPage, AdminCalendarPage, TrainerCalendarPage, TrainerStudentsPage, TrainerSalaryPage } from './views-schedule.js';
import { MeSchedulePage, MeSubscriptionsPage, MePaymentsPage, MeHomeworkPage } from './views-me.js';
import { openBugReport, FeedbackPage } from './views-feedback.js';
import { MonitoringPage } from './views-monitoring.js';
import { NotificationsPage, openMyNotifications } from './views-notifications.js';
import { openSearch } from './views-search.js';
import {
  StudentsPage, ParentsPage, TrainersPage, GroupsPage, TariffsPage, CatalogsPage,
  PaymentsPage, SubscriptionsPage, InvoicesPage, DebtorsPage, RequestsPage, SalaryPage, ExpensesPage,
  AnnouncementsPage, SettingsPage, MessagesPage, AuditPage, WeekdayPage, AdminsPage, ClosuresPage, UpdatesPage,
  ReportPage
} from './views-admin.js';

/* ---------- иконки ---------- */
const ICONS = {
  home: '<path d="M3 10.5 12 3l9 7.5V21a1 1 0 0 1-1 1h-5v-7H9v7H4a1 1 0 0 1-1-1z"/>',
  calendar: '<rect x="3" y="5" width="18" height="16" rx="2"/><path d="M8 3v4M16 3v4M3 10h18"/>',
  users: '<path d="M16 21v-2a4 4 0 0 0-4-4H6a4 4 0 0 0-4 4v2"/><circle cx="9" cy="7" r="4"/><path d="M22 21v-2a4 4 0 0 0-3-3.87"/><path d="M16 3.13a4 4 0 0 1 0 7.75"/>',
  child: '<circle cx="12" cy="8" r="4"/><path d="M4 21c0-4 3.6-7 8-7s8 3 8 7"/>',
  spark: '<path d="M12 3v4M12 17v4M3 12h4M17 12h4M5.6 5.6l2.8 2.8M15.6 15.6l2.8 2.8M18.4 5.6l-2.8 2.8M8.4 15.6l-2.8 2.8"/>',
  layers: '<path d="m12 2 9 5-9 5-9-5z"/><path d="m3 12 9 5 9-5"/><path d="m3 17 9 5 9-5"/>',
  wallet: '<rect x="3" y="6" width="18" height="14" rx="2"/><path d="M3 10h18"/><circle cx="17" cy="15" r="1.4"/>',
  card: '<rect x="2" y="5" width="20" height="14" rx="2"/><path d="M2 10h20"/>',
  alert: '<path d="M10.3 3.6 1.8 18a2 2 0 0 0 1.7 3h17a2 2 0 0 0 1.7-3L13.7 3.6a2 2 0 0 0-3.4 0z"/><path d="M12 9v4M12 17h.01"/>',
  inbox: '<path d="M22 12h-6l-2 3h-4l-2-3H2"/><path d="M5.5 5.1 2 12v6a2 2 0 0 0 2 2h16a2 2 0 0 0 2-2v-6l-3.5-6.9A2 2 0 0 0 16.8 4H7.2a2 2 0 0 0-1.7 1.1z"/>',
  banknote: '<rect x="2" y="6" width="20" height="12" rx="2"/><circle cx="12" cy="12" r="3"/><path d="M6 12h.01M18 12h.01"/>',
  receipt: '<path d="M5 3h14v18l-3-2-2 2-2-2-2 2-2-2-3 2z"/><path d="M9 8h6M9 12h6"/>',
  tag: '<path d="M20.6 13.4 12 22l-9-9V4h9z"/><circle cx="7.5" cy="7.5" r="1.2"/>',
  pin: '<path d="M21 10c0 6-9 12-9 12S3 16 3 10a9 9 0 0 1 18 0z"/><circle cx="12" cy="10" r="3"/>',
  megaphone: '<path d="m3 11 15-7v16L3 13z"/><path d="M6 12v6a2 2 0 0 0 4 0"/>',
  gear: '<circle cx="12" cy="12" r="3"/><path d="M19.4 15a1.7 1.7 0 0 0 .3 1.9l.1.1a2 2 0 1 1-2.8 2.8l-.1-.1a1.7 1.7 0 0 0-2.9 1.2 2 2 0 1 1-4 0 1.7 1.7 0 0 0-2.9-1.2l-.1.1a2 2 0 1 1-2.8-2.8l.1-.1A1.7 1.7 0 0 0 3 15a2 2 0 1 1 0-4 1.7 1.7 0 0 0 1.5-2.9l-.1-.1a2 2 0 1 1 2.8-2.8l.1.1A1.7 1.7 0 0 0 10 4a2 2 0 1 1 4 0 1.7 1.7 0 0 0 2.9 1.5l.1-.1a2 2 0 1 1 2.8 2.8l-.1.1A1.7 1.7 0 0 0 21 11a2 2 0 1 1 0 4z"/>',
  history: '<path d="M3 12a9 9 0 1 0 3-6.7L3 8"/><path d="M3 3v5h5"/><path d="M12 7v5l3 2"/>',
  logout: '<path d="M9 21H5a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2h4"/><path d="m16 17 5-5-5-5M21 12H9"/>',
  menu: '<path d="M3 6h18M3 12h18M3 18h18"/>',
  plus: '<path d="M12 5v14M5 12h14"/>',
  download: '<path d="M12 3v12M7 11l5 5 5-5M4 21h16"/>',
  clock: '<circle cx="12" cy="12" r="9"/><path d="M12 7v5l3 2"/>',
  check: '<path d="m4 12 5 5L20 6"/>',
  chart: '<path d="M4 20V10M10 20V4M16 20v-7M22 20H2"/>',
  search: '<circle cx="11" cy="11" r="7"/><path d="m20 20-3.5-3.5"/>',
  bell: '<path d="M18 8a6 6 0 0 0-12 0c0 7-3 9-3 9h18s-3-2-3-9"/><path d="M13.7 21a2 2 0 0 1-3.4 0"/>'
};

function icon(name, size = 18) {
  return `<svg width="${size}" height="${size}" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.7"
    stroke-linecap="round" stroke-linejoin="round">${ICONS[name] || ''}</svg>`;
}

function logo(size = 38) {
  return brandLogo(size);
}

/* ---------- маршруты ---------- */
const ROUTES = {
  dashboard: {
    title: 'Панель',
    render: (root) => (isOwner() ? OwnerDashboard(root)
      : isAdmin() ? AdminDashboard(root) : TrainerDashboard(root))
  },
  calendar: {
    title: 'Расписание',
    permission: 'trainer',
    render: (root) => (isOwner() ? OwnerCalendarPage(root)
      : isAdmin() ? AdminCalendarPage(root) : TrainerCalendarPage(root))
  },
  students: { title: 'Ученики', render: StudentsPage, staff: true, permission: 'students' },
  parents: { title: 'Родители', render: ParentsPage, staff: true, permission: 'students' },
  trainers: { title: 'Преподаватели', render: TrainersPage, owner: true },
  groups: { title: 'Группы', render: GroupsPage, owner: true, permission: 'references' },
  slots: { title: 'Шаблоны расписания', render: WeekdayPage, owner: true, permission: 'references' },
  tariffs: { title: 'Тарифы', render: TariffsPage, owner: true, permission: 'references' },
  catalogs: { title: 'Справочники', render: CatalogsPage, owner: true, permission: 'references' },
  payments: { title: 'Платежи', render: PaymentsPage, staff: true, permission: 'finance' },
  subscriptions: { title: 'Абонементы', render: SubscriptionsPage, staff: true, permission: 'finance' },
  invoices: { title: 'Счета', render: InvoicesPage, staff: true, permission: 'invoices' },
  debtors: { title: 'Должники', render: DebtorsPage, staff: true, permission: 'finance' },
  requests: { title: 'Заявки', render: RequestsPage, staff: true, permission: 'finance' },
  report: { title: 'Отчёт', render: ReportPage, owner: true, permission: 'finance' },
  salary: { title: 'Зарплаты сотрудников', render: SalaryPage, owner: true },
  expenses: { title: 'Расходы', render: ExpensesPage, owner: true },
  announcements: { title: 'Объявления', render: AnnouncementsPage, staff: true, permission: 'announcements' },
  settings: { title: 'Настройки школы', render: SettingsPage, owner: true, permission: 'settings' },
  closures: { title: 'Форс-мажор', render: ClosuresPage, owner: true, permission: 'references' },
  admins: { title: 'Администраторы', render: AdminsPage, owner: true, permission: 'staff' },
  audit: { title: 'Журнал действий', render: AuditPage, owner: true, permission: 'settings' },
  updates: { title: 'Обновления', render: UpdatesPage, owner: true, permission: 'updates' },
  feedback: { title: 'Ошибки', render: FeedbackPage, owner: true },
  messages: { title: 'Настройка сообщений', render: MessagesPage, owner: true, permission: 'settings' },
  // «Мониторинг» — раздел владельца: администратору он не нужен
  monitoring: { title: 'Мониторинг', render: MonitoringPage, owner: true },
  notifications: { title: 'Уведомления', render: NotificationsPage },
  'trainer-students': { title: 'Мои ученики', render: TrainerStudentsPage, permission: 'trainer' },
  'trainer-salary': { title: 'Зарплата', render: TrainerSalaryPage, permission: 'trainer' },
  me: { title: 'Главная', render: MeHome },
  'me-schedule': { title: 'Расписание', render: MeSchedulePage },
  'me-subscriptions': {
    title: 'Абонементы',
    render: MeSubscriptionsPage
  },
  'me-payments': { title: 'Оплата', render: MePaymentsPage },
  'me-homework': { title: 'Домашние задания', render: MeHomeworkPage }
};

const NAV = {
  owner: [
    { items: [{ route: 'dashboard', label: 'Панель', icon: 'home' }, { route: 'calendar', label: 'Расписание', icon: 'calendar' }] },
    {
      label: 'Люди и занятия',
      items: [
        { route: 'students', label: 'Ученики', icon: 'child' },
        { route: 'parents', label: 'Родители', icon: 'users' },
        { route: 'trainers', label: 'Преподаватели', icon: 'spark' },
        { route: 'admins', label: 'Администраторы', icon: 'users' },
        { route: 'groups', label: 'Группы', icon: 'layers' },
        { route: 'slots', label: 'Шаблоны', icon: 'clock' }
      ]
    },
    {
      label: 'Деньги',
      items: [
        { route: 'payments', label: 'Платежи', icon: 'card' },
        { route: 'subscriptions', label: 'Абонементы', icon: 'tag' },
        { route: 'invoices', label: 'Счета', icon: 'receipt' },
        { route: 'debtors', label: 'Должники', icon: 'alert' },
        { route: 'requests', label: 'Заявки', icon: 'inbox' },
        { route: 'report', label: 'Отчёт за месяц', icon: 'chart' },
        { route: 'salary', label: 'Зарплаты', icon: 'banknote' },
        { route: 'expenses', label: 'Расходы', icon: 'receipt' },
        { route: 'tariffs', label: 'Тарифы', icon: 'wallet' }
      ]
    },
    {
      label: 'Школа',
      items: [
        { route: 'announcements', label: 'Объявления', icon: 'megaphone' },
        { route: 'closures', label: 'Форс-мажор', icon: 'alert' },
        { route: 'catalogs', label: 'Справочники', icon: 'pin' },
        { route: 'settings', label: 'Школа', icon: 'gear' }
      ]
    },
    {
      label: 'Система',
      collapsed: true,
      items: [
        { route: 'messages', label: 'Настройка сообщений', icon: 'inbox' },
        { route: 'audit', label: 'Журнал', icon: 'history' },
        { route: 'monitoring', label: 'Мониторинг', icon: 'chart' },
        { route: 'updates', label: 'Обновления', icon: 'download' },
        { route: 'feedback', label: 'Ошибки', icon: 'alert' }
      ]
    }
  ],
  admin: [
    {
      items: [{ route: 'dashboard', label: 'Панель', icon: 'home' }, { route: 'calendar', label: 'Расписание', icon: 'calendar' }]
    },
    {
      label: 'Работа',
      items: [
        { route: 'students', label: 'Ученики', icon: 'child' },
        { route: 'parents', label: 'Родители', icon: 'users' }
      ]
    },
    {
      label: 'Деньги',
      items: [
        { route: 'payments', label: 'Платежи', icon: 'card' },
        { route: 'subscriptions', label: 'Абонементы', icon: 'tag' },
        { route: 'invoices', label: 'Счета', icon: 'receipt' },
        { route: 'debtors', label: 'Должники', icon: 'alert' },
        { route: 'requests', label: 'Заявки', icon: 'inbox' }
      ]
    },
    {
      label: 'Школа',
      items: [
        { route: 'announcements', label: 'Объявления', icon: 'megaphone' }
      ]
    }
  ],
  trainer: [
    {
      items: [
        { route: 'dashboard', label: 'Панель', icon: 'home' },
        { route: 'calendar', label: 'Мои занятия', icon: 'calendar' },
        { route: 'trainer-students', label: 'Мои ученики', icon: 'users' },
        { route: 'trainer-salary', label: 'Зарплата', icon: 'banknote' }
      ]
    }
  ],
  student: [
    {
      items: [
        { route: 'me', label: 'Главная', icon: 'home' },
        { route: 'me-schedule', label: 'Расписание', icon: 'calendar' },
        { route: 'me-subscriptions', label: 'Абонемент', icon: 'tag' },
        { route: 'me-payments', label: 'Оплата', icon: 'card' },
        { route: 'me-homework', label: 'Задания', icon: 'check' }
      ]
    }
  ],
  parent: [
    {
      items: [
        { route: 'me', label: 'Главная', icon: 'home' },
        { route: 'me-schedule', label: 'Расписание', icon: 'calendar' },
        { route: 'me-subscriptions', label: 'Абонементы', icon: 'tag' },
        { route: 'me-payments', label: 'Оплата', icon: 'card' },
        { route: 'me-homework', label: 'Задания', icon: 'check' }
      ]
    }
  ]
};

function defaultRoute() {
  if (state.user?.role === 'owner' || state.user?.role === 'admin' || state.user?.role === 'trainer')
    return 'dashboard';
  return 'me';
}

/* ---------- вход ---------- */
function renderLogin() {
  const app = document.getElementById('app');
  const school = state.meta?.school || {};
  app.innerHTML = `
    <div class="login-wrap">
      <section class="login-art">
        <div>
          <div class="brand">
            ${logo(46)}
            <div>
              <div class="brand-name" style="font-size:26px">ТриадА</div>
              <div class="brand-sub">${esc(school.school_tagline || 'Школа танцев и ударного искусства')}</div>
            </div>
          </div>
          <h2 style="margin-top:56px">Твой зал.<br>Твоё расписание.<br>Твой абонемент.</h2>
          <p class="lead">Breaking и Drumming, High heels и цифровое граффити. Личный кабинет для учеников, родителей, преподавателей, администратора и владельца школы.</p>
        </div>
        <div>
          <div class="addresses">
            ${(state.meta?.locations || []).map((l) => `<div>${esc(l.name)}${l.address ? ' · ' + esc(l.address) : ''}</div>`).join('')}
            ${(state.meta?.locations || []).length === 0 ? '<div>Адреса уточните у администратора школы</div>' : ''}
            <div style="margin-top:8px">${esc(school.phone || '+7 (977) 930-30-06')} · ${esc(school.site || '')}</div>
          </div>
        </div>
      </section>
      <section class="login-form">
        <div class="login-card">
          <div class="brand">${logo(40)}<div><div class="brand-name">ТриадА</div><div class="brand-sub">Личный кабинет</div></div></div>
          <h1>Вход</h1>
          <div class="sub">Логин и пароль выдаёт школа</div>
          <form id="login-form" autocomplete="on">
            ${field({ name: 'login', label: 'Логин', placeholder: 'например, ageeva', required: true })}
            ${field({ name: 'password', label: 'Пароль', type: 'password', placeholder: '••••••••', required: true })}
            <div id="login-error"></div>
            <button class="btn btn-primary btn-block" type="submit" data-act="login">Войти</button>
          </form>
        </div>
      </section>
    </div>`;

  const form = app.querySelector('#login-form');
  form.addEventListener('submit', async (e) => {
    e.preventDefault();
    const values = formValues(form);
    const btn = form.querySelector('[data-act="login"]');
    const errorBox = form.querySelector('#login-error');
    errorBox.innerHTML = '';
    btn.disabled = true;
    btn.textContent = 'Входим…';
    try {
      state.user = await api.post('/api/auth/login', { login: values.login, password: values.password });
      if (state.user.isDeveloper && !localStorage.getItem('triada.viewRole'))
        localStorage.setItem('triada.viewRole', 'owner');
      await loadMeta();
      await boot();
      toast(`Здравствуйте, ${state.user.name.split(' ')[0]}!`, 'good');
    } catch (err) {
      errorBox.innerHTML = errorNotice(err, 'Ошибка', 'margin-bottom:14px');
      btn.disabled = false;
      btn.textContent = 'Войти';
    }
  });
  form.querySelector('input[name="login"]').focus();
}

/* ---------- обязательная смена временного пароля ---------- */
function renderPasswordChange() {
  const app = document.getElementById('app');
  const school = state.meta?.school || {};
  app.innerHTML = `
    <div class="login-wrap">
      <section class="login-art">
        <div>
          <div class="brand">
            ${logo(46)}
            <div>
              <div class="brand-name" style="font-size:26px">ТриадА</div>
              <div class="brand-sub">${esc(school.school_tagline || 'Школа танцев и ударного искусства')}</div>
            </div>
          </div>
          <h2 style="margin-top:56px">Свой пароль.<br>Только ваш вход.</h2>
          <p class="lead">Вы вошли с временным паролем, который знают все, кому его выдали. Придумайте свой — после этого кабинет откроется.</p>
        </div>
        <div>
          <div class="addresses">
            ${(state.meta?.locations || []).map((l) => `<div>${esc(l.name)}${l.address ? ' · ' + esc(l.address) : ''}</div>`).join('')}
            <div style="margin-top:8px">${esc(school.phone || '+7 (977) 930-30-06')} · ${esc(school.site || '')}</div>
          </div>
        </div>
      </section>
      <section class="login-form">
        <div class="login-card">
          <div class="brand">${logo(40)}<div><div class="brand-name">ТриадА</div><div class="brand-sub">Личный кабинет</div></div></div>
          <h1>Смените пароль</h1>
          <div class="sub">${esc(state.user.name)} · ${esc(state.user.login)}</div>
          <form id="password-form" autocomplete="off">
            ${field({ name: 'current', label: 'Текущий (временный) пароль', type: 'password', required: true })}
            ${field({ name: 'next', label: 'Новый пароль', type: 'password', required: true, hint: 'Минимум 6 символов' })}
            ${field({ name: 'repeat', label: 'Повторите новый пароль', type: 'password', required: true })}
            <div id="password-error"></div>
            <button class="btn btn-primary btn-block" type="submit" data-act="change">Сменить пароль и продолжить</button>
            <button class="btn btn-ghost btn-block" type="button" data-act="logout" style="margin-top:8px">Выйти</button>
          </form>
        </div>
      </section>
    </div>`;

  const form = app.querySelector('#password-form');
  const errorBox = form.querySelector('#password-error');
  const submit = form.querySelector('[data-act="change"]');
  app.querySelector('[data-act="logout"]').onclick = logout;
  form.addEventListener('submit', async (e) => {
    e.preventDefault();
    const v = formValues(form);
    errorBox.innerHTML = '';
    if (String(v.next || '').length < 6) {
      errorBox.innerHTML = '<div class="notice bad" style="margin-bottom:14px">Новый пароль должен быть не короче 6 символов</div>';
      return;
    }
    if (v.next !== v.repeat) {
      errorBox.innerHTML = '<div class="notice bad" style="margin-bottom:14px">Пароли не совпадают</div>';
      return;
    }
    submit.disabled = true;
    submit.textContent = 'Сохраняем…';
    try {
      await api.post('/api/auth/password', { current: v.current, next: v.next });
      state.user.mustChangePassword = false;
      toast('Пароль изменён — добро пожаловать!', 'good');
      await boot();
    } catch (err) {
      errorBox.innerHTML = errorNotice(err, 'Ошибка', 'margin-bottom:14px');
      submit.disabled = false;
      submit.textContent = 'Сменить пароль и продолжить';
    }
  });
  form.querySelector('input[name="current"]').focus();
}

/* ---------- оболочка ---------- */
function hasTrainerProfile() {
  return (state.meta?.trainers || []).some((t) => Number(t.id) === Number(state.user?.id));
}

function renderShell() {
  let nav = (NAV[state.user.role] || NAV.student)
    .map((group) => ({ ...group, items: [...group.items] }))
    // закрытые владельцем разделы не показываем в меню: сервер всё равно ответит 403
    // ученику с родителем оплата закрыта, пока её не включат в карточке
    .map((group) => ({ ...group, items: group.items.filter((item) => canOpenRoute(item.route)
      && !(item.route === 'me-payments' && state.user.role === 'student' && !state.user.canPay)) }))
    .filter((group) => group.items.length > 0);
  // Администратор с профилем преподавателя сохраняет доступ к своим занятиям и зарплате.
  // Группу ставим после первой: «Панель» остаётся самым верхним пунктом меню.
  if (state.user.role === 'admin' && hasTrainerProfile() && can('trainer')) {
    nav.splice(1, 0, {
      label: 'Преподавание',
      items: [
        { route: 'calendar', label: 'Мои занятия', icon: 'calendar' },
        { route: 'trainer-students', label: 'Мои ученики', icon: 'users' },
        { route: 'trainer-salary', label: 'Зарплата', icon: 'banknote' }
      ]
    });
  }
  // Выданные владельцем разделы добавляем администратору отдельной группой.
  if (state.user.role === 'admin') {
    const shown = new Set(nav.flatMap((group) => group.items.map((item) => item.route)));
    const icons = {
      groups: 'layers', slots: 'clock', tariffs: 'wallet', catalogs: 'pin',
      closures: 'alert', settings: 'gear', audit: 'history', updates: 'download', admins: 'users'
    };
    const extra = Object.keys(ROUTES)
      .filter((route) => !shown.has(route) && ROUTES[route].owner && canOpenRoute(route))
      .map((route) => ({ route, label: String(ROUTES[route].title), icon: icons[route] || 'gear' }));
    if (extra.length > 0) nav.push({ label: 'Доступ владельца', items: extra });
  }
  const dev = !!state.user.isDeveloper;
  const viewOptions = [
    ['owner', 'Владелец'], ['admin', 'Администратор'], ['trainer', 'Преподаватель'],
    ['student', 'Ученик'], ['parent', 'Родитель']
  ];
  const activeRoute = (location.hash.replace(/^#\/?/, '').split(/[/?]/)[0]) || '';
  const navHtml = nav.map((group) => {
    const items = group.items.map((item) => `
      <button class="nav-item" data-route="${item.route}" type="button">
        ${icon(item.icon)}<span>${esc(item.label)}</span>
      </button>`).join('');
    if (!group.collapsed) {
      return `${group.label ? `<div class="nav-label">${esc(group.label)}</div>` : ''}${items}`;
    }
    const open = group.items.some((item) => item.route === activeRoute);
    return `
      <button class="nav-label nav-toggle" data-toggle="${esc(group.label)}" type="button" aria-expanded="${open}">
        <span>${esc(group.label)}</span><span class="nav-caret"></span>
      </button>
      <div data-nav-group="${esc(group.label)}"${open ? '' : ' hidden'}>${items}</div>`;
  }).join('');
  const bugButton = '<button class="btn btn-sm btn-block" data-act="bug" type="button" style="margin-top:6px">Сообщить об ошибке</button>';

  document.getElementById('app').innerHTML = `
    <div class="shell">
      <aside class="sidebar" id="sidebar">
        <div class="brand">
          ${logo(38)}
          <div><div class="brand-name">ТриадА</div><div class="brand-sub">личный кабинет</div></div>
        </div>
        ${dev ? `<div class="dev-panel">
          <div class="dev-panel-title">Режим разработчика</div>
          <div class="small muted" style="margin-bottom:6px">Только просмотр. Свой профиль — в «Пароль и профиль».</div>
          <label class="dev-panel-label">Интерфейс
            <select class="select" id="view-role">
              ${viewOptions.map(([value, label]) => `<option value="${value}"${value === state.user.role ? ' selected' : ''}>${label}</option>`).join('')}
            </select>
          </label>
          <button class="btn btn-sm btn-block" data-act="dev-view" type="button" style="margin-top:6px">Выбрать кабинет</button>
        </div>` : ''}
        <nav class="nav">${navHtml}</nav>
        <div class="sidebar-foot">
          <div class="user-mini">
            ${avatar(state.user.name)}
            <div><div class="nm">${esc(state.user.name)}</div><div class="rl">${esc(dev ? `Разработчик · ${roleLabel(state.user.role)}` : roleLabel(state.user.role))}</div></div>
          </div>
          <button class="btn btn-sm btn-block" data-act="my-notifications" type="button">Мои уведомления</button>
          ${dev
            ? '<button class="btn btn-sm btn-block" data-act="bug" data-bug-title="Сообщения об ошибках" data-bug-manage="1" type="button" style="margin-top:6px">Сообщения об ошибках</button>'
            : bugButton}
          <button class="btn btn-sm btn-block" data-act="profile" type="button" style="margin-top:6px">Пароль и профиль</button>
          <button class="btn btn-sm btn-block" data-act="install" type="button" style="margin-top:6px" hidden>Установить приложение</button>
          <button class="btn btn-ghost btn-sm btn-block" data-act="logout" type="button" style="margin-top:6px">Выйти</button>
        </div>
      </aside>
      <div class="scrim" id="scrim"></div>
      <div class="main">
        <header class="topbar">
          <button class="icon-btn burger" id="burger" type="button" aria-label="Меню">${icon('menu')}</button>
          <div class="title" id="page-title"></div>
          <div class="spacer"></div>
          ${['owner', 'admin', 'trainer'].includes(state.user.role) || isDeveloper() ? `<button class="icon-btn" data-act="search" type="button" aria-label="Поиск по школе" title="Поиск (Ctrl+K)">${icon('search')}</button>` : ''}
          <button class="icon-btn topbar-bell" data-route="notifications" type="button" aria-label="Уведомления" title="Уведомления">
            ${icon('bell')}<span class="icon-count" id="unread-badge"></span>
          </button>
          ${state.meta?.test_stand ? '<span class="badge bad" id="test-badge" title="Тестовый стенд: данные не боевые">ТЕСТ</span>' : ''}
          <span class="badge" id="today-badge" title="${esc(fmtDateFull(todayISO()))}"><span class="date-full">${esc(fmtDateFull(todayISO()))}</span><span class="date-short">${esc(fmtDateShort(todayISO()))}</span></span>
          <button class="icon-btn" data-act="profile" type="button" aria-label="Профиль">${avatar(state.user.name, 26)}</button>
        </header>
        <main class="content" id="view"></main>
      </div>
    </div>`;

  document.querySelectorAll('.nav-toggle').forEach((t) => {
    t.onclick = () => {
      const box = document.querySelector(`[data-nav-group="${t.dataset.toggle}"]`);
      box.hidden = !box.hidden;
      t.setAttribute('aria-expanded', String(!box.hidden));
    };
  });
  document.querySelectorAll('[data-route]').forEach((btn) => {
    btn.addEventListener('click', () => {
      location.hash = '#/' + btn.dataset.route;
      closeSidebar();
    });
  });
  document.querySelectorAll('[data-act="profile"]').forEach((b) => b.addEventListener('click', openProfile));
  document.querySelectorAll('[data-act="search"]').forEach((b) => b.addEventListener('click', openSearch));
  document.querySelectorAll('[data-act="dev-view"]').forEach((b) => b.addEventListener('click', openDeveloperMode));
  setupInstallButton();
  document.querySelectorAll('[data-act="bug"]').forEach((b) => b.addEventListener('click', () => openBugReport({
    title: b.dataset.bugTitle, manage: b.dataset.bugManage === '1'
  })));
  document.querySelectorAll('[data-act="my-notifications"]').forEach((b) => b.addEventListener('click', openMyNotifications));
  document.querySelectorAll('[data-act="logout"]').forEach((b) => b.addEventListener('click', logout));
  document.getElementById('view-role')?.addEventListener('change', (e) => {
    localStorage.setItem('triada.viewRole', e.target.value);
    // выбранный ранее пользователь относится к другой роли — сбрасываем его
    localStorage.removeItem('triada.viewUser');
    // у разных ролей разные стартовые страницы; убираем старый маршрут
    location.href = location.pathname + location.search;
  });

  const burger = document.getElementById('burger');
  burger.addEventListener('click', () => {
    setSidebarOpen(!document.getElementById('sidebar').classList.contains('open'));
  });
  document.getElementById('scrim').addEventListener('click', closeSidebar);
  setupSwipe();
}

/* Быстрый свайп от левого края Safari и Chrome понимают как команду «назад» и
   уводят со страницы раньше, чем страница заберёт жест. Пока палец лежит на полосе
   у края, в истории стоит своя запись с тем же адресом: «назад» возвращает на неё,
   адрес не меняется, а страница открывает меню вместо перехода. */
let guardOn = false;    // своя запись в истории уже стоит
let guardUrl = '';      // адрес, с которым она сделана
let guardTimer = 0;     // убрать запись, если «назад» не случился
let ignorePop = false;  // убираем свою запись сами

function armGuard() {
  if (guardOn) return;
  guardUrl = location.href;
  history.pushState({ edgeMenu: 1 }, '', guardUrl);
  guardOn = true;
  clearTimeout(guardTimer);
  guardTimer = setTimeout(dropGuard, 8000); // запись не держим дольше нужного
}

function dropGuard() {
  clearTimeout(guardTimer);
  guardTimer = 0;
  if (!guardOn) return;
  guardOn = false;
  if (location.href !== guardUrl) return; // страница уже ушла вперёд: запись не трогаем
  ignorePop = true;
  history.back(); // адрес тот же, поэтому экран не меняется
}

function scheduleGuardDrop() {
  if (!guardOn) return;
  clearTimeout(guardTimer);
  guardTimer = setTimeout(dropGuard, 300);
}

window.addEventListener('popstate', () => {
  if (ignorePop) { ignorePop = false; return; }
  clearTimeout(guardTimer);
  guardTimer = 0;
  if (!guardOn) return;
  guardOn = false;
  setSidebarOpen(true); // «назад» от края открывает меню
});

/* Свайп слева направо в любом месте экрана открывает меню на телефоне,
   свайп справа налево — закрывает. Меню идёт за пальцем; горизонтальный
   жест гасит прокрутку и возврат браузера. */
function setupSwipe() {
  const sidebar = document.getElementById('sidebar');
  const scrim = document.getElementById('scrim');
  if (!sidebar || !scrim) return;
  const mobile = () => window.matchMedia('(max-width: 780px)').matches;
  const modalOpen = () => !!document.querySelector('.modal-backdrop');
  // Зона у левого края задана в CSS переменной --edge: быстрый свайп оттуда
  // браузер может принять за «назад».
  const EDGE = parseFloat(getComputedStyle(document.documentElement).getPropertyValue('--edge')) || 28;
  const START = 6;   // сдвиг, после которого ясно направление жеста
  // Горизонтально прокручиваемые блоки (ленты, календарь) листаем как обычно.
  const inScroller = (el) => {
    for (let node = el; node && node !== document.body; node = node.parentElement) {
      if (node.scrollWidth > node.clientWidth + 4) {
        const ox = getComputedStyle(node).overflowX;
        if (ox === 'auto' || ox === 'scroll') return true;
      }
    }
    return false;
  };
  let width = 280;   // ширина меню
  let startX = 0;
  let startY = 0;
  let touchId = null;   // палец, который ведёт жест
  let closing = false;  // жест закрывает открытое меню
  let tracking = false;
  let decided = false;  // направление жеста уже ясно

  // Одна величина — доля открытого меню от 0 до 1. По ней же идёт затемнение.
  const show = (progress) => {
    const p = Math.max(0, Math.min(1, progress));
    sidebar.style.transform = `translateX(${(p - 1) * 100}%)`;
    // Пока палец ведёт меню, затемнение идёт за ним без задержки.
    scrim.style.transition = 'none';
    scrim.classList.toggle('show', p > 0);
    scrim.style.opacity = String(p);
  };
  // Встроенные стили убираем: дальше положение задаёт класс .open с переходом.
  const clear = () => {
    sidebar.style.transition = '';
    sidebar.style.transform = '';
    scrim.style.transition = '';
    scrim.style.opacity = '';
  };
  // Жест не наш (прокрутка или движение не в ту сторону): отпускаем его как обычно.
  const drop = () => {
    tracking = false;
    clear();
    if (!closing) scheduleGuardDrop();
  };
  const progressOf = (x) => (closing ? width + x - startX : x - startX) / width;
  // ищем именно тот палец, с которого начат жест
  const findTouch = (list) => {
    for (const t of list || []) if (t.identifier === touchId) return t;
    return null;
  };

  document.addEventListener('touchstart', (event) => {
    if (tracking) return; // второй палец не сбрасывает уже начатый жест
    closing = false;
    decided = false;
    if (!mobile() || modalOpen() || event.touches.length !== 1) return;
    const touch = event.touches[0];
    const target = event.target;
    if (sidebar.classList.contains('open')) {
      closing = true;
    } else {
      // В полях ввода, внутри меню и в лентах с горизонтальной прокруткой свайп не наш.
      if (target.closest('input, textarea, select, [contenteditable="true"], .sidebar')) return;
      if (inScroller(target)) return;
      if (touch.clientX <= EDGE) armGuard(); // страховка: быстрый свайп от края браузер считает «назад»
    }
    startX = touch.clientX;
    startY = touch.clientY;
    touchId = touch.identifier;
    width = sidebar.offsetWidth || 280;
    tracking = true;
    sidebar.style.transition = 'none'; // без задержки: меню движется за пальцем
  }, { passive: true });

  document.addEventListener('touchmove', (event) => {
    if (!tracking) return;
    const touch = findTouch(event.touches);
    if (!touch) return;
    const dx = touch.clientX - startX;
    const dy = touch.clientY - startY;
    if (!decided) {
      if (Math.abs(dx) < START && Math.abs(dy) < START) return;
      if (Math.abs(dy) >= Math.abs(dx)) { drop(); return; } // это прокрутка
      // открываем только движением вправо, закрываем только движением влево
      if ((closing && dx >= 0) || (!closing && dx <= 0)) { drop(); return; }
      decided = true;
    }
    // горизонтальный жест наш: гасим прокрутку и переход назад браузером
    if (event.cancelable) event.preventDefault();
    show(progressOf(touch.clientX));
  }, { passive: false });

  // Отпускание: меню открыто при доле 0.5 и больше. Без движения и при отмене
  // жеста состояние остаётся прежним.
  const finish = (event, cancelled) => {
    const touch = findTouch(event.changedTouches);
    if (!tracking || !touch) return; // отпустили не тот палец — жест продолжается
    tracking = false;
    const open = cancelled || !decided ? closing : progressOf(touch.clientX) >= 0.5;
    clear();
    setSidebarOpen(open);
    // При отмене жест забрал браузер: запись истории нужна, «назад» ещё придёт.
    if (!cancelled) scheduleGuardDrop();
  };

  document.addEventListener('touchend', (event) => finish(event, false), { passive: true });
  document.addEventListener('touchcancel', (event) => finish(event, true), { passive: true });
}

/* Положение меню и затемнение задаёт один класс .open. */
function setSidebarOpen(open) {
  const sidebar = document.getElementById('sidebar');
  const scrim = document.getElementById('scrim');
  if (sidebar) {
    sidebar.classList.toggle('open', open);
    if (!open) {
      sidebar.style.transition = '';
      sidebar.style.transform = '';
    }
  }
  if (scrim) scrim.classList.toggle('show', open);
}

function closeSidebar() {
  setSidebarOpen(false);
}

/* ---------- инструкция ---------- */
function openHelp() {
  const role = state.user?.role || 'student';
  const common = `
    <p class="small muted">Кнопка «Инструкция» есть в разделе «Пароль и профиль». Если что-то не получается — нажмите «Сообщить об ошибке».</p>`;
  const sections = {
    owner: [
      ['Панель', 'Показывает занятия на сегодня, доход и расходы за месяц, долги, новые заявки и неотмеченные посещения. Начинайте день с неё.'],
      ['Расписание и посещения', 'Создавайте занятия вручную или по шаблонам. В карточке занятия отмечайте посещения, меняйте тему и комментарий для учеников.'],
      ['Ученики и группы', 'Создавайте учеников, родителей и преподавателей. В группах назначайте нескольких преподавателей и состав учеников.'],
      ['Деньги', 'Принимайте оплату, оформляйте абонементы, подтверждайте заявки, следите за должниками и зарплатами.'],
      ['Настройки и копии', 'В разделе «Школа» настраивайте контакты, площадки и автоматическую скидку. Регулярно проверяйте автокопии и скачивайте базу.'],
      ['Форс-мажор', 'Приостановка блокирует будущие занятия выбранной площадки. После возобновления будущие комментарии к занятиям очищаются автоматически.'],
      ['Инструкция', 'Показывает эту памятку. Раздел «Журнал» помогает понять, кто и когда изменил данные.']
    ],
    admin: [
      ['Ученики и родители', 'Добавляйте учеников, привязывайте родителей к детям и указывайте площадку. Доступ ограничен выбранными площадками.'],
      ['Оплаты', 'Принимайте оплату, оформляйте абонементы и подтверждайте заявки учеников и родителей.'],
      ['Заявки', 'Проверяйте сумму и способ оплаты. После подтверждения создаётся платёж, а для нового абонемента — запись абонемента.'],
      ['Объявления', 'Публикуйте изменения для учеников, родителей или преподавателей.'],
      ['Помощь', 'Если данных нет на экране — проверьте выбранную площадку и обновите страницу. О проблеме сообщите владельцу.' ]
    ],
    trainer: [
      ['Мои занятия', 'В календаре видны занятия, где вы основной или дополнительный преподаватель. Нажмите на занятие, чтобы отметить посещения.'],
      ['Посещения', '«Был» и «Опоздал» списывают занятие с абонемента. «Уважительная» не списывает. «Прогул» зависит от настройки школы.'],
      ['Мои ученики', 'Показывает учеников ваших групп, контакты и статистику посещений.'],
      ['Зарплата', 'Показывает начисление, выплаты и остаток за выбранный месяц. Если цифры не совпадают — сообщите владельцу.'],
      ['Помощь', 'Расписание на месяц открывается в разделе «Мои занятия». Если занятие не видно — проверьте, что вас добавили в преподаватели группы.' ]
    ],
    student: [
      ['Главная', 'Ближайшее занятие, остаток абонемента, долг и посещения за месяц.'],
      ['Расписание', 'Смотрите свои занятия и подтверждайте участие: «Буду», «Не буду», «Опоздаю» или «Болею».'],
      ['Абонементы', 'Проверяйте срок, остаток занятий, скидку и долг.'],
      ['Оплата', 'Выберите абонемент и группу до оплаты. Если абонемент уже действует, новый начнётся после его окончания. После перевода отправьте заявку.'],
      ['Помощь', 'Пароль и телефон можно изменить в профиле. Если не видите группу или абонемент — обратитесь к администратору.' ]
    ],
    parent: [
      ['Дети', 'На главной и в разделах оплаты переключайтесь между детьми.' ],
      ['Расписание', 'Смотрите занятия ребёнка и подтверждайте участие.' ],
      ['Абонементы', 'Проверяйте остаток, срок, скидку и задолженность по каждому ребёнку.' ],
      ['Оплата', 'Выберите абонемент и группу ребёнка до оплаты. Если по группе уже есть действующий абонемент, новый станет продлением.' ],
      ['Помощь', 'Если ребёнок не привязан к вашему профилю — попросите администратора школы добавить его.' ]
    ]
  };
  const rows = sections[role] || sections.student;
  const m = openModal({
    title: `Инструкция · ${roleLabel(role)}`,
    wide: true,
    content: `${common}<div style="display:flex;flex-direction:column;gap:12px">${rows.map(([title, text]) => `
      <div><div class="strong">${esc(title)}</div><div class="small muted" style="margin-top:3px">${esc(text)}</div></div>`).join('')}</div>`,
    footer: '<button class="btn btn-primary" data-act="close" type="button">Понятно</button>'
  });
  m.root.querySelector('[data-act="close"]').onclick = () => m.close();
}

/* ---------- профиль ---------- */
async function openProfile() {
  // разработчик всегда видит и меняет свой профиль, даже в режиме просмотра
  const dev = isDeveloper();
  let me = state.user;
  if (dev) {
    const own = await api.get('/api/me/profile').then((r) => r.user).catch(() => null);
    me = {
      name: own?.full_name || '—', role: 'developer', login: own?.login || '—',
      phone: own?.phone || '', email: own?.email || ''
    };
  }
  const m = openModal({
    title: 'Профиль и пароль',
    content: `
      <div class="kv"><span class="k">ФИО</span><span>${esc(me.name)}</span></div>
      <div class="kv"><span class="k">Роль</span><span>${esc(roleLabel(me.role))}</span></div>
      <div class="kv"><span class="k">Логин</span><span class="mono">${esc(me.login)}</span></div>
      <div class="section-title">Контакты</div>
      <div class="form-row">
        ${field({ name: 'phone', label: 'Телефон', value: me.phone || '' })}
        ${field({ name: 'email', label: 'Email', type: 'email', value: me.email || '' })}
      </div>
      <button class="btn" data-act="save-contacts" type="button">Сохранить контакты</button>
      <div class="section-title">Уведомления на устройстве</div>
      <div id="push-settings"><div class="small muted">Проверяем…</div></div>
      ${dev ? '' : `<div class="section-title">Календарь занятий</div>
      <div id="calendar-export"><div class="small muted">Проверяем…</div></div>`}
      <div class="section-title">Смена пароля</div>
      <div class="form-row">
        ${field({ name: 'current', label: 'Текущий пароль', type: 'password', required: true })}
        ${field({ name: 'next', label: 'Новый пароль', type: 'password', required: true })}
      </div>
      <button class="btn" data-act="change-password" type="button">Сменить пароль</button>
      <div class="section-title">Вид интерфейса</div>
      <div id="ui-prefs"></div>
      <div class="section-title">Помощь</div>
      <button class="btn" data-act="open-help" type="button">Инструкция</button>`
  });
  const root = m.root;
  root.querySelector('[data-act="save-contacts"]').onclick = async () => {
    const v = formValues(root);
    try {
      await api.put('/api/me/profile', { phone: v.phone, email: v.email });
      me.phone = v.phone;
      me.email = v.email;
      if (!dev) { state.user.phone = v.phone; state.user.email = v.email; }
      toast('Контакты сохранены', 'good');
    } catch (e) { toast(e.message, 'bad'); }
  };
  root.querySelector('[data-act="change-password"]').onclick = async () => {
    const v = formValues(root);
    try {
      await api.post('/api/auth/password', { current: v.current, next: v.next });
      toast('Пароль изменён', 'good');
      m.close();
    } catch (e) { toast(e.message, 'bad'); }
  };
  root.querySelector('[data-act="open-help"]').onclick = () => {
    m.close();
    openHelp();
  };
  mountPushSettings(root.querySelector('#push-settings'));
  mountCalendarExport(root.querySelector('#calendar-export'));
  mountUiPrefs(root.querySelector('#ui-prefs'));
}

/* Подписка на расписание в календаре телефона: постоянная ссылка и файл .ics. */
async function mountCalendarExport(box) {
  if (!box) return;
  const load = async () => {
    try {
      const info = await api.get('/api/me/calendar');
      const url = `${location.origin}${info.path}`;
      box.innerHTML = `
        <p class="small muted">Добавьте занятия в календарь телефона: скопируйте ссылку и выберите в календаре «Подписаться на календарь» (или «Добавить по URL»).</p>
        <input class="input" id="calendar-url" readonly value="${esc(url)}">
        <div style="display:flex;gap:8px;flex-wrap:wrap;margin-top:8px">
          <button class="btn btn-primary" data-act="calendar-copy" type="button">Скопировать ссылку</button>
          <a class="btn" href="${esc(info.path)}">Скачать .ics</a>
          <button class="btn btn-sm" data-act="calendar-reset" type="button">Обновить ссылку</button>
        </div>`;
      const input = box.querySelector('#calendar-url');
      box.querySelector('[data-act="calendar-copy"]').onclick = async () => {
        try {
          if (navigator.clipboard?.writeText) await navigator.clipboard.writeText(url);
          else { input.select(); document.execCommand('copy'); }
          toast('Ссылка скопирована', 'good');
        } catch {
          input.select();
          toast('Не удалось скопировать — выделите ссылку и скопируйте вручную', 'bad');
        }
      };
      box.querySelector('[data-act="calendar-reset"]').onclick = async () => {
        if (!(await confirmBox('Обновить ссылку? Старая ссылка перестанет работать, и календарь нужно будет подключить заново.', {
          title: 'Обновление ссылки', okText: 'Обновить'
        }))) return;
        try {
          await api.post('/api/me/calendar/reset');
          toast('Новая ссылка готова', 'good');
          await load();
        } catch (e) { toast(e.message, 'bad'); }
      };
    } catch (e) {
      box.innerHTML = errorNotice(e);
    }
  };
  await load();
}

/* ---------- вид интерфейса ---------- */
function mountUiPrefs(box) {
  if (!box) return;
  let prefs = normalizePrefs(state.user.uiPrefs);
  let timer = 0;

  // значок в шапке меняется сразу, без перезагрузки страницы
  const refreshBrand = () => {
    document.querySelectorAll('.sidebar .brand > .brand-mark').forEach((el) => {
      const size = Number(el.getAttribute('width')) || 38;
      el.outerHTML = iconMarkup(prefs.icon, size);
    });
  };

  const commit = (delay = 0) => {
    clearTimeout(timer);
    state.user.uiPrefs = JSON.stringify(prefs);
    applyUiPrefs(prefs);
    refreshBrand();
    const send = async () => {
      try {
        const res = await api.put('/api/me/ui', prefs);
        if (res?.uiPrefs) state.user.uiPrefs = res.uiPrefs;
      } catch (e) { toast(e.message, 'bad'); }
    };
    if (delay > 0) timer = setTimeout(send, delay);
    else send();
  };

  const render = () => {
    box.innerHTML = `
      <div class="ui-label">Значок приложения</div>
      <div class="ui-icons">
        ${UI_ICONS.map((ic) => `<button type="button" class="ui-icon-btn${ic.id === prefs.icon ? ' active' : ''}" data-icon="${ic.id}" title="${esc(ic.label)}" aria-label="${esc(ic.label)}">
          ${iconMarkup(ic.id, 36)}<span>${esc(ic.label)}</span></button>`).join('')}
      </div>
      <div class="ui-label">Цветовая тема</div>
      <div class="chips">
        ${UI_THEMES.map((t) => `<button type="button" class="chip${t.id === prefs.theme ? ' active' : ''}" data-theme="${t.id}">
          <i class="ui-dot${t.bg ? '' : ' custom'}"${t.bg ? ` style="background:linear-gradient(135deg, ${t.bg} 45%, ${t.accent} 55%)"` : ''}></i>${esc(t.label)}</button>`).join('')}
      </div>
      <div class="ui-custom"${prefs.theme === 'custom' ? '' : ' hidden'}>
        <label class="ui-color-field"><span>Цвет акцента</span>
          <input type="color" data-ui-color="accent" value="${prefs.accent}"></label>
        <label class="ui-color-field"><span>Цвет фона</span>
          <input type="color" data-ui-color="bg" value="${prefs.bg}"></label>
        ${UI_EXTRA_COLORS.map((c) => `<label class="ui-color-field"><span>${esc(c.label)}</span>
          <input type="color" data-ui-color="${c.id}" value="${prefs[c.id]}"></label>`).join('')}
      </div>
      <div class="form-hint" style="margin:4px 0 0">Вид сохраняется в вашем профиле и виден только вам.</div>`;

    box.querySelectorAll('[data-icon]').forEach((btn) => {
      btn.onclick = () => {
        prefs = { ...prefs, icon: btn.dataset.icon };
        render();
        commit();
        toast('Значок изменён', 'good');
      };
    });
    box.querySelectorAll('[data-theme]').forEach((btn) => {
      btn.onclick = () => {
        const t = UI_THEMES.find((x) => x.id === btn.dataset.theme);
        if (!t) return;
        // в «свои цвета» переходим с цветами текущей темы
        prefs = t.bg
          ? { ...prefs, theme: t.id, accent: t.accent, bg: t.bg }
          : { ...prefs, theme: 'custom' };
        render();
        commit();
        toast('Тема изменена', 'good');
      };
    });
    const applyCustom = () => {
      const next = { ...prefs };
      box.querySelectorAll('[data-ui-color]').forEach((inp) => {
        const key = inp.dataset.uiColor;
        if (key && inp.value) next[key] = inp.value;
      });
      prefs = next;
      commit(350);
    };
    box.querySelectorAll('[data-ui-color]').forEach((inp) => {
      inp.oninput = applyCustom;
      inp.onchange = () => { applyCustom(); toast('Цвета сохранены', 'good'); };
    });
  };
  render();
}

/* ---------- push-уведомления ---------- */
function pushSupported() {
  return 'serviceWorker' in navigator && 'PushManager' in window && window.isSecureContext;
}

function pushKeyBytes(value) {
  const text = String(value || '');
  const pad = '='.repeat((4 - (text.length % 4)) % 4);
  const raw = atob(text.replace(/-/g, '+').replace(/_/g, '/') + pad);
  return Uint8Array.from(raw, (ch) => ch.charCodeAt(0));
}

function pushUnsupportedHint() {
  if (isIos()) {
    return 'На iPhone уведомления работают только в установленном приложении: «Поделиться» → «На экран „Домой“», затем откройте его с этого ярлыка. Нужен адрес по HTTPS.';
  }
  return 'Нужен защищённый адрес (HTTPS) или localhost. По локальной сети http://192.168.x.x браузер уведомления не разрешает.';
}

async function mountPushSettings(box) {
  if (!box) return;
  if (!pushSupported()) {
    box.innerHTML = `<p class="small muted">Этот браузер не поддерживает push-уведомления. ${esc(pushUnsupportedHint())}</p>`;
    return;
  }

  let sub = null;
  try {
    sub = await (await navigator.serviceWorker.ready).pushManager.getSubscription();
  } catch { /* подписки ещё нет */ }

  let info = { key: '', devices: 0 };
  let devices = [];
  let prefs = [];
  const load = async () => {
    const [key, list, pref] = await Promise.all([
      api.get('/api/push/key'),
      api.post('/api/push/devices', { endpoint: sub ? sub.endpoint : '' }),
      api.get('/api/push/prefs')
    ]);
    info = key;
    devices = list.items || [];
    prefs = (pref.items || []).filter((p) => p.applicable);
  };
  try { await load(); } catch (e) { box.innerHTML = errorNotice(e); return; }

  let note = '';

  const render = () => {
    box.innerHTML = `
      <p class="small muted">Важные события — резервные копии, напоминания, оплаты и отмены занятий — приходят на это устройство, даже когда кабинет закрыт.</p>
      ${note ? `<div class="form-hint" style="margin:0 0 10px">${esc(note)}</div>` : ''}
      <div class="kv"><span class="k">Это устройство</span><span>${sub ? 'подключено' : 'не подключено'}</span></div>
      ${Number(info.devices) > 0 ? `<div class="kv"><span class="k">Всего устройств</span><span>${Number(info.devices)}</span></div>` : ''}
      <button class="btn ${sub ? '' : 'btn-primary'}" data-act="push-toggle" type="button">${sub ? 'Отключить на этом устройстве' : 'Включить уведомления'}</button>
      ${devices.length ? `<div class="section-title">Устройства</div>
        ${devices.map((d) => `<div class="small" style="display:flex;gap:8px;justify-content:space-between;align-items:center;padding:3px 0">
          <span>${esc(d.name)}${d.current ? ' · это устройство' : ''}
            <span class="muted"> · добавлено ${esc((d.created_at || '').slice(0, 10))}${d.last_ok ? ` · последний push ${esc(d.last_ok.slice(0, 10))}` : ' · push ещё не приходил'}</span></span>
          ${d.current ? '' : `<button class="btn btn-sm" data-revoke="${d.id}" type="button">Отключить</button>`}
        </div>`).join('')}` : ''}
      ${prefs.length ? `<div class="section-title">Какие уведомления присылать</div>
        ${prefs.map((p) => `<label class="small" style="display:flex;gap:8px;align-items:center;padding:2px 0">
          <input type="checkbox" data-pref="${esc(p.key)}" ${p.enabled ? 'checked' : ''}>
          <span>${esc(p.title)}</span></label>`).join('')}
        <p class="small muted" style="margin:6px 0 0">Отключённое не приходит ни в кабинет, ни в push.</p>` : ''}`;

    box.querySelector('[data-act="push-toggle"]').onclick = toggle;
    box.querySelectorAll('[data-revoke]').forEach((btn) => {
      btn.onclick = async () => {
        btn.disabled = true;
        try {
          await api.post('/api/push/revoke', { id: Number(btn.dataset.revoke) });
          await load();
          render();
          toast('Устройство отключено', 'good');
        } catch (e) { toast(e.message, 'bad'); btn.disabled = false; }
      };
    });
    box.querySelectorAll('[data-pref]').forEach((cb) => {
      cb.onchange = async () => {
        try {
          await api.post('/api/push/prefs', { evt: cb.dataset.pref, enabled: cb.checked });
          toast(cb.checked ? 'Уведомления включены' : 'Уведомления отключены', 'good');
        } catch (e) { cb.checked = !cb.checked; toast(e.message, 'bad'); }
      };
    });
  };

  const toggle = async (event) => {
    const btn = event.currentTarget;
    btn.disabled = true;
    note = '';
    try {
      if (sub) {
        const previous = sub;
        await api.post('/api/push/unsubscribe', { endpoint: sub.endpoint });
        sub = null;
        await previous.unsubscribe().catch(() => {});
        toast('Уведомления отключены', 'good');
      } else {
        let permission = Notification.permission;
        if (permission === 'default') permission = await Notification.requestPermission();
        if (permission !== 'granted') {
          note = 'Браузер запретил уведомления. Разрешите их в настройках сайта и попробуйте снова.';
        } else {
          const reg = await navigator.serviceWorker.ready;
          const created = await reg.pushManager.subscribe({
            userVisibleOnly: true,
            applicationServerKey: pushKeyBytes(info.key)
          });
          try {
            await api.post('/api/push/subscribe', created.toJSON());
            sub = created;
            toast('Уведомления включены', 'good');
          } catch (err) {
            await created.unsubscribe().catch(() => {});
            throw err;
          }
        }
      }
    } catch (err) {
      note = err?.name === 'NotAllowedError'
        ? 'Браузер запретил уведомления для этого сайта.'
        : (err?.message || 'Не удалось изменить подписку');
    }
    try { await load(); } catch { /* список обновится при следующем открытии */ }
    render();
  };

  render();
}

/* Подписка на этом устройстве могла обновиться (например, после обновления браузера). */
async function syncPushSubscription() {
  if (!pushSupported() || Notification.permission !== 'granted') return;
  try {
    const reg = await navigator.serviceWorker.ready;
    const sub = await reg.pushManager.getSubscription();
    if (sub) await api.post('/api/push/subscribe', sub.toJSON());
  } catch { /* уведомления не должны мешать входу и работе */ }
}

/* Значок приложения и колокольчик в шапке: сколько непрочитанных. */
async function refreshUnreadBadge() {
  let count;
  try {
    // своя учётная запись: раздел /api/ops закрыт от администратора и тренера
    const d = await api.get('/api/me/notifications/count');
    count = Number(d.unread) || 0;
  } catch { return; }
  const badge = document.getElementById('unread-badge');
  if (badge) badge.textContent = count ? (count > 99 ? '99+' : String(count)) : '';
  if (typeof navigator.setAppBadge === 'function') {
    try {
      if (count > 0) await navigator.setAppBadge(count);
      else await navigator.clearAppBadge();
    } catch { /* значок не должен мешать работе */ }
  }
}
window.addEventListener('triada:unread', refreshUnreadBadge);

/* Режим разработчика: выбор кабинета отдельно от своего профиля. */
function openDeveloperMode() {
  const m = openModal({
    title: 'Режим разработчика',
    content: `
      <p class="small muted">Школьные данные открываются только для чтения. Свой профиль и пароль меняются в разделе «Пароль и профиль».</p>
      <div id="dev-view-box"><div class="empty">Загрузка…</div></div>`,
    footer: '<button class="btn btn-primary" data-act="close" type="button">Понятно</button>'
  });
  mountDeveloperView(m.root.querySelector('#dev-view-box'));
  m.root.querySelector('[data-act="close"]').onclick = () => m.close();
}

/* Переключение на интерфейс конкретного пользователя (режим разработчика). */
async function mountDeveloperView(box) {
  let users = [];
  try {
    users = await api.get('/api/dev/users');
  } catch (e) {
    box.innerHTML = errorNotice(e);
    return;
  }
  const stored = Number(localStorage.getItem('triada.viewUser')) || 0;
  const current = users.find((u) => Number(u.id) === stored);
  const groups = [
    ['owner', 'Владельцы'], ['admin', 'Администраторы'], ['trainer', 'Преподаватели'],
    ['parent', 'Родители'], ['student', 'Ученики']
  ];
  const options = groups.map(([role, label]) => {
    const list = users.filter((u) => u.role === role);
    if (!list.length) return '';
    return `<optgroup label="${esc(label)}">${list.map((u) =>
      `<option value="${Number(u.id)}"${Number(u.id) === stored ? ' selected' : ''}>${esc(u.full_name)} · ${esc(u.login)}</option>`).join('')}</optgroup>`;
  }).join('');

  box.innerHTML = `
    <div class="field">
      <label>Открыть кабинет как</label>
      <select class="select" id="dev-view-user">
        <option value="">— по роли: ${esc(roleLabel(state.user.role))} —</option>
        ${options}
      </select>
      <div class="form-hint" style="margin-top:0">Выбранный пользователь видит только свои данные. Школьные данные в режиме разработчика только для чтения; доступны обновление и откат сборки и базы.</div>
    </div>
    <div class="small muted" style="margin-bottom:12px">Сейчас: ${current
      ? `<b>${esc(current.full_name)}</b> · ${esc(roleLabel(current.role))}`
      : `интерфейс роли «${esc(roleLabel(state.user.role))}»`}</div>`;

  box.querySelector('#dev-view-user').onchange = (e) => {
    const user = users.find((u) => Number(u.id) === Number(e.target.value));
    if (user) {
      localStorage.setItem('triada.viewUser', String(user.id));
      localStorage.setItem('triada.viewRole', user.role);
    } else {
      localStorage.removeItem('triada.viewUser');
    }
    location.href = location.pathname + location.search;
  };
}

async function logout() {
  try { await api.post('/api/auth/logout'); } catch { /* ignore */ }
  state.user = null;
  state.meta = null;
  applyUiPrefs(null);
  location.hash = '';
  document.getElementById('app').innerHTML = '';
  await boot();
}

/* ---------- маршрутизация ---------- */
function setActive(route) {
  document.querySelectorAll('.nav-item').forEach((el) => {
    el.classList.toggle('active', el.dataset.route === route);
  });
}

/* Раздел открыт, если роль его допускает и владелец не снял право в карточке. */
function canOpenRoute(route) {
  const def = ROUTES[route];
  if (!def) return false;
  if (def.permission && !can(def.permission)) return false;
  // разделы владельца открываются администратору только выданным правом
  if (def.owner && !isOwner() && !(def.permission && can(def.permission))) return false;
  if (def.staff && !canManage()) return false;
  return true;
}

/* Первый доступный раздел: после закрытия прав текущий может быть недоступен. */
function firstRoute() {
  const preferred = defaultRoute();
  if (canOpenRoute(preferred)) return preferred;
  return Object.keys(ROUTES).find(canOpenRoute) || preferred;
}

async function renderRoute() {
  if (!state.user) return;
  const route = (location.hash.replace(/^#\/?/, '').split('?')[0] || firstRoute());
  if (route === 'ops') { location.hash = '#/monitoring'; return; }
  let def = ROUTES[route];
  if (!canOpenRoute(route)) {
    location.hash = '#/' + firstRoute();
    return;
  }
  closeSidebar();
  setActive(route);
  const title = typeof def.title === 'function' ? def.title() : def.title;
  document.getElementById('page-title').textContent = title;
  const view = document.getElementById('view');
  view.innerHTML = '<div class="empty">Загрузка…</div>';
  try {
    await def.render(view);
  } catch (e) {
    view.innerHTML = e?.status === 0
      ? '<div class="empty">Данные появятся, когда восстановится связь.</div>'
      : errorNotice(e);
  }
  window.scrollTo(0, 0);
}

async function boot() {
  applyUiPrefs(null);
  try {
    state.user = await api.get('/api/auth/me');
  } catch {
    state.user = null;
  }
  if (!state.user) {
    if (!state.meta) {
      try { await loadMeta(); } catch { /* сервер недоступен */ }
    }
    applyTestStand();
    renderLogin();
    return;
  }
  applyUiPrefs(state.user.uiPrefs);
  if (!state.meta) await loadMeta();
  applyTestStand();
  if (state.user.mustChangePassword) {
    renderPasswordChange();
    return;
  }
  if (!document.getElementById('view')) renderShell();
  if (!location.hash) location.hash = '#/' + firstRoute();
  else await renderRoute();
  syncPushSubscription();
  refreshUnreadBadge();
}

window.addEventListener('triada:unauthorized', () => {
  if (!state.user) return;
  state.user = null;
  state.meta = null;
  toast('Сессия истекла, войдите снова', 'bad');
  document.getElementById('app').innerHTML = '';
  boot();
});

window.addEventListener('hashchange', renderRoute);

/* ---------- связь и установка приложения ---------- */
let installPrompt = null;
window.addEventListener('beforeinstallprompt', (e) => {
  e.preventDefault();
  installPrompt = e;
  const btn = document.querySelector('[data-act="install"]');
  if (btn) btn.hidden = !['student', 'parent', 'trainer'].includes(state.user?.role);
});

function isIos() {
  return /iphone|ipad|ipod/i.test(navigator.userAgent) && !window.MSStream;
}

function setupInstallButton() {
  const btn = document.querySelector('[data-act="install"]');
  if (!btn) return;
  const role = state.user?.role;
  const standalone = window.matchMedia?.('(display-mode: standalone)').matches || navigator.standalone;
  if (!['student', 'parent', 'trainer'].includes(role) || standalone) { btn.hidden = true; return; }
  // до установки Chrome/Edge присылают beforeinstallprompt; в Safari его нет — даём инструкцию
  btn.hidden = !installPrompt && !isIos();
  btn.onclick = async () => {
    if (installPrompt) {
      installPrompt.prompt();
      try { await installPrompt.userChoice; } catch { /* пользователь мог закрыть */ }
      installPrompt = null;
      btn.hidden = true;
      return;
    }
    const m = openModal({
      title: 'Установить приложение',
      content: `<p class="muted">В Safari нажмите «Поделиться» <b>⎋</b> внизу экрана и выберите «На экран „Домой“». В Chrome откройте меню ⋮ и выберите «Установить приложение».</p>
        <p class="small muted">Адрес для телефона показан в окне сервера: http://192.168.x.x:5080. Для установки нужен HTTPS или localhost; в локальной сети пользуйтесь ярлыком на главном экране.</p>`,
      footer: '<button class="btn btn-primary" data-act="close" type="button">Понятно</button>'
    });
    m.root.querySelector('[data-act="close"]').onclick = () => m.close();
  };
}

function setupConnectivity() {
  const banner = document.createElement('div');
  banner.id = 'net-banner';
  banner.className = 'net-banner';
  banner.hidden = true;
  banner.textContent = 'Нет связи с сервером. Проверьте, что компьютер школы включён, — данные появятся автоматически.';
  document.body.appendChild(banner);
  const set = (online) => { banner.hidden = online; };
  window.addEventListener('online', () => set(true));
  window.addEventListener('offline', () => set(false));
  window.addEventListener('triada:online', () => set(true));
  window.addEventListener('triada:offline', () => set(false));
  set(navigator.onLine);
}
window.addEventListener('keydown', (e) => {
  if (!(e.ctrlKey || e.metaKey) || String(e.key).toLowerCase() !== 'k') return;
  if (!state.user || !['owner', 'admin', 'trainer'].includes(state.user.role)) return;
  e.preventDefault();
  openSearch();
});
setupConnectivity();

if ('serviceWorker' in navigator && (location.protocol === 'https:' || ['localhost', '127.0.0.1'].includes(location.hostname))) {
  // телефон не должен оставаться на старом service worker: всегда проверяем новый файл
  navigator.serviceWorker.register('/sw.js', { updateViaCache: 'none' })
    .then((reg) => {
      reg.update();
      // повторяем квитанции показа, которые не ушли с телефона раньше
      const worker = reg.active || navigator.serviceWorker.controller;
      if (worker) worker.postMessage({ type: 'flush-receipts' });
    })
    .catch(() => {});
}

boot();
