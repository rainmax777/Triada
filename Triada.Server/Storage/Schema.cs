using Microsoft.Data.Sqlite;

namespace Triada.Data;

/// <summary>Схема базы данных ТриадА.</summary>
public static class Schema
{
    public const string Ddl = """
CREATE TABLE IF NOT EXISTS users (
  id            INTEGER PRIMARY KEY AUTOINCREMENT,
  role          TEXT NOT NULL,              -- owner | admin | developer | trainer | student | parent
  full_name     TEXT NOT NULL,
  login         TEXT NOT NULL UNIQUE,
  phone         TEXT NOT NULL DEFAULT '',
  email         TEXT NOT NULL DEFAULT '',
  password_hash TEXT NOT NULL,
  password_salt TEXT NOT NULL,
  must_change_password INTEGER NOT NULL DEFAULT 0, -- временный пароль: сменить при входе
  active        INTEGER NOT NULL DEFAULT 1,
  note          TEXT NOT NULL DEFAULT '',
  created_at    TEXT NOT NULL,
  last_seen_at  TEXT NOT NULL DEFAULT '',  -- последняя активность (сохраняется после выхода)
  last_ip       TEXT NOT NULL DEFAULT '',  -- адрес последней активности
  ui_prefs      TEXT NOT NULL DEFAULT ''   -- вид интерфейса: значок, тема, свои цвета (JSON)
);

-- точечные права администраторов и разработчиков: отметки владельца из карточки
CREATE TABLE IF NOT EXISTS user_permissions (
  user_id    INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
  permission TEXT NOT NULL,
  allowed    INTEGER NOT NULL DEFAULT 1,
  PRIMARY KEY (user_id, permission)
);

CREATE TABLE IF NOT EXISTS students (
  user_id      INTEGER PRIMARY KEY REFERENCES users(id) ON DELETE CASCADE,
  location_id  INTEGER REFERENCES locations(id) ON DELETE SET NULL,
  birth_date   TEXT NOT NULL DEFAULT '',
  address      TEXT NOT NULL DEFAULT '',
  source       TEXT NOT NULL DEFAULT '',
  trial_date   TEXT NOT NULL DEFAULT '',
  medical_note TEXT NOT NULL DEFAULT '',
  status       TEXT NOT NULL DEFAULT 'active',  -- active | paused | left
  can_pay      INTEGER NOT NULL DEFAULT 0,      -- 1: ученик оплачивает сам, даже если есть родитель
  payment_promise_on TEXT NOT NULL DEFAULT ''   -- дата, когда обещали оплатить
);

CREATE TABLE IF NOT EXISTS trainers (
  user_id        INTEGER PRIMARY KEY REFERENCES users(id) ON DELETE CASCADE,
  specialization TEXT NOT NULL DEFAULT '',
  pay_type       TEXT NOT NULL DEFAULT 'percent', -- percent | per_lesson | fixed
  pay_value      REAL NOT NULL DEFAULT 0,
  hired_on       TEXT NOT NULL DEFAULT '',
  bio            TEXT NOT NULL DEFAULT ''
);

CREATE TABLE IF NOT EXISTS admins (
  user_id  INTEGER PRIMARY KEY REFERENCES users(id) ON DELETE CASCADE,
  salary   REAL NOT NULL DEFAULT 0,
  hired_on TEXT NOT NULL DEFAULT '',
  note     TEXT NOT NULL DEFAULT ''
);

CREATE TABLE IF NOT EXISTS parent_links (
  parent_id  INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
  student_id INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
  relation   TEXT NOT NULL DEFAULT '',
  PRIMARY KEY (parent_id, student_id)
);

-- администратор может быть привязан к одной или нескольким площадкам;
-- отсутствие строк означает доступ ко всей школе
CREATE TABLE IF NOT EXISTS admin_locations (
  user_id     INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
  location_id INTEGER NOT NULL REFERENCES locations(id) ON DELETE CASCADE,
  PRIMARY KEY (user_id, location_id)
);
CREATE INDEX IF NOT EXISTS ix_admin_locations_location ON admin_locations(location_id);

CREATE TABLE IF NOT EXISTS directions (
  id          INTEGER PRIMARY KEY AUTOINCREMENT,
  name        TEXT NOT NULL,
  color       TEXT NOT NULL DEFAULT '#FF4B2B',
  description TEXT NOT NULL DEFAULT '',
  active      INTEGER NOT NULL DEFAULT 1
);

CREATE TABLE IF NOT EXISTS locations (
  id      INTEGER PRIMARY KEY AUTOINCREMENT,
  name    TEXT NOT NULL,
  city    TEXT NOT NULL DEFAULT '',
  address TEXT NOT NULL DEFAULT '',
  note    TEXT NOT NULL DEFAULT '',
  active  INTEGER NOT NULL DEFAULT 1
);

CREATE TABLE IF NOT EXISTS groups (
  id           INTEGER PRIMARY KEY AUTOINCREMENT,
  name         TEXT NOT NULL,
  direction_id INTEGER REFERENCES directions(id) ON DELETE SET NULL,
  trainer_id   INTEGER REFERENCES users(id) ON DELETE SET NULL,
  trainer_ids  TEXT NOT NULL DEFAULT '',   -- несколько преподавателей: id через запятую
  location_id  INTEGER REFERENCES locations(id) ON DELETE SET NULL,
  level        TEXT NOT NULL DEFAULT '',
  capacity     INTEGER NOT NULL DEFAULT 15,
  note         TEXT NOT NULL DEFAULT '',
  active       INTEGER NOT NULL DEFAULT 1
);

CREATE TABLE IF NOT EXISTS enrollments (
  id         INTEGER PRIMARY KEY AUTOINCREMENT,
  student_id INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
  group_id   INTEGER NOT NULL REFERENCES groups(id) ON DELETE CASCADE,
  started_on TEXT NOT NULL DEFAULT '',
  ended_on   TEXT NOT NULL DEFAULT '',
  active     INTEGER NOT NULL DEFAULT 1,
  UNIQUE (student_id, group_id)
);

CREATE TABLE IF NOT EXISTS schedule_slots (
  id           INTEGER PRIMARY KEY AUTOINCREMENT,
  group_id     INTEGER NOT NULL REFERENCES groups(id) ON DELETE CASCADE,
  trainer_id   INTEGER REFERENCES users(id) ON DELETE SET NULL,
  trainer_ids  TEXT NOT NULL DEFAULT '',   -- несколько преподавателей: id через запятую
  location_id  INTEGER REFERENCES locations(id) ON DELETE SET NULL,
  weekday      INTEGER NOT NULL DEFAULT 0,  -- 0 = понедельник ... 6 = воскресенье
  start_time   TEXT NOT NULL DEFAULT '18:00',
  duration_min INTEGER NOT NULL DEFAULT 60,
  room         TEXT NOT NULL DEFAULT '',
  valid_from   TEXT NOT NULL DEFAULT '',
  valid_to     TEXT NOT NULL DEFAULT '',
  active       INTEGER NOT NULL DEFAULT 1
);

CREATE TABLE IF NOT EXISTS lessons (
  id           INTEGER PRIMARY KEY AUTOINCREMENT,
  group_id     INTEGER REFERENCES groups(id) ON DELETE SET NULL,
  slot_id      INTEGER REFERENCES schedule_slots(id) ON DELETE SET NULL,
  trainer_id   INTEGER REFERENCES users(id) ON DELETE SET NULL,
  trainer_ids  TEXT NOT NULL DEFAULT '',   -- несколько преподавателей: id через запятую
  location_id  INTEGER REFERENCES locations(id) ON DELETE SET NULL,
  starts_at    TEXT NOT NULL,               -- yyyy-MM-ddTHH:mm (местное время)
  duration_min INTEGER NOT NULL DEFAULT 60,
  topic        TEXT NOT NULL DEFAULT '',
  status       TEXT NOT NULL DEFAULT 'planned', -- planned | done | cancelled
  price_single REAL NOT NULL DEFAULT 0,
  note         TEXT NOT NULL DEFAULT '',
  notice       TEXT NOT NULL DEFAULT '',
  cancelled_by_closure INTEGER,
  closure_previous_notice TEXT NOT NULL DEFAULT '',
  updated_at   TEXT NOT NULL DEFAULT '',
  created_by   INTEGER,
  created_at   TEXT NOT NULL DEFAULT ''
);
CREATE INDEX IF NOT EXISTS ix_lessons_start ON lessons(starts_at);
CREATE UNIQUE INDEX IF NOT EXISTS ux_lessons_group_start ON lessons(group_id, starts_at);

CREATE TABLE IF NOT EXISTS attendance (
  lesson_id       INTEGER NOT NULL REFERENCES lessons(id) ON DELETE CASCADE,
  student_id      INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
  status          TEXT NOT NULL DEFAULT 'present', -- present | late | absent | excused
  comment         TEXT NOT NULL DEFAULT '',
  subscription_id INTEGER REFERENCES subscriptions(id) ON DELETE SET NULL,
  marked_by       INTEGER,
  marked_at       TEXT NOT NULL DEFAULT '',
  PRIMARY KEY (lesson_id, student_id)
);

CREATE TABLE IF NOT EXISTS lesson_rsvp (
  lesson_id  INTEGER NOT NULL REFERENCES lessons(id) ON DELETE CASCADE,
  student_id INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
  status     TEXT NOT NULL DEFAULT 'will', -- will | no | late | sick
  comment    TEXT NOT NULL DEFAULT '',
  updated_by INTEGER,
  updated_at TEXT NOT NULL DEFAULT '',
  PRIMARY KEY (lesson_id, student_id)
);
CREATE INDEX IF NOT EXISTS ix_lesson_rsvp_lesson ON lesson_rsvp(lesson_id);

-- подтверждение посещения прошедшего занятия учеником или родителем
CREATE TABLE IF NOT EXISTS attendance_confirm (
  lesson_id  INTEGER NOT NULL REFERENCES lessons(id) ON DELETE CASCADE,
  student_id INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
  status     TEXT NOT NULL DEFAULT 'yes', -- yes = был, no = не был
  comment    TEXT NOT NULL DEFAULT '',
  updated_at TEXT NOT NULL DEFAULT '',    -- кто и когда — в журнале действий
  PRIMARY KEY (lesson_id, student_id)
);

CREATE TABLE IF NOT EXISTS tariffs (
  id            INTEGER PRIMARY KEY AUTOINCREMENT,
  name          TEXT NOT NULL,
  direction_id  INTEGER REFERENCES directions(id) ON DELETE SET NULL,
  kind          TEXT NOT NULL DEFAULT 'lessons', -- trial | single | lessons | monthly
  duration_min  INTEGER NOT NULL DEFAULT 60,     -- длительность занятия: 60 (1 ч) | 90 (1,5 ч)
  auto_groups   INTEGER NOT NULL DEFAULT 1,      -- подбирать группы автоматически
  price         REAL NOT NULL DEFAULT 0,
  lessons_count INTEGER NOT NULL DEFAULT 0,      -- 0 = без ограничения по количеству
  duration_days INTEGER NOT NULL DEFAULT 30,
  freeze_days   INTEGER NOT NULL DEFAULT 0,
  description   TEXT NOT NULL DEFAULT '',
  active        INTEGER NOT NULL DEFAULT 1
);

-- тарифы, доступные конкретной группе (если привязок нет — действуют тарифы направления)
CREATE TABLE IF NOT EXISTS group_tariffs (
  group_id  INTEGER NOT NULL REFERENCES groups(id) ON DELETE CASCADE,
  tariff_id INTEGER NOT NULL REFERENCES tariffs(id) ON DELETE CASCADE,
  auto      INTEGER NOT NULL DEFAULT 0,  -- 1 = привязка подобрана автоматически по направлению и длительности
  PRIMARY KEY (group_id, tariff_id)
);
CREATE INDEX IF NOT EXISTS ix_group_tariffs_tariff ON group_tariffs(tariff_id);

CREATE TABLE IF NOT EXISTS subscriptions (
  id            INTEGER PRIMARY KEY AUTOINCREMENT,
  student_id    INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
  tariff_id     INTEGER REFERENCES tariffs(id) ON DELETE SET NULL,
  group_id      INTEGER REFERENCES groups(id) ON DELETE SET NULL,
  purchased_on  TEXT NOT NULL DEFAULT '',
  starts_on     TEXT NOT NULL DEFAULT '',
  ends_on       TEXT NOT NULL DEFAULT '',
  lessons_total INTEGER NOT NULL DEFAULT 0,
  lessons_left  INTEGER NOT NULL DEFAULT 0,
  base_price    REAL NOT NULL DEFAULT 0,
  price         REAL NOT NULL DEFAULT 0,
  discount_percent REAL NOT NULL DEFAULT 0,
  discount_type TEXT NOT NULL DEFAULT '', -- individual | automatic
  amount_paid   REAL NOT NULL DEFAULT 0,
  status        TEXT NOT NULL DEFAULT 'active', -- active | frozen | finished | cancelled
  frozen_from   TEXT NOT NULL DEFAULT '',       -- дата начала текущей заморозки
  frozen_until  TEXT NOT NULL DEFAULT '',       -- плановая дата возобновления (фактическая — после возобновления)
  comment       TEXT NOT NULL DEFAULT '',
  created_by    INTEGER,
  created_at    TEXT NOT NULL DEFAULT ''
);
CREATE INDEX IF NOT EXISTS ix_subs_student ON subscriptions(student_id);

-- история заморозок абонемента: пауза, причина, сколько дней зачтено
CREATE TABLE IF NOT EXISTS subscription_freezes (
  id              INTEGER PRIMARY KEY AUTOINCREMENT,
  subscription_id INTEGER NOT NULL REFERENCES subscriptions(id) ON DELETE CASCADE,
  starts_on       TEXT NOT NULL DEFAULT '',
  ends_on         TEXT NOT NULL DEFAULT '',   -- фактическая дата возобновления; пусто = идёт сейчас
  days            INTEGER NOT NULL DEFAULT 0, -- зачтённые дни (после возобновления)
  planned_days    INTEGER NOT NULL DEFAULT 0,
  reason          TEXT NOT NULL DEFAULT '',
  created_by      INTEGER,
  created_at      TEXT NOT NULL,
  resumed_by      INTEGER,
  resumed_at      TEXT NOT NULL DEFAULT ''
);
CREATE INDEX IF NOT EXISTS ix_sub_freezes_sub ON subscription_freezes(subscription_id);

CREATE TABLE IF NOT EXISTS payments (
  id              INTEGER PRIMARY KEY AUTOINCREMENT,
  student_id      INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
  subscription_id INTEGER REFERENCES subscriptions(id) ON DELETE SET NULL,
  invoice_id      INTEGER,
  amount          REAL NOT NULL DEFAULT 0,
  method          TEXT NOT NULL DEFAULT 'cash', -- cash | card | transfer | online
  paid_on         TEXT NOT NULL DEFAULT '',
  purpose         TEXT NOT NULL DEFAULT '',
  comment         TEXT NOT NULL DEFAULT '',
  received_by     INTEGER,
  created_at      TEXT NOT NULL DEFAULT ''
);
CREATE INDEX IF NOT EXISTS ix_payments_date ON payments(paid_on);

CREATE TABLE IF NOT EXISTS invoices (
  id              INTEGER PRIMARY KEY AUTOINCREMENT,
  student_id      INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
  subscription_id INTEGER REFERENCES subscriptions(id) ON DELETE SET NULL,
  lesson_id       INTEGER REFERENCES lessons(id) ON DELETE CASCADE, -- счёт за разовое посещение
  title           TEXT NOT NULL DEFAULT '',
  amount          REAL NOT NULL DEFAULT 0,
  due_on          TEXT NOT NULL DEFAULT '',
  status          TEXT NOT NULL DEFAULT 'open', -- open | paid | cancelled
  comment         TEXT NOT NULL DEFAULT '',
  created_by      INTEGER,
  created_at      TEXT NOT NULL DEFAULT ''
);

CREATE TABLE IF NOT EXISTS payment_requests (
  id              INTEGER PRIMARY KEY AUTOINCREMENT,
  student_id      INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
  created_by      INTEGER,
  tariff_id       INTEGER REFERENCES tariffs(id) ON DELETE SET NULL,
  group_id        INTEGER REFERENCES groups(id) ON DELETE SET NULL,
  amount          REAL NOT NULL DEFAULT 0,
  subscription_id INTEGER,
  invoice_id      INTEGER,
  method          TEXT NOT NULL DEFAULT 'transfer',
  comment         TEXT NOT NULL DEFAULT '',
  status          TEXT NOT NULL DEFAULT 'new', -- new | confirmed | rejected
  created_at      TEXT NOT NULL DEFAULT '',
  processed_by    INTEGER,
  processed_at    TEXT NOT NULL DEFAULT '',
  payment_id      INTEGER
);

CREATE TABLE IF NOT EXISTS expenses (
  id          INTEGER PRIMARY KEY AUTOINCREMENT,
  category    TEXT NOT NULL DEFAULT 'other', -- rent | equipment | repair | salary | marketing | other
  title       TEXT NOT NULL DEFAULT '',
  amount      REAL NOT NULL DEFAULT 0,
  spent_on    TEXT NOT NULL DEFAULT '',
  location_id INTEGER REFERENCES locations(id) ON DELETE SET NULL,
  trainer_id  INTEGER REFERENCES users(id) ON DELETE SET NULL,
  comment     TEXT NOT NULL DEFAULT '',
  created_by  INTEGER,
  created_at  TEXT NOT NULL DEFAULT ''
);

CREATE TABLE IF NOT EXISTS announcements (
  id          INTEGER PRIMARY KEY AUTOINCREMENT,
  title       TEXT NOT NULL,
  body        TEXT NOT NULL DEFAULT '',
  audience    TEXT NOT NULL DEFAULT 'all', -- all | trainers | students | parents | group
  group_id    INTEGER REFERENCES groups(id) ON DELETE SET NULL,
  location_id INTEGER REFERENCES locations(id) ON DELETE SET NULL,
  pinned      INTEGER NOT NULL DEFAULT 0,
  created_by  INTEGER,
  created_at  TEXT NOT NULL DEFAULT ''
);

CREATE TABLE IF NOT EXISTS school_closures (
  id                   INTEGER PRIMARY KEY AUTOINCREMENT,
  starts_on            TEXT NOT NULL,
  location_id          INTEGER REFERENCES locations(id) ON DELETE SET NULL,
  paused_at            TEXT NOT NULL DEFAULT '',
  ends_on              TEXT NOT NULL DEFAULT '',
  reason               TEXT NOT NULL DEFAULT '',
  status               TEXT NOT NULL DEFAULT 'active', -- active | resumed
  auto_resume          INTEGER NOT NULL DEFAULT 0,
  days_shifted         INTEGER NOT NULL DEFAULT 0,
  lessons_cancelled    INTEGER NOT NULL DEFAULT 0,
  subscriptions_extended INTEGER NOT NULL DEFAULT 0,
  announcement_id      INTEGER,
  resume_announcement_id INTEGER,
  created_by           INTEGER,
  created_at           TEXT NOT NULL DEFAULT '',
  resumed_at           TEXT NOT NULL DEFAULT ''
);
CREATE INDEX IF NOT EXISTS ix_school_closures_status ON school_closures(status);
CREATE TABLE IF NOT EXISTS closure_subscriptions (
  closure_id      INTEGER NOT NULL REFERENCES school_closures(id) ON DELETE CASCADE,
  subscription_id INTEGER NOT NULL REFERENCES subscriptions(id) ON DELETE CASCADE,
  PRIMARY KEY (closure_id, subscription_id)
);

CREATE TABLE IF NOT EXISTS settings (
  key   TEXT PRIMARY KEY,
  value TEXT NOT NULL DEFAULT ''
);

CREATE TABLE IF NOT EXISTS sessions (
  token      TEXT PRIMARY KEY,
  user_id    INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
  created_at TEXT NOT NULL,
  expires_at TEXT NOT NULL,
  user_agent TEXT NOT NULL DEFAULT '',
  ip         TEXT NOT NULL DEFAULT '',
  last_seen_at TEXT NOT NULL DEFAULT ''
);

CREATE TABLE IF NOT EXISTS audit_log (
  id        INTEGER PRIMARY KEY AUTOINCREMENT,
  user_id   INTEGER,
  action    TEXT NOT NULL,
  entity    TEXT NOT NULL DEFAULT '',
  entity_id INTEGER,
  details   TEXT NOT NULL DEFAULT '',
  at        TEXT NOT NULL
);

-- обращения об ошибках: доступны автору и разработчику/владельцу
CREATE TABLE IF NOT EXISTS bug_reports (
  id              INTEGER PRIMARY KEY AUTOINCREMENT,
  user_id         INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
  role            TEXT NOT NULL DEFAULT '',
  page            TEXT NOT NULL DEFAULT '',
  message         TEXT NOT NULL,
  screenshot_file TEXT NOT NULL DEFAULT '',
  screenshot_name TEXT NOT NULL DEFAULT '',
  screenshot_type TEXT NOT NULL DEFAULT '',
  status          TEXT NOT NULL DEFAULT 'new', -- new | answered | resolved
  reply           TEXT NOT NULL DEFAULT '',
  replied_by      INTEGER,
  replied_at      TEXT NOT NULL DEFAULT '',
  app_version     TEXT NOT NULL DEFAULT '', -- версия сборки в момент обращения
  resolved_at     TEXT NOT NULL DEFAULT '',
  resolved_by     INTEGER,
  deleted_at      TEXT NOT NULL DEFAULT '', -- корзина: запись скрыта, но восстановима
  deleted_by      INTEGER,
  created_at      TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS ix_bug_reports_user ON bug_reports(user_id);
CREATE INDEX IF NOT EXISTS ix_bug_reports_status ON bug_reports(status);

-- защита от повторной отправки (двойной клик, обрыв связи): результат первого запроса
CREATE TABLE IF NOT EXISTS idempotency_keys (
  key        TEXT PRIMARY KEY,
  user_id    INTEGER,
  scope      TEXT NOT NULL DEFAULT '',
  result     TEXT NOT NULL DEFAULT '',
  created_at TEXT NOT NULL
);

-- защита от подбора паролей: счётчики неудачных входов по IP и по логину
CREATE TABLE IF NOT EXISTS login_throttle (
  key          TEXT PRIMARY KEY,
  fails        INTEGER NOT NULL DEFAULT 0,
  first_at     TEXT NOT NULL,
  locked_until TEXT NOT NULL DEFAULT '',
  updated_at   TEXT NOT NULL
);

-- уведомления и напоминания сотрудникам (каждому адресату своя запись)
CREATE TABLE IF NOT EXISTS notifications (
  id         INTEGER PRIMARY KEY AUTOINCREMENT,
  user_id    INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
  kind       TEXT NOT NULL DEFAULT 'info', -- info | warning | alert
  title      TEXT NOT NULL,
  body       TEXT NOT NULL DEFAULT '',
  link       TEXT NOT NULL DEFAULT '',
  dedupe_key TEXT NOT NULL DEFAULT '',
  created_at TEXT NOT NULL,
  read_at    TEXT NOT NULL DEFAULT ''
);
CREATE INDEX IF NOT EXISTS ix_notifications_user ON notifications(user_id, read_at);
CREATE UNIQUE INDEX IF NOT EXISTS ux_notifications_dedupe ON notifications(user_id, dedupe_key)
  WHERE dedupe_key <> '';

-- подписки устройств на push-уведомления (ПК и телефоны, Web Push)
CREATE TABLE IF NOT EXISTS push_subscriptions (
  id         INTEGER PRIMARY KEY AUTOINCREMENT,
  user_id    INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
  endpoint   TEXT NOT NULL UNIQUE,
  p256dh     TEXT NOT NULL,
  auth       TEXT NOT NULL,
  user_agent TEXT NOT NULL DEFAULT '',
  created_at TEXT NOT NULL,
  last_ok    TEXT NOT NULL DEFAULT ''  -- последняя успешная доставка (для чистки мёртвых устройств)
);
CREATE INDEX IF NOT EXISTS ix_push_user ON push_subscriptions(user_id);

-- попытки доставки push: одна строка на пару «уведомление × устройство»
CREATE TABLE IF NOT EXISTS push_deliveries (
  id              INTEGER PRIMARY KEY AUTOINCREMENT,
  notification_id INTEGER NOT NULL REFERENCES notifications(id) ON DELETE CASCADE,
  subscription_id INTEGER NOT NULL,
  user_id         INTEGER NOT NULL,
  status          TEXT NOT NULL DEFAULT 'pending', -- pending | held | retry | sent | digest | failed | gone
  attempts        INTEGER NOT NULL DEFAULT 0,
  code            INTEGER NOT NULL DEFAULT 0,
  error           TEXT NOT NULL DEFAULT '',
  next_at         TEXT NOT NULL DEFAULT '',
  shown_at        TEXT NOT NULL DEFAULT '', -- квитанция: плашка показана на устройстве
  created_at      TEXT NOT NULL,
  updated_at      TEXT NOT NULL DEFAULT '',
  UNIQUE(notification_id, subscription_id)
);
CREATE INDEX IF NOT EXISTS ix_push_delivery_due ON push_deliveries(status, next_at);
CREATE INDEX IF NOT EXISTS ix_push_delivery_notification ON push_deliveries(notification_id);

-- личные предпочтения: какие события человек получает (по умолчанию — все)
CREATE TABLE IF NOT EXISTS notification_prefs (
  user_id INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
  evt     TEXT NOT NULL,
  enabled INTEGER NOT NULL DEFAULT 1,
  PRIMARY KEY (user_id, evt)
);

-- лист ожидания: ученик ждёт место в группе
CREATE TABLE IF NOT EXISTS waitlist (
  id           INTEGER PRIMARY KEY AUTOINCREMENT,
  student_id   INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
  group_id     INTEGER NOT NULL REFERENCES groups(id) ON DELETE CASCADE,
  desired_from TEXT NOT NULL DEFAULT '',
  comment      TEXT NOT NULL DEFAULT '',
  status       TEXT NOT NULL DEFAULT 'waiting', -- waiting | offered | enrolled | cancelled
  created_by   INTEGER,
  created_at   TEXT NOT NULL,
  updated_at   TEXT NOT NULL DEFAULT ''
);
CREATE INDEX IF NOT EXISTS ix_waitlist_group ON waitlist(group_id, status);

-- воронка пробных занятий
CREATE TABLE IF NOT EXISTS trials (
  id           INTEGER PRIMARY KEY AUTOINCREMENT,
  name         TEXT NOT NULL,
  phone        TEXT NOT NULL DEFAULT '',
  direction_id INTEGER REFERENCES directions(id) ON DELETE SET NULL,
  location_id  INTEGER REFERENCES locations(id) ON DELETE SET NULL,
  scheduled_at TEXT NOT NULL DEFAULT '',
  status       TEXT NOT NULL DEFAULT 'new', -- new | scheduled | attended | converted | declined
  comment      TEXT NOT NULL DEFAULT '',
  student_id   INTEGER REFERENCES users(id) ON DELETE SET NULL,
  created_by   INTEGER,
  created_at   TEXT NOT NULL,
  updated_at   TEXT NOT NULL DEFAULT ''
);
CREATE INDEX IF NOT EXISTS ix_trials_status ON trials(status);

-- журнал импортов из Excel
CREATE TABLE IF NOT EXISTS import_log (
  id         INTEGER PRIMARY KEY AUTOINCREMENT,
  user_id    INTEGER,
  file_name  TEXT NOT NULL DEFAULT '',
  rows       INTEGER NOT NULL DEFAULT 0,
  created    INTEGER NOT NULL DEFAULT 0,
  skipped    INTEGER NOT NULL DEFAULT 0,
  errors     TEXT NOT NULL DEFAULT '',
  at         TEXT NOT NULL
);

-- подписка на календарь: постоянная ссылка для календаря телефона
CREATE TABLE IF NOT EXISTS calendar_tokens (
  token      TEXT PRIMARY KEY,
  user_id    INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
  created_at TEXT NOT NULL
);
CREATE UNIQUE INDEX IF NOT EXISTS ux_calendar_tokens_user ON calendar_tokens(user_id);

-- недоступность преподавателя: отпуск, больничный или другая причина на даты
CREATE TABLE IF NOT EXISTS trainer_absences (
  id         INTEGER PRIMARY KEY AUTOINCREMENT,
  trainer_id INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
  from_on    TEXT NOT NULL,
  to_on      TEXT NOT NULL,
  kind       TEXT NOT NULL DEFAULT 'vacation', -- vacation | sick | other
  note       TEXT NOT NULL DEFAULT '',
  created_by INTEGER,
  created_at TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS ix_trainer_absences_trainer ON trainer_absences(trainer_id, from_on, to_on);

-- заявки на заморозку абонемента из личного кабинета: администратор подтверждает
CREATE TABLE IF NOT EXISTS freeze_requests (
  id              INTEGER PRIMARY KEY AUTOINCREMENT,
  subscription_id INTEGER NOT NULL REFERENCES subscriptions(id) ON DELETE CASCADE,
  student_id      INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
  created_by      INTEGER,
  days            INTEGER NOT NULL DEFAULT 0,
  reason          TEXT NOT NULL DEFAULT '',
  status          TEXT NOT NULL DEFAULT 'new', -- new | confirmed | rejected
  comment         TEXT NOT NULL DEFAULT '',
  created_at      TEXT NOT NULL DEFAULT '',
  processed_by    INTEGER,
  processed_at    TEXT NOT NULL DEFAULT ''
);
CREATE INDEX IF NOT EXISTS ix_freeze_requests_sub ON freeze_requests(subscription_id, status);
-- у абонемента может быть только одна заявка на заморозку в ожидании
CREATE UNIQUE INDEX IF NOT EXISTS ux_freeze_requests_pending ON freeze_requests(subscription_id)
  WHERE status='new';

-- домашние задания: группе или одному ученику
CREATE TABLE IF NOT EXISTS homework (
  id          INTEGER PRIMARY KEY AUTOINCREMENT,
  group_id    INTEGER REFERENCES groups(id) ON DELETE CASCADE,
  student_id  INTEGER REFERENCES users(id) ON DELETE CASCADE,
  title       TEXT NOT NULL,
  description TEXT NOT NULL DEFAULT '',
  due_on      TEXT NOT NULL DEFAULT '',
  created_by  INTEGER,
  created_at  TEXT NOT NULL DEFAULT ''
);
CREATE INDEX IF NOT EXISTS ix_homework_group ON homework(group_id);
CREATE INDEX IF NOT EXISTS ix_homework_student ON homework(student_id);

-- отметки выполнения домашних заданий учеником или родителем
CREATE TABLE IF NOT EXISTS homework_done (
  homework_id INTEGER NOT NULL REFERENCES homework(id) ON DELETE CASCADE,
  student_id  INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
  done        INTEGER NOT NULL DEFAULT 1,
  comment     TEXT NOT NULL DEFAULT '',
  marked_by   INTEGER,
  marked_at   TEXT NOT NULL DEFAULT '',
  PRIMARY KEY (homework_id, student_id)
);

-- фото и видео из карточки ученика; файлы лежат в папке media рядом с базой
CREATE TABLE IF NOT EXISTS student_media (
  id            INTEGER PRIMARY KEY AUTOINCREMENT,
  student_id    INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
  kind          TEXT NOT NULL DEFAULT 'photo', -- photo | video
  title         TEXT NOT NULL DEFAULT '',
  comment       TEXT NOT NULL DEFAULT '',
  file_name     TEXT NOT NULL DEFAULT '',
  original_name TEXT NOT NULL DEFAULT '',
  mime          TEXT NOT NULL DEFAULT '',
  size          INTEGER NOT NULL DEFAULT 0,
  uploaded_by   INTEGER,
  created_at    TEXT NOT NULL DEFAULT ''
);
CREATE INDEX IF NOT EXISTS ix_student_media_student ON student_media(student_id);

-- онлайн-оплата через платёжный сервис (ЮKassa): от создания до зачисления
CREATE TABLE IF NOT EXISTS online_payments (
  id                  INTEGER PRIMARY KEY AUTOINCREMENT,
  student_id          INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
  created_by          INTEGER,
  processed_by        INTEGER,
  payment_request_id  INTEGER,
  tariff_id           INTEGER,
  group_id            INTEGER,
  subscription_id     INTEGER,
  invoice_id          INTEGER,
  amount              REAL NOT NULL DEFAULT 0,
  currency            TEXT NOT NULL DEFAULT 'RUB',
  provider            TEXT NOT NULL DEFAULT 'yookassa',
  provider_payment_id TEXT NOT NULL DEFAULT '',
  confirmation_url    TEXT NOT NULL DEFAULT '',
  receipt_contact     TEXT NOT NULL DEFAULT '', -- email или телефон покупателя для чека 54-ФЗ
  status              TEXT NOT NULL DEFAULT 'pending', -- pending | waiting | processing | succeeded | canceled | failed
  description         TEXT NOT NULL DEFAULT '',
  payment_id          INTEGER,
  paid_at             TEXT NOT NULL DEFAULT '',
  error               TEXT NOT NULL DEFAULT '',
  created_at          TEXT NOT NULL DEFAULT '',
  updated_at          TEXT NOT NULL DEFAULT '',
  sync_requested_at   TEXT NOT NULL DEFAULT '', -- время последней ручной проверки статуса
  expires_at          TEXT NOT NULL DEFAULT '', -- срок действия ссылки на оплату (пусто — без срока)
  autopay             INTEGER NOT NULL DEFAULT 0, -- автоплатёж с сохранённой карты
  receipt_state       TEXT NOT NULL DEFAULT '', -- регистрация чека в ЮKassa: pending | succeeded | canceled
  save_method         INTEGER NOT NULL DEFAULT 0 -- сохранить карту для автоплатежей после оплаты
);
CREATE INDEX IF NOT EXISTS ix_online_payments_student ON online_payments(student_id, id DESC);
CREATE UNIQUE INDEX IF NOT EXISTS ux_online_payments_provider ON online_payments(provider_payment_id)
  WHERE provider_payment_id <> '';

-- журнал уведомлений (вебхуков) платёжного сервиса
CREATE TABLE IF NOT EXISTS online_payment_events (
  id                  INTEGER PRIMARY KEY AUTOINCREMENT,
  online_payment_id   INTEGER,
  online_refund_id    INTEGER,
  provider            TEXT NOT NULL DEFAULT 'yookassa',
  provider_payment_id TEXT NOT NULL DEFAULT '',
  event               TEXT NOT NULL DEFAULT '',
  status              TEXT NOT NULL DEFAULT '',
  payload             TEXT NOT NULL DEFAULT '',
  ip                  TEXT NOT NULL DEFAULT '',
  created_at          TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS ix_online_payment_events_payment ON online_payment_events(online_payment_id);

-- сохранённая карта для автоплатежей: одна на ученика (номер карты и ключ хранит ЮKassa)
CREATE TABLE IF NOT EXISTS saved_payment_methods (
  id         INTEGER PRIMARY KEY AUTOINCREMENT,
  student_id INTEGER NOT NULL UNIQUE REFERENCES users(id) ON DELETE CASCADE,
  method_id  TEXT NOT NULL DEFAULT '', -- payment_method_id в ЮKassa
  title      TEXT NOT NULL DEFAULT '',
  created_at TEXT NOT NULL DEFAULT ''
);

-- возвраты онлайн-платежей через ЮKassa: полная сумма или часть
CREATE TABLE IF NOT EXISTS online_refunds (
  id                 INTEGER PRIMARY KEY AUTOINCREMENT,
  online_payment_id  INTEGER NOT NULL REFERENCES online_payments(id) ON DELETE CASCADE,
  provider           TEXT NOT NULL DEFAULT 'yookassa',
  provider_refund_id TEXT NOT NULL DEFAULT '',
  amount             REAL NOT NULL DEFAULT 0,
  currency           TEXT NOT NULL DEFAULT 'RUB',
  status             TEXT NOT NULL DEFAULT 'pending', -- pending | processing | succeeded | canceled | failed
  reason             TEXT NOT NULL DEFAULT '',
  payment_id         INTEGER, -- отрицательный платёж в payments: возврат уменьшает оплаты ученика
  created_by         INTEGER,
  processed_by       INTEGER,
  error              TEXT NOT NULL DEFAULT '',
  created_at         TEXT NOT NULL DEFAULT '',
  updated_at         TEXT NOT NULL DEFAULT ''
);
CREATE INDEX IF NOT EXISTS ix_online_refunds_payment ON online_refunds(online_payment_id, id);
CREATE UNIQUE INDEX IF NOT EXISTS ux_online_refunds_provider ON online_refunds(provider_refund_id)
  WHERE provider_refund_id <> '';
""";

    public static void Apply(SqliteConnection c)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = Ddl;
        cmd.ExecuteNonQuery();

        // миграция уже существующих баз: поля публичного комментария и времени обновления
        foreach (var sql in new[]
                 {
                     "ALTER TABLE lessons ADD COLUMN notice TEXT NOT NULL DEFAULT ''",
                     "ALTER TABLE lessons ADD COLUMN updated_at TEXT NOT NULL DEFAULT ''",
                     "ALTER TABLE subscriptions ADD COLUMN base_price REAL NOT NULL DEFAULT 0",
                     "ALTER TABLE subscriptions ADD COLUMN discount_percent REAL NOT NULL DEFAULT 0",
                     "ALTER TABLE subscriptions ADD COLUMN discount_type TEXT NOT NULL DEFAULT ''",
                     "ALTER TABLE students ADD COLUMN location_id INTEGER",
                     "ALTER TABLE announcements ADD COLUMN location_id INTEGER",
                     "ALTER TABLE school_closures ADD COLUMN auto_resume INTEGER NOT NULL DEFAULT 0",
                     "ALTER TABLE school_closures ADD COLUMN paused_at TEXT NOT NULL DEFAULT ''",
                     "ALTER TABLE school_closures ADD COLUMN location_id INTEGER",
                     "ALTER TABLE lessons ADD COLUMN cancelled_by_closure INTEGER",
                     "ALTER TABLE lessons ADD COLUMN closure_previous_notice TEXT NOT NULL DEFAULT ''",
                     "ALTER TABLE groups ADD COLUMN trainer_ids TEXT NOT NULL DEFAULT ''",
                     "ALTER TABLE schedule_slots ADD COLUMN trainer_ids TEXT NOT NULL DEFAULT ''",
                     "ALTER TABLE lessons ADD COLUMN trainer_ids TEXT NOT NULL DEFAULT ''",
                     "ALTER TABLE subscriptions ADD COLUMN group_id INTEGER",
                     "ALTER TABLE subscriptions ADD COLUMN frozen_from TEXT NOT NULL DEFAULT ''",
                     "ALTER TABLE payment_requests ADD COLUMN tariff_id INTEGER",
                     "ALTER TABLE payment_requests ADD COLUMN group_id INTEGER",
                     "ALTER TABLE sessions ADD COLUMN last_seen_at TEXT NOT NULL DEFAULT ''",
                     "ALTER TABLE users ADD COLUMN must_change_password INTEGER NOT NULL DEFAULT 0",
                     "ALTER TABLE users ADD COLUMN last_seen_at TEXT NOT NULL DEFAULT ''",
                     "ALTER TABLE users ADD COLUMN last_ip TEXT NOT NULL DEFAULT ''",
                     "ALTER TABLE invoices ADD COLUMN lesson_id INTEGER",
                     "ALTER TABLE tariffs ADD COLUMN duration_min INTEGER NOT NULL DEFAULT 60",
                     "ALTER TABLE tariffs ADD COLUMN auto_groups INTEGER NOT NULL DEFAULT 1",
                     "ALTER TABLE group_tariffs ADD COLUMN auto INTEGER NOT NULL DEFAULT 0",
                     "ALTER TABLE bug_reports ADD COLUMN app_version TEXT NOT NULL DEFAULT ''",
                     "ALTER TABLE bug_reports ADD COLUMN resolved_at TEXT NOT NULL DEFAULT ''",
                     "ALTER TABLE bug_reports ADD COLUMN resolved_by INTEGER",
                     "ALTER TABLE bug_reports ADD COLUMN deleted_at TEXT NOT NULL DEFAULT ''",
                     "ALTER TABLE bug_reports ADD COLUMN deleted_by INTEGER",
                     "ALTER TABLE lessons ADD COLUMN original_trainer_id INTEGER",
                     "ALTER TABLE lessons ADD COLUMN substituted_at TEXT NOT NULL DEFAULT ''",
                     "ALTER TABLE notifications ADD COLUMN push_state TEXT NOT NULL DEFAULT ''",
                     "ALTER TABLE push_subscriptions ADD COLUMN last_ok TEXT NOT NULL DEFAULT ''",
                     "ALTER TABLE push_deliveries ADD COLUMN shown_at TEXT NOT NULL DEFAULT ''",
                     "ALTER TABLE students ADD COLUMN can_pay INTEGER NOT NULL DEFAULT 0",
                     "ALTER TABLE students ADD COLUMN payment_promise_on TEXT NOT NULL DEFAULT ''",
                     "ALTER TABLE users ADD COLUMN ui_prefs TEXT NOT NULL DEFAULT ''",
                     "ALTER TABLE online_payments ADD COLUMN receipt_contact TEXT NOT NULL DEFAULT ''",
                     "ALTER TABLE online_payment_events ADD COLUMN online_refund_id INTEGER",
                     "ALTER TABLE online_payments ADD COLUMN sync_requested_at TEXT NOT NULL DEFAULT ''",
                     "ALTER TABLE online_payments ADD COLUMN expires_at TEXT NOT NULL DEFAULT ''",
                     "ALTER TABLE online_payments ADD COLUMN autopay INTEGER NOT NULL DEFAULT 0",
                     "ALTER TABLE online_payments ADD COLUMN receipt_state TEXT NOT NULL DEFAULT ''",
                     "ALTER TABLE online_payments ADD COLUMN save_method INTEGER NOT NULL DEFAULT 0",
                     "ALTER TABLE subscriptions ADD COLUMN autopay INTEGER NOT NULL DEFAULT 0"
                 })
        {
            try { c.Exec(sql); }
            catch (SqliteException ex) when (ex.SqliteErrorCode == 1) { /* колонка уже есть */ }
        }

        // ученик без родителя оплачивает сам: флажок в карточке включён
        c.Exec("UPDATE students SET can_pay=1 WHERE user_id NOT IN (SELECT student_id FROM parent_links)");

        // старые записи с одним преподавателем дополняем новым полем
        c.Exec("UPDATE groups SET trainer_ids = CAST(trainer_id AS TEXT) WHERE trainer_ids='' AND trainer_id IS NOT NULL");
        c.Exec("UPDATE schedule_slots SET trainer_ids = CAST(trainer_id AS TEXT) WHERE trainer_ids='' AND trainer_id IS NOT NULL");
        c.Exec("UPDATE lessons SET trainer_ids = CAST(trainer_id AS TEXT) WHERE trainer_ids='' AND trainer_id IS NOT NULL");

        // если у ученика ровно одна активная группа, старый абонемент можно однозначно привязать к ней
        c.Exec("""
            UPDATE subscriptions
            SET group_id = (
                SELECT e.group_id FROM enrollments e
                WHERE e.student_id=subscriptions.student_id AND e.active=1
                LIMIT 1)
            WHERE group_id IS NULL
              AND (SELECT COUNT(DISTINCT e.group_id) FROM enrollments e
                   WHERE e.student_id=subscriptions.student_id AND e.active=1) = 1
            """);

        // счёт, созданный вместе с абонементом, повторял долг абонемента: закрываем старые неоплаченные счета
        c.Exec("""
            UPDATE invoices SET status='cancelled'
            WHERE status='open' AND subscription_id IS NOT NULL
              AND NOT EXISTS (SELECT 1 FROM payments p WHERE p.invoice_id=invoices.id)
            """);

        // подтверждения посещений храним за последний месяц и на будущее
        c.Exec("""
            DELETE FROM lesson_rsvp
            WHERE lesson_id IN (SELECT id FROM lessons WHERE datetime(starts_at) < datetime('now','-1 month'))
            """);
        c.Exec("""
            DELETE FROM attendance_confirm
            WHERE lesson_id IN (SELECT id FROM lessons WHERE datetime(starts_at) < datetime('now','-1 month'))
            """);

        // разовые посещения без абонемента раньше были только «виртуальным» долгом —
        // превращаем их в счета, чтобы долг можно было закрыть оплатой (однократно)
        if (c.Long("SELECT COUNT(*) FROM settings WHERE key='visit_invoices_migrated'") == 0)
        {
            c.Exec($"""
                INSERT INTO invoices(student_id, lesson_id, title, amount, due_on, status, comment, created_at)
                SELECT student_id, lesson_id, title, amount, due_on, 'open', '', datetime('now')
                FROM (
                    SELECT a.student_id, l.id AS lesson_id,
                           'Разовое занятие · ' || COALESCE(g.name, '') || ' · ' || replace(substr(l.starts_at, 1, 16), 'T', ' ') AS title,
                           {Pricing.SinglePriceSql} AS amount,
                           substr(l.starts_at, 1, 10) AS due_on
                    FROM attendance a
                    JOIN lessons l ON l.id = a.lesson_id
                    LEFT JOIN groups g ON g.id = l.group_id
                    WHERE a.subscription_id IS NULL AND a.status IN ('present','late') AND l.status <> 'cancelled'
                ) WHERE amount > 0
                """);
            c.Exec("INSERT OR IGNORE INTO settings(key,value) VALUES('visit_invoices_migrated', @v)", ("@v", Db.Now()));
        }

        // привязка тарифов к группам: однократно переносим действующую схему
        // (тарифы направления и общие тарифы) в явные привязки, дальше её ведёт администратор
        if (c.Long("SELECT COUNT(*) FROM settings WHERE key='group_tariffs_seeded'") == 0)
        {
            c.Exec("""
                INSERT OR IGNORE INTO group_tariffs(group_id, tariff_id)
                SELECT g.id, t.id FROM groups g JOIN tariffs t
                  ON t.active=1 AND (t.direction_id IS NULL OR t.direction_id = g.direction_id)
                WHERE t.kind IN ('lessons','monthly','single')
                """);
            c.Exec("INSERT OR IGNORE INTO settings(key,value) VALUES('group_tariffs_seeded', @v)", ("@v", Db.Now()));
        }

        // старые привязки были построены только по направлению — переводим их
        // в автоматические, чтобы дальше их пересобирала привязка по длительности занятия
        if (c.Long("SELECT COUNT(*) FROM settings WHERE key='group_tariffs_duration_migrated'") == 0)
        {
            // длительность старых тарифов берём из названия: «1.5 часа» → 90 минут
            c.Exec("""
                UPDATE tariffs SET duration_min = 90
                WHERE name LIKE '%1.5%' OR name LIKE '%1,5%' OR name LIKE '%90 мин%'
                """);
            c.Exec("UPDATE group_tariffs SET auto=1");
            c.Exec("INSERT OR IGNORE INTO settings(key,value) VALUES('group_tariffs_duration_migrated', @v)", ("@v", Db.Now()));
        }
        Pricing.SyncAutoBindings(c);

        // настройки по умолчанию (не перезаписываем существующие)
        var defaults = new (string Key, string Value)[]
        {
            ("school_name", "ТриадА"),
            ("school_tagline", "Школа танцев и ударного искусства"),
            ("phone", "+7 (977) 930-30-06"),
            ("site", "88triada88.orgs.biz"),
            ("payment_details", "Перевод по СБП: +7 (977) 930-30-06 (получатель — школа ТриадА). В комментарии укажите фамилию ученика и период абонемента."),
            ("sbp_payment_url", "https://qr.nspk.ru/AS1A000FPGGBTSVS84VRQ60HL0EB9DHJ?type=01&bank=100000000111&crc=5547"),
            ("online_payments_enabled", "0"),
            ("yookassa_shop_id", ""),
            ("yookassa_secret_key", ""),
            ("online_payments_return_url", ""),
            ("yookassa_receipt_enabled", "0"),
            ("yookassa_vat_code", "1"),
            ("online_link_hours", "48"),
            ("online_reminders_enabled", "1"),
            ("online_reminder_days", "5"),
            ("online_autopay_enabled", "1"),
            ("currency", "₽"),
            ("absent_deducts_lesson", "0"),
            ("subscription_warning_days", "7"),
            ("attendance_confirm_enabled", "1"),
            ("auto_discount_enabled", "1"),
            ("auto_discount_percent", "5"),
            ("auto_discount_min_paid", "2"),
            ("auto_discount_window_days", "180"),
            ("auto_discount_grace_days", "7"),
            ("owner_email", ""),
            ("notify_enabled", "1"),
            ("notify_subscription_days", "7"),
            ("notify_unmarked_hours", "24"),
            ("notify_quiet_from", "22"),
            ("notify_quiet_to", "8"),
            ("notify_keep", "200"),
            ("backup_alert_hours", "36"),
            ("conflict_block", "1"),
            ("alert_disk_free_gb", "5"),
            ("alert_memory_percent", "90"),
            ("alert_cpu_percent", "90"),
            ("privacy_screenshot_days", "180")
        };
        foreach (var (key, value) in defaults)
            c.Exec("INSERT OR IGNORE INTO settings(key,value) VALUES(@k,@v)", ("@k", key), ("@v", value));

        // вторая часть онлайн-оплаты: в выпуске 1 напоминания и автоплатёж были
        // скрыты и стояли «0» — включаем их один раз при обновлении
        if (c.Long("SELECT COUNT(*) FROM settings WHERE key='online_part2_enabled'") == 0)
        {
            c.Exec("""
                UPDATE settings SET value='1'
                WHERE key IN ('online_reminders_enabled','online_autopay_enabled') AND value='0'
                """);
            c.Exec("INSERT OR IGNORE INTO settings(key,value) VALUES('online_part2_enabled','1')");
        }
    }
}
