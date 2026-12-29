using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Triada.Api;
using Triada.Auth;
using Triada.Data;

// Тесты работают только на временных базах: production-данные не читаются и не изменяются.
Environment.SetEnvironmentVariable("TRIADA_SEED", "none");
Environment.SetEnvironmentVariable("TRIADA_BACKUP_EXTERNAL_DIR", null);
Environment.SetEnvironmentVariable("TRIADA_BACKUP_KEY", null);

var tests = new (string Name, Action Body)[]
{
    ("Права: иерархия владелец → администратор → преподаватель", RoleHierarchy),
    ("Скидки: итоговая цена и допустимые проценты", DiscountMath),
    ("Абонемент: цена со скидкой, сроки и остаток занятий", SubscriptionPriceAndTerm),
    ("Абонемент: оплата при оформлении и закрытие счёта", SubscriptionPaymentAndInvoice),
    ("Оплаты: несколько платежей, переплата и защита от нулевой суммы", PaymentsRecalculation),
    ("Продление: новый абонемент начинается после действующего", RenewalAfterActive),
    ("Продление: без действующего абонемента начинается сегодня", RenewalWithoutActive),
    ("Продление: ученик не записан в группу — отказ", RenewalRequiresEnrollment),
    ("Продление: берётся самый поздний действующий абонемент", RenewalUsesLatestEnd),
    ("Посещение без абонемента: списывается цена разового занятия", UnpaidVisitPrice),
    ("Тарифы: привязка к группе ограничивает оплату", GroupTariffBinding),
    ("Тарифы: автопривязка по направлению и длительности занятия", AutoTariffBinding),
    ("Заморозка: срок сдвигается, остаток занятий сохраняется", FreezeShiftsEndAndKeepsLessons),
    ("Заморозка: лимит дней по тарифу и история", FreezeLimitByTariff),
    ("Пароли: массовый сброс, генерация и доступ по площадкам", BulkStudentPasswords),
    ("Временный пароль: обязательная смена при входе", TemporaryPasswordMustChange),
    ("Мониторинг: онлайн по окну 5 минут", OpsUsersOnlineWindow),
    ("Мониторинг: берётся самая свежая живая сессия", OpsUsersPicksFreshSession),
    ("Мониторинг: адрес показывается как IPv4", OpsUsersIpv4),
    ("Мониторинг: активность видна после выхода", OpsUsersActivityAfterLogout),
    ("Сессии: просроченные и лишние входы удаляются", SessionsCleanupKeepsHistory),
    ("Сессии: повторные входы не копятся", RepeatedLoginsDoNotPileUp),
    ("Копия базы: создание, проверка и восстановление", BackupCreateAndRestore),
    ("Копия базы: внешняя зашифрованная копия расшифровывается", BackupExternalEncryption),
    ("Шифрование: повреждённая копия не совпадает с исходной", CorruptedCipherRejected),
    ("Обновления: проверка структуры ZIP-пакета", UpdatePackageValidation),
    ("Обновления: импорт и распаковка пакета", UpdateImportAndExtract),
    ("Обновления: установка не затирает config.cmd и файлы установки", UpdateInstallKeepsLocalFiles),
    ("Обновления: бэкап кода и базы и задание на откат", UpdateBackupAndJobFlow),
    ("Обновления: проверка свободного места перед копией и распаковкой", UpdateSpaceChecks),
    ("Обновления: версия в result.json не подменяет предыдущую запись", UpdateResultVersionRepair),
    ("Обновления: сбой копирования возвращает прежнюю сборку", UpdateInterruptedCopyRestoresBackup),
    ("Обновления: менеджер ставится через .pending после остановки", UpdateManagerPendingOnExit),
    ("Обновления: .pending с другой сборкой применяется при остановке процесса", UpdateManagerPendingDifferentBuild),
    ("Обновления: зависшее задание снимается только на своей версии", UpdateStaleJobCancel),
    ("Права разработчика: обслуживание разрешено, школьные данные — нет", DeveloperWriteAllowlist),
    ("Разработчик: временный пароль тоже требует смены", DeveloperTemporaryPassword),
    ("Разработчик: кабинет читается от выбранного пользователя", DeveloperViewKeepsRealId),
    ("Разработчик: выгрузки данных запрещены", DeveloperExportDenied),
    ("Разработчик: контакты, адрес и мед. заметка скрыты", DeveloperMasking),
    ("Права: точечные отметки владельца для администратора и разработчика", PermissionRights),
    ("Пароли по умолчанию: первый вход требует смены", DefaultPasswordsForceChange),
    ("Разработчик: журнал просмотра без повторов", DeveloperViewAuditOnce),
    ("Пароль: смена закрывает остальные сессии", PasswordChangeEndsOtherSessions),
    ("Журнал обслуживания: записи переживают замену базы", MaintenanceAuditSurvivesDatabaseReplace),
    ("Мониторинг: время работы ПК, загрузка ЦП и память машины", MachineStatsSnapshot),
    ("Мониторинг: непрочитанные уведомления — только выбранного профиля", UnreadNotificationsPerProfile),
    ("Уведомления: адресаты мониторинга, посещений и тестового сообщения", NotificationAudience),
    ("Уведомления: отмена отдельного занятия", LessonCancellationNotice),
    ("Календарь: ссылка подписки и файл iCal для ученика, родителя и тренера", CalendarSubscription),
    ("Недоступность: отпуск и больничный предупреждают при создании занятия", TrainerAbsenceBlocksLesson),
    ("Долги: обещанная оплата в списке и напоминания семье и владельцу", PaymentPromiseReminders),
    ("Пробные: напоминание через 2 дня и автоконверсия по абонементу", TrialFollowUpAutomation),
    ("Уведомления: окно тихих часов и его границы", NoticeQuietWindowBounds),
    ("Уведомления: уборка старых доставок и устройств", NoticePruneOldData),
    ("Разработчик: суммы скрыты, итоги не падают", DeveloperMoneyMasking),
    ("Push: подписки устройств, ключ VAPID и шифрование", PushSubscriptionsAndVapidKeys),
    ("Push: квитанция без device отмечает только одно устройство", PushReceiptLegacyDevice),
    ("Сервер обновлений: сравнение версий и порядок релизов", ReleaseVersionOrdering),
    ("Сервер обновлений: настройки, адрес фида и список изменений", ReleaseSettingsAndChangelog),
    ("Сервер обновлений: сетевая ошибка возвращается текстом, а не исключением", ReleaseNetworkErrors),
    ("Сервер обновлений: таймаут скачивания возвращается текстом, а не исключением", ReleaseDownloadNetworkErrors),
    ("Заморозка: заявка, отмена учеником, отказ с причиной и подтверждение", FreezeRequestFlow),
    ("Домашние задания: комментарий ученика и напоминания о сроке", HomeworkCommentsAndReminders),
    ("Медиа: лимиты на ученика и право удаления файла", MediaLimitsAndRights),
    ("Копия базы: фото и видео сохраняются и восстанавливаются вместе с базой", BackupMediaArchiveRestore),
    ("Отчёт владельца: доход, долги, заморозки и заполняемость групп", OwnerMonthlyReport),
    ("Абонемент: проверка активного абонемента и доступной группы", SubscriptionGroupAndActiveChecks),
    ("Абонементы: серверный поиск по ученику и сортировка", SubscriptionSearchAndSort),
    ("Онлайн-оплата: зачисление платежа и проверка суммы", OnlinePaymentCredit),
    ("Онлайн-оплата: возврат и повторная проверка", OnlinePaymentRefund),
    ("Онлайн-оплата: вебхук от ЮKassa", OnlinePaymentWebhook),
    ("Онлайн-оплата: сверка находит расхождения", OnlinePaymentReconcile),
    ("Онлайн-оплата: ежедневная сверка уведомляет один раз в день", OnlinePaymentDailyReconcile),
    ("Онлайн-оплата: оплата счёта и долга по абонементу", OnlinePaymentInvoiceAndDebt),
    ("Онлайн-оплата: защита от дублей", OnlinePaymentDuplicateGuards),
    ("Онлайн-оплата: напоминания о долге со ссылкой", OnlinePaymentDebtReminder),
    ("Онлайн-оплата: миграция настроек второй части", OnlinePaymentPart2Migration),
    ("Онлайн-оплата: сохранённая карта и автоплатёж", OnlinePaymentSavedCardAndAutopay),
};

var passed = 0;
var failed = 0;
var failures = new List<string>();

Console.WriteLine("Triada · автотесты денег, абонементов и восстановления");
Console.WriteLine(new string('-', 64));

foreach (var (name, body) in tests)
{
    try
    {
        body();
        passed++;
        Console.WriteLine($"  PASS  {name}");
    }
    catch (Exception ex)
    {
        failed++;
        failures.Add(name);
        Console.WriteLine($"  FAIL  {name}");
        Console.WriteLine($"        {ex.Message}");
    }
}

Console.WriteLine(new string('-', 64));
Console.WriteLine($"Итог: {passed} из {tests.Length} проверок пройдено, ошибок: {failed}");
if (failed > 0)
{
    Console.WriteLine("Провалены: " + string.Join("; ", failures));
    return 1;
}
return 0;

// ======================= тесты =======================

static void RoleHierarchy()
{
    var owner = new CurrentUser(1, "owner", "Владелец", "owner", "", "");
    var admin = new CurrentUser(2, "admin", "Администратор", "admin", "", "");
    var trainer = new CurrentUser(3, "trainer", "Преподаватель", "trainer", "", "");
    var parent = new CurrentUser(4, "parent", "Родитель", "parent", "", "");

    Check.True(owner.InRole("owner") && owner.InRole("admin") && owner.InRole("trainer"),
        "владелец включает все роли");
    Check.True(admin.InRole("admin") && admin.InRole("trainer"),
        "администратор включает преподавателя");
    Check.True(!admin.InRole("owner"),
        "администратор не получает права владельца");
    Check.True(trainer.InRole("trainer"), "преподаватель — своя роль");
    Check.True(!trainer.InRole("admin") && !trainer.InRole("owner"),
        "преподаватель не получает чужих прав");
    Check.True(parent.InRole("parent") && !parent.InRole("trainer"),
        "родитель остаётся родителем");
    Check.True(!parent.InRole("student"), "родитель не становится учеником");
}

static void DiscountMath()
{
    Check.Near(4180, Discounts.FinalPrice(4400, 5), "4400 ₽ со скидкой 5%");
    Check.Near(3960, Discounts.FinalPrice(4400, 10), "4400 ₽ со скидкой 10%");
    Check.Near(0, Discounts.FinalPrice(0, 50), "нулевая база");
    Check.Near(949.99, Discounts.FinalPrice(999.99, 5), "округление до копеек");

    Check.True(Discounts.IsValidIndividual(0), "0% — допустимая ручная скидка");
    Check.True(Discounts.IsValidIndividual(5), "5% допустима");
    Check.True(Discounts.IsValidIndividual(100), "100% допустима");
    Check.True(!Discounts.IsValidIndividual(3), "3% недопустима");
    Check.True(!Discounts.IsValidIndividual(7), "7% недопустима (шаг 5)");
    Check.True(!Discounts.IsValidIndividual(101), "101% недопустима");
}

static void SubscriptionPriceAndTerm()
{
    using var t = new TestDb();
    var c = t.Connection;
    var owner = Owner(c);
    var student = AddStudent(c, "Ученик Скидочный");
    var tariff = AddTariff(c, "8 занятий", 4400, 8, 30);

    var id = FinanceApi.CreateSubscription(c, owner, student, Body($$"""
        { "tariff_id": {{tariff}}, "starts_on": "2026-01-10", "discount_percent": 10 }
        """));
    var s = Row(c, id);

    Check.Same(4400d, s["base_price"], "базовая цена");
    Check.Same(3960d, s["price"], "цена со скидкой");
    Check.Same(10d, s["discount_percent"], "процент скидки");
    Check.Same("individual", s["discount_type"], "тип скидки");
    Check.Same(8L, s["lessons_total"], "занятий в абонементе");
    Check.Same(8L, s["lessons_left"], "остаток занятий");
    Check.Same("2026-01-10", s["starts_on"], "дата начала");
    Check.Same("2026-02-09", s["ends_on"], "дата окончания (30 дней)");
    Check.Same(0d, s["amount_paid"], "оплачено");
    Check.Same(0L, c.Long("SELECT COUNT(*) FROM payments WHERE subscription_id=@id", ("@id", id)),
        "платёж не создаётся без оплаты");
}

static void SubscriptionPaymentAndInvoice()
{
    using var t = new TestDb();
    var c = t.Connection;
    var owner = Owner(c);
    var student = AddStudent(c, "Ученик Счёт");
    var tariff = AddTariff(c, "10 занятий", 5000, 10, 30);

    var id = FinanceApi.CreateSubscription(c, owner, student, Body($$"""
        { "tariff_id": {{tariff}}, "starts_on": "2026-01-10", "amount_paid": 3000, "create_invoice": true }
        """));
    var s = Row(c, id);
    Check.Same(3000d, s["amount_paid"], "частичная оплата в абонементе");

    var payment = c.Row("SELECT * FROM payments WHERE subscription_id=@id", ("@id", id));
    Check.True(payment is not null, "платёж при оформлении создан");
    Check.Same(3000d, payment!["amount"], "сумма платежа");

    var invoice = c.Row("SELECT * FROM invoices WHERE subscription_id=@id", ("@id", id));
    Check.True(invoice is not null, "счёт на остаток создан");
    Check.Same(2000d, invoice!["amount"], "остаток по счёту");
    Check.Same("open", invoice["status"], "счёт открыт");

    var debtRow = DashboardApi.Debtors(c).Find((d) => Convert.ToInt64(d["id"]) == student);
    Check.True(debtRow is not null, "должник по абонементу есть");
    Check.Same(2000d, debtRow!["total_debt"], "счёт на остаток не удваивает долг абонемента");
    Check.Same(0d, debtRow["invoice_debt"], "долг по счетам не включает счёт абонемента");

    var second = FinanceApi.CreatePayment(c, owner, student, 2000, "card", "2026-01-11", id,
        Convert.ToInt64(invoice["id"]), "Доплата", "");
    Check.True(second > 0, "доплата проведена");
    Check.Same(5000d, Row(c, id)["amount_paid"], "абонемент оплачен полностью");
    Check.Same("paid", c.Row("SELECT status FROM invoices WHERE id=@id", ("@id", invoice["id"]))!["status"],
        "счёт закрыт после доплаты");
    Check.True(DashboardApi.Debtors(c).TrueForAll((d) => Convert.ToInt64(d["id"]) != student),
        "после доплаты долга нет");
}

static void PaymentsRecalculation()
{
    using var t = new TestDb();
    var c = t.Connection;
    var owner = Owner(c);
    var student = AddStudent(c, "Ученик Оплаты");
    var tariff = AddTariff(c, "5 занятий", 5000, 5, 30);
    var id = FinanceApi.CreateSubscription(c, owner, student, Body($$"""
        { "tariff_id": {{tariff}}, "starts_on": "2026-01-10" }
        """));

    FinanceApi.CreatePayment(c, owner, student, 1500, "cash", "2026-01-10", id, null, "Часть 1", "");
    FinanceApi.CreatePayment(c, owner, student, 3500, "transfer", "2026-01-12", id, null, "Часть 2", "");
    Check.Same(5000d, Row(c, id)["amount_paid"], "сумма двух платежей");
    Check.Same(2L, c.Long("SELECT COUNT(*) FROM payments WHERE subscription_id=@id", ("@id", id)), "два платежа");

    FinanceApi.CreatePayment(c, owner, student, 250, "cash", "2026-01-13", id, null, "Переплата", "");
    Check.Same(5250d, Row(c, id)["amount_paid"], "переплата сохраняется");

    Check.Throws<ApiException>(() =>
        FinanceApi.CreatePayment(c, owner, student, 0, "cash", "2026-01-14", id, null, "Ноль", ""),
        "нулевой платёж отклоняется");
    Check.Throws<ApiException>(() =>
        FinanceApi.CreatePayment(c, owner, student, -100, "cash", "2026-01-14", id, null, "Минус", ""),
        "отрицательный платёж отклоняется");
}

static void RenewalAfterActive()
{
    using var t = new TestDb();
    var c = t.Connection;
    var owner = Owner(c);
    var student = AddStudent(c, "Ученик Продление");
    var group = AddGroup(c, "Breaking · продление");
    Enroll(c, student, group);
    var tariff = AddTariff(c, "30 дней", 4400, 8, 30);
    var today = DateTime.Today;
    var currentEnd = today.AddDays(10);
    AddSubscription(c, student, tariff, group, today.AddDays(-20), currentEnd, 4400, 4400, "active");

    var id = FinanceApi.CreateRenewalSubscription(c, owner, student, tariff, group, 4400, today.ToString("yyyy-MM-dd"));
    var s = Row(c, id);

    Check.Same(currentEnd.AddDays(1).ToString("yyyy-MM-dd"), s["starts_on"], "начало на следующий день");
    Check.Same(currentEnd.AddDays(31).ToString("yyyy-MM-dd"), s["ends_on"], "окончание через 30 дней");
    Check.Same("Продление по заявке ученика", s["comment"], "комментарий продления");
    Check.Same("active", s["status"], "статус нового абонемента");
    Check.Same(4400d, s["amount_paid"], "сумма к оплате зафиксирована");

    FinanceApi.CreatePayment(c, owner, student, 4400, "transfer", today.ToString("yyyy-MM-dd"), id, null,
        "Продление", "");
    Check.Same(4400d, Row(c, id)["amount_paid"], "оплата продления не удваивается");
}

static void RenewalWithoutActive()
{
    using var t = new TestDb();
    var c = t.Connection;
    var owner = Owner(c);
    var student = AddStudent(c, "Ученик Без Абонемента");
    var group = AddGroup(c, "High heels");
    Enroll(c, student, group);
    var tariff = AddTariff(c, "30 дней", 3900, 8, 30);
    var today = DateTime.Today;

    var id = FinanceApi.CreateRenewalSubscription(c, owner, student, tariff, group, 3900, today.ToString("yyyy-MM-dd"));
    var s = Row(c, id);
    Check.Same(today.ToString("yyyy-MM-dd"), s["starts_on"], "начало сегодня");
    Check.Same(today.AddDays(30).ToString("yyyy-MM-dd"), s["ends_on"], "окончание через 30 дней");
    Check.Same("Оформлен по заявке ученика", s["comment"], "комментарий нового абонемента");
}

static void RenewalRequiresEnrollment()
{
    using var t = new TestDb();
    var c = t.Connection;
    var owner = Owner(c);
    var student = AddStudent(c, "Ученик Вне Группы");
    var group = AddGroup(c, "Drumming");
    var tariff = AddTariff(c, "30 дней", 4400, 8, 30);

    var ex = Check.Throws<ApiException>(() =>
        FinanceApi.CreateRenewalSubscription(c, owner, student, tariff, group, 4400, Db.Today()),
        "продление без записи в группу отклоняется");
    Check.Same(403, ex.Status, "код ошибки 403");
    Check.Same(0L, c.Long("SELECT COUNT(*) FROM subscriptions WHERE student_id=@s", ("@s", student)),
        "абонемент не создан");
}

static void RenewalUsesLatestEnd()
{
    using var t = new TestDb();
    var c = t.Connection;
    var owner = Owner(c);
    var student = AddStudent(c, "Ученик Два Абонемента");
    var group = AddGroup(c, "Digital graffiti");
    Enroll(c, student, group);
    var tariff = AddTariff(c, "30 дней", 4400, 8, 30);
    var today = DateTime.Today;
    AddSubscription(c, student, tariff, group, today.AddDays(-10), today.AddDays(5), 4400, 4400, "active");
    AddSubscription(c, student, tariff, group, today.AddDays(-5), today.AddDays(20), 4400, 4400, "active");

    var id = FinanceApi.CreateRenewalSubscription(c, owner, student, tariff, group, 4400, Db.Today());
    Check.Same(today.AddDays(21).ToString("yyyy-MM-dd"), Row(c, id)["starts_on"],
        "начало после самого позднего окончания");
}

static void FreezeShiftsEndAndKeepsLessons()
{
    using var t = new TestDb();
    var c = t.Connection;
    var owner = Owner(c);
    var student = AddStudent(c, "Ученик Заморозка");
    var tariff = AddTariff(c, "8 занятий · заморозка", 4400, 8, 30);
    c.Exec("UPDATE tariffs SET freeze_days=14 WHERE id=@id", ("@id", tariff));
    var today = DateTime.Today;
    AddSubscription(c, student, tariff, null, today.AddDays(-20), today.AddDays(10), 4400, 4400, "active");
    var id = c.Long("SELECT MAX(id) FROM subscriptions WHERE student_id=@s", ("@s", student));

    var freezeId = Freezes.Start(c, id, 5, "Болезнь", owner, today.AddDays(-5));
    var frozen = Row(c, id);
    Check.Same("frozen", frozen["status"], "статус заморожен");
    Check.Same(today.AddDays(10).ToString("yyyy-MM-dd"), frozen["ends_on"],
        "во время паузы срок не меняется");
    Check.Same(today.AddDays(-5).ToString("yyyy-MM-dd"), frozen["frozen_from"], "начало паузы");
    Check.Same(today.ToString("yyyy-MM-dd"), frozen["frozen_until"], "плановое возобновление");
    Check.Same(4L, frozen["lessons_left"], "остаток занятий сохранён");
    Check.Same(5, Freezes.UsedDays(c, id), "использовано 5 дней паузы");
    Check.Same(14, Freezes.TariffLimit(c, id), "лимит тарифа читается");

    var (days, endsOn) = Freezes.Resume(c, id, owner);
    Check.Same(5, days, "фактических дней заморозки");
    Check.Same(today.AddDays(15).ToString("yyyy-MM-dd"), endsOn, "срок продлён на дни паузы");
    var resumed = Row(c, id);
    Check.Same("active", resumed["status"], "статус снова активен");
    Check.Same(today.AddDays(15).ToString("yyyy-MM-dd"), resumed["ends_on"], "дата окончания сохранена");
    Check.Same(4L, resumed["lessons_left"], "остаток занятий не изменился");
    Check.Same("", (string)resumed["frozen_from"]!, "начало паузы очищено");

    var hist = c.Row("SELECT * FROM subscription_freezes WHERE id=@id", ("@id", freezeId))!;
    Check.Same(5L, hist["days"], "в историю записаны зачтённые дни");
    Check.Same(5L, hist["planned_days"], "в истории сохранён план");
    Check.Same(today.ToString("yyyy-MM-dd"), hist["ends_on"], "в истории дата возобновления");
    Check.Same("Болезнь", hist["reason"], "причина заморозки сохранена");
    Check.True(Convert.ToInt64(hist["created_by"]) == owner, "автор заморозки");
    Check.Same(1L, c.Long("SELECT COUNT(*) FROM audit_log WHERE action='subscription_freeze'"), "заморозка в аудите");
    Check.Same(1L, c.Long("SELECT COUNT(*) FROM audit_log WHERE action='subscription_resume'"), "возобновление в аудите");
}

static void FreezeLimitByTariff()
{
    using var t = new TestDb();
    var c = t.Connection;
    var owner = Owner(c);
    var student = AddStudent(c, "Ученик Лимит");
    var tariff = AddTariff(c, "8 занятий · лимит 3", 4400, 8, 30);
    c.Exec("UPDATE tariffs SET freeze_days=3 WHERE id=@id", ("@id", tariff));
    var today = DateTime.Today;
    AddSubscription(c, student, tariff, null, today.AddDays(-10), today.AddDays(20), 4400, 4400, "active");
    var id = c.Long("SELECT MAX(id) FROM subscriptions WHERE student_id=@s", ("@s", student));

    Check.Throws<ApiException>(() => Freezes.Start(c, id, 5, "Поездка", owner), "больше лимита тарифа нельзя");

    Freezes.Start(c, id, 3, "Поездка", owner, today.AddDays(-5));
    var (days, endsOn) = Freezes.Resume(c, id, owner);
    Check.Same(3, days, "засчитан лимит, а не фактические 5 дней");
    Check.Same(today.AddDays(23).ToString("yyyy-MM-dd"), endsOn, "срок продлён в пределах лимита");
    Check.Same(3L, c.Long("SELECT planned_days FROM subscription_freezes WHERE subscription_id=@id", ("@id", id)),
        "в истории сохранён заявленный план");

    Check.Throws<ApiException>(() => Freezes.Start(c, id, 1, "Ещё", owner), "лимит исчерпан");

    var noFreezeTariff = AddTariff(c, "Без заморозки", 4400, 8, 30);
    AddSubscription(c, student, noFreezeTariff, null, today, today.AddDays(30), 4400, 4400, "active");
    var second = c.Long("SELECT MAX(id) FROM subscriptions WHERE student_id=@s", ("@s", student));
    Check.Throws<ApiException>(() => Freezes.Start(c, second, 1, "Болезнь", owner),
        "тариф без заморозки не допускает паузу");
}

static void BulkStudentPasswords()
{
    using var t = new TestDb();
    var c = t.Connection;
    var owner = new CurrentUser(Owner(c), "owner", "Владелец", "owner", "", "");
    var first = AddStudent(c, "Ученик Первый");
    var second = AddStudent(c, "Ученик Второй");
    c.Exec("INSERT INTO sessions(token,user_id,created_at,expires_at) VALUES('bulk1',@u,@n,@e)",
        ("@u", first), ("@n", Db.Now()),
        ("@e", DateTime.Now.AddDays(1).ToString("yyyy-MM-dd HH:mm:ss")));

    var common = StudentPasswords.Reset(c, owner, false, "student2026");
    Check.Same(2, common.Count, "общий пароль задан всем ученикам");
    Check.True(common.All(x => x.Password == "student2026"), "в выгрузке общий пароль");
    Check.True(PasswordMatches(c, first, "student2026") && PasswordMatches(c, second, "student2026"),
        "пароли сохранены хешем и проверяются");
    Check.Same(0L, c.Long("SELECT COUNT(*) FROM sessions WHERE user_id=@u", ("@u", first)),
        "сеансы учеников завершены");
    Check.Same(1L, c.Long("SELECT COUNT(*) FROM audit_log WHERE action='password_reset'"),
        "массовый сброс записан в журнал");

    var generated = StudentPasswords.Reset(c, owner, true);
    Check.Same(2, generated.Count, "сгенерированы пароли всем ученикам");
    Check.True(generated.All(x => x.Password.Length == StudentPasswords.GeneratedLength),
        "длина сгенерированного пароля");
    Check.Same(2, generated.Select(x => x.Password).Distinct().Count(), "пароли разные");
    foreach (var s in generated)
        Check.True(PasswordMatches(c, s.Id, s.Password), "пароль сохранён: " + s.Login);
    Check.True(!PasswordMatches(c, generated[0].Id, generated[1].Password), "чужой пароль не подходит");
    Check.True(!PasswordMatches(c, first, "student2026"), "прежний общий пароль больше не действует");

    // администратор с ограничением по площадке сбрасывает пароли только своим ученикам
    var locA = c.Insert("locations", new Dictionary<string, object?> { ["name"] = "Площадка A" });
    var locB = c.Insert("locations", new Dictionary<string, object?> { ["name"] = "Площадка B" });
    c.Exec("UPDATE students SET location_id=@l WHERE user_id=@u", ("@l", locA), ("@u", first));
    c.Exec("UPDATE students SET location_id=@l WHERE user_id=@u", ("@l", locB), ("@u", second));
    var adminId = c.Insert("users", new Dictionary<string, object?>
    {
        ["role"] = "admin", ["full_name"] = "Админ Площадки", ["login"] = "scope_admin",
        ["password_hash"] = "x", ["password_salt"] = "y", ["active"] = 1, ["created_at"] = Db.Now()
    });
    c.Exec("INSERT INTO admin_locations(user_id,location_id) VALUES(@u,@l)",
        ("@u", adminId), ("@l", locA));
    var admin = new CurrentUser(adminId, "admin", "Админ Площадки", "scope_admin", "", "");
    var scoped = StudentPasswords.Reset(c, admin, false, "other2026");
    Check.Same(1, scoped.Count, "администратор видит только свой круг");
    Check.Same(first, scoped[0].Id, "сброшен пароль ученика своей площадки");
    Check.True(PasswordMatches(c, first, "other2026"), "новый пароль действует");
    Check.True(!PasswordMatches(c, second, "other2026"), "чужой ученик не тронут");

    Check.True(StudentPasswords.IsValidCommon("student2026"), "обычный пароль допустим");
    Check.True(!StudentPasswords.IsValidCommon("12345"), "короткий пароль недопустим");
    Check.True(!StudentPasswords.IsValidCommon("   "), "пробелы недопустимы");
    Check.True(!StudentPasswords.IsValidCommon(new string('a', 101)), "слишком длинный пароль недопустим");
}

static void TemporaryPasswordMustChange()
{
    using var t = new TestDb();
    var c = t.Connection;
    var owner = new CurrentUser(Owner(c), "owner", "Владелец", "owner", "", "");
    var student = AddStudent(c, "Ученик Временный");
    var login = (string)c.Row("SELECT login FROM users WHERE id=@id", ("@id", student))!["login"]!;

    StudentPasswords.Reset(c, owner, false, "student2026");
    Check.Same(1L, c.Long("SELECT must_change_password FROM users WHERE id=@id", ("@id", student)),
        "выданный школой пароль помечен временным");

    var auth = new AuthService(t.Db);
    var first = auth.Login(login, "student2026", "tests", "127.0.0.1");
    Check.True(first.Ok, "вход с временным паролем");
    Check.True(first.User!.MustChangePassword, "вход сообщает о необходимости смены");
    var user = first.User!;

    Check.Same("Текущий пароль неверный", AuthApi.ChangeOwnPassword(c, user, "wrong", "newpass123", ""),
        "неверный текущий пароль не даёт сменить");
    Check.Same("Новый пароль должен отличаться от текущего",
        AuthApi.ChangeOwnPassword(c, user, "student2026", "student2026", ""),
        "нельзя оставить временный пароль");
    Check.Same(null, AuthApi.ChangeOwnPassword(c, user, "student2026", "newpass123", ""), "пароль сменён");
    Check.Same(0L, c.Long("SELECT must_change_password FROM users WHERE id=@id", ("@id", student)),
        "признак временного пароля снят");

    Check.True(!auth.Login(login, "student2026", "tests", "127.0.0.1").Ok, "старый пароль больше не подходит");
    var again = auth.Login(login, "newpass123", "tests", "127.0.0.1");
    Check.True(again.Ok && !again.User!.MustChangePassword, "новый пароль действует без принудительной смены");

    // сгенерированный пароль тоже временный
    StudentPasswords.Reset(c, owner, true);
    Check.Same(1L, c.Long("SELECT must_change_password FROM users WHERE id=@id", ("@id", student)),
        "сгенерированный пароль тоже временный");

    // принудительную смену при входе можно выключить настройкой школы
    StudentPasswords.Reset(c, owner, false, "student2026");
    c.Exec("INSERT INTO settings(key,value) VALUES('force_password_change','0') ON CONFLICT(key) DO UPDATE SET value='0'");
    var optional = auth.Login(login, "student2026", "tests", "127.0.0.1");
    Check.True(optional.Ok && !optional.User!.MustChangePassword,
        "смена при входе не требуется, если настройка выключена");
    Check.Same(1L, c.Long("SELECT must_change_password FROM users WHERE id=@id", ("@id", student)),
        "признак временного пароля остаётся в базе для будущих проверок");

    c.Exec("UPDATE settings SET value='1' WHERE key='force_password_change'");
    var required = auth.Login(login, "student2026", "tests", "127.0.0.1");
    Check.True(required.Ok && required.User!.MustChangePassword,
        "после включения настройки снова требуется смена");
}

// ======================= /api/ops/users =======================

static void OpsUsersOnlineWindow()
{
    using var t = new TestDb();
    var c = t.Connection;
    var now = DateTime.Now;
    var fresh = AddUser(c, "student", "Ученик Свежий");
    var stale = AddUser(c, "student", "Ученик Давний");
    var never = AddUser(c, "student", "Ученик Без Входа");
    var disabled = AddUser(c, "student", "Ученик Отключённый", active: false);

    c.Exec("UPDATE users SET last_seen_at=@t, last_ip='10.0.0.1' WHERE id=@id",
        ("@t", Stamp(now.AddMinutes(-1))), ("@id", fresh));
    c.Exec("UPDATE users SET last_seen_at=@t WHERE id=@id",
        ("@t", Stamp(now.AddMinutes(-6))), ("@id", stale));
    c.Exec("UPDATE users SET last_seen_at=@t WHERE id=@id",
        ("@t", Stamp(now.AddMinutes(-30))), ("@id", disabled));

    var items = OpsApi.UsersActivity(c);
    Check.Same(5, OpsApi.OnlineWindowMinutes, "окно онлайна — 5 минут");
    Check.True(items.Single(x => x.UserId == fresh).Online, "активность минуту назад — онлайн");
    Check.Same("10.0.0.1", items.Single(x => x.UserId == fresh).Ip, "адрес сохранённой активности");
    Check.True(!items.Single(x => x.UserId == stale).Online, "активность 6 минут назад — уже не в сети");
    Check.True(!items.Single(x => x.UserId == never).Online, "без входов — не в сети");
    Check.Same("", items.Single(x => x.UserId == never).LastSeenAt, "у не заходившего время пустое");
    Check.True(items.All(x => x.UserId != disabled), "отключённые пользователи в список не попадают");
    Check.True(items[0].Online, "онлайн-пользователи идут первыми");

    // и то же в самом ответе эндпоинта
    using var doc = JsonDocument.Parse(JsonSerializer.Serialize(OpsApi.UsersOverview(c)));
    var root = doc.RootElement;
    Check.Same(5, root.GetProperty("window_minutes").GetInt32(), "окно в ответе");
    Check.Same(1, root.GetProperty("online").GetInt32(), "онлайн в ответе");
    Check.Same(items.Count, root.GetProperty("total").GetInt32(), "всего в ответе");
    var first = root.GetProperty("items")[0];
    Check.Same(fresh, first.GetProperty("user_id").GetInt64(), "первый в ответе — онлайн");
    Check.True(first.GetProperty("online").GetBoolean(), "признак онлайна в ответе");
    Check.Same("10.0.0.1", first.GetProperty("ip").GetString(), "адрес в ответе");
}

static void OpsUsersPicksFreshSession()
{
    using var t = new TestDb();
    var c = t.Connection;
    var now = DateTime.Now;
    var user = AddUser(c, "trainer", "Тренер С Двумя Сессиями");
    // сохранённая активность старше сессий — должна уступить живой сессии
    c.Exec("UPDATE users SET last_seen_at=@t, last_ip='10.9.9.9' WHERE id=@id",
        ("@t", Stamp(now.AddMinutes(-4))), ("@id", user));

    AddSession(c, user, "192.168.1.50", now.AddMinutes(-1), now.AddDays(1), "Chrome/Windows");
    AddSession(c, user, "192.168.1.9", now.AddMinutes(-2), now.AddDays(1), "Safari/iPhone");
    // просроченная сессия свежее всех, но живой не считается
    AddSession(c, user, "203.0.113.5", now, now.AddDays(-1), "Старый браузер");

    var item = OpsApi.UsersActivity(c).Single(x => x.UserId == user);
    Check.Same("192.168.1.50", item.Ip, "адрес взят из самой свежей живой сессии");
    Check.Same("Chrome/Windows", item.UserAgent, "устройство из самой свежей живой сессии");
    Check.Same(2L, item.Sessions, "считаются только живые сессии");
    Check.Same(Stamp(now.AddMinutes(-1)), item.LastSeenAt, "время активности — из живой сессии");
    Check.True(item.Online, "свежая сессия делает пользователя онлайн");
}

static void OpsUsersIpv4()
{
    using var t = new TestDb();
    var c = t.Connection;
    var mapped = AddUser(c, "student", "Ученик IPv4-обёртка");
    var loopback = AddUser(c, "student", "Ученик Локальный");
    var v6 = AddUser(c, "student", "Ученик IPv6");
    var empty = AddUser(c, "student", "Ученик Без Адреса");

    c.Exec("UPDATE users SET last_ip='::ffff:192.168.1.77' WHERE id=@id", ("@id", mapped));
    c.Exec("UPDATE users SET last_ip='::1' WHERE id=@id", ("@id", loopback));
    c.Exec("UPDATE users SET last_ip='2001:db8::1' WHERE id=@id", ("@id", v6));

    var items = OpsApi.UsersActivity(c);
    Check.Same("192.168.1.77", items.Single(x => x.UserId == mapped).Ip,
        "IPv4 в IPv6-обёртке показывается как IPv4");
    Check.Same("127.0.0.1", items.Single(x => x.UserId == loopback).Ip,
        "IPv6-петля показывается как 127.0.0.1");
    Check.Same("2001:db8::1", items.Single(x => x.UserId == v6).Ip, "обычный IPv6 не меняется");
    Check.Same("", items.Single(x => x.UserId == empty).Ip, "без адреса — пусто");

    // адрес из сессии тоже приводится к IPv4
    var live = AddUser(c, "student", "Ученик С Сессией");
    AddSession(c, live, "::ffff:10.1.2.3", DateTime.Now.AddMinutes(-1));
    Check.Same("10.1.2.3", OpsApi.UsersActivity(c).Single(x => x.UserId == live).Ip,
        "адрес из сессии приводится к IPv4");
}

static void OpsUsersActivityAfterLogout()
{
    using var t = new TestDb();
    var c = t.Connection;
    var now = DateTime.Now;
    var recent = AddUser(c, "student", "Ученик Вышел Недавно");
    var old = AddUser(c, "student", "Ученик Вышел Давно");

    // сессии удалены при выходе — остаются только отметки в users
    c.Exec("UPDATE users SET last_seen_at=@t, last_ip='192.168.0.25' WHERE id=@id",
        ("@t", Stamp(now.AddMinutes(-2))), ("@id", recent));
    c.Exec("UPDATE users SET last_seen_at=@t, last_ip='192.168.0.30' WHERE id=@id",
        ("@t", Stamp(now.AddMinutes(-40))), ("@id", old));
    Check.Same(0L, c.Long("SELECT COUNT(*) FROM sessions WHERE user_id IN (@a,@b)",
        ("@a", recent), ("@b", old)), "живых сессий нет — пользователи вышли");

    var items = OpsApi.UsersActivity(c);
    var r = items.Single(x => x.UserId == recent);
    Check.True(r.Online, "вышел 2 минуты назад — ещё в пределах окна онлайна");
    Check.Same(Stamp(now.AddMinutes(-2)), r.LastSeenAt, "время последней активности сохранено");
    Check.Same("192.168.0.25", r.Ip, "адрес последней активности сохранён");
    Check.Same(0L, r.Sessions, "после выхода сессий нет");

    var o = items.Single(x => x.UserId == old);
    Check.True(!o.Online, "вышел 40 минут назад — не в сети");
    Check.Same(Stamp(now.AddMinutes(-40)), o.LastSeenAt, "время давнего выхода сохранено");
    Check.Same("192.168.0.30", o.Ip, "адрес давнего выхода сохранён");
}

// ======================= уборка сессий =======================

static void SessionsCleanupKeepsHistory()
{
    using var t = new TestDb();
    var c = t.Connection;
    var now = DateTime.Now;
    var user = AddUser(c, "trainer", "Тренер Много Входов");
    c.Exec("UPDATE users SET last_seen_at=@t, last_ip='192.168.3.44' WHERE id=@id",
        ("@t", Stamp(now.AddMinutes(-3))), ("@id", user));

    var tokens = new List<string>();
    for (var i = 0; i < 12; i++)
        tokens.Add(AddSession(c, user, $"10.0.0.{i + 1}", now.AddMinutes(-i), now.AddDays(1)));
    var expired = AddSession(c, user, "203.0.113.9", now, now.AddDays(-2));

    var other = AddUser(c, "student", "Другой Пользователь");
    var otherToken = AddSession(c, other, "10.9.0.1", now.AddMinutes(-1));

    Check.Same(1, Sessions.PruneExpired(c), "удалена только просроченная сессия");
    Check.Same(0L, c.Long("SELECT COUNT(*) FROM sessions WHERE token=@t", ("@t", expired)),
        "просроченной сессии больше нет");
    Check.Same(12L, c.Long("SELECT COUNT(*) FROM sessions WHERE user_id=@u", ("@u", user)),
        "живые сессии до уборки на месте");

    Check.Same(2, Sessions.TrimPerUser(c, user), "сверх лимита удалены два самых старых входа");
    Check.Same(10L, c.Long("SELECT COUNT(*) FROM sessions WHERE user_id=@u", ("@u", user)),
        "у пользователя остаётся 10 сессий");
    Check.Same(1L, c.Long("SELECT COUNT(*) FROM sessions WHERE token=@t", ("@t", tokens[0])),
        "самый свежий вход сохранён");
    Check.Same(1L, c.Long("SELECT COUNT(*) FROM sessions WHERE token=@t", ("@t", tokens[9])),
        "десятый вход сохранён");
    Check.Same(0L, c.Long("SELECT COUNT(*) FROM sessions WHERE token=@t", ("@t", tokens[10])),
        "одиннадцатый вход удалён");
    Check.Same(0L, c.Long("SELECT COUNT(*) FROM sessions WHERE token=@t", ("@t", tokens[11])),
        "самый старый вход удалён");
    Check.Same(1L, c.Long("SELECT COUNT(*) FROM sessions WHERE token=@t", ("@t", otherToken)),
        "сессии других пользователей не тронуты");

    // история последней активности и адреса живёт в users и не должна пострадать
    Check.Same(Stamp(now.AddMinutes(-3)),
        c.Scalar("SELECT last_seen_at FROM users WHERE id=@id", ("@id", user)), "время активности сохранено");
    Check.Same("192.168.3.44", c.Scalar("SELECT last_ip FROM users WHERE id=@id", ("@id", user)),
        "IP сохранён");
    var item = OpsApi.UsersActivity(c).Single(x => x.UserId == user);
    Check.Same(10L, item.Sessions, "в мониторинге 10 сессий");
    Check.Same("10.0.0.1", item.Ip, "адрес берётся из самой свежей оставшейся сессии");

    Sessions.CleanupAll(c);
    Check.Same(10L, c.Long("SELECT COUNT(*) FROM sessions WHERE user_id=@u", ("@u", user)),
        "повторная уборка ничего лишнего не удаляет");
    Check.Same(1L, c.Long("SELECT COUNT(*) FROM sessions WHERE token=@t", ("@t", otherToken)),
        "повторная уборка чужие сессии не трогает");
}

static void RepeatedLoginsDoNotPileUp()
{
    using var t = new TestDb();
    var c = t.Connection;
    var user = AddUser(c, "student", "Ученик Частый Вход");
    var login = Convert.ToString(c.Scalar("SELECT login FROM users WHERE id=@id", ("@id", user)))!;
    var (hash, salt) = AuthService.HashPassword("test-pass-123");
    c.Exec("UPDATE users SET password_hash=@h, password_salt=@s WHERE id=@id",
        ("@h", hash), ("@s", salt), ("@id", user));

    var auth = new AuthService(t.Db);
    var tokens = new List<string>();
    for (var i = 0; i < 12; i++)
    {
        var res = auth.Login(login, "test-pass-123", "tests/unit", "::ffff:10.0.0.7");
        Check.True(res.Ok && res.Token is not null, "вход " + (i + 1));
        tokens.Add(res.Token!);
    }

    Check.Same(12, tokens.Distinct().Count(), "каждый вход выдаёт свой токен");
    Check.Same(10L, c.Long("SELECT COUNT(*) FROM sessions WHERE user_id=@u", ("@u", user)),
        "больше 10 живых входов не хранится");
    Check.Same(1L, c.Long("SELECT COUNT(*) FROM sessions WHERE token=@t", ("@t", tokens[^1])),
        "последний вход остаётся действующим");
    Check.Same(1L, c.Long("SELECT COUNT(*) FROM users WHERE id=@id AND last_seen_at<>''", ("@id", user)),
        "последняя активность записана");
    Check.Same("::ffff:10.0.0.7", c.Scalar("SELECT last_ip FROM users WHERE id=@id", ("@id", user)),
        "адрес последнего входа записан");

    // выход удаляет только текущий токен, история активности остаётся
    auth.Logout(tokens[^1]);
    Check.Same(9L, c.Long("SELECT COUNT(*) FROM sessions WHERE user_id=@u", ("@u", user)),
        "выход убирает одну сессию");
    Check.Same(1L, c.Long("SELECT COUNT(*) FROM users WHERE id=@id AND last_seen_at<>'' AND last_ip<>''",
        ("@id", user)), "после выхода активность и адрес сохранены");
    var item = OpsApi.UsersActivity(c).Single(x => x.UserId == user);
    Check.Same(9L, item.Sessions, "в мониторинге 9 сессий после выхода");
    Check.Same("10.0.0.7", item.Ip, "адрес показывается как IPv4");
    Check.True(item.Online && item.LastSeenAt.Length > 0, "недавний вход виден в мониторинге");
}

static bool PasswordMatches(SqliteConnection c, long userId, string password)
{
    var row = c.Row("SELECT password_hash, password_salt FROM users WHERE id=@id", ("@id", userId));
    return row is not null &&
           AuthService.Verify(password, (string)row["password_hash"]!, (string)row["password_salt"]!);
}

static void UnpaidVisitPrice()
{
    using var t = new TestDb();
    var c = t.Connection;
    var owner = Owner(c);
    var direction = c.Insert("directions", new Dictionary<string, object?>
    {
        ["name"] = "Breaking", ["color"] = "#FF4B2B", ["active"] = 1
    });
    var group = c.Insert("groups", new Dictionary<string, object?>
    {
        ["name"] = "Breaking · разовые", ["direction_id"] = direction, ["capacity"] = 15, ["active"] = 1
    });
    c.Insert("tariffs", new Dictionary<string, object?>
    {
        ["name"] = "Разовое · Breaking", ["direction_id"] = direction, ["kind"] = "single",
        ["price"] = 900, ["lessons_count"] = 1, ["duration_days"] = 1, ["active"] = 1
    });
    c.Insert("tariffs", new Dictionary<string, object?>
    {
        ["name"] = "Разовое общее", ["kind"] = "single",
        ["price"] = 700, ["lessons_count"] = 1, ["duration_days"] = 1, ["active"] = 1
    });
    var startsAt = DateTime.Today.ToString("yyyy-MM-dd") + "T18:00";
    var lesson = c.Insert("lessons", new Dictionary<string, object?>
    {
        ["group_id"] = group, ["starts_at"] = startsAt, ["duration_min"] = 60,
        ["status"] = "planned", ["created_at"] = Db.Now()
    });

    var student = AddStudent(c, "Ученик Без Абонемента");
    Enroll(c, student, group);
    var res = AttendanceService.Mark(c, lesson, student, "present", owner);
    Check.Same(1L, Convert.ToInt64(res["unpaid_warning"]), "посещение без абонемента помечено неоплаченным");
    Check.Same(0L, Convert.ToInt64(res["charged"]), "с абонемента ничего не списано");
    Check.Near(900, Convert.ToDouble(res["unpaid_amount"]), "цена разового по направлению группы");

    Check.Same(1L, c.Long("SELECT COUNT(*) FROM invoices WHERE lesson_id=@l AND student_id=@s AND status='open'",
        ("@l", lesson), ("@s", student)), "разовое посещение стало открытым счётом");

    var debt = DashboardApi.Debtors(c).FirstOrDefault(r => Convert.ToInt64(r["id"]) == student);
    Check.True(debt is not null, "ученик попал в должники");
    Check.Near(900, Convert.ToDouble(debt!["unpaid_lessons_amount"]), "сумма разового посещения в долге");
    Check.Near(900, Convert.ToDouble(debt!["total_debt"]), "долг равен цене разового занятия");
    Check.Near(900, Convert.ToDouble(DashboardApi.StudentSummary(c, student)["debt"]), "долг в карточке ученика");

    // цена, указанная в занятии, важнее тарифов — счёт обновляется при повторной отметке
    c.Exec("UPDATE lessons SET price_single=1200 WHERE id=@id", ("@id", lesson));
    AttendanceService.Mark(c, lesson, student, "present", owner);
    var withPrice = DashboardApi.Debtors(c).First(r => Convert.ToInt64(r["id"]) == student);
    Check.Near(1200, Convert.ToDouble(withPrice["total_debt"]), "цена занятия важнее тарифа");

    // оплата без выбора счёта закрывает разовое посещение
    FinanceApi.CreatePayment(c, owner, student, 1200, "cash", Db.Today(), null, null, "", "");
    Check.Same("paid", c.Scalar("SELECT status FROM invoices WHERE lesson_id=@l AND student_id=@s",
        ("@l", lesson), ("@s", student)), "счёт за разовое закрыт оплатой");
    Check.True(DashboardApi.Debtors(c).All(r => Convert.ToInt64(r["id"]) != student),
        "после оплаты ученик вышел из должников");
    Check.Near(0, Convert.ToDouble(DashboardApi.StudentSummary(c, student)["debt"]), "долг в карточке закрыт");

    // с действующим абонементом разовое не начисляется
    var student2 = AddStudent(c, "Ученик С Абонементом");
    Enroll(c, student2, group);
    var tariff = AddTariff(c, "8 занятий", 4400, 8, 30);
    var today = DateTime.Today;
    AddSubscription(c, student2, tariff, group, today.AddDays(-1), today.AddDays(29), 4400, 4400, "active");
    var res2 = AttendanceService.Mark(c, lesson, student2, "present", owner);
    Check.Same(1L, Convert.ToInt64(res2["charged"]), "с абонемента списывается занятие");
    Check.Near(0, Convert.ToDouble(res2["unpaid_amount"]), "разовое не начисляется при абонементе");
    Check.Same(3L, c.Long("SELECT lessons_left FROM subscriptions WHERE student_id=@s", ("@s", student2)),
        "остаток занятий уменьшился");
    Check.True(DashboardApi.Debtors(c).All(r => Convert.ToInt64(r["id"]) != student2),
        "ученик с абонементом в должники не попадает");

    // оплата без привязки закрывает и недоплату по абонементу
    var student3 = AddStudent(c, "Ученик С Долгом За Абонемент");
    Enroll(c, student3, group);
    AddSubscription(c, student3, tariff, group, today.AddDays(-1), today.AddDays(29), 4400, 0, "active");
    var debt3 = DashboardApi.Debtors(c).First(r => Convert.ToInt64(r["id"]) == student3);
    Check.Near(4400, Convert.ToDouble(debt3["total_debt"]), "долг по абонементу");
    FinanceApi.CreatePayment(c, owner, student3, 1000, "cash", Db.Today(), null, null, "", "");
    Check.Near(1000, c.Num("SELECT amount_paid FROM subscriptions WHERE student_id=@s", ("@s", student3)),
        "часть оплаты ушла в абонемент");
    FinanceApi.CreatePayment(c, owner, student3, 3400, "cash", Db.Today(), null, null, "", "");
    Check.Near(0, Convert.ToDouble(DashboardApi.StudentSummary(c, student3)["debt"]), "абонемент оплачен полностью");
    Check.True(DashboardApi.Debtors(c).All(r => Convert.ToInt64(r["id"]) != student3),
        "после оплаты абонемента ученик вышел из должников");
}

static void GroupTariffBinding()
{
    using var t = new TestDb();
    var c = t.Connection;
    var owner = Owner(c);
    var direction = c.Insert("directions", new Dictionary<string, object?>
    {
        ["name"] = "Breaking", ["color"] = "#FF4B2B", ["active"] = 1
    });
    var group = c.Insert("groups", new Dictionary<string, object?>
    {
        ["name"] = "Breaking · группа", ["direction_id"] = direction, ["capacity"] = 15, ["active"] = 1
    });
    var boundSingle = c.Insert("tariffs", new Dictionary<string, object?>
    {
        ["name"] = "Разовое группы", ["kind"] = "single", ["price"] = 1100,
        ["lessons_count"] = 1, ["duration_days"] = 1, ["active"] = 1
    });
    var otherSingle = c.Insert("tariffs", new Dictionary<string, object?>
    {
        ["name"] = "Разовое другой группы", ["kind"] = "single", ["price"] = 800,
        ["lessons_count"] = 1, ["duration_days"] = 1, ["active"] = 1
    });
    c.Exec("INSERT INTO group_tariffs(group_id,tariff_id) VALUES(@g,@t)", ("@g", group), ("@t", boundSingle));

    Check.True(Pricing.TariffAvailableForGroup(c, group, boundSingle), "привязанный тариф доступен группе");
    Check.True(!Pricing.TariffAvailableForGroup(c, group, otherSingle), "непривязанный тариф недоступен группе");

    var lesson = c.Insert("lessons", new Dictionary<string, object?>
    {
        ["group_id"] = group, ["starts_at"] = DateTime.Today.ToString("yyyy-MM-dd") + "T19:00",
        ["duration_min"] = 60, ["status"] = "planned", ["created_at"] = Db.Now()
    });
    var student = AddStudent(c, "Ученик По Тарифу Группы");
    Enroll(c, student, group);
    var res = AttendanceService.Mark(c, lesson, student, "present", owner);
    Check.Near(1100, Convert.ToDouble(res["unpaid_amount"]), "цена разового берётся из тарифа группы");

    var lessonsTariff = AddTariff(c, "Абонемент группы", 4000, 8, 30);
    c.Exec("INSERT INTO group_tariffs(group_id,tariff_id) VALUES(@g,@t)", ("@g", group), ("@t", lessonsTariff));
    var otherLessons = AddTariff(c, "Абонемент другого направления", 5000, 8, 30);

    Check.Throws<ApiException>(() => FinanceApi.CreateSubscription(c, owner, student,
            Body($$"""{ "tariff_id": {{otherLessons}}, "group_id": {{group}} }""")),
        "абонемент по непривязанному тарифу не оформляется");
    var id = FinanceApi.CreateSubscription(c, owner, student,
        Body($$"""{ "tariff_id": {{lessonsTariff}}, "group_id": {{group}} }"""));
    Check.Near(4000, c.Num("SELECT price FROM subscriptions WHERE id=@id", ("@id", id)),
        "абонемент по тарифу группы оформляется");

    // группа без явных привязок по-прежнему использует тарифы направления
    var freeGroup = AddGroup(c, "Без привязок");
    Check.True(Pricing.TariffAvailableForGroup(c, freeGroup, otherSingle),
        "без привязок действуют общие тарифы");
}

static void AutoTariffBinding()
{
    using var t = new TestDb();
    var c = t.Connection;
    var breaking = c.Insert("directions", new Dictionary<string, object?>
    {
        ["name"] = "Breaking", ["color"] = "#FF4B2B", ["active"] = 1
    });
    var drumming = c.Insert("directions", new Dictionary<string, object?>
    {
        ["name"] = "Drumming", ["color"] = "#2B7BFF", ["active"] = 1
    });

    long GroupWithSlot(long direction, int minutes)
    {
        var g = c.Insert("groups", new Dictionary<string, object?>
        {
            ["name"] = $"Группа {direction} · {minutes}", ["direction_id"] = direction,
            ["capacity"] = 15, ["active"] = 1
        });
        c.Insert("schedule_slots", new Dictionary<string, object?>
        {
            ["group_id"] = g, ["weekday"] = 1, ["start_time"] = "19:00",
            ["duration_min"] = minutes, ["active"] = 1
        });
        return g;
    }

    var g60 = GroupWithSlot(breaking, 60);
    var g90 = GroupWithSlot(breaking, 90);
    var other60 = GroupWithSlot(drumming, 60);

    long Tariff(long? direction, int minutes, string name) => c.Insert("tariffs", new Dictionary<string, object?>
    {
        ["name"] = name, ["kind"] = "lessons", ["direction_id"] = direction,
        ["duration_min"] = minutes, ["auto_groups"] = 1, ["price"] = 4000,
        ["lessons_count"] = 8, ["duration_days"] = 30, ["active"] = 1
    });

    var breaking60 = Tariff(breaking, 60, "Breaking 1 ч");
    var breaking90 = Tariff(breaking, 90, "Breaking 1,5 ч");
    var general60 = Tariff(null, 60, "Общий 1 ч");

    Pricing.SyncAutoBindings(c);

    Check.True(Pricing.TariffAvailableForGroup(c, g60, breaking60), "1 ч тариф привязан к группе 1 ч");
    Check.True(!Pricing.TariffAvailableForGroup(c, g60, breaking90), "1,5 ч тариф не привязан к группе 1 ч");
    Check.True(Pricing.TariffAvailableForGroup(c, g90, breaking90), "1,5 ч тариф привязан к группе 1,5 ч");
    Check.True(!Pricing.TariffAvailableForGroup(c, g90, breaking60), "1 ч тариф не привязан к группе 1,5 ч");
    Check.True(Pricing.TariffAvailableForGroup(c, g60, general60), "общий тариф привязан по длительности");
    Check.True(!Pricing.TariffAvailableForGroup(c, other60, breaking60), "другое направление не получает тариф");

    // длительность занятия изменилась — состав групп пересобирается
    c.Exec("UPDATE schedule_slots SET duration_min=90 WHERE group_id=@g", ("@g", g60));
    Pricing.SyncAutoBindings(c, g60);
    Check.True(!Pricing.TariffAvailableForGroup(c, g60, breaking60), "после смены длительности 1 ч тариф снят");
    Check.True(Pricing.TariffAvailableForGroup(c, g60, breaking90), "после смены длительности добавлен 1,5 ч тариф");

    // ручной режим: выбранная группа сохраняется, автоподбор её не трогает
    c.Exec("UPDATE tariffs SET auto_groups=0 WHERE id=@t", ("@t", breaking60));
    c.Exec("INSERT INTO group_tariffs(group_id,tariff_id,auto) VALUES(@g,@t,0)", ("@g", g90), ("@t", breaking60));
    Pricing.SyncAutoBindings(c);
    Check.True(Pricing.TariffAvailableForGroup(c, g90, breaking60), "ручная привязка сохраняется");
    Check.True(c.Long("SELECT COUNT(*) FROM group_tariffs WHERE tariff_id=@t AND auto=1", ("@t", breaking60)) == 0,
        "ручной тариф не получает автопривязок");
}

static void BackupCreateAndRestore()
{
    using var t = new TestDb();
    var c = t.Connection;
    var owner = Owner(c);
    var student = AddStudent(c, "Ученик Копии");
    AddTariff(c, "Разовая", 800, 1, 1);

    Check.True(BackupStore.Create(t.Db, NullLogger.Instance), "копия создана и проверена");
    var status = BackupStore.ReadStatus(t.Db);
    Check.True(status.LastVerified, "копия отмечена проверенной");
    Check.True(status.LastFileName.StartsWith("triada-"), "имя копии");
    var backupPath = Path.Combine(BackupStore.DirectoryFor(t.Db), status.LastFileName);
    Check.True(File.Exists(backupPath), "файл копии существует");
    Check.True(new FileInfo(backupPath).Length > 0, "файл копии не пуст");
    Check.True(BackupStore.List(t.Db).Any(f => f.FileName == status.LastFileName), "копия видна в списке");

    var restorePath = Path.Combine(t.Dir, "restore-check.db");
    Check.True(BackupStore.CopyDatabase(t.Db.FilePath, restorePath, out var error), "копия разворачивается: " + error);
    using (var restored = new SqliteConnection(new SqliteConnectionStringBuilder
           {
               DataSource = restorePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false
           }.ToString()))
    {
        restored.Open();
        using var integrity = new SqliteCommand("PRAGMA integrity_check", restored);
        Check.Same("ok", Convert.ToString(integrity.ExecuteScalar()), "integrity_check восстановленной копии");
        using var users = new SqliteCommand("SELECT COUNT(*) FROM users", restored);
        Check.Same(c.Long("SELECT COUNT(*) FROM users"), Convert.ToInt64(users.ExecuteScalar()),
            "число пользователей совпадает");
        using var ownerCheck = new SqliteCommand("SELECT COUNT(*) FROM users WHERE id=" + owner, restored);
        Check.Same(1L, Convert.ToInt64(ownerCheck.ExecuteScalar()), "владелец есть в копии");
    }

    var before = c.Long("SELECT COUNT(*) FROM users");
    Check.True(BackupStore.CopyDatabase(backupPath, Path.Combine(t.Dir, "second-check.db"), out _),
        "повторное восстановление из готовой копии");
    Check.Same(before, c.Long("SELECT COUNT(*) FROM users"), "текущая база не изменилась");
}

static void BackupExternalEncryption()
{
    using var t = new TestDb();
    var c = t.Connection;
    Owner(c);
    AddStudent(c, "Ученик Внешней Копии");

    var external = Path.Combine(t.Dir, "external");
    Directory.CreateDirectory(external);
    const string key = "unit-test-key-123456789";
    var oldDir = Environment.GetEnvironmentVariable("TRIADA_BACKUP_EXTERNAL_DIR");
    var oldKey = Environment.GetEnvironmentVariable("TRIADA_BACKUP_KEY");
    try
    {
        Environment.SetEnvironmentVariable("TRIADA_BACKUP_EXTERNAL_DIR", external);
        Environment.SetEnvironmentVariable("TRIADA_BACKUP_KEY", key);

        Check.True(BackupStore.Create(t.Db, NullLogger.Instance), "локальная копия создана");
        var status = BackupStore.ReadStatus(t.Db);
        Check.True(status.ExternalEncrypted, "внешняя копия зашифрована");
        Check.True(status.ExternalFile.EndsWith(".enc"), "расширение внешней копии .enc");
        Check.True(status.ExternalError.Length == 0, "ошибок внешнего копирования нет: " + status.ExternalError);

        var encryptedPath = Path.Combine(external, status.ExternalFile);
        Check.True(File.Exists(encryptedPath), "зашифрованный файл существует");
        var decryptedPath = Path.Combine(t.Dir, "external-decrypted.db");
        Check.True(BackupCipher.Decrypt(encryptedPath, decryptedPath, key, out var decryptError),
            "копия расшифровывается: " + decryptError);
        Check.Same(BackupCipher.Sha256(Path.Combine(BackupStore.DirectoryFor(t.Db), status.LastFileName)),
            BackupCipher.Sha256(decryptedPath), "расшифрованная копия совпадает с локальной");

        var wrongPath = Path.Combine(t.Dir, "wrong-key.db");
        var wrongOk = BackupCipher.Decrypt(encryptedPath, wrongPath, "definitely-wrong-key", out _);
        Check.True(!wrongOk || !File.Exists(wrongPath) ||
                   BackupCipher.Sha256(wrongPath) != BackupCipher.Sha256(decryptedPath),
            "с чужим ключом данные не совпадают");
    }
    finally
    {
        Environment.SetEnvironmentVariable("TRIADA_BACKUP_EXTERNAL_DIR", oldDir);
        Environment.SetEnvironmentVariable("TRIADA_BACKUP_KEY", oldKey);
    }
}

static void CorruptedCipherRejected()
{
    using var t = new TestDb();
    var source = Path.Combine(t.Dir, "plain.txt");
    File.WriteAllText(source, new string('A', 4096) + "конец файла", Encoding.UTF8);
    var encrypted = Path.Combine(t.Dir, "plain.enc");
    var decrypted = Path.Combine(t.Dir, "plain.out");
    const string key = "corruption-test-key";

    Check.True(BackupCipher.Encrypt(source, encrypted, key, out var encryptError),
        "файл зашифрован: " + encryptError);

    var bytes = File.ReadAllBytes(encrypted);
    bytes[^1] ^= 0xFF;
    File.WriteAllBytes(encrypted, bytes);
    var ok = BackupCipher.Decrypt(encrypted, decrypted, key, out _);
    Check.True(!ok || BackupCipher.Sha256(decrypted) != BackupCipher.Sha256(source),
        "повреждённая копия не выдаётся за исходную");
}

// ======================= обновления =======================

static string[] PackageFiles() => new[]
{
    "Triada.dll", "Triada.exe", "coreclr.dll", "appsettings.json",
    "wwwroot/index.html", "wwwroot/js/app.js"
};

static void UpdatePackageValidation()
{
    var dir = TempDir("update-validate");
    try
    {
        var good = Path.Combine(dir, "good.zip");
        MakeUpdatePackage(good, "build", PackageFiles(), "1.2.3");
        var check = UpdateStore.Validate(good);
        Check.True(check.Ok, "пакет принимается: " + check.Error);
        Check.Same("1.2.3", check.Version, "версия из build.json");
        Check.True(check.Files.Any(f => f.EndsWith("wwwroot/js/app.js")), "состав пакета прочитан");

        var flat = Path.Combine(dir, "flat.zip");
        MakeUpdatePackage(flat, "", PackageFiles());
        Check.True(UpdateStore.Validate(flat).Ok, "пакет без корневой папки тоже принимается");

        var incomplete = Path.Combine(dir, "incomplete.zip");
        MakeUpdatePackage(incomplete, "", new[] { "Triada.dll", "Triada.exe", "wwwroot/index.html" });
        var incompleteCheck = UpdateStore.Validate(incomplete);
        Check.True(!incompleteCheck.Ok, "неполный пакет отклоняется");
        Check.True(incompleteCheck.Error.Contains("coreclr.dll"),
            "сообщение указывает на отсутствующий файл: " + incompleteCheck.Error);

        var wrong = Path.Combine(dir, "wrong.zip");
        MakeUpdatePackage(wrong, "", new[] { "readme.txt", "wwwroot/index.html" });
        var wrongCheck = UpdateStore.Validate(wrong);
        Check.True(!wrongCheck.Ok && wrongCheck.Error.Contains("Triada.dll"),
            "пакет без сборки отклоняется: " + wrongCheck.Error);

        var unsafePath = Path.Combine(dir, "unsafe.zip");
        MakeUpdatePackage(unsafePath, "", PackageFiles());
        using (var zip = ZipFile.Open(unsafePath, ZipArchiveMode.Update))
        {
            var entry = zip.CreateEntry("../escape.txt");
            using var writer = new StreamWriter(entry.Open());
            writer.Write("bad");
        }
        var unsafeCheck = UpdateStore.Validate(unsafePath);
        Check.True(!unsafeCheck.Ok, "путь за пределы папки отклоняется");

        // Windows PowerShell Compress-Archive может сохранять пути с обратными слэшами
        var windowsZip = Path.Combine(dir, "windows.zip");
        using (var zip = ZipFile.Open(windowsZip, ZipArchiveMode.Create))
        {
            foreach (var file in PackageFiles().Append("build.json"))
            {
                var entry = zip.CreateEntry("pkg\\" + file.Replace('/', '\\'));
                using var writer = new StreamWriter(entry.Open());
                writer.Write(file == "build.json" ? "{\"version\":\"2.0.0\"}" : "test");
            }
        }
        var windowsCheck = UpdateStore.Validate(windowsZip);
        Check.True(windowsCheck.Ok, "архив с обратными слэшами принимается: " + windowsCheck.Error);
        Check.Same("2.0.0", windowsCheck.Version, "версия читается из архива с обратными слэшами");

        var notZip = Path.Combine(dir, "not.zip");
        File.WriteAllText(notZip, "это не архив");
        Check.True(!UpdateStore.Validate(notZip).Ok, "не ZIP отклоняется");
        Check.True(!UpdateStore.Validate(Path.Combine(dir, "missing.zip")).Ok, "отсутствующий файл отклоняется");
    }
    finally { TryDeleteDir(dir); }
}

static void UpdateImportAndExtract()
{
    using var t = new TestDb();
    var dir = TempDir("update-import");
    try
    {
        var zipPath = Path.Combine(dir, "build.zip");
        MakeUpdatePackage(zipPath, "Triada-1.2",
            PackageFiles().Concat(new[] { "data/triada.db", "owner-password.txt", "config.cmd" }).ToArray(), "1.2.4");

        using var stream = File.OpenRead(zipPath);
        var (item, error) = UpdateStore.Import(stream, "build.zip", t.Dir);
        Check.True(item is not null, "пакет принят: " + error);
        Check.Same("1.2.4", item!.Version, "версия сохранена в описании пакета");
        Check.True(item.PackageBytes > 0, "размер пакета записан");
        Check.Same(64, item.PackageSha256.Length, "SHA256 пакета записан");

        var pkg = Path.Combine(UpdateStore.StampDir(t.Dir, item.Stamp), "pkg");
        Check.True(File.Exists(Path.Combine(pkg, "Triada.dll")), "Triada.dll распакован без корневой папки");
        Check.True(File.Exists(Path.Combine(pkg, "wwwroot", "js", "app.js")), "вложенные папки распакованы");
        Check.True(!File.Exists(Path.Combine(pkg, "data", "triada.db")), "база из пакета не распаковывается");
        Check.True(!File.Exists(Path.Combine(pkg, "owner-password.txt")),
            "пароли установки из пакета не распаковываются");
        Check.True(!File.Exists(Path.Combine(pkg, "config.cmd")),
            "config.cmd с настройками установки из пакета не распаковывается");
        Check.True(UpdateStore.ValidateStaged(pkg).ok, "распакованная сборка проходит проверку");

        var broken = Path.Combine(dir, "broken.zip");
        File.WriteAllText(broken, "не архив");
        using var brokenStream = File.OpenRead(broken);
        var (badItem, badError) = UpdateStore.Import(brokenStream, "broken.zip", t.Dir);
        Check.True(badItem is null && badError.Length > 0, "битый архив не принимается");
    }
    finally { TryDeleteDir(dir); }
}

static void UpdateInstallKeepsLocalFiles()
{
    var dir = TempDir("update-local-files");
    try
    {
        var appDir = Path.Combine(dir, "app");
        var dataDir = Path.Combine(dir, "data");
        var stamp = "update-20260101-000001";
        var stampDir = Path.Combine(dir, "updates", stamp);
        var pkg = Path.Combine(stampDir, "pkg");

        WriteFiles(pkg, PackageFiles().Select(f => (f, "новое"))
            .Concat(new[] { ("config.cmd", "set \"TRIADA_EXTERNAL_HOST=\""), ("config.sample.cmd", "новый образец") })
            .ToArray());
        WriteFiles(appDir, PackageFiles().Select(f => (f, "старое"))
            .Concat(new[] { ("config.cmd", "set \"TRIADA_EXTERNAL_HOST=p1.tail300d9b.ts.net\""), ("config.sample.cmd", "старый образец") })
            .ToArray());

        var outcome = UpdateApply.Install(pkg, appDir, dataDir, stampDir, stamp,
            out var error, out _);
        Check.Same(UpdateApplyOutcome.Ok, outcome, "установка прошла: " + error);
        Check.Same("новое", File.ReadAllText(Path.Combine(appDir, "Triada.dll")), "сборка обновлена");
        var config = File.ReadAllText(Path.Combine(appDir, "config.cmd"));
        Check.True(config.Contains("p1.tail300d9b.ts.net"),
            "внешний адрес установки не затирается файлом из пакета: " + config);
        Check.True(UpdateApply.IsLocalFile("config.cmd"), "config.cmd — файл конкретной установки");
        Check.True(!UpdateApply.IsLocalFile("config.sample.cmd"),
            "образец настроек обновляется вместе со сборкой");
        Check.Same("новый образец", File.ReadAllText(Path.Combine(appDir, "config.sample.cmd")),
            "config.sample.cmd приходит из пакета");
    }
    finally { TryDeleteDir(dir); }
}

static void UpdateBackupAndJobFlow()
{
    using var t = new TestDb();
    var appDir = Path.Combine(t.Dir, "app");
    Directory.CreateDirectory(Path.Combine(appDir, "wwwroot", "js"));
    Directory.CreateDirectory(Path.Combine(appDir, "data"));
    File.WriteAllText(Path.Combine(appDir, "Triada.dll"), "старая сборка");
    File.WriteAllText(Path.Combine(appDir, "Triada.exe"), "exe");
    File.WriteAllText(Path.Combine(appDir, "coreclr.dll"), "runtime");
    File.WriteAllText(Path.Combine(appDir, "wwwroot", "index.html"), "<html></html>");
    File.WriteAllText(Path.Combine(appDir, "wwwroot", "js", "app.js"), "js");
    File.WriteAllText(Path.Combine(appDir, "server.log"), "log");
    File.WriteAllText(Path.Combine(appDir, "data", "secret.txt"), "рабочие данные");

    var stamp = UpdateStore.NewStamp();
    var pkg = Path.Combine(UpdateStore.StampDir(t.Dir, stamp), "pkg");
    Directory.CreateDirectory(Path.Combine(pkg, "wwwroot"));
    File.WriteAllText(Path.Combine(pkg, "Triada.dll"), "новая сборка");
    File.WriteAllText(Path.Combine(pkg, "Triada.exe"), "exe");
    File.WriteAllText(Path.Combine(pkg, "coreclr.dll"), "runtime");
    File.WriteAllText(Path.Combine(pkg, "wwwroot", "index.html"), "<html>new</html>");
    Directory.CreateDirectory(Path.Combine(pkg, "wwwroot", "js"));
    File.WriteAllText(Path.Combine(pkg, "wwwroot", "js", "app.js"), "new js");

    Check.True(!UpdateStore.PrepareInstall(t.Dir, appDir, "../evil", "owner").ok, "недопустимый номер отклоняется");
    var install = UpdateStore.PrepareInstall(t.Dir, appDir, stamp, "owner");
    Check.True(install.ok, "задание на установку создано вместе с копией: " + install.error);
    Check.Same("install", UpdateStore.ReadJob(t.Dir)?.Kind, "вид задания");
    Check.True(!UpdateStore.PrepareInstall(t.Dir, appDir, stamp, "owner").ok,
        "второе задание не ставится поверх текущего");
    var backupDir = Path.Combine(UpdateStore.StampDir(t.Dir, stamp), "backup");
    Check.True(File.Exists(Path.Combine(backupDir, "app", "Triada.dll")), "сборка сохранена в копию");
    Check.True(File.Exists(Path.Combine(backupDir, "app", "wwwroot", "js", "app.js")), "вложенные файлы сохранены");
    Check.True(!File.Exists(Path.Combine(backupDir, "app", "data", "secret.txt")), "рабочие данные в копию кода не попадают");
    Check.True(File.Exists(Path.Combine(backupDir, "db", "triada.db")), "база сохранена в копию");

    UpdateStore.ClearJob(t.Dir);
    var rollback = UpdateStore.RequestRollback(t.Dir, stamp, "owner");
    Check.True(rollback.ok, "откат по копии доступен: " + rollback.error);
    Check.Same("rollback", UpdateStore.ReadJob(t.Dir)?.Kind, "вид задания на откат");
    UpdateStore.ClearJob(t.Dir);
    Check.True(!UpdateStore.RequestRollback(t.Dir, "update-19990101-000000", "owner").ok, "без копии откат невозможен");

    var item = UpdateStore.List(t.Dir).FirstOrDefault(i => i.Stamp == stamp);
    Check.True(item is not null, "обновление видно в списке");
    Check.True(item!.HasPackage && item.HasBackup, "пакет и копия отмечены");
    Check.True(item.BackupBytes > 0, "размер копии посчитан");
    Check.Same("ready", item.State, "состояние: готово к установке");

    UpdateStore.WriteResult(t.Dir, stamp, new UpdateResult
    {
        Kind = "install", Stamp = stamp, Ok = false, RolledBack = true,
        Error = "не запустилась", FinishedAt = Db.Now()
    });
    Check.Same("auto_rolled_back", UpdateStore.ReadInfo(t.Dir, stamp)!.State, "автоматический откат виден в списке");

    var logBefore = UpdateStore.ReadLog(t.Dir, stamp);
    UpdateStore.AppendLog(t.Dir, stamp, "строка журнала");
    Check.True(UpdateStore.ReadLog(t.Dir, stamp).Contains("строка журнала"), "журнал установки пополняется");
    Check.True(logBefore.Contains("запрошено"), "создание задания пишется в журнал");
}

static void UpdateStaleJobCancel()
{
    using var t = new TestDb();
    var appDir = Path.Combine(t.Dir, "app");
    WriteFiles(appDir, PackageFiles().Select(f => (f, "старое")).ToArray());
    File.WriteAllText(Path.Combine(appDir, "build.json"), "{\"version\":\"1.1.0\"}");

    var stamp = UpdateStore.NewStamp();
    var pkg = Path.Combine(UpdateStore.StampDir(t.Dir, stamp), "pkg");
    WriteFiles(pkg, PackageFiles().Select(f => (f, "новое")).ToArray());
    File.WriteAllText(Path.Combine(pkg, "build.json"), "{\"version\":\"1.2.3\"}");

    var install = UpdateStore.PrepareInstall(t.Dir, appDir, stamp, "owner");
    Check.True(install.ok, "задание на установку создано: " + install.error);

    var fresh = UpdateStore.ReadJobState(t.Dir, appDir);
    Check.True(fresh is not null, "состояние задания читается");
    Check.Same("1.2.3", fresh!.TargetVersion, "версия задания — из пакета");
    Check.Same("1.1.0", fresh.RunningVersion, "версия сервера — из сборки приложения");
    Check.True(!fresh.CanCancel, "свежее задание снять нельзя");
    Check.True(fresh.CancelReason.Contains("меньше минуты"), "причина объясняет свежесть: " + fresh.CancelReason);
    Check.True(!UpdateStore.CancelJob(t.Dir, appDir, stamp, "owner").ok, "свежее задание не снимается");

    // служба не выполнила задание, но сервер ещё работает на старой версии
    var jobPath = UpdateStore.JobPath(t.Dir);
    var job = UpdateStore.ReadJob(t.Dir)!;
    job.RequestedAt = DateTime.Now.AddMinutes(-15).ToString("yyyy-MM-dd HH:mm:ss");
    File.WriteAllText(jobPath, JsonSerializer.Serialize(job, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

    var stale = UpdateStore.ReadJobState(t.Dir, appDir)!;
    Check.True(stale.AgeMinutes >= 10, "возраст задания посчитан: " + stale.AgeMinutes);
    Check.True(!stale.CanCancel && stale.CancelReason.Contains("1.2.3"),
        "задание не снимается, пока сервер на другой версии: " + stale.CancelReason);
    Check.True(!UpdateStore.CancelJob(t.Dir, appDir, stamp, "owner").ok, "отмена на другой версии не проходит");
    Check.True(File.Exists(jobPath), "файл задания остался");

    // сервер уже работает на версии задания — менять файлы больше нечего
    File.WriteAllText(Path.Combine(appDir, "build.json"), "{\"version\":\"1.2.3\"}");
    var ready = UpdateStore.ReadJobState(t.Dir, appDir)!;
    Check.True(ready.CanCancel, "на своей версии задание можно снять: " + ready.CancelReason);
    Check.True(!UpdateStore.CancelJob(t.Dir, appDir, "update-19990101-000000", "owner").ok,
        "чужой номер задания не принимается");

    var cancel = UpdateStore.CancelJob(t.Dir, appDir, stamp, "owner");
    Check.True(cancel.ok, "зависшее задание снято: " + cancel.error);
    Check.True(!File.Exists(jobPath), "файл задания удалён");
    Check.True(Directory.Exists(pkg), "пакет остался на месте");
    Check.True(File.Exists(Path.Combine(UpdateStore.StampDir(t.Dir, stamp), "backup", "app", "Triada.dll")),
        "резервная копия осталась на месте");
    Check.True(UpdateStore.ReadLog(t.Dir, stamp).Contains("снято"), "снятие записано в журнал");
    Check.True(UpdateStore.ReadJobState(t.Dir, appDir) is null, "после снятия задания нет");

    // повторное снятие ничего не ломает
    Check.True(UpdateStore.CancelJob(t.Dir, appDir, stamp, "owner").ok, "повторное снятие безвредно");
}

static void UpdateSpaceChecks()
{
    var dir = TempDir("update-space");
    try
    {
        var enough = UpdateStore.EnsureSpace(500L * 1024 * 1024, 10L * 1024 * 1024, "для копии");
        Check.True(enough.ok, "при достаточном месте проверка проходит");

        var shortage = UpdateStore.EnsureSpace(120L * 1024 * 1024, 700L * 1024 * 1024,
            "для резервной копии и распаковки");
        Check.True(!shortage.ok, "при нехватке места установка отклоняется");
        Check.True(shortage.error.Contains("Недостаточно свободного места"),
            "ошибка объясняет нехватку: " + shortage.error);
        Check.True(shortage.error.Contains("нужно") && shortage.error.Contains("свободно"),
            "в ошибке есть сколько нужно и сколько свободно: " + shortage.error);

        Check.True(UpdateStore.EnsureSpace(-1, long.MaxValue, "для копии").ok,
            "неизвестный размер диска не блокирует установку");

        var extract = UpdateStore.CheckExtractSpace(dir, long.MaxValue / 2);
        Check.True(!extract.ok && extract.error.Contains("распаковки"),
            "нехватка места под распаковку отклоняется: " + extract.error);

        var appDir = Path.Combine(dir, "app");
        WriteFiles(appDir, new[] { ("Triada.dll", "dll"), ("wwwroot/index.html", "<html></html>") });
        var stamp = UpdateStore.NewStamp();
        Directory.CreateDirectory(Path.Combine(UpdateStore.StampDir(dir, stamp), "pkg"));
        var install = UpdateStore.CheckInstallSpace(dir, appDir, stamp);
        Check.True(install.ok, "при обычных размерах установка проходит проверку: " + install.error);
        Check.True(!UpdateStore.CheckInstallSpace(dir, appDir, "../evil").ok,
            "недопустимый номер обновления не проверяется по диску");
    }
    finally { TryDeleteDir(dir); }
}

static void UpdateResultVersionRepair()
{
    var dir = TempDir("update-result-version");
    try
    {
        var older = "update-20260101-000001";
        var newer = "update-20260101-000002";
        WritePackageMeta(dir, older, "2026-01-01 10:00:01");
        WritePackageMeta(dir, newer, "2026-01-01 10:00:02");
        UpdateStore.WriteResult(dir, older, new UpdateResult
        {
            Kind = "install", Stamp = older, Ok = true, FinishedAt = "2026-01-01 10:00:05", Version = "1.1.7"
        });
        UpdateStore.WriteResult(dir, newer, new UpdateResult
        {
            Kind = "install", Stamp = newer, Ok = true, FinishedAt = "2026-01-01 10:00:09"
        });

        // установка ещё идёт: новая сборка уже ответила, а result.json новой записи не записан
        File.WriteAllText(UpdateStore.JobPath(dir),
            "{\"kind\":\"install\",\"stamp\":\"" + newer + "\"}");
        Check.True(!UpdateStore.RepairResultVersion(dir, "1.1.8"),
            "при незавершённой установке версия не дописывается");
        Check.Same("1.1.7", UpdateStore.ReadResult(dir, older)!.Version,
            "версия предыдущей записи не подменена новой");
        Check.Same("", UpdateStore.ReadResult(dir, newer)!.Version, "результат установки не тронут");

        // задание завершено, но служба записала результат без версии — дописываем последней записи
        UpdateStore.ClearJob(dir);
        Check.True(UpdateStore.RepairResultVersion(dir, "1.1.8"),
            "без задания версия дописывается последней записи");
        Check.Same("1.1.8", UpdateStore.ReadResult(dir, newer)!.Version, "версия новой записи верная");
        Check.Same("1.1.7", UpdateStore.ReadResult(dir, older)!.Version, "старая запись не изменилась");
        Check.True(!UpdateStore.RepairResultVersion(dir, "1.1.9"),
            "повторно версия не перезаписывается");

        // пустая версия у старой записи не должна заполняться версией текущей сборки
        UpdateStore.WriteResult(dir, older, new UpdateResult
        {
            Kind = "install", Stamp = older, Ok = true, FinishedAt = "2026-01-01 10:00:05"
        });
        Check.True(!UpdateStore.RepairResultVersion(dir, "1.1.9"),
            "старые записи без версии не дозаполняются");
        Check.Same("", UpdateStore.ReadResult(dir, older)!.Version, "у старой записи версия не появилась");
    }
    finally { TryDeleteDir(dir); }
}

static void DeveloperWriteAllowlist()
{
    static HttpContext WithEndpoint(params object[] metadata)
    {
        var ctx = new DefaultHttpContext();
        ctx.SetEndpoint(new Endpoint(null, new EndpointMetadataCollection(metadata), "test"));
        return ctx;
    }

    Check.True(Api.IsDeveloperWriteAllowed(WithEndpoint(new Api.DeveloperWriteAttribute())),
        "маршрут обслуживания разрешён по метке");
    Check.True(!Api.IsDeveloperWriteAllowed(new DefaultHttpContext()),
        "без метки запись разработчику запрещена");
    Check.True(!Api.IsDeveloperWriteAllowed(WithEndpoint("post")),
        "чужая метка разрешения не выдаёт");
}

static HttpContext ContextWith(CurrentUser user, Db db)
{
    var ctx = new DefaultHttpContext();
    ctx.Items["user"] = user;
    var services = new ServiceCollection();
    services.AddSingleton(new AuthService(db));
    ctx.RequestServices = services.BuildServiceProvider();
    return ctx;
}

static void DeveloperTemporaryPassword()
{
    using var t = new TestDb();
    var dev = AddUser(t.Connection, "developer", "Разработчик");
    var user = new CurrentUser(dev, "developer", "Разработчик", "developer", "", "", dev, "developer",
        MustChangePassword: true);

    var ex = Check.Throws<ApiException>(() => ContextWith(user, t.Db).Require(),
        "разработчику с временным паролем нельзя работать");
    Check.Same(403, ex.Status, "ответ 403");

    var changed = user with { MustChangePassword = false };
    Check.Same(dev, ContextWith(changed, t.Db).Require().RealId, "после смены пароля работа открыта");
}

static void DeveloperViewKeepsRealId()
{
    using var t = new TestDb();
    var dev = AddUser(t.Connection, "developer", "Разработчик");
    var student = AddStudent(t.Connection, "Ученик Кабинетный");
    var developer = new CurrentUser(dev, "developer", "Разработчик", "developer", "", "", dev, "developer");

    var viewed = AuthService.ApplyDeveloperView(developer, t.Db, student.ToString(), "");
    Check.True(viewed.IsDeveloper, "режим разработчика сохраняется");
    Check.Same(dev, viewed.RealId, "свои действия остаются на RealId");
    Check.Same(student, viewed.Id, "данные читаются от выбранного ученика");
    Check.Same("student", viewed.Role, "роль выбранного ученика");

    var roleView = AuthService.ApplyDeveloperView(developer, t.Db, "", "student");
    Check.Same(student, roleView.Id, "интерфейс ученика открывается на первом ученике");
    Check.Same(dev, roleView.RealId, "свой RealId сохраняется и в просмотре роли");
}

static void DeveloperExportDenied()
{
    using var t = new TestDb();
    var dev = AddUser(t.Connection, "developer", "Разработчик");
    var developer = new CurrentUser(dev, "developer", "Разработчик", "developer", "", "", dev, "developer");

    var ex = Check.Throws<ApiException>(() => ContextWith(developer, t.Db).RequireExport("owner"),
        "выгрузка данных для разработчика запрещена");
    Check.Same(403, ex.Status, "ответ 403");

    var owner = new CurrentUser(dev, "owner", "Владелец", "owner", "", "");
    Check.Same(dev, ContextWith(owner, t.Db).RequireExport("owner").Id, "владельцу выгрузка разрешена");
}

static void DefaultPasswordsForceChange()
{
    using var t = new TestDb();
    var owner = Owner(t.Connection);
    var admin = t.Connection.Long("SELECT id FROM users WHERE role='admin' ORDER BY id LIMIT 1");
    Check.Same(1L, t.Connection.Long("SELECT must_change_password FROM users WHERE id=@id", ("@id", owner)),
        "владелец с паролем по умолчанию обязан сменить его при входе");
    Check.Same(1L, t.Connection.Long("SELECT must_change_password FROM users WHERE id=@id", ("@id", admin)),
        "администратор с паролем по умолчанию обязан сменить его при входе");
}

static void DeveloperMasking()
{
    var developer = new CurrentUser(1, "owner", "Разработчик", "developer", "", "", 1, "developer");
    var owner = new CurrentUser(1, "owner", "Владелец", "owner", "", "");
    var row = new Dictionary<string, object?>
    {
        ["phone"] = "+7 (916) 200-33-44", ["email"] = "trainer@triada.local",
        ["student_phone"] = "+7 916 555-66-77", ["address"] = "Москва",
        ["medical_note"] = "аллергия", ["location_address"] = "Пушкино, Лесная 1",
        ["parents"] = "Ольга Агеева · +7 (916) 777-88-99; Елена Волкова · "
    };

    Api.MaskFor(owner, row);
    Check.Same("+7 (916) 200-33-44", row["phone"], "владельцу телефон виден");

    Api.MaskFor(developer, row);
    Check.Same("•••• 3344", row["phone"], "телефон преподавателя скрыт");
    Check.Same("t•••@triada.local", row["email"], "email скрыт");
    Check.Same("•••• 6677", row["student_phone"], "телефон ученика в списке скрыт");
    // адрес и медицинская заметка скрываются только там, где это данные ученика
    Check.Same("Москва", row["address"], "общий список адрес не трогает");
    Api.MaskPersonal(row);
    Check.Same("•••", row["address"], "адрес ученика скрыт");
    Check.Same("•••", row["medical_note"], "медицинская заметка скрыта");
    Check.Same("Пушкино, Лесная 1", row["location_address"], "адрес площадки остаётся");
    Check.Same("Ольга Агеева · •••• 8899; Елена Волкова · ", row["parents"],
        "телефоны родителей в списке скрыты");
}

static void PermissionRights()
{
    using var t = new TestDb();
    var adminId = t.Connection.Long("SELECT id FROM users WHERE role='admin' ORDER BY id LIMIT 1");

    // умолчания повторяют прежние правила ролей: ученики и деньги открыты, копии — нет
    var defaults = Permissions.Load(t.Connection, adminId, "admin");
    Check.True(defaults["students"] && defaults["finance"] && defaults["personal"],
        "администратору по умолчанию открыты ученики, деньги и выгрузка ПДн");
    Check.True(!defaults["backups"] && !defaults["settings"] && !defaults["staff"],
        "копии, настройки и сотрудники по умолчанию закрыты");

    // владелец снимает деньги и открывает копии: отметки перекрывают умолчания
    t.Connection.Exec("INSERT INTO user_permissions(user_id,permission,allowed) VALUES(@u,'finance',0),(@u,'backups',1)",
        ("@u", adminId));
    var changed = Permissions.Load(t.Connection, adminId, "admin");
    var admin = new CurrentUser(adminId, "admin", "Администратор", "admin", "", "", null, null, false, changed);
    Check.True(admin.Can("backups"), "выданное право видно в CurrentUser");
    Check.True(!admin.Can("finance"), "снятое право закрыто в CurrentUser");
    Check.True(!admin.Can("dev.write"), "права другой роли не выдаются");

    // маршрут определяет раздел: снятое право закрывает весь раздел
    Check.Same("finance", Permissions.ForPath("/api/admin/payments"), "платежи — раздел денег");
    Check.Same("staff", Permissions.ForPath("/api/admin/users/7/role"), "смена роли — сотрудники");
    Check.Same("personal", Permissions.ForPath("/api/admin/users/7/personal-export"), "выгрузка ПДн — своё право");
    Check.Same("students", Permissions.ForPath("/api/admin/users"), "карточки — ученики");
    Check.Same("references", Permissions.ForPath("/api/admin/res/groups"), "группы — справочники");
    Check.Same("invoices", Permissions.ForPath("/api/admin/res/invoices"), "счета — свой раздел");
    Check.True(Permissions.ForPath("/api/meta") is null, "общие маршруты правами не закрываются");

    // выданный раздел владельца открывает маршрут с Require("owner")
    t.Connection.Exec("INSERT INTO user_permissions(user_id,permission,allowed) VALUES(@u,'settings',1)",
        ("@u", adminId));
    var granted = new CurrentUser(adminId, "admin", "Администратор", "admin", "", "", null, null, false,
        Permissions.Load(t.Connection, adminId, "admin"));
    var settingsCtx = ContextWith(granted, t.Db);
    settingsCtx.Request.Path = "/api/admin/settings";
    Check.Same(adminId, settingsCtx.Require("owner").Id, "выданный раздел открывает маршрут владельца");
    var paymentsCtx = ContextWith(granted, t.Db);
    paymentsCtx.Request.Path = "/api/admin/payments";
    Check.Throws<ApiException>(() => paymentsCtx.Require("owner"), "невыданный раздел остаётся закрытым");

    // разработчик: контакты и личные данные скрыты, пока владелец не откроет право
    var devId = AddUser(t.Connection, "developer", "Разработчик");
    var dev = new CurrentUser(devId, "developer", "Разработчик", "developer", "", "", devId, "developer",
        false, Permissions.Load(t.Connection, devId, "developer"));
    var row = new Dictionary<string, object?> { ["phone"] = "+7 916 555-66-77", ["address"] = "Москва" };
    Api.MaskFor(dev, row);
    Api.MaskPersonal(dev, row);
    Check.Same("•••• 6677", row["phone"], "телефон скрыт по умолчанию");
    Check.Same("•••", row["address"], "адрес скрыт по умолчанию");

    // деньги разработчику по умолчанию видны как разделы, но без цифр — конфиденциально
    Check.True(!dev.Can("dev.finance"), "суммы разработчику по умолчанию скрыты");
    Check.True(Api.FinanceHidden(dev), "финансовый режим разработчика включён");
    var financeRow = new Dictionary<string, object?>
    {
        ["student_name"] = "Ученик", ["amount"] = 1500.0, ["debt"] = 500.0, ["lessons_left"] = 3L
    };
    Api.MaskFor(dev, financeRow);
    Check.Same(Api.HiddenMoney, financeRow["amount"], "сумма платежа скрыта по умолчанию");
    Check.Same(Api.HiddenMoney, financeRow["debt"], "долг скрыт по умолчанию");
    Check.Same(3L, financeRow["lessons_left"], "остальные цифры видны");
    Check.Same("Ученик", financeRow["student_name"], "строки разделов остаются");
    Check.Same(Api.HiddenMoney, Api.Money(dev, 1500), "отдельная сумма скрыта");
    var financeCtx = ContextWith(dev, t.Db);
    financeCtx.Request.Path = "/api/admin/payments";
    Check.Same(devId, financeCtx.Require().Id, "раздел денег открыт разработчику");

    t.Connection.Exec("INSERT INTO user_permissions(user_id,permission,allowed) VALUES(@u,'dev.contacts',1),(@u,'dev.personal',1),(@u,'dev.exports',1),(@u,'dev.finance',1)",
        ("@u", devId));
    var opened = new CurrentUser(devId, "developer", "Разработчик", "developer", "", "", devId, "developer",
        false, Permissions.Load(t.Connection, devId, "developer"));
    var openRow = new Dictionary<string, object?> { ["phone"] = "+7 916 555-66-77", ["address"] = "Москва" };
    Api.MaskFor(opened, openRow);
    Api.MaskPersonal(opened, openRow);
    Check.Same("+7 916 555-66-77", openRow["phone"], "выданное право открывает телефон");
    Check.Same("Москва", openRow["address"], "выданное право открывает адрес");
    Check.True(!Api.FinanceHidden(opened), "выданное право открывает суммы");
    var openFinanceRow = new Dictionary<string, object?> { ["amount"] = 1500.0 };
    Api.MaskFor(opened, openFinanceRow);
    Check.Same(1500.0, openFinanceRow["amount"], "с правом суммы не скрываются");
    var openFinanceCtx = ContextWith(opened, t.Db);
    openFinanceCtx.Request.Path = "/api/admin/payments";
    Check.Same(devId, openFinanceCtx.Require().Id, "с правом платежи разработчику доступны");

    // выгрузка разработчику открывается только правом
    var ex = Check.Throws<ApiException>(() => ContextWith(dev, t.Db).RequireExport("owner"),
        "выгрузка разработчику закрыта");
    Check.Same(403, ex.Status, "ответ 403");
    Check.Same(devId, ContextWith(opened, t.Db).RequireExport("owner").Id, "с правом выгрузка разрешена");
}

static void DeveloperViewAuditOnce()
{
    using var t = new TestDb();
    var dev = AddUser(t.Connection, "developer", "Разработчик");
    var student = AddStudent(t.Connection, "Ученик Журнальный");
    var developer = new CurrentUser(dev, "developer", "Разработчик", "developer", "", "", dev, "developer");

    AuthService.ApplyDeveloperView(developer, t.Db, student.ToString(), "");
    AuthService.ApplyDeveloperView(developer, t.Db, student.ToString(), "");
    Check.Same(1L, t.Connection.Long(
        "SELECT COUNT(*) FROM audit_log WHERE user_id=@u AND action='view_as' AND entity_id=@t",
        ("@u", dev), ("@t", student)), "переключение на кабинет записано один раз");

    var own = AuthService.ApplyDeveloperView(developer, t.Db, dev.ToString(), "");
    Check.Same(dev, own.Id, "свой кабинет открывается без подмены");
    Check.Same(0L, t.Connection.Long(
        "SELECT COUNT(*) FROM audit_log WHERE user_id=@u AND action='view_as' AND entity_id=@u",
        ("@u", dev)), "свой кабинет в журнал просмотра не пишется");
}

static void PasswordChangeEndsOtherSessions()
{
    using var t = new TestDb();
    var c = t.Connection;
    var (hash, salt) = AuthService.HashPassword("oldpass123");
    var id = c.Insert("users", new Dictionary<string, object?>
    {
        ["role"] = "trainer", ["full_name"] = "Преподаватель Сессионный",
        ["login"] = "test_" + Guid.NewGuid().ToString("N")[..10],
        ["password_hash"] = hash, ["password_salt"] = salt, ["active"] = 1,
        ["created_at"] = Db.Now()
    });
    var current = AddSession(c, id, "127.0.0.1");
    var other = AddSession(c, id, "127.0.0.1");
    var user = new CurrentUser(id, "trainer", "Преподаватель Сессионный", "login", "", "");

    Check.Same(null, AuthApi.ChangeOwnPassword(c, user, "oldpass123", "newpass123", current), "пароль сменён");
    Check.Same(1L, c.Long("SELECT COUNT(*) FROM sessions WHERE token=@t", ("@t", current)),
        "текущая сессия остаётся");
    Check.Same(0L, c.Long("SELECT COUNT(*) FROM sessions WHERE token=@t", ("@t", other)),
        "остальные сессии закрыты");
}

static void MaintenanceAuditSurvivesDatabaseReplace()
{
    var dir = TempDir("maintenance-audit");
    try
    {
        MaintenanceAuditStore.Write(dir, 7, "Владелец", "owner", "backup_create", "backup", "triada-1.db");
        MaintenanceAuditStore.Write(dir, 27, "Разработчик", "developer", "update_rollback", "update",
            "update-1 · версия 1.1.9");
        // откат заменяет triada.db, а журнал лежит отдельным файлом рядом с ней
        Check.True(File.Exists(MaintenanceAuditStore.PathFor(dir)), "журнал хранится вне базы");

        var rows = MaintenanceAuditStore.Read(dir, 10);
        Check.Same(2, rows.Count, "обе записи прочитаны");
        Check.Same("backup_create", Convert.ToString(rows[0]["action"]), "первая запись — создание копии");
        Check.Same("update_rollback", Convert.ToString(rows[1]["action"]), "последняя запись — откат");
        Check.Same("Разработчик", Convert.ToString(rows[1]["user_name"]), "видно, кто выполнял");

        var limited = MaintenanceAuditStore.Read(dir, 1);
        Check.Same(1, limited.Count, "ограничение количества записей");
        Check.Same("update_rollback", Convert.ToString(limited[0]["action"]), "отдаётся последняя запись");
    }
    finally { TryDeleteDir(dir); }
}

static void WritePackageMeta(string dataDir, string stamp, string importedAt)
{
    var dir = UpdateStore.StampDir(dataDir, stamp);
    Directory.CreateDirectory(dir);
    File.WriteAllText(Path.Combine(dir, "package.json"),
        "{\"imported_at\":\"" + importedAt + "\"}");
}

static void UpdateInterruptedCopyRestoresBackup()
{
    var dir = TempDir("update-copy-fail");
    try
    {
        var appDir = Path.Combine(dir, "app");
        var dataDir = Path.Combine(dir, "data");
        var stamp = UpdateStore.NewStamp();
        var stampDir = UpdateStore.StampDir(dataDir, stamp);
        var pkg = Path.Combine(stampDir, "pkg");
        var backupApp = Path.Combine(stampDir, "backup", "app");

        var oldFiles = new[]
        {
            ("Triada.dll", "старая сборка"), ("Triada.exe", "exe"), ("coreclr.dll", "runtime"),
            ("wwwroot/index.html", "<html>old</html>")
        };
        var pkgFiles = new[]
        {
            ("Triada.dll", "новая сборка"), ("Triada.exe", "exe"), ("coreclr.dll", "runtime"),
            ("wwwroot/index.html", "<html>new</html>"), ("extra/new.dll", "лишний файл")
        };
        WriteFiles(pkg, pkgFiles);
        WriteFiles(backupApp, oldFiles);
        WriteFiles(appDir, oldFiles);
        // как будто часть новой сборки уже легла на диск
        File.WriteAllText(Path.Combine(appDir, "Triada.dll"), "новая сборка");
        // копирование сорвётся на этом файле: на его месте в папке сервера лежит папка
        Directory.CreateDirectory(Path.Combine(appDir, "extra", "new.dll"));

        var outcome = UpdateApply.Install(pkg, appDir, dataDir, stampDir, stamp, out var error, out var restored);
        Check.Same(UpdateApplyOutcome.Failed, outcome, "сбой копирования не считается установкой: " + error);
        Check.True(restored, "прежняя сборка возвращена сразу же: " + error);
        Check.True(error.Contains("резервной копии"), "ошибка объясняет возврат копии: " + error);
        Check.Same("старая сборка", File.ReadAllText(Path.Combine(appDir, "Triada.dll")),
            "наполовину заменённый файл возвращён из копии");
        Check.Same("<html>old</html>", File.ReadAllText(Path.Combine(appDir, "wwwroot", "index.html")),
            "остальные файлы сборки тоже прежние");
        Check.True(!File.Exists(Path.Combine(stampDir, UpdateApply.FailedMarker)),
            "метка сбоя снята после возврата копии");

        // вернуть копию не удалось: сервер не должен запускаться со смешанной сборкой
        var blockedStamp = stamp + "-b";
        var blockedDir = UpdateStore.StampDir(dataDir, blockedStamp);
        var blockedApp = Path.Combine(dir, "app-b");
        WriteFiles(Path.Combine(blockedDir, "pkg"), pkgFiles);
        WriteFiles(blockedApp, oldFiles);
        Directory.CreateDirectory(Path.Combine(blockedApp, "extra", "new.dll"));

        var blocked = UpdateApply.Install(Path.Combine(blockedDir, "pkg"), blockedApp, dataDir,
            blockedDir, blockedStamp, out var blockedError, out var blockedRestored);
        Check.Same(UpdateApplyOutcome.Blocked, blocked, "запуск со смешанной сборкой запрещён: " + blockedError);
        Check.True(!blockedRestored, "отказ не выдаётся за удачный откат");
        Check.True(File.Exists(Path.Combine(blockedDir, UpdateApply.FailedMarker)),
            "метка сбоя остаётся до возврата копии");

        // копия появилась — повторная попытка возвращает прежнюю сборку
        WriteFiles(Path.Combine(blockedDir, "backup", "app"), oldFiles);
        var retry = UpdateApply.Install(Path.Combine(blockedDir, "pkg"), blockedApp, dataDir,
            blockedDir, blockedStamp, out var retryError, out var retryRestored);
        Check.Same(UpdateApplyOutcome.Failed, retry, "повторная попытка вернула копию: " + retryError);
        Check.True(retryRestored && retryError.Contains("резервной копии"), "повтор тоже сообщает о возврате");
        Check.Same("старая сборка", File.ReadAllText(Path.Combine(blockedApp, "Triada.dll")),
            "после повтора сборка прежняя");
        Check.True(!File.Exists(Path.Combine(blockedDir, UpdateApply.FailedMarker)),
            "метка снята после успешного повтора");
    }
    finally { TryDeleteDir(dir); }
}

static void UpdateManagerPendingOnExit()
{
    var dir = TempDir("update-manager-pending");
    try
    {
        var appDir = Path.Combine(dir, "app");
        var dataDir = Path.Combine(dir, "data");
        var stamp = UpdateStore.NewStamp();
        var stampDir = UpdateStore.StampDir(dataDir, stamp);
        var pkg = Path.Combine(stampDir, "pkg");

        var oldFiles = new[]
        {
            ("Triada.dll", "старая сборка"), ("Triada.exe", "exe"), ("coreclr.dll", "runtime"),
            ("wwwroot/index.html", "<html>old</html>"), (UpdateApply.ManagerExeName, "старый менеджер")
        };
        var pkgFiles = new[]
        {
            ("Triada.dll", "новая сборка"), ("Triada.exe", "exe"), ("coreclr.dll", "runtime"),
            ("wwwroot/index.html", "<html>new</html>"), (UpdateApply.ManagerExeName, "новый менеджер")
        };
        WriteFiles(pkg, pkgFiles);
        WriteFiles(Path.Combine(stampDir, "backup", "app"), oldFiles);
        WriteFiles(appDir, oldFiles);

        var outcome = UpdateApply.Install(pkg, appDir, dataDir, stampDir, stamp, out var error, out var restored);
        Check.Same(UpdateApplyOutcome.Ok, outcome, "установка прошла: " + error);
        Check.True(!restored, "откат не потребовался");

        // работающий exe службы не подменяется под собой: он остаётся прежним
        Check.Same("старый менеджер", File.ReadAllText(Path.Combine(appDir, UpdateApply.ManagerExeName)),
            "работающий Triada.Manager.exe не заменён");
        var pending = Path.Combine(appDir, UpdateApply.PendingManagerName);
        Check.True(File.Exists(pending), "новая копия менеджера лежит рядом как .pending");
        Check.Same("новый менеджер", File.ReadAllText(pending), "в .pending лежит файл из пакета");
        Check.True(!File.Exists(Path.Combine(appDir, UpdateApply.PendingManagerTempName)),
            "временный файл копии не остаётся");
        Check.Same("новая сборка", File.ReadAllText(Path.Combine(appDir, "Triada.dll")),
            "остальная сборка обновлена");

        // обрыв прошлой копии не должен ни примениться, ни помешать замене
        File.WriteAllText(Path.Combine(appDir, UpdateApply.PendingManagerTempName), "обрыв");

        // подмена выполняется после остановки процесса, следующий запуск читает новый exe
        Check.True(UpdateApply.ApplyPendingManager(appDir), "после остановки .pending применяется");
        Check.Same("новый менеджер", File.ReadAllText(Path.Combine(appDir, UpdateApply.ManagerExeName)),
            "на месте менеджера новая копия");
        Check.True(!File.Exists(pending), ".pending после применения убран");
        Check.True(!File.Exists(Path.Combine(appDir, UpdateApply.PendingManagerTempName)),
            "недокопированный временный файл убран при подмене");
        Check.Same(0, Directory.GetFiles(appDir, UpdateApply.ManagerExeName + ".old-*").Length,
            "временная копия прежнего exe удалена");
        Check.True(!UpdateApply.ApplyPendingManager(appDir), "без .pending применять нечего");

        // сбой откладывания менеджера не срывает установку, но виден в журнале
        var logApp = Path.Combine(dir, "app-log");
        WriteFiles(logApp, oldFiles);
        // на месте временного файла — папка: копирование .pending сорвётся
        Directory.CreateDirectory(Path.Combine(logApp, UpdateApply.PendingManagerTempName));
        var messages = new List<string>();
        var logOutcome = UpdateApply.Install(pkg, logApp, dataDir, stampDir, stamp,
            out var logError, out _, messages.Add);
        Check.Same(UpdateApplyOutcome.Ok, logOutcome, "сбой .pending не срывает установку: " + logError);
        Check.True(!File.Exists(Path.Combine(logApp, UpdateApply.PendingManagerName)), ".pending не создан");
        Check.Same("новая сборка", File.ReadAllText(Path.Combine(logApp, "Triada.dll")),
            "сборка всё равно обновлена");
        Check.True(messages.Any(m => m.Contains(UpdateApply.PendingManagerName)),
            "сбой .pending записан в журнал: " + string.Join("; ", messages));
    }
    finally { TryDeleteDir(dir); }
}

static void UpdateManagerPendingDifferentBuild()
{
    var dir = TempDir("update-manager-swap");
    try
    {
        // настоящие разные сборки: тот же исходник, разные версии
        var current = Path.Combine(dir, "build-current");
        var next = Path.Combine(dir, "build-next");
        PublishManager("1.0.1", current);
        PublishManager("1.0.2", next);

        var appDir = Path.Combine(dir, "app");
        Directory.CreateDirectory(appDir);
        var exe = Path.Combine(appDir, UpdateApply.ManagerExeName);
        File.Copy(Path.Combine(current, UpdateApply.ManagerExeName), exe);
        var pending = Path.Combine(appDir, UpdateApply.PendingManagerName);
        File.Copy(Path.Combine(next, UpdateApply.ManagerExeName), pending);

        // остановка процесса: не падает и ставит новую сборку на место
        var stopped = RunManager(exe, "--version");
        Check.Same(0, stopped.Code, "остановка процесса без падения: " + stopped.Output);
        Check.Same("1.0.1", stopped.Output, "до подмены запускалась прежняя версия");
        Check.True(!File.Exists(pending), ".pending после остановки применён");
        Check.Same(Sha256(Path.Combine(next, UpdateApply.ManagerExeName)), Sha256(exe),
            "на диске exe из новой сборки");
        Check.Same(1, Directory.GetFiles(appDir, UpdateApply.ManagerExeName + ".old-*").Length,
            "прежний exe отложен как уникальный .old-*");

        // следующий запуск — уже новая сборка
        var started = RunManager(exe, "--version");
        Check.Same(0, started.Code, "новая сборка запускается: " + started.Output);
        Check.Same("1.0.2", started.Output, "следующий запуск сообщает новую версию");
    }
    finally { TryDeleteDir(dir); }
}

/// <summary>Корень проекта: по нему ищется Triada.Manager.csproj для проверочных сборок.</summary>
static string RepoRoot()
{
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Triada.Manager", "Triada.Manager.csproj")))
        dir = dir.Parent;
    return dir?.FullName ?? throw new InvalidOperationException("Не найден корень с Triada.Manager.csproj");
}

/// <summary>Собирает отдельную single-file сборку менеджера заданной версии.</summary>
static void PublishManager(string version, string output)
{
    Directory.CreateDirectory(output);
    var psi = new ProcessStartInfo("dotnet")
    {
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false
    };
    foreach (var arg in new[]
             {
                 "publish", Path.Combine(RepoRoot(), "Triada.Manager", "Triada.Manager.csproj"),
                 "-c", "Release", "-r", "win-x64", "--self-contained", "false",
                 "-p:PublishSingleFile=true", "-p:Version=" + version,
                 "-p:DebugType=None", "-p:DebugSymbols=false",
                 "-o", output, "--nologo", "-v", "q"
             })
        psi.ArgumentList.Add(arg);
    using var p = Process.Start(psi)!;
    if (!p.WaitForExit(180_000) || p.ExitCode != 0)
        throw new InvalidOperationException(
            $"Не удалось собрать менеджер {version}: {p.StandardError.ReadToEnd()}{p.StandardOutput.ReadToEnd()}");
}

static (int Code, string Output) RunManager(string exe, string arguments)
{
    var psi = new ProcessStartInfo(exe, arguments)
    {
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
        WorkingDirectory = Path.GetDirectoryName(exe)!
    };
    using var p = Process.Start(psi)!;
    if (!p.WaitForExit(60_000))
    {
        try { p.Kill(true); } catch { }
        throw new InvalidOperationException("Менеджер не завершился за минуту");
    }
    return (p.ExitCode, (p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd()).Trim());
}

static string Sha256(string path)
{
    using var stream = File.OpenRead(path);
    return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream));
}

static void WriteFiles(string root, (string Path, string Text)[] files)
{
    foreach (var (path, text) in files)
    {
        var full = Path.Combine(root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
    }
}

static string TempDir(string name)
{
    var dir = Path.Combine(Path.GetTempPath(), "triada-tests", name, Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    return dir;
}

static void TryDeleteDir(string dir)
{
    try { Directory.Delete(dir, true); } catch { }
}

static void MakeUpdatePackage(string path, string prefix, string[] files, string version = "")
{
    using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
    foreach (var file in files)
    {
        var name = (prefix.Length > 0 ? prefix + "/" : "") + file;
        var entry = zip.CreateEntry(name);
        using var writer = new StreamWriter(entry.Open());
        if (file == "build.json" && version.Length > 0) writer.Write($"{{\"version\":\"{version}\"}}");
        else writer.Write("test");
    }
    if (version.Length > 0 && !files.Contains("build.json"))
    {
        var entry = zip.CreateEntry((prefix.Length > 0 ? prefix + "/" : "") + "build.json");
        using var writer = new StreamWriter(entry.Open());
        writer.Write($"{{\"version\":\"{version}\"}}");
    }
}

// ======================= помощники =======================

static long Owner(SqliteConnection c) => c.Long("SELECT id FROM users WHERE role='owner' ORDER BY id LIMIT 1");

static string Stamp(DateTime at) => at.ToString("yyyy-MM-dd HH:mm:ss");

static long AddUser(SqliteConnection c, string role, string name, bool active = true)
    => c.Insert("users", new Dictionary<string, object?>
    {
        ["role"] = role, ["full_name"] = name,
        ["login"] = "test_" + Guid.NewGuid().ToString("N")[..10],
        ["password_hash"] = "x", ["password_salt"] = "y",
        ["active"] = active ? 1 : 0, ["created_at"] = Db.Now()
    });

static string AddSession(SqliteConnection c, long userId, string ip,
    DateTime? seen = null, DateTime? expires = null, string userAgent = "")
{
    var token = "tok_" + Guid.NewGuid().ToString("N");
    c.Insert("sessions", new Dictionary<string, object?>
    {
        ["token"] = token,
        ["user_id"] = userId,
        ["created_at"] = Db.Now(),
        ["expires_at"] = Stamp(expires ?? DateTime.Now.AddDays(1)),
        ["user_agent"] = userAgent, ["ip"] = ip,
        ["last_seen_at"] = Stamp(seen ?? DateTime.Now)
    });
    return token;
}

static long AddStudent(SqliteConnection c, string name)
{
    var login = "test_" + Guid.NewGuid().ToString("N")[..10];
    var id = c.Insert("users", new Dictionary<string, object?>
    {
        ["role"] = "student", ["full_name"] = name, ["login"] = login,
        ["password_hash"] = "x", ["password_salt"] = "y", ["active"] = 1, ["created_at"] = Db.Now()
    });
    c.Insert("students", new Dictionary<string, object?> { ["user_id"] = id, ["status"] = "active" });
    return id;
}

static long AddTariff(SqliteConnection c, string name, double price, int lessons, int days)
    => c.Insert("tariffs", new Dictionary<string, object?>
    {
        ["name"] = name, ["kind"] = "lessons", ["price"] = price,
        ["lessons_count"] = lessons, ["duration_days"] = days, ["active"] = 1
    });

static long AddGroup(SqliteConnection c, string name)
    => c.Insert("groups", new Dictionary<string, object?>
    {
        ["name"] = name, ["capacity"] = 15, ["active"] = 1
    });

static void Enroll(SqliteConnection c, long student, long group)
    => c.Insert("enrollments", new Dictionary<string, object?>
    {
        ["student_id"] = student, ["group_id"] = group,
        ["started_on"] = Db.Today(), ["active"] = 1
    });

static void AddSubscription(SqliteConnection c, long student, long tariff, long? group,
    DateTime starts, DateTime ends, double price, double paid, string status)
    => c.Insert("subscriptions", new Dictionary<string, object?>
    {
        ["student_id"] = student, ["tariff_id"] = tariff, ["group_id"] = group,
        ["purchased_on"] = Db.Today(), ["starts_on"] = starts.ToString("yyyy-MM-dd"),
        ["ends_on"] = ends.ToString("yyyy-MM-dd"), ["lessons_total"] = 8, ["lessons_left"] = 4,
        ["base_price"] = price, ["price"] = price, ["amount_paid"] = paid,
        ["status"] = status, ["created_at"] = Db.Now()
    });

static Dictionary<string, object?> Row(SqliteConnection c, long subscriptionId)
    => c.Row("SELECT * FROM subscriptions WHERE id=@id", ("@id", subscriptionId))
       ?? throw new InvalidOperationException("Абонемент не найден: " + subscriptionId);

static Dictionary<string, JsonElement> Body(string json)
{
    using var doc = JsonDocument.Parse(json);
    return doc.RootElement.EnumerateObject()
        .ToDictionary(p => p.Name, p => p.Value.Clone(), StringComparer.OrdinalIgnoreCase);
}

/* Квитанция старого service worker приходит без device: показ можно отнести
   к устройству только тогда, когда оно одно. */
static void PushReceiptLegacyDevice()
{
    using var t = new TestDb();
    var c = t.Connection;
    const long user = 9001;
    c.Exec("INSERT INTO users(id,role,full_name,login,password_hash,password_salt,created_at) " +
           "VALUES(@id,'owner','Тест','legacy-receipt','x','y','2026-01-01 00:00:00')", ("@id", user));
    c.Exec("INSERT INTO notifications(id,user_id,kind,title,created_at) VALUES(101,@u,'info','Одно устройство','2026-01-01 00:00:00')", ("@u", user));
    c.Exec("INSERT INTO notifications(id,user_id,kind,title,created_at) VALUES(102,@u,'info','Два устройства','2026-01-01 00:00:00')", ("@u", user));
    foreach (var (n, sub) in new (long, long)[] { (101, 10), (102, 10), (102, 11) })
    {
        c.Exec("INSERT INTO push_deliveries(notification_id,subscription_id,user_id,created_at) " +
               "VALUES(@n,@s,@u,'2026-01-01 00:00:00')", ("@n", n), ("@s", sub), ("@u", user));
    }

    Check.Same(10, PushNotifications.ReceiptDevice(c, user, new long[] { 101 }, 0),
        "одно устройство: показ относится к нему");
    Check.Same(0, PushNotifications.ReceiptDevice(c, user, new long[] { 102 }, 0),
        "два устройства без device: показ не отмечается нигде");
    Check.Same(11, PushNotifications.ReceiptDevice(c, user, new long[] { 102 }, 11),
        "явный device остаётся как пришёл");
    Check.Same(0, PushNotifications.ReceiptDevice(c, user, new long[] { 999 }, 0),
        "нет доставок: устройство неизвестно");
}

static void PushSubscriptionsAndVapidKeys()
{
    using var t = new TestDb();
    var c = t.Connection;

    var key = PushNotifications.PublicKey(c);
    Check.True(PushNotifications.IsVapidPublicKey(key), "ключ VAPID — точка P-256 в base64url: " + key);
    Check.Same(key, PushNotifications.PublicKey(c), "ключ VAPID не меняется между запросами");

    // настоящая пара ключей устройства: сервер шифрует payload на её публичную часть
    using var device = System.Security.Cryptography.ECDiffieHellman.Create(
        System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
    var parameters = device.ExportParameters(false);
    var publicKey = new byte[65];
    publicKey[0] = 0x04;
    parameters.Q.X!.CopyTo(publicKey, 1);
    parameters.Q.Y!.CopyTo(publicKey, 33);
    var p256dh = PushNotifications.Base64Url(publicKey);
    var auth = PushNotifications.Base64Url(new byte[16]);
    const string endpoint = "https://fcm.googleapis.com/wp/test-endpoint";

    Check.True(PushNotifications.Subscribe(c, 1, endpoint, p256dh, auth, "ua", out var error),
        "подписка сохранена: " + error);
    Check.Same(1, PushNotifications.DeviceCount(c, 1), "одно устройство у пользователя");
    Check.True(PushNotifications.Subscribe(c, 1, endpoint, p256dh, auth, "ua2", out _),
        "повторная подписка обновляет запись");
    Check.Same(1, PushNotifications.DeviceCount(c, 1), "повторная подписка не дублируется");

    Check.True(!PushNotifications.Subscribe(c, 1, "http://fcm.googleapis.com/wp/x", p256dh, auth, "", out _),
        "http-адрес подписки отклоняется");
    Check.True(!PushNotifications.Subscribe(c, 1, "https://127.0.0.1/push", p256dh, auth, "", out _),
        "локальный адрес подписки отклоняется");
    Check.True(!PushNotifications.Subscribe(c, 1, "https://fcm.googleapis.com:8443/wp/x", p256dh, auth, "", out _),
        "адрес подписки не на 443 отклоняется");
    Check.True(PushNotifications.EndpointError("https://fcm.googleapis.com/wp/x") == null,
        "адрес службы проходит формальную проверку");
    Check.True(!PushNotifications.IsPublicAddress(IPAddress.Parse("127.0.0.1")) &&
               !PushNotifications.IsPublicAddress(IPAddress.Parse("192.168.0.10")) &&
               !PushNotifications.IsPublicAddress(IPAddress.Parse("172.20.0.1")) &&
               !PushNotifications.IsPublicAddress(IPAddress.Parse("100.64.0.1")) &&
               !PushNotifications.IsPublicAddress(IPAddress.Parse("169.254.1.1")) &&
               !PushNotifications.IsPublicAddress(IPAddress.Parse("::1")) &&
               !PushNotifications.IsPublicAddress(IPAddress.Parse("fd00::1")),
        "локальные и частные адреса не считаются публичными");
    Check.True(PushNotifications.IsPublicAddress(IPAddress.Parse("8.8.8.8")),
        "адрес push-службы считается публичным");
    Check.True(!PushNotifications.Subscribe(c, 1, "https://fcm.googleapis.com/wp/x", "bad", auth, "", out _),
        "битые ключи подписки отклоняются");
    Check.True(PushNotifications.EndpointErrorAsync("https://127.0.0.1/push", default)
            .GetAwaiter().GetResult() != null,
        "резолв адреса подписки отклоняет локальный хост");

    // устройство вошло под другим аккаунтом — подписка переходит к нему
    Check.True(PushNotifications.Subscribe(c, 2, endpoint, p256dh, auth, "", out _),
        "устройство переподключено к другому пользователю");
    Check.Same(0, PushNotifications.DeviceCount(c, 1), "у прежнего пользователя подписки нет");
    Check.Same(1, PushNotifications.DeviceCount(c, 2), "у нового пользователя одна подписка");

    // квитанция держится на payload: у обычного уведомления свой id,
    // у сводки — список id пачки и id своего устройства
    var payload = PushNotifications.Payload(7, "alert", "Резервная копия", "Не создана", "#/ops", 34);
    Check.True(payload.Contains("#/ops") && payload.Contains("triada-7"), "payload для сервис-воркера: " + payload);
    using (var doc = JsonDocument.Parse(payload))
    {
        var root = doc.RootElement;
        Check.Same(7, root.GetProperty("id").GetInt64(), "payload уведомления: свой id");
        Check.Same(34, root.GetProperty("device").GetInt64(), "payload уведомления: своё устройство");
        var ids = root.GetProperty("ids").EnumerateArray().Select(x => x.GetInt64()).ToList();
        Check.Same("7", string.Join(",", ids), "payload уведомления: один id в списке");
    }

    var digest = PushNotifications.DigestPayload(3, new[] { "Раз", "Два", "Три" }, 34,
        new long[] { 11, 12, 13 });
    using (var doc = JsonDocument.Parse(digest))
    {
        var root = doc.RootElement;
        Check.Same(0, root.GetProperty("id").GetInt64(), "сводка: id=0, плашка общая");
        Check.Same(34, root.GetProperty("device").GetInt64(), "сводка: своё устройство");
        var ids = root.GetProperty("ids").EnumerateArray().Select(x => x.GetInt64()).ToList();
        Check.Same("11,12,13", string.Join(",", ids), "сводка: все уведомления пачки в ids");
        Check.Same("triada-digest", root.GetProperty("tag").GetString(), "сводка: свой тег");
    }

    // VAPID: подпись ES256 действительно проверяется публичным ключом
    var keys = PushNotifications.EnsureKeys(c);
    var token = PushNotifications.CreateVapidToken(keys, new Uri(endpoint));
    var parts = token.Split('.');
    Check.Same(3, parts.Length, "VAPID-токен состоит из трёх частей");
    var claims = Encoding.UTF8.GetString(PushNotifications.FromBase64Url(parts[1]));
    Check.True(claims.Contains("\"aud\":\"https://fcm.googleapis.com\""), "aud — origin push-сервиса: " + claims);
    var vapidPublic = PushNotifications.FromBase64Url(keys.PublicKey);
    using (var verify = ECDsa.Create(new ECParameters
    {
        Curve = ECCurve.NamedCurves.nistP256,
        Q = new ECPoint { X = vapidPublic[1..33], Y = vapidPublic[33..65] }
    }))
    {
        Check.True(verify.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]),
                PushNotifications.FromBase64Url(parts[2]), HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation),
            "подпись VAPID проверяется публичным ключом");
    }

    var plainBytes = Encoding.UTF8.GetBytes("проверка push");
    var encrypted = PushNotifications.EncryptPayload(p256dh, auth, plainBytes);
    // 16 salt + 4 размер записи + 1 длина ключа + 65 ключ + (текст + 1) + 16 тег
    Check.Same(16 + 4 + 1 + 65 + (plainBytes.Length + 1) + 16, encrypted.Length,
        "payload шифруется по aes128gcm");

    // расшифровываем ключом устройства — проверяем раскладку заголовка и вывод ключей
    var salt = encrypted[..16];
    var idLength = encrypted[20];
    var asPublic = encrypted[21..(21 + idLength)];
    var cipherText = encrypted[(21 + idLength)..^16];
    var tag = encrypted[^16..];
    var p256dhBytes = PushNotifications.FromBase64Url(p256dh);
    using (var asKey = ECDiffieHellman.Create(new ECParameters
    {
        Curve = ECCurve.NamedCurves.nistP256,
        Q = new ECPoint { X = asPublic[1..33], Y = asPublic[33..65] }
    }))
    {
        // сырой секрет ECDH, без хеширования KDF (DeriveKeyMaterial вернул бы SHA-256)
        var shared = device.DeriveRawSecretAgreement(asKey.PublicKey);
        var authBytes = PushNotifications.FromBase64Url(auth);
        var prk = HKDF.Extract(HashAlgorithmName.SHA256, shared, authBytes);
        var keyInfoBytes = Encoding.UTF8.GetBytes("WebPush: info\0")
            .Concat(p256dhBytes).Concat(asPublic).ToArray();
        var ikm = HKDF.Expand(HashAlgorithmName.SHA256, prk, 32, keyInfoBytes);
        var prk2 = HKDF.Extract(HashAlgorithmName.SHA256, ikm, salt);
        var cek = HKDF.Expand(HashAlgorithmName.SHA256, prk2, 16,
            Encoding.UTF8.GetBytes("Content-Encoding: aes128gcm\0"));
        var nonce = HKDF.Expand(HashAlgorithmName.SHA256, prk2, 12,
            Encoding.UTF8.GetBytes("Content-Encoding: nonce\0"));
        var record = new byte[cipherText.Length];
        using (var aes = new AesGcm(cek, 16)) aes.Decrypt(nonce, cipherText, tag, record);
        Check.Same("проверка push", Encoding.UTF8.GetString(record[..^1]),
            "payload расшифровывается ключом устройства");
        Check.Same(0x02, record[^1], "последний байт записи — 0x02");
    }
}

static void UnreadNotificationsPerProfile()
{
    using var t = new TestDb();
    var a = AddUser(t.Connection, "trainer", "Профиль А");
    var b = AddUser(t.Connection, "trainer", "Профиль Б");
    long Add(long user, bool read = false) => t.Connection.Insert("notifications", new Dictionary<string, object?>
    {
        ["user_id"] = user, ["title"] = "Тест", ["body"] = "",
        ["created_at"] = Db.Now(), ["read_at"] = read ? Db.Now() : ""
    });
    Add(a); Add(a); Add(a, read: true);
    var bUnread = Add(b);

    Check.Same(2, OpsApi.UnreadNotifications(t.Connection, a), "непрочитанные профиля А");
    Check.Same(1, OpsApi.UnreadNotifications(t.Connection, b), "непрочитанные профиля Б");

    t.Connection.Exec("UPDATE notifications SET read_at=@n WHERE id=@id",
        ("@n", Db.Now()), ("@id", bUnread));
    Check.Same(0, OpsApi.UnreadNotifications(t.Connection, b), "после прочтения у профиля Б");
    Check.Same(2, OpsApi.UnreadNotifications(t.Connection, a), "у профиля А счётчик не меняется");
}

static void NoticeQuietWindowBounds()
{
    var night = PushWorker.InQuietWindow(22, 8, new DateTime(2026, 5, 10, 23, 30, 0));
    Check.True(night.Active, "23:30 попадает в окно 22–8");
    Check.Same("2026-05-11 08:00:00", night.Until, "окно кончается утром следующего дня");
    Check.True(!PushWorker.InQuietWindow(22, 8, new DateTime(2026, 5, 10, 12, 0, 0)).Active,
        "днём окно не действует");
    Check.True(PushWorker.InQuietWindow(22, 8, new DateTime(2026, 5, 10, 3, 0, 0)).Active,
        "после полуночи окно ещё открыто");
    var day = PushWorker.InQuietWindow(9, 10, new DateTime(2026, 5, 10, 9, 59, 0));
    Check.True(day.Active && day.Until == "2026-05-10 10:00:00", "дневное окно закрывается в 10:00");
    Check.True(!PushWorker.InQuietWindow(9, 10, new DateTime(2026, 5, 10, 10, 0, 0)).Active,
        "ровно в 10:00 сообщения уже не держатся");
    Check.True(!PushWorker.InQuietWindow(8, 8, new DateTime(2026, 5, 10, 8, 30, 0)).Active,
        "одинаковые часы выключают окно");
}

static void NoticePruneOldData()
{
    using var t = new TestDb();
    var c = t.Connection;
    var user = AddUser(c, "student", "Ученик Старый");
    var fresh = AddUser(c, "student", "Ученик Свежий");
    string Ago(int days) => DateTime.Now.AddDays(-days).ToString("yyyy-MM-dd HH:mm:ss");

    var oldNotice = c.Insert("notifications", new Dictionary<string, object?>
    {
        ["user_id"] = user, ["kind"] = "info", ["title"] = "старое", ["body"] = "",
        ["link"] = "", ["dedupe_key"] = "old", ["created_at"] = Ago(200), ["read_at"] = Ago(200)
    });
    var newNotice = c.Insert("notifications", new Dictionary<string, object?>
    {
        ["user_id"] = fresh, ["kind"] = "info", ["title"] = "свежее", ["body"] = "",
        ["link"] = "", ["dedupe_key"] = "new", ["created_at"] = Ago(1), ["read_at"] = Ago(1)
    });
    var oldDevice = c.Insert("push_subscriptions", new Dictionary<string, object?>
    {
        ["user_id"] = user, ["endpoint"] = "https://old.example/1", ["p256dh"] = "k",
        ["auth"] = "a", ["user_agent"] = "", ["created_at"] = Ago(300), ["last_ok"] = Ago(300)
    });
    var freshDevice = c.Insert("push_subscriptions", new Dictionary<string, object?>
    {
        ["user_id"] = fresh, ["endpoint"] = "https://new.example/1", ["p256dh"] = "k",
        ["auth"] = "a", ["user_agent"] = "", ["created_at"] = Ago(1), ["last_ok"] = Ago(1)
    });
    foreach (var (notice, device) in new[] { (oldNotice, oldDevice), (newNotice, freshDevice) })
        c.Insert("push_deliveries", new Dictionary<string, object?>
        {
            ["notification_id"] = notice, ["subscription_id"] = device, ["user_id"] = user,
            ["status"] = "sent", ["attempts"] = 1, ["code"] = 200, ["error"] = "",
            ["next_at"] = "", ["created_at"] = notice == oldNotice ? Ago(200) : Ago(1),
            ["updated_at"] = Ago(1)
        });

    PushWorker.Prune(c);
    Check.Same(0L, c.Long("SELECT COUNT(*) FROM notifications WHERE id=@i", ("@i", oldNotice)),
        "прочитанное старое уведомление удалено");
    Check.Same(1L, c.Long("SELECT COUNT(*) FROM notifications WHERE id=@i", ("@i", newNotice)),
        "свежее уведомление осталось");
    Check.Same(0L, c.Long("SELECT COUNT(*) FROM push_subscriptions WHERE id=@i", ("@i", oldDevice)),
        "устройство без push полгода удалено");
    Check.Same(1L, c.Long("SELECT COUNT(*) FROM push_subscriptions WHERE id=@i", ("@i", freshDevice)),
        "рабочее устройство осталось");
    Check.Same(0L, c.Long("SELECT COUNT(*) FROM push_deliveries WHERE created_at<@d", ("@d", Ago(100))),
        "старые доставки удалены");
}

static void DeveloperMoneyMasking()
{
    var dev = new CurrentUser(1, "developer", "Разработчик", "dev", "", "",
        1, "developer", false, new Dictionary<string, bool>());
    var row = new Dictionary<string, object?>
    {
        ["debt"] = 1250.0,
        ["active_subscription"] = new Dictionary<string, object?> { ["price"] = 800.0, ["name"] = "Абонемент" }
    };
    Api.MaskFor(dev, row);
    Check.True(row["debt"] is string, "долг скрыт от разработчика");
    var sub = (Dictionary<string, object?>)row["active_subscription"]!;
    Check.True(sub["price"] is string, "цена внутри абонемента тоже скрыта");
    Check.Same("Абонемент", sub["name"], "название абонемента осталось видно");

    Check.True(Api.FinanceHidden(dev), "без права dev.finance цифры закрыты");
}

static void NotificationAudience()
{
    using var t = new TestDb();
    var owner = Owner(t.Connection);
    if (owner == 0) owner = AddUser(t.Connection, "owner", "Владелец");
    var admin = AddUser(t.Connection, "admin", "Администратор");
    // аккаунт разработчика создаётся при инициализации базы — берём его
    var dev = t.Connection.Long("SELECT id FROM users WHERE role='developer' ORDER BY id LIMIT 1");
    if (dev == 0) dev = AddUser(t.Connection, "developer", "Разработчик");
    var trainer = AddUser(t.Connection, "trainer", "Преподаватель");

    // неотмеченное занятие: владелец и администраторы видят все занятия,
    // преподаватель получает только своё — его добавляет ReminderWorker
    Notify.Send(t.Connection, "attendance", new[] { "owner", "admin" }, "warning",
        "Не отмечены посещения", "тест", "#/calendar", "att");
    Notify.Monitoring(t.Connection, "alert", "Мало места на диске", "тест", "#/ops", "disk");
    Notify.Staff(t.Connection, "info", "Общее уведомление", "тест", "", "staff");

    List<long> Recipients(string pattern) => t.Connection.Rows(
            "SELECT user_id FROM notifications WHERE dedupe_key LIKE @k", ("@k", pattern))
        .Select(r => Convert.ToInt64(r["user_id"])).Distinct().OrderBy(x => x).ToList();

    long Active(string role) => t.Connection.Long(
        "SELECT COUNT(*) FROM users WHERE role=@r AND active=1", ("@r", role));

    var attendance = Recipients("att%");
    Check.Same((int)(Active("owner") + Active("admin")), attendance.Count, "о посещениях — владельцу и администраторам");
    Check.True(attendance.Contains(owner) && attendance.Contains(admin), "посещения получили владелец и администратор");
    Check.True(!attendance.Contains(dev), "посещения не уходят разработчику");
    Check.True(Notify.RolesFor(t.Connection, "attendance").Contains("trainer"), "преподаватель входит в событие посещений");

    var monitoring = Recipients("disk%");
    Check.Same((int)(Active("owner") + Active("developer")), monitoring.Count, "мониторинг — владельцу и разработчику");
    Check.True(monitoring.Contains(owner) && monitoring.Contains(dev), "мониторинг получили владелец и разработчик");
    Check.True(!monitoring.Contains(admin), "мониторинг администратору не уходит");

    var staff = Recipients("staff%");
    Check.Same((int)(Active("owner") + Active("admin")), staff.Count, "общие — владельцу и администраторам");
    Check.True(staff.Contains(owner) && staff.Contains(admin), "общие получили владелец и администратор");
    Check.True(!staff.Contains(trainer) && !staff.Contains(dev), "общие не уходят преподавателю и разработчику");

    // тестовое сообщение конкретному пользователю попадает в его уведомления
    Notify.Add(t.Connection, trainer, "test", "Тестовое сообщение", "проверка", "#/ops");
    Check.Same(1L, t.Connection.Long(
            "SELECT COUNT(*) FROM notifications WHERE user_id=@u AND kind='test'", ("@u", trainer)),
        "тестовое сообщение — выбранному пользователю");
}

static void LessonCancellationNotice()
{
    using var t = new TestDb();
    var student = AddUser(t.Connection, "student", "Ученик Отменённый");
    var parent = AddUser(t.Connection, "parent", "Родитель Ученика");
    t.Connection.Insert("parent_links", new Dictionary<string, object?>
    {
        ["parent_id"] = parent, ["student_id"] = student, ["relation"] = "мама"
    });
    var group = AddGroup(t.Connection, "Breaking · отмена");
    Enroll(t.Connection, student, group);
    var startsAt = DateTime.Today.AddDays(1).ToString("yyyy-MM-dd") + "T18:00";
    var lesson = t.Connection.Insert("lessons", new Dictionary<string, object?>
    {
        ["group_id"] = group, ["starts_at"] = startsAt, ["duration_min"] = 60,
        ["status"] = "cancelled", ["created_at"] = Db.Now()
    });

    Notify.LessonCancelled(t.Connection, lesson);
    var recipients = t.Connection.Rows("SELECT user_id FROM notifications WHERE dedupe_key LIKE @k",
            ("@k", $"lesson-cancelled:{lesson}%"))
        .Select(r => Convert.ToInt64(r["user_id"])).ToList();
    Check.Same(2, recipients.Count, "об отмене занятия — ученику и родителю");
    Check.True(recipients.Contains(student) && recipients.Contains(parent), "ученик и родитель получили сообщение");
    Check.True(t.Connection.Long("""
            SELECT COUNT(*) FROM notifications
            WHERE user_id=@u AND link='#/notifications' AND body LIKE '%18:00%' AND title='Занятие отменено'
            """, ("@u", student)) == 1,
        "в сообщении время занятия и ссылка в личные уведомления");

    Notify.LessonCancelled(t.Connection, lesson);
    Check.Same(2L, t.Connection.Long("SELECT COUNT(*) FROM notifications WHERE dedupe_key LIKE @k",
            ("@k", $"lesson-cancelled:{lesson}%")),
        "повторная отмена не дублирует сообщение");
}

static void CalendarSubscription()
{
    using var t = new TestDb();
    var c = t.Connection;
    var student = AddUser(c, "student", "Ученик Календарь");
    var other = AddUser(c, "student", "Другой Ученик");
    var parent = AddUser(c, "parent", "Родитель Календаря");
    var trainer = AddUser(c, "trainer", "Тренер Календаря");
    c.Insert("parent_links", new Dictionary<string, object?>
    {
        ["parent_id"] = parent, ["student_id"] = student, ["relation"] = "мама"
    });
    var group = AddGroup(c, "Hip-Hop, зал 1");
    var strangerGroup = AddGroup(c, "Барабаны");
    Enroll(c, student, group);
    Enroll(c, other, strangerGroup);
    var day = DateTime.Today.AddDays(1).ToString("yyyy-MM-dd");
    c.Insert("lessons", new Dictionary<string, object?>
    {
        ["group_id"] = group, ["trainer_id"] = trainer, ["starts_at"] = day + "T18:00",
        ["duration_min"] = 90, ["topic"] = "Связка; финал", ["status"] = "planned",
        ["created_at"] = Db.Now()
    });
    c.Insert("lessons", new Dictionary<string, object?>
    {
        ["group_id"] = group, ["trainer_id"] = trainer, ["starts_at"] = day + "T20:00",
        ["duration_min"] = 60, ["status"] = "cancelled", ["notice"] = "Праздник, зал закрыт",
        ["created_at"] = Db.Now()
    });
    c.Insert("lessons", new Dictionary<string, object?>
    {
        ["group_id"] = strangerGroup, ["starts_at"] = day + "T10:00",
        ["duration_min"] = 60, ["status"] = "planned", ["created_at"] = Db.Now()
    });

    var token = CalendarApi.EnsureToken(c, student);
    Check.Same(token, CalendarApi.EnsureToken(c, student), "повторный запрос отдаёт ту же ссылку");
    Check.True(token.Length >= 32, "токен ссылки длинный и случайный");

    var studentIcs = CalendarApi.BuildIcs(c, student, "student");
    Check.True(studentIcs.StartsWith("BEGIN:VCALENDAR\r\n"), "файл начинается с календаря iCal");
    Check.True(studentIcs.Contains("DTSTART:" + day.Replace("-", "") + "T180000"), "время занятия в iCal");
    Check.True(studentIcs.Contains("DTEND:" + day.Replace("-", "") + "T193000"), "время окончания с учётом длительности");
    Check.True(studentIcs.Contains("STATUS:CANCELLED"), "отменённое занятие помечено отменённым");
    Check.True(studentIcs.Contains("Связка\\; финал"), "точка с запятой экранируется");
    Check.True(studentIcs.Contains("Праздник\\, зал закрыт"), "запятая экранируется");
    Check.True(!studentIcs.Contains("Барабаны"), "чужая группа не попадает в календарь ученика");
    foreach (var line in studentIcs.Split("\r\n"))
        Check.True(Encoding.UTF8.GetByteCount(line) <= 75, "строка iCal не длиннее 75 байт");

    var parentIcs = CalendarApi.BuildIcs(c, parent, "parent");
    Check.True(parentIcs.Contains("Hip-Hop"), "родитель видит занятия ребёнка");
    Check.True(!parentIcs.Contains("Барабаны"), "родитель не видит чужие группы");
    var trainerIcs = CalendarApi.BuildIcs(c, trainer, "trainer");
    Check.True(trainerIcs.Contains("Hip-Hop"), "тренер видит свои занятия");
    var otherIcs = CalendarApi.BuildIcs(c, other, "student");
    Check.True(otherIcs.Contains("Барабаны") && !otherIcs.Contains("Hip-Hop"), "другой ученик видит только свою группу");
}

static void TrainerAbsenceBlocksLesson()
{
    using var t = new TestDb();
    var c = t.Connection;
    var trainer = AddUser(c, "trainer", "Тренер Отпуск");
    var group = AddGroup(c, "Группа Отпуск");
    var day = DateTime.Today.AddDays(5);
    var from = day.ToString("yyyy-MM-dd");
    var to = day.AddDays(3).ToString("yyyy-MM-dd");
    c.Insert("trainer_absences", new Dictionary<string, object?>
    {
        ["trainer_id"] = trainer, ["from_on"] = from, ["to_on"] = to,
        ["kind"] = "vacation", ["note"] = "", ["created_at"] = Db.Now()
    });
    var msg = AbsenceApi.Conflict(c, from + "T18:00", new[] { trainer });
    Check.True(msg is not null && msg.Contains("в отпуске") && msg.Contains("замену"),
        "предупреждение про отпуск и замену");
    Check.True(AbsenceApi.Conflict(c, day.AddDays(-1).ToString("yyyy-MM-dd") + "T18:00", new[] { trainer }) is null,
        "до отпуска преподаватель доступен");
    Check.True(AbsenceApi.Conflict(c, day.AddDays(4).ToString("yyyy-MM-dd") + "T18:00", new[] { trainer }) is null,
        "после отпуска преподаватель доступен");
    var vacation = OpsApi.LessonConflict(c, from + "T18:00", 60, trainer.ToString(), group, null);
    Check.True(vacation is not null && vacation.Contains("отпуске"), "создание занятия предупреждает об отпуске");
    c.Exec("UPDATE trainer_absences SET kind='sick' WHERE trainer_id=@t", ("@t", trainer));
    var sick = OpsApi.LessonConflict(c, from + "T18:00", 60, trainer.ToString(), group, null);
    Check.True(sick is not null && sick.Contains("больничном"), "больничный тоже предупреждает");
}

static void PaymentPromiseReminders()
{
    using var t = new TestDb();
    var c = t.Connection;
    var owner = Owner(c);
    if (owner == 0) owner = AddUser(c, "owner", "Владелец");
    var student = AddStudent(c, "Ученик Обещал Оплату");
    var other = AddStudent(c, "Ученик Без Обещания");
    var parent = AddUser(c, "parent", "Родитель Обещал");
    c.Insert("parent_links", new Dictionary<string, object?>
    {
        ["parent_id"] = parent, ["student_id"] = student, ["relation"] = "мама"
    });
    var tariff = AddTariff(c, "8 занятий", 4400, 8, 30);
    var today = DateTime.Today;
    AddSubscription(c, student, tariff, null, today.AddDays(-5), today.AddDays(25), 4400, 0, "active");
    AddSubscription(c, other, tariff, null, today.AddDays(-5), today.AddDays(25), 9000, 0, "active");
    var todayText = today.ToString("yyyy-MM-dd");
    c.Exec("UPDATE students SET payment_promise_on=@d WHERE user_id=@s", ("@d", todayText), ("@s", student));

    var debts = DashboardApi.Debtors(c);
    var mine = debts.First(r => Convert.ToInt64(r["id"]) == student);
    Check.Same(todayText, mine["promise_on"], "должник показывает обещанную дату");
    Check.Same(student, Convert.ToInt64(debts[0]["id"]), "должники с обещанной датой идут первыми");

    new ReminderWorker(t.Db, NullLogger<ReminderWorker>.Instance).Run();
    Check.Same(1L, c.Long("SELECT COUNT(*) FROM notifications WHERE user_id=@u AND title='Сегодня день оплаты'",
            ("@u", parent)), "в день обещанной оплаты напоминание уходит родителю");

    var yesterday = today.AddDays(-1).ToString("yyyy-MM-dd");
    c.Exec("UPDATE students SET payment_promise_on=@d WHERE user_id=@s", ("@d", yesterday), ("@s", student));
    new ReminderWorker(t.Db, NullLogger<ReminderWorker>.Instance).Run();
    Check.Same(1L, c.Long("""
            SELECT COUNT(*) FROM notifications
            WHERE user_id=@u AND title='Обещанная оплата не поступила' AND dedupe_key LIKE 'promise-overdue:%'
            """, ("@u", owner)), "после срока владелец получает уведомление");
}

static void TrialFollowUpAutomation()
{
    using var t = new TestDb();
    var c = t.Connection;
    var owner = Owner(c);
    if (owner == 0) owner = AddUser(c, "owner", "Владелец");
    var old = DateTime.Now.AddDays(-3).ToString("yyyy-MM-dd HH:mm:ss");
    var day = DateTime.Today.AddDays(-3).ToString("yyyy-MM-dd") + "T18:00";
    var trial = c.Insert("trials", new Dictionary<string, object?>
    {
        ["name"] = "Пробник Иванов", ["phone"] = "+79990000001", ["scheduled_at"] = day,
        ["status"] = "attended", ["created_at"] = old, ["updated_at"] = old
    });
    new ReminderWorker(t.Db, NullLogger<ReminderWorker>.Instance).Run();
    Check.Same(1L, c.Long("SELECT COUNT(*) FROM notifications WHERE user_id=@u AND dedupe_key=@k",
            ("@u", owner), ("@k", $"trial-unsold:{trial}:{owner}")),
        "через 2 дня владелец получает напоминание о пробном без абонемента");

    var student = AddStudent(c, "Ученик После Пробного");
    var tariff = AddTariff(c, "8 занятий · пробный", 4400, 8, 30);
    var today = DateTime.Today;
    AddSubscription(c, student, tariff, null, today, today.AddDays(30), 4400, 4400, "active");
    var buyer = c.Insert("trials", new Dictionary<string, object?>
    {
        ["name"] = "Купивший Абонемент", ["phone"] = "+79990000002", ["scheduled_at"] = day,
        ["status"] = "attended", ["student_id"] = student, ["created_at"] = old, ["updated_at"] = old
    });
    new ReminderWorker(t.Db, NullLogger<ReminderWorker>.Instance).Run();
    Check.Same("converted", Convert.ToString(c.Scalar("SELECT status FROM trials WHERE id=@id", ("@id", buyer))),
        "пробное с действующим абонементом становится «Купил»");
    Check.Same(0L, c.Long("SELECT COUNT(*) FROM notifications WHERE dedupe_key LIKE @k",
            ("@k", $"trial-unsold:{buyer}:%")), "по купившему напоминание не приходит");
}

static void MachineStatsSnapshot()
{
    var first = MachineStats.Read();
    Check.True(first.UptimeSeconds > 0, "время с включения ПК больше нуля");
    if (!OperatingSystem.IsWindows()) return;
    Check.True(first.MemoryTotalBytes > 512L * 1024 * 1024, "общий объём памяти определён");
    Check.True(first.MemoryFreeBytes > 0 && first.MemoryFreeBytes <= first.MemoryTotalBytes,
        "свободная память в пределах общей");
    Check.True(first.MemoryLoadPercent is >= 0 and <= 100, "процент занятой памяти в диапазоне 0–100");
    Thread.Sleep(300);
    var second = MachineStats.Read();
    Check.True(second.CpuPercent is >= 0 and <= 100, "загрузка ЦП машины в диапазоне 0–100");
    Check.True(second.UptimeSeconds >= first.UptimeSeconds, "время работы ПК не уменьшается");
}

// ======================= сервер обновлений =======================

static void SubscriptionGroupAndActiveChecks()
{
    using var t = new TestDb();
    var c = t.Connection;
    var owner = Owner(c);
    if (owner == 0) owner = AddUser(c, "owner", "Владелец");
    var student = AddStudent(c, "Ученик Проверка Абонемента");
    var direction = c.Insert("directions", new Dictionary<string, object?>
    {
        ["name"] = "Breaking проверка", ["color"] = "#FF4B2B", ["active"] = 1
    });
    var group = c.Insert("groups", new Dictionary<string, object?>
    {
        ["name"] = "Группа Своя", ["direction_id"] = direction, ["capacity"] = 15, ["active"] = 1
    });
    var otherGroup = c.Insert("groups", new Dictionary<string, object?>
    {
        ["name"] = "Группа Чужая", ["direction_id"] = direction, ["capacity"] = 15, ["active"] = 1
    });
    var closedGroup = c.Insert("groups", new Dictionary<string, object?>
    {
        ["name"] = "Группа Закрыта", ["direction_id"] = direction, ["capacity"] = 15, ["active"] = 0
    });
    var tariff = AddTariff(c, "8 занятий · проверка", 4400, 8, 30);
    c.Exec("INSERT INTO group_tariffs(group_id,tariff_id) VALUES(@g,@t)", ("@g", group), ("@t", tariff));
    Enroll(c, student, group);
    Enroll(c, student, closedGroup);
    var today = DateTime.Today;
    var starts = today.ToString("yyyy-MM-dd");
    var ends = today.AddDays(30).ToString("yyyy-MM-dd");

    var id = FinanceApi.CreateSubscription(c, owner, student, Body($$"""
        { "tariff_id": {{tariff}}, "group_id": {{group}}, "starts_on": "{{starts}}", "ends_on": "{{ends}}" }
        """));
    Check.True(id > 0, "абонемент по своей группе создан");

    var overlap = Check.Throws<ApiException>(() => FinanceApi.CreateSubscription(c, owner, student, Body($$"""
        { "tariff_id": {{tariff}}, "group_id": {{group}}, "starts_on": "{{starts}}", "ends_on": "{{ends}}" }
        """)), "второй активный на ту же группу и даты не создаётся");
    Check.True(overlap.Message.Contains("уже есть действующий абонемент"),
        "понятное сообщение про активный абонемент: " + overlap.Message);

    var noGroup = Check.Throws<ApiException>(() => FinanceApi.CreateSubscription(c, owner, student, Body($$"""
        { "tariff_id": {{tariff}}, "starts_on": "{{starts}}", "ends_on": "{{ends}}" }
        """)), "без группы активный абонемент тоже проверяется");
    Check.True(noGroup.Message.Contains("уже есть действующий абонемент"),
        "сообщение про активный абонемент без группы");

    var nextStart = today.AddDays(31).ToString("yyyy-MM-dd");
    var nextEnd = today.AddDays(60).ToString("yyyy-MM-dd");
    var renewal = FinanceApi.CreateSubscription(c, owner, student, Body($$"""
        { "tariff_id": {{tariff}}, "group_id": {{group}}, "starts_on": "{{nextStart}}", "ends_on": "{{nextEnd}}" }
        """));
    Check.True(renewal > 0, "следующий абонемент после окончания создаётся");

    var foreign = Check.Throws<ApiException>(() => FinanceApi.CreateSubscription(c, owner, student, Body($$"""
        { "tariff_id": {{tariff}}, "group_id": {{otherGroup}}, "starts_on": "{{starts}}", "ends_on": "{{ends}}" }
        """)), "нельзя оформить на группу, где ученик не записан");
    Check.True(foreign.Message.Contains("не записан"), "сообщение про запись в группу: " + foreign.Message);

    var inactive = Check.Throws<ApiException>(() => FinanceApi.CreateSubscription(c, owner, student, Body($$"""
        { "tariff_id": {{tariff}}, "group_id": {{closedGroup}}, "starts_on": "{{starts}}", "ends_on": "{{ends}}" }
        """)), "нельзя оформить на закрытую группу");
    Check.True(inactive.Message.Contains("не активна"), "сообщение про закрытую группу: " + inactive.Message);

    var badDates = Check.Throws<ApiException>(() => FinanceApi.CreateSubscription(c, owner, student, Body($$"""
        { "tariff_id": {{tariff}}, "group_id": {{group}}, "starts_on": "{{ends}}", "ends_on": "{{starts}}" }
        """)), "дата окончания раньше начала отклоняется");
    Check.True(badDates.Message.Contains("раньше"), "сообщение про даты: " + badDates.Message);
}

static void SubscriptionSearchAndSort()
{
    List<Dictionary<string, object?>> Rows() => new()
    {
        new() { ["id"] = 1L, ["student_name"] = "Яблоков Иван", ["student_phone"] = "+79990001122", ["status"] = "active", ["ends_on"] = "2026-03-01", ["debt"] = 0d, ["price"] = 5000d },
        new() { ["id"] = 2L, ["student_name"] = "ёлкин Пётр", ["student_phone"] = "+79990003344", ["status"] = "frozen", ["ends_on"] = "2026-01-15", ["debt"] = 1500d, ["price"] = 3000d },
        new() { ["id"] = 3L, ["student_name"] = "Егоров Олег", ["student_phone"] = "+79995556677", ["status"] = "finished", ["ends_on"] = "2026-02-01", ["debt"] = 500d, ["price"] = 4000d },
        new() { ["id"] = 4L, ["student_name"] = "жуков Анна", ["student_phone"] = "+79998889900", ["status"] = "active", ["ends_on"] = "2026-04-01", ["debt"] = 0d, ["price"] = 6000d }
    };

    var byName = FinanceApi.FilterAndSortSubscriptions(Rows(), "яблОК", "");
    Check.Same(1, byName.Count, "поиск по фамилии без учёта регистра");
    Check.Same("Яблоков Иван", byName[0]["student_name"], "найден нужный ученик");

    var byPhone = FinanceApi.FilterAndSortSubscriptions(Rows(), "0033", "");
    Check.Same(1, byPhone.Count, "поиск по телефону");
    Check.Same("ёлкин Пётр", byPhone[0]["student_name"], "найден ученик по телефону");

    var asc = FinanceApi.FilterAndSortSubscriptions(Rows(), "", "student_asc")
        .Select(r => (string)r["student_name"]!).ToList();
    Check.Same("Егоров Олег", asc[0], "русский порядок: Егоров первый");
    Check.Same("ёлкин Пётр", asc[1], "русский порядок: ё после е");
    Check.Same("жуков Анна", asc[2], "русский порядок: ж после ё");
    Check.Same("Яблоков Иван", asc[3], "русский порядок: Яблоков последний");

    var desc = FinanceApi.FilterAndSortSubscriptions(Rows(), "", "student_desc")
        .Select(r => (string)r["student_name"]!).ToList();
    Check.Same("Яблоков Иван", desc[0], "обратный русский порядок");
    Check.Same("Егоров Олег", desc[3], "обратный русский порядок: конец списка");

    var byDebt = FinanceApi.FilterAndSortSubscriptions(Rows(), "", "debt_desc");
    Check.Same(2L, Convert.ToInt64(byDebt[0]["id"]), "сортировка по долгу: больше первый");
    var byPrice = FinanceApi.FilterAndSortSubscriptions(Rows(), "", "price_desc");
    Check.Same(4L, Convert.ToInt64(byPrice[0]["id"]), "сортировка по цене: больше первый");
    var byEnds = FinanceApi.FilterAndSortSubscriptions(Rows(), "", "ends_asc");
    Check.Same(2L, Convert.ToInt64(byEnds[0]["id"]), "сортировка по окончанию: раньше первый");
    var byStatus = FinanceApi.FilterAndSortSubscriptions(Rows(), "", "status");
    Check.Same("active", byStatus[0]["status"], "сортировка по статусу");
    var same = FinanceApi.FilterAndSortSubscriptions(Rows(), "", "");
    Check.Same(1L, Convert.ToInt64(same[0]["id"]), "без сортировки порядок сохраняется");
}

static void FreezeRequestFlow()
{
    using var t = new TestDb();
    var c = t.Connection;
    var owner = Owner(c);
    if (owner == 0) owner = AddUser(c, "owner", "Владелец");
    var admin = AddUser(c, "admin", "Администратор Заявок");
    var student = AddStudent(c, "Ученик Заявка");
    var other = AddStudent(c, "Ученик Чужой");
    var tariff = AddTariff(c, "8 занятий · заявка", 4400, 8, 30);
    c.Exec("UPDATE tariffs SET freeze_days=14 WHERE id=@id", ("@id", tariff));
    var today = DateTime.Today;
    AddSubscription(c, student, tariff, null, today.AddDays(-10), today.AddDays(20), 4400, 4400, "active");
    var subId = c.Long("SELECT MAX(id) FROM subscriptions WHERE student_id=@s", ("@s", student));

    var first = Freezes.CreateRequest(c, subId, student, student, 5, "Болезнь");
    Check.Throws<ApiException>(() => Freezes.CreateRequest(c, subId, student, student, 3, "Ещё"),
        "вторая заявка не создаётся");
    Check.Same(subId, Freezes.CancelRequest(c, first, student, student), "заявка отменяется учеником");
    Check.Throws<ApiException>(() => Freezes.CancelRequest(c, first, other, other), "чужая заявка не отменяется");
    Check.Same(0L, c.Long("SELECT COUNT(*) FROM freeze_requests WHERE subscription_id=@id AND status='new'",
        ("@id", subId)), "после отмены ожидающих заявок нет");

    var second = Freezes.CreateRequest(c, subId, student, student, 5, "Поездка");
    var row = c.Row("SELECT * FROM freeze_requests WHERE id=@id", ("@id", second))!;
    Check.Same(student, Freezes.RejectRequest(c, row, admin, "Нет оснований"),
        "отказ возвращает ученика для уведомления");
    var rejected = c.Row("SELECT * FROM freeze_requests WHERE id=@id", ("@id", second))!;
    Check.Same("rejected", rejected["status"], "статус отклонена");
    Check.Same("Нет оснований", rejected["comment"], "причина отказа сохранена");
    Check.Same(admin, Convert.ToInt64(rejected["processed_by"]), "кто отклонил");
    Check.True(Convert.ToString(rejected["processed_at"])!.Length > 0, "когда отклонил");

    var third = Freezes.CreateRequest(c, subId, student, student, 4, "Отпуск");
    var thirdRow = c.Row("SELECT * FROM freeze_requests WHERE id=@id", ("@id", third))!;
    var freezeId = Freezes.ApproveRequest(c, thirdRow, owner);
    var approved = c.Row("SELECT * FROM freeze_requests WHERE id=@id", ("@id", third))!;
    Check.Same("confirmed", approved["status"], "заявка подтверждена");
    Check.Same(owner, Convert.ToInt64(approved["processed_by"]), "кто подтвердил");
    Check.Same("frozen", Row(c, subId)["status"], "абонемент на паузе");
    Check.Same(1L, c.Long("SELECT COUNT(*) FROM subscription_freezes WHERE id=@id AND planned_days=4",
        ("@id", freezeId)), "пауза создана по заявке");
}

static void HomeworkCommentsAndReminders()
{
    using var t = new TestDb();
    var c = t.Connection;
    var owner = Owner(c);
    if (owner == 0) owner = AddUser(c, "owner", "Владелец");
    var student = AddStudent(c, "Ученик Задание");
    var parent = AddUser(c, "parent", "Родитель Задание");
    c.Insert("parent_links", new Dictionary<string, object?>
    {
        ["parent_id"] = parent, ["student_id"] = student, ["relation"] = "мама"
    });
    var group = AddGroup(c, "Группа Задание");
    Enroll(c, student, group);
    var tomorrow = DateTime.Today.AddDays(1).ToString("yyyy-MM-dd");
    var future = c.Insert("homework", new Dictionary<string, object?>
    {
        ["group_id"] = group, ["title"] = "Выучить связку", ["description"] = "", ["due_on"] = tomorrow,
        ["created_by"] = owner, ["created_at"] = Db.Now()
    });
    new ReminderWorker(t.Db, NullLogger<ReminderWorker>.Instance).Run();
    Check.Same(1L, c.Long("SELECT COUNT(*) FROM notifications WHERE user_id=@u AND title='Срок задания завтра'",
        ("@u", student)), "ученик получает напоминание о сроке завтра");
    Check.Same(1L, c.Long("SELECT COUNT(*) FROM notifications WHERE user_id=@u AND title='Срок задания завтра'",
        ("@u", parent)), "родитель получает напоминание о сроке завтра");

    HomeworkApi.SaveDone(c, future, student, true, "Сделал, но не понял шаг", student);
    var saved = c.Row("SELECT * FROM homework_done WHERE homework_id=@h AND student_id=@s",
        ("@h", future), ("@s", student))!;
    Check.Same("Сделал, но не понял шаг", saved["comment"], "комментарий ученика сохранён");
    Check.Same(1L, saved["done"], "отметка сделано");
    HomeworkApi.SaveDone(c, future, student, true, null, parent);
    Check.Same("Сделал, но не понял шаг",
        c.Scalar("SELECT comment FROM homework_done WHERE homework_id=@h AND student_id=@s",
            ("@h", future), ("@s", student)),
        "без нового комментария прежний сохраняется");
    new ReminderWorker(t.Db, NullLogger<ReminderWorker>.Instance).Run();
    Check.Same(1L, c.Long("SELECT COUNT(*) FROM notifications WHERE user_id=@u AND title='Срок задания завтра'",
        ("@u", student)), "выполненное задание не напоминает повторно");

    c.Insert("homework", new Dictionary<string, object?>
    {
        ["group_id"] = group, ["title"] = "Просроченное", ["description"] = "",
        ["due_on"] = DateTime.Today.AddDays(-2).ToString("yyyy-MM-dd"),
        ["created_by"] = owner, ["created_at"] = Db.Now()
    });
    new ReminderWorker(t.Db, NullLogger<ReminderWorker>.Instance).Run();
    new ReminderWorker(t.Db, NullLogger<ReminderWorker>.Instance).Run();
    Check.Same(1L, c.Long("SELECT COUNT(*) FROM notifications WHERE user_id=@u AND title='Задание просрочено' AND body LIKE '%Просроченное%'",
        ("@u", student)), "просроченное задание напоминает ученику один раз");
    Check.Same(1L, c.Long("SELECT COUNT(*) FROM notifications WHERE user_id=@u AND title='Задание просрочено' AND body LIKE '%Просроченное%'",
        ("@u", parent)), "просроченное задание напоминает родителю один раз");
}

static void MediaLimitsAndRights()
{
    using var t = new TestDb();
    var c = t.Connection;
    var ownerId = Owner(c);
    if (ownerId == 0) ownerId = AddUser(c, "owner", "Владелец");
    var student = AddStudent(c, "Ученик Медиа");
    var uploader = AddUser(c, "trainer", "Тренер Загрузчик");
    var otherTrainer = AddUser(c, "trainer", "Тренер Другой");
    var admin = AddUser(c, "admin", "Администратор Медиа");
    c.Exec("INSERT INTO settings(key,value) VALUES('media_max_files','2') ON CONFLICT(key) DO UPDATE SET value='2'");
    c.Exec("INSERT INTO settings(key,value) VALUES('media_max_mb','1') ON CONFLICT(key) DO UPDATE SET value='1'");

    Check.Same("", StudentMediaApi.LimitError(c, student, 1024), "первый файл в пределах лимита");
    c.Insert("student_media", new Dictionary<string, object?>
    {
        ["student_id"] = student, ["kind"] = "photo", ["title"] = "1", ["file_name"] = "a.jpg",
        ["size"] = 600 * 1024, ["uploaded_by"] = uploader, ["created_at"] = Db.Now()
    });
    Check.Same("", StudentMediaApi.LimitError(c, student, 300 * 1024), "второй файл в пределах лимита");
    Check.True(StudentMediaApi.LimitError(c, student, 500 * 1024).Contains("1 МБ"), "превышение объёма отклоняется");
    c.Insert("student_media", new Dictionary<string, object?>
    {
        ["student_id"] = student, ["kind"] = "photo", ["title"] = "2", ["file_name"] = "b.jpg",
        ["size"] = 100 * 1024, ["uploaded_by"] = uploader, ["created_at"] = Db.Now()
    });
    Check.True(StudentMediaApi.LimitError(c, student, 1024).Contains("Лимит: 2"), "лимит числа файлов отклоняется");
    c.Exec("UPDATE settings SET value='0' WHERE key='media_max_files'");
    Check.Same("", StudentMediaApi.LimitError(c, student, 1024), "0 снимает лимит числа файлов");
    c.Exec("UPDATE settings SET value='0' WHERE key='media_max_mb'");
    Check.Same("", StudentMediaApi.LimitError(c, student, 100L * 1024 * 1024), "0 снимает лимит объёма");

    var owner = new CurrentUser(ownerId, "owner", "Владелец", "owner", "", "");
    var adminUser = new CurrentUser(admin, "admin", "Администратор", "admin", "", "");
    var author = new CurrentUser(uploader, "trainer", "Тренер", "trainer", "", "");
    var stranger = new CurrentUser(otherTrainer, "trainer", "Другой", "trainer", "", "");
    Check.True(StudentMediaApi.CanDelete(author, uploader), "автор загрузки может удалить файл");
    Check.True(!StudentMediaApi.CanDelete(stranger, uploader), "другой преподаватель не может удалить чужой файл");
    Check.True(StudentMediaApi.CanDelete(owner, uploader), "владелец может удалить любой файл");
    Check.True(StudentMediaApi.CanDelete(adminUser, uploader), "администратор может удалить файл");
    Check.True(!StudentMediaApi.CanDelete(author, null), "без автора загрузки преподаватель не удаляет");
}

static void BackupMediaArchiveRestore()
{
    using var t = new TestDb();
    var c = t.Connection;
    var owner = Owner(c);
    if (owner == 0) owner = AddUser(c, "owner", "Владелец");
    var student = AddStudent(c, "Ученик Фото Копии");
    var mediaDir = BackupStore.MediaDirectoryFor(t.Db.FilePath);
    Directory.CreateDirectory(mediaDir);
    var photo = Path.Combine(mediaDir, "photo1.jpg");
    var bytes = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3, 4 };
    File.WriteAllBytes(photo, bytes);
    c.Insert("student_media", new Dictionary<string, object?>
    {
        ["student_id"] = student, ["kind"] = "photo", ["title"] = "Копия", ["file_name"] = "photo1.jpg",
        ["original_name"] = "photo1.jpg", ["mime"] = "image/jpeg", ["size"] = bytes.Length,
        ["uploaded_by"] = owner, ["created_at"] = Db.Now()
    });

    Check.True(BackupStore.Create(t.Db, NullLogger.Instance), "копия с фото создана");
    var status = BackupStore.ReadStatus(t.Db);
    var backupPath = Path.Combine(BackupStore.DirectoryFor(t.Db), status.LastFileName);
    var archive = BackupStore.MediaZipPathFor(backupPath);
    Check.True(File.Exists(archive), "архив фото и видео создан рядом с копией");

    File.Delete(photo);
    c.Exec("DELETE FROM student_media WHERE student_id=@s", ("@s", student));
    c.Dispose();
    SqliteConnection.ClearAllPools();

    var request = RestoreStore.Request(t.Db, status.LastFileName, "owner", NullLogger.Instance);
    Check.True(request.error.Length == 0, "заявка на восстановление создана: " + request.error);
    var applied = RestoreStore.ApplyPending(t.Dir, NullLogger.Instance);
    Check.True(applied is { Ok: true }, "копия применена");
    Check.True(File.Exists(photo), "фото восстановлено из архива копии");
    Check.True(File.ReadAllBytes(photo).SequenceEqual(bytes), "содержимое фото совпадает");
    using (var c2 = t.Db.Open())
        Check.Same(1L, c2.Long("SELECT COUNT(*) FROM student_media WHERE student_id=@s", ("@s", student)),
            "запись о фото восстановлена");
    Check.True(File.Exists(BackupStore.MediaZipPathFor(Path.Combine(BackupStore.DirectoryFor(t.Db), request.safetyFile))),
        "создана защитная копия текущего архива");
}

static void OwnerMonthlyReport()
{
    using var t = new TestDb();
    var c = t.Connection;
    var owner = Owner(c);
    if (owner == 0) owner = AddUser(c, "owner", "Владелец");
    var student = AddStudent(c, "Ученик Отчёт");
    var other = AddStudent(c, "Ученик Должник Отчёт");
    var today = DateTime.Today;
    var monthStart = new DateTime(today.Year, today.Month, 1);
    var day = today.ToString("yyyy-MM-dd");
    c.Insert("payments", new Dictionary<string, object?>
    {
        ["student_id"] = student, ["amount"] = 3000d, ["method"] = "cash", ["paid_on"] = day,
        ["purpose"] = "Абонемент", ["comment"] = "", ["received_by"] = owner, ["created_at"] = Db.Now()
    });
    c.Insert("expenses", new Dictionary<string, object?>
    {
        ["spent_on"] = day, ["category"] = "rent", ["title"] = "Аренда", ["amount"] = 1000d,
        ["comment"] = "", ["created_at"] = Db.Now()
    });
    var tariff = AddTariff(c, "8 занятий · отчёт", 4400, 8, 30);
    AddSubscription(c, other, tariff, null, today, today.AddDays(30), 4400, 0, "active");
    c.Exec("UPDATE tariffs SET freeze_days=14 WHERE id=@id", ("@id", tariff));
    var subId = c.Long("SELECT MAX(id) FROM subscriptions WHERE student_id=@s", ("@s", other));
    c.Insert("subscription_freezes", new Dictionary<string, object?>
    {
        ["subscription_id"] = subId, ["starts_on"] = monthStart.ToString("yyyy-MM-dd"),
        ["ends_on"] = monthStart.AddDays(1).ToString("yyyy-MM-dd"), ["days"] = 4, ["planned_days"] = 5,
        ["reason"] = "Отпуск", ["created_by"] = owner, ["created_at"] = Db.Now()
    });
    c.Insert("payments", new Dictionary<string, object?>
    {
        ["student_id"] = other, ["subscription_id"] = subId, ["amount"] = 1500d, ["method"] = "cash",
        ["paid_on"] = day, ["purpose"] = "Абонемент", ["comment"] = "", ["received_by"] = owner,
        ["created_at"] = Db.Now()
    });
    var group = AddGroup(c, "Группа Отчёт");
    c.Exec("UPDATE groups SET capacity=4 WHERE id=@g", ("@g", group));
    Enroll(c, student, group);
    Enroll(c, other, group);

    var report = DashboardApi.OwnerReport(c, monthStart);
    Check.Near(4500, Convert.ToDouble(report["income"]), "доход за месяц");
    Check.Near(1000, Convert.ToDouble(report["expenses"]), "расходы за месяц");
    Check.Near(3500, Convert.ToDouble(report["profit"]), "прибыль за месяц");
    Check.Near(4400, Convert.ToDouble(report["debt_total"]), "долг по абонементам");
    Check.Same(1, Convert.ToInt32(report["debtors_count"]), "один должник");
    Check.Same(4, Convert.ToInt32(report["freeze_days"]), "дни заморозки за месяц");
    Check.Same(1, Convert.ToInt32(report["freeze_count"]), "одна заморозка");
    Check.Same(1L, Convert.ToInt64(report["active_subscriptions"]), "один активный абонемент");
    Check.Same(0L, Convert.ToInt64(report["frozen_subscriptions"]), "замороженных нет");
    Check.Same(1L, Convert.ToInt64(report["sold_subscriptions"]), "за месяц продан один абонемент");
    var tariffRevenue = (List<Dictionary<string, object?>>)report["revenue_by_tariff"]!;
    var tariffRow = tariffRevenue.FirstOrDefault(r => Convert.ToString(r["tariff_name"]) == "8 занятий · отчёт");
    Check.True(tariffRow is not null, "выручка по тарифу есть");
    Check.Near(1500, Convert.ToDouble(tariffRow!["revenue"]), "выручка по тарифу за месяц");
    var groups = (List<Dictionary<string, object?>>)report["groups"]!;
    var row = groups.First(g => Convert.ToInt64(g["id"]) == group);
    Check.Same(2L, Convert.ToInt64(row["students"]), "учеников в группе");
    Check.Same(50, Convert.ToInt32(row["fill_percent"]), "заполняемость 50%");
    Check.Same(2L, Convert.ToInt64(row["free_seats"]), "свободных мест 2");
    var next = DashboardApi.OwnerReport(c, monthStart.AddMonths(1));
    Check.Near(0, Convert.ToDouble(next["income"]), "в другом месяце доход нулевой");
    Check.Same(0, Convert.ToInt32(next["freeze_days"]), "в другом месяце заморозок нет");
}

static void ReleaseVersionOrdering()
{
    Check.True(ReleaseVersion.IsValid("1.1.20"), "версия 1.1.20 допустима");
    Check.True(!ReleaseVersion.IsValid("1"), "одна часть — ещё не версия");
    Check.True(!ReleaseVersion.IsValid("1.2.x"), "буквы в версии недопустимы");
    Check.True(!ReleaseVersion.IsValid(""), "пустая версия недопустима");
    Check.True(ReleaseVersion.Compare("1.2.10", "1.2.9") > 0, "1.2.10 новее 1.2.9");
    Check.True(ReleaseVersion.Compare("1.3", "1.2.9") > 0, "1.3 новее 1.2.9");
    Check.Same(0, ReleaseVersion.Compare("1.1.20", "1.1.20"), "равные версии совпадают");
    Check.True(ReleaseVersion.Newer("1.2.0", "1.1.20"), "новая версия определяется");
    Check.True(!ReleaseVersion.Newer("1.1.20", "1.1.20"), "текущая версия не считается новой");
    Check.True(!ReleaseVersion.Newer("1.0.0", "1.1.20"), "старая версия не ставится");

    var sorted = ReleaseVersion.Sort(new List<ReleaseEntry>
    {
        new() { Version = "1.1.19" },
        new() { Version = "1.2.0" },
        new() { Version = "1.1.20" }
    });
    Check.Same("1.2.0", sorted[0].Version, "первым идёт самый новый релиз");
    Check.Same("1.1.19", sorted[2].Version, "последним — самый старый");
}

static void ReleaseSettingsAndChangelog()
{
    var dir = TempDir("release-settings");
    try
    {
        var settings = new ReleaseSettings
        {
            FeedUrl = "https://example.test/releases/feed.json",
            Token = "ключ-доступа",
            AutoInstall = true,
            CheckHours = 12
        };
        settings.Save(dir);

        var loaded = ReleaseSettings.Load(dir);
        Check.Same(settings.FeedUrl, loaded.FeedUrl, "адрес фида сохраняется");
        Check.Same(settings.Token, loaded.Token, "ключ доступа сохраняется");
        Check.True(loaded.AutoInstall, "автоустановка сохраняется");
        Check.Same(12, loaded.SafeCheckHours, "интервал проверки сохраняется");

        loaded.CheckHours = 0;
        Check.Same(6, loaded.SafeCheckHours, "некорректный интервал заменяется на 6 часов");
        loaded.CheckHours = 1000;
        Check.Same(6, loaded.SafeCheckHours, "слишком большой интервал заменяется на 6 часов");

        Check.Same("https://h.test/releases/feed.json",
            ReleaseClient.NormalizeFeedUrl("https://h.test/releases"), "адрес дополняется до feed.json");
        Check.Same("https://h.test/releases/feed.json",
            ReleaseClient.NormalizeFeedUrl("h.test/releases"), "схема https добавляется автоматически");
        Check.Same("https://h.test/releases", ReleaseClient.BaseUrl("https://h.test/releases/feed.json"),
            "базовый адрес отделяется от feed.json");
        Check.True(!ReleaseClient.IsAllowedUrl(new Uri("ftp://h.test/x.zip")), "разрешён только https");
        Check.True(!ReleaseClient.IsAllowedUrl(new Uri("http://h.test/feed.json")), "чужой http запрещён");
        Check.True(ReleaseClient.IsAllowedUrl(new Uri("http://127.0.0.1:5081/releases/feed.json")),
            "локальная проверка по http допустима");

        var many = new ReleaseSettings
        {
            FeedUrl = "https://main.test/releases",
            FeedUrls = new List<string>
            {
                "http://127.0.0.1:5081/releases",
                "https://main.test/releases/feed.json",
                ""
            },
            LastGoodFeedUrl = "http://127.0.0.1:5081/releases/feed.json"
        };
        var configured = ReleaseClient.ConfiguredFeedUrls(many);
        Check.Same(2, configured.Count, "адреса фида без повторов");
        Check.Same("https://main.test/releases/feed.json", configured[0], "основной адрес идёт первым");
        Check.Same("http://127.0.0.1:5081/releases/feed.json", configured[1], "дополнительный адрес сохраняется");

        var candidates = ReleaseClient.FeedCandidates(many);
        Check.Same("http://127.0.0.1:5081/releases/feed.json", candidates[0],
            "адрес, сработавший в прошлый раз, проверяется первым");
        Check.Same("https://main.test/releases/feed.json", candidates[1], "остальные адреса идут следом");
        Check.Same(2, candidates.Count, "лишние адреса не добавляются");

        var changelog = ReleaseChangelog.Text(new ReleaseFeed
        {
            Releases = new List<ReleaseEntry>
            {
                new() { Version = "1.1.19", Notes = "старое изменение" },
                new() { Version = "1.1.20", Notes = "- новая настройка\n- исправление" }
            }
        });
        Check.True(changelog.Contains("1.1.20"), "в списке изменений есть версия");
        Check.True(changelog.IndexOf("1.1.20", StringComparison.Ordinal) <
                   changelog.IndexOf("1.1.19", StringComparison.Ordinal), "новые релизы идут первыми");
        Check.True(changelog.Contains("новая настройка"), "заметки попадают в список изменений");
    }
    finally
    {
        try { Directory.Delete(dir, true); } catch { }
    }
}

static void ReleaseNetworkErrors()
{
    // свободный порт, который сразу закрываем: подключение к нему отклоняется
    var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
    probe.Start();
    var port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
    probe.Stop();

    var settings = new ReleaseSettings
    {
        FeedUrl = $"http://127.0.0.1:{port}/releases/feed.json"
    };
    var (feed, error) = ReleaseClient.FetchAsync(settings, CancellationToken.None).GetAwaiter().GetResult();
    Check.True(feed is null, "недоступный фид не возвращает релизы");
    Check.True(error.Contains("Не удалось связаться", StringComparison.Ordinal),
        "сетевая ошибка возвращается текстом: " + error);

    // отмена самим клиентом по-прежнему пробрасывается — это не ошибка фида
    using var cancelled = new CancellationTokenSource();
    cancelled.Cancel();
    var cancelledThrown = false;
    try
    {
        ReleaseClient.FetchAsync(settings, cancelled.Token).GetAwaiter().GetResult();
    }
    catch (OperationCanceledException)
    {
        cancelledThrown = true;
    }
    Check.True(cancelledThrown, "отмена клиентом не превращается в ошибку сервера обновлений");
}

static void ReleaseDownloadNetworkErrors()
{
    var dir = Path.Combine(Path.GetTempPath(), "triada-dl-" + Guid.NewGuid().ToString("N"));
    var entry = new ReleaseEntry
    {
        Version = "9.9.9",
        File = "Triada-9.9.9.zip",
        Sha256 = new string('A', 64)
    };
    var settings = new ReleaseSettings();

    // 1. Сервер принимает соединение и молчит: загрузка упирается в свой срок (а не в отмену клиентом).
    var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
    listener.Start();
    var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
    using var stop = new CancellationTokenSource();
    var accepted = new List<System.Net.Sockets.TcpClient>();
    var acceptor = Task.Run(async () =>
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(stop.Token);
                lock (accepted) accepted.Add(client);
            }
        }
        catch { }
    });

    try
    {
        entry.Url = $"http://127.0.0.1:{port}/Triada-9.9.9.zip";
        var (path, _, error) = ReleaseClient.DownloadAsync(settings, entry, dir,
            CancellationToken.None, TimeSpan.FromMilliseconds(700)).GetAwaiter().GetResult();
        Check.True(path is null, "таймаут скачивания не отдаёт файл");
        Check.True(error.Contains("не ответил вовремя", StringComparison.Ordinal),
            "таймаут скачивания возвращается текстом: " + error);
        Check.True(!Directory.Exists(dir) || Directory.GetFiles(dir).Length == 0,
            "недокачанный пакет удалён");
    }
    finally
    {
        stop.Cancel();
        listener.Stop();
        lock (accepted) foreach (var client in accepted) client.Dispose();
        try { acceptor.Wait(TimeSpan.FromSeconds(5)); } catch { }
    }

    // 2. Отмена самим клиентом по-прежнему пробрасывается — это не таймаут.
    using var cancelled = new CancellationTokenSource();
    cancelled.Cancel();
    var cancelledThrown = false;
    try
    {
        ReleaseClient.DownloadAsync(settings, entry, dir, cancelled.Token).GetAwaiter().GetResult();
    }
    catch (OperationCanceledException)
    {
        cancelledThrown = true;
    }
    Check.True(cancelledThrown, "отмена клиентом при скачивании не превращается в ошибку сервера обновлений");

    // 3. Обычная сетевая ошибка (порт закрыт) — текст, а не исключение.
    var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
    probe.Start();
    var closedPort = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
    probe.Stop();

    entry.Url = $"http://127.0.0.1:{closedPort}/Triada-9.9.9.zip";
    var (failedPath, _, failedError) = ReleaseClient.DownloadAsync(settings, entry, dir,
        CancellationToken.None, TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
    Check.True(failedPath is null, "недоступный пакет не скачивается");
    Check.True(failedError.StartsWith("Не удалось скачать пакет", StringComparison.Ordinal),
        "сетевая ошибка скачивания возвращается текстом: " + failedError);

    try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
}

// ======================= онлайн-оплата =======================

static void WithYooKassa(HttpMock mock, Action body)
{
    var oldUrl = Environment.GetEnvironmentVariable("TRIADA_YOOKASSA_API_URL");
    Environment.SetEnvironmentVariable("TRIADA_YOOKASSA_API_URL", mock.BaseUrl + "/v3");
    try { body(); }
    finally { Environment.SetEnvironmentVariable("TRIADA_YOOKASSA_API_URL", oldUrl); }
}

static void EnableOnline(TestDb t)
{
    foreach (var (k, v) in new[]
    {
        ("online_payments_enabled", "1"), ("yookassa_shop_id", "123456"),
        ("yookassa_secret_key", "test_secret"), ("yookassa_receipt_enabled", "0"),
        ("notify_enabled", "1"), ("online_payments_return_url", "http://127.0.0.1/#/me-payments")
    })
        t.Connection.Exec("INSERT INTO settings(key,value) VALUES(@k,@v) ON CONFLICT(key) DO UPDATE SET value=@v",
            ("@k", k), ("@v", v));
}

static long AddOnline(SqliteConnection c, long student, double amount, string status = "waiting",
    string providerId = "", long? subscriptionId = null, long? invoiceId = null,
    string description = "Оплата обучения", string? createdAt = null)
{
    var now = createdAt ?? Db.Now();
    return c.Insert("online_payments", new Dictionary<string, object?>
    {
        ["student_id"] = student, ["created_by"] = 0, ["subscription_id"] = subscriptionId,
        ["invoice_id"] = invoiceId, ["amount"] = amount, ["currency"] = "RUB",
        ["provider"] = "yookassa", ["provider_payment_id"] = providerId,
        ["confirmation_url"] = providerId.Length > 0 ? "https://yookassa.test/pay" : "",
        ["status"] = status, ["description"] = description,
        ["created_at"] = now, ["updated_at"] = now
    });
}

static string PayJson(string id, string status = "succeeded", bool paid = true, double amount = 1000,
    string studentId = "", string description = "Оплата обучения",
    string createdAt = "2026-12-29T10:00:00.000Z")
    => JsonSerializer.Serialize(new Dictionary<string, object?>
    {
        ["id"] = id, ["status"] = status, ["paid"] = paid,
        ["amount"] = new Dictionary<string, object?>
        {
            ["value"] = amount.ToString("0.00", CultureInfo.InvariantCulture), ["currency"] = "RUB"
        },
        ["description"] = description, ["created_at"] = createdAt,
        ["metadata"] = new Dictionary<string, string> { ["student_id"] = studentId }
    });

static void WithApi(TestDb t, Func<string, Task> body)
{
    var builder = WebApplication.CreateBuilder(new WebApplicationOptions
    {
        EnvironmentName = "Production",
        ContentRootPath = t.Dir
    });
    builder.Logging.ClearProviders();
    builder.WebHost.UseUrls("http://127.0.0.1:0");
    builder.Services.AddSingleton(t.Db);
    builder.Services.AddSingleton(new AuthService(t.Db));
    var app = builder.Build();
    try
    {
        OnlinePaymentsApi.Map(app);
        app.StartAsync().GetAwaiter().GetResult();
        var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!;
        body(addresses.Addresses.First()).GetAwaiter().GetResult();
    }
    finally
    {
        app.StopAsync().GetAwaiter().GetResult();
        app.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}

static void OnlinePaymentCredit()
{
    using var t = new TestDb();
    var c = t.Connection;
    var owner = Owner(c);
    EnableOnline(t);
    var student = AddStudent(c, "Ученик Онлайн Зачёт");
    var tariff = AddTariff(c, "8 занятий · онлайн", 4400, 8, 30);
    var today = DateTime.Today;
    AddSubscription(c, student, tariff, null, today, today.AddDays(30), 4400, 0, "active");
    var sub = c.Long("SELECT MAX(id) FROM subscriptions WHERE student_id=@s", ("@s", student));

    using var mock = new HttpMock((method, path, body) => (method, path) switch
    {
        ("GET", "/v3/payments/pay-credit") => (200, PayJson("pay-credit", "succeeded", true, 1000,
            student.ToString(), "Оплата абонемента · 8 занятий")),
        ("GET", "/v3/payments/pay-mismatch") => (200, PayJson("pay-mismatch", "succeeded", true, 400,
            student.ToString())),
        _ => (404, "{\"description\":\"not found\"}")
    });
    WithYooKassa(mock, () =>
    {
        var onlineId = AddOnline(c, student, 1000, "waiting", "pay-credit", sub, null, "Оплата абонемента · 8 занятий");
        var (row, error, _) = OnlinePayments.SyncAsync(c, onlineId, 0).GetAwaiter().GetResult();
        Check.True(error is null && row is not null, "платёж зачтён без ошибки: " + error);
        Check.Same("succeeded", Convert.ToString(row!["status"]), "статус платежа — оплачен");
        var paymentId = Convert.ToInt64(row["payment_id"] ?? 0L);
        Check.True(paymentId > 0, "зачисление создало платёж в кассе");
        var payment = c.Row("SELECT * FROM payments WHERE id=@id", ("@id", paymentId))!;
        Check.Near(1000, Convert.ToDouble(payment["amount"]), "сумма зачисленного платежа");
        Check.Same("online", Convert.ToString(payment["method"]), "способ платежа — онлайн");
        Check.Same(sub, Convert.ToInt64(payment["subscription_id"]), "платёж привязан к абонементу");
        Check.Near(1000, Convert.ToDouble(Row(c, sub)["amount_paid"]), "оплата абонемента увеличилась");
        Check.Same(1L, c.Long("SELECT COUNT(*) FROM notifications WHERE title='Оплата получена' AND user_id=@u",
            ("@u", student)), "ученик получил подтверждение оплаты");
        Check.Same(1L, c.Long("SELECT COUNT(*) FROM notifications WHERE title='Онлайн-оплата получена' AND user_id=@u",
            ("@u", owner)), "сотрудники получили уведомление об оплате");

        var (again, againError, _) = OnlinePayments.SyncAsync(c, onlineId, 0).GetAwaiter().GetResult();
        Check.True(againError is null && Convert.ToString(again!["status"]) == "succeeded",
            "повторная проверка оставляет платёж оплаченным");
        Check.Same(1L, c.Long("SELECT COUNT(*) FROM payments WHERE subscription_id=@s", ("@s", sub)),
            "повторная проверка не создала второй платёж");
        Check.Near(1000, Convert.ToDouble(Row(c, sub)["amount_paid"]), "оплата не удвоилась");
        Check.Same(1, mock.Count("GET", "/v3/payments/pay-credit"),
            "повтор по оплаченному платежу не ходит в ЮKassa");
        Check.Same(1L, c.Long("SELECT COUNT(*) FROM notifications WHERE title='Онлайн-оплата получена' AND user_id=@u",
            ("@u", owner)), "повторная проверка не прислала второе уведомление");

        // сумма в ЮKassa меньше заказа: платёж не зачисляется, ошибка остаётся в карточке
        var mismatchId = AddOnline(c, student, 500, "waiting", "pay-mismatch");
        var (mismatch, mismatchError, _) = OnlinePayments.SyncAsync(c, mismatchId, 0).GetAwaiter().GetResult();
        Check.True(mismatchError is not null && mismatchError.Contains("не совпадает"),
            "несовпадение суммы возвращает ошибку: " + mismatchError);
        Check.True(Convert.ToString(mismatch!["status"]) != "succeeded", "платёж с другой суммой не зачтён");
        Check.Same(1L, c.Long("SELECT COUNT(*) FROM payments WHERE student_id=@s", ("@s", student)),
            "лишний платёж в кассе не создан");
    });
}

static void OnlinePaymentRefund()
{
    using var t = new TestDb();
    var c = t.Connection;
    var owner = Owner(c);
    EnableOnline(t);
    var student = AddStudent(c, "Ученик Онлайн Возврат");
    var tariff = AddTariff(c, "8 занятий · возврат", 5000, 8, 30);
    var today = DateTime.Today;
    AddSubscription(c, student, tariff, null, today, today.AddDays(30), 5000, 0, "active");
    var sub = c.Long("SELECT MAX(id) FROM subscriptions WHERE student_id=@s", ("@s", student));

    using var mock = new HttpMock((method, path, body) => (method, path) switch
    {
        ("GET", "/v3/payments/pay-ref") => (200, PayJson("pay-ref", "succeeded", true, 1000,
            student.ToString(), "Оплата абонемента")),
        ("POST", "/v3/refunds") => (200, "{\"id\":\"ref-1\",\"status\":\"pending\"}"),
        ("GET", "/v3/refunds/ref-1") => (200,
            "{\"id\":\"ref-1\",\"status\":\"succeeded\",\"amount\":{\"value\":\"400.00\",\"currency\":\"RUB\"}}"),
        _ => (404, "{\"description\":\"not found\"}")
    });
    WithYooKassa(mock, () =>
    {
        var onlineId = AddOnline(c, student, 1000, "waiting", "pay-ref", sub);
        var (paid, paidError, _) = OnlinePayments.SyncAsync(c, onlineId, 0).GetAwaiter().GetResult();
        Check.True(paidError is null && Convert.ToString(paid!["status"]) == "succeeded",
            "исходный платёж зачтён: " + paidError);
        Check.Near(1000, Convert.ToDouble(Row(c, sub)["amount_paid"]), "оплата абонемента до возврата");

        var refundId = c.Insert("online_refunds", new Dictionary<string, object?>
        {
            ["online_payment_id"] = onlineId, ["provider"] = "yookassa", ["amount"] = 400d,
            ["currency"] = "RUB", ["status"] = "pending", ["reason"] = "Частичный возврат",
            ["created_by"] = owner, ["created_at"] = Db.Now(), ["updated_at"] = Db.Now()
        });
        var (refund, error, _) = OnlinePayments.SyncRefundAsync(c, refundId, owner).GetAwaiter().GetResult();
        Check.True(error is null && refund is not null, "возврат обработан без ошибки: " + error);
        Check.Same("succeeded", Convert.ToString(refund!["status"]), "статус возврата — выполнен");
        Check.Same("ref-1", Convert.ToString(refund["provider_refund_id"]), "номер возврата из ЮKassa сохранён");
        Check.True(refund["payment_id"] is not null, "возврат создал запись в кассе");
        var negative = c.Row("SELECT * FROM payments WHERE student_id=@s AND amount<0", ("@s", student))!;
        Check.Near(-400, Convert.ToDouble(negative["amount"]), "сумма возврата отрицательная");
        Check.Same(sub, Convert.ToInt64(negative["subscription_id"]), "возврат привязан к тому же абонементу");
        Check.Near(600, Convert.ToDouble(Row(c, sub)["amount_paid"]), "оплата абонемента уменьшилась на возврат");

        var (again, againError, _) = OnlinePayments.SyncRefundAsync(c, refundId, owner).GetAwaiter().GetResult();
        Check.True(againError is null && Convert.ToString(again!["status"]) == "succeeded",
            "повторная проверка возврата безопасна");
        Check.Same(1L, c.Long("SELECT COUNT(*) FROM payments WHERE student_id=@s AND amount<0", ("@s", student)),
            "повторная проверка не создала второй возврат");
        Check.Near(600, Convert.ToDouble(Row(c, sub)["amount_paid"]), "сумма возврата не списалась дважды");
        Check.Same(1, mock.Count("POST", "/v3/refunds"), "в ЮKassa запрос возврата отправлен один раз");
    });
}

static void OnlinePaymentWebhook()
{
    using var t = new TestDb();
    var c = t.Connection;
    EnableOnline(t);
    var student = AddStudent(c, "Ученик Вебхук");
    var failErr = true;
    using var mock = new HttpMock((method, path, body) => (method, path) switch
    {
        ("GET", "/v3/payments/pay-wh") => (200, PayJson("pay-wh", "succeeded", true, 700,
            student.ToString(), "Оплата обучения")),
        ("GET", "/v3/payments/pay-err") => failErr
            ? (500, "{\"description\":\"Временная ошибка\"}")
            : (200, PayJson("pay-err", "succeeded", true, 150, student.ToString(), "Оплата обучения")),
        ("GET", "/v3/refunds/ref-wh") => (200,
            "{\"id\":\"ref-wh\",\"status\":\"succeeded\",\"amount\":{\"value\":\"200.00\",\"currency\":\"RUB\"}}"),
        _ => (404, "{\"description\":\"not found\"}")
    });
    WithYooKassa(mock, () =>
    {
        var onlineId = AddOnline(c, student, 700, "waiting", "pay-wh");
        WithApi(t, async baseUrl =>
        {
            using var http = new HttpClient { BaseAddress = new Uri(baseUrl) };
            var first = await http.PostAsync("/api/payments/yookassa/webhook", new StringContent(
                "{\"event\":\"payment.succeeded\",\"object\":{\"id\":\"pay-wh\",\"status\":\"succeeded\"}}",
                Encoding.UTF8, "application/json"));
            Check.Same(200, (int)first.StatusCode, "вебхук известного платежа принят");
            Check.Same("succeeded", Convert.ToString(c.Scalar(
                "SELECT status FROM online_payments WHERE id=@id", ("@id", onlineId))), "вебхук зачёл платёж");
            Check.Same(1L, c.Long("SELECT COUNT(*) FROM payments WHERE student_id=@s", ("@s", student)),
                "зачисление создало один платёж");
            Check.Same(1L, c.Long("""
                SELECT COUNT(*) FROM online_payment_events
                WHERE online_payment_id=@id AND event='payment.succeeded'
                """, ("@id", onlineId)), "уведомление записано в журнал");

            var second = await http.PostAsync("/api/payments/yookassa/webhook", new StringContent(
                "{\"event\":\"payment.succeeded\",\"object\":{\"id\":\"pay-wh\"}}",
                Encoding.UTF8, "application/json"));
            Check.Same(200, (int)second.StatusCode, "повторный вебхук принят");
            Check.Same(1L, c.Long("SELECT COUNT(*) FROM payments WHERE student_id=@s", ("@s", student)),
                "повторный вебхук не создал второй платёж");
            Check.Same(2L, c.Long("SELECT COUNT(*) FROM online_payment_events WHERE online_payment_id=@id",
                ("@id", onlineId)), "оба уведомления записаны в журнал");

            // уведомление о возврате приходит с номером возврата, а не платежа
            var refundId = c.Insert("online_refunds", new Dictionary<string, object?>
            {
                ["online_payment_id"] = onlineId, ["provider"] = "yookassa",
                ["provider_refund_id"] = "ref-wh", ["amount"] = 200d, ["currency"] = "RUB",
                ["status"] = "processing", ["reason"] = "Частичный возврат",
                ["created_by"] = 0, ["created_at"] = Db.Now(), ["updated_at"] = Db.Now()
            });
            var refundHook = await http.PostAsync("/api/payments/yookassa/webhook", new StringContent(
                "{\"event\":\"refund.succeeded\",\"object\":{\"id\":\"ref-wh\",\"status\":\"succeeded\"}}",
                Encoding.UTF8, "application/json"));
            Check.Same(200, (int)refundHook.StatusCode, "вебхук возврата принят");
            Check.Same("succeeded", Convert.ToString(c.Scalar(
                "SELECT status FROM online_refunds WHERE id=@id", ("@id", refundId))), "вебхук зачёл возврат");
            Check.Same(1L, c.Long("SELECT COUNT(*) FROM payments WHERE student_id=@s AND amount=-200",
                ("@s", student)), "возврат создал отрицательный платёж");
            Check.Same(1L, c.Long("""
                SELECT COUNT(*) FROM online_payment_events
                WHERE online_refund_id=@id AND event='refund.succeeded'
                """, ("@id", refundId)), "уведомление о возврате записано в журнал");

            var unknown = await http.PostAsync("/api/payments/yookassa/webhook", new StringContent(
                "{\"event\":\"payment.succeeded\",\"object\":{\"id\":\"pay-unknown\"}}",
                Encoding.UTF8, "application/json"));
            Check.Same(200, (int)unknown.StatusCode, "неизвестный платёж получает ответ 200");
            Check.Same(3L, c.Long("SELECT COUNT(*) FROM online_payment_events"),
                "чужое уведомление в журнал не пишется");

            var bad = await http.PostAsync("/api/payments/yookassa/webhook",
                new StringContent("{не json", Encoding.UTF8, "application/json"));
            Check.Same(400, (int)bad.StatusCode, "некорректный JSON отклоняется");

            // ЮKassa временно недоступна: вебхук просит повторить, после восстановления оплата зачтена
            var errId = AddOnline(c, student, 150, "waiting", "pay-err");
            var errHook = await http.PostAsync("/api/payments/yookassa/webhook", new StringContent(
                "{\"event\":\"payment.succeeded\",\"object\":{\"id\":\"pay-err\"}}",
                Encoding.UTF8, "application/json"));
            Check.Same(500, (int)errHook.StatusCode, "при ошибке ЮKassa вебхук просит повтор");
            Check.True(Convert.ToString(c.Scalar("SELECT status FROM online_payments WHERE id=@id",
                ("@id", errId))) != "succeeded", "платёж не зачтён при ошибке связи");
            failErr = false;
            var retryHook = await http.PostAsync("/api/payments/yookassa/webhook", new StringContent(
                "{\"event\":\"payment.succeeded\",\"object\":{\"id\":\"pay-err\"}}",
                Encoding.UTF8, "application/json"));
            Check.Same(200, (int)retryHook.StatusCode, "повторный вебхук после восстановления принят");
            Check.Same("succeeded", Convert.ToString(c.Scalar(
                "SELECT status FROM online_payments WHERE id=@id", ("@id", errId))),
                "оплата зачтена после повтора");
            Check.Same(1L, c.Long("SELECT COUNT(*) FROM payments WHERE student_id=@s AND amount=150",
                ("@s", student)), "платёж по повторному вебхуку создан один раз");
        });
    });
}

static void OnlinePaymentReconcile()
{
    using var t = new TestDb();
    var c = t.Connection;
    var owner = Owner(c);
    EnableOnline(t);
    var student = AddStudent(c, "Ученик Сверка");
    var sid = student.ToString();
    AddOnline(c, student, 500, "succeeded", "p-ok", createdAt: Db.Now());
    AddOnline(c, student, 300, "waiting", "p-notcredited", createdAt: Db.Now());
    AddOnline(c, student, 400, "succeeded", "p-notconfirmed", createdAt: Db.Now());
    AddOnline(c, student, 600, "succeeded", "p-amount", createdAt: Db.Now());
    var list = "{\"type\":\"list\",\"next_cursor\":null,\"items\":[" +
        PayJson("p-ok", "succeeded", true, 500, sid) + "," +
        PayJson("p-notcredited", "succeeded", true, 300, sid) + "," +
        PayJson("p-amount", "succeeded", true, 550, sid) + "," +
        PayJson("p-extra", "succeeded", true, 200, sid) + "," +
        PayJson("p-anon", "succeeded", true, 100, "") + "]}";
    using var mock = new HttpMock((method, path, body) =>
        method == "GET" && path.StartsWith("/v3/payments?")
            ? (200, list)
            : (404, "{\"description\":\"not found\"}"));
    WithYooKassa(mock, () =>
    {
        var user = new CurrentUser(owner, "owner", "Владелец", "owner", "", "");
        var (report, error) = OnlinePayments.ReconcileAsync(c, user, DateTime.Today, DateTime.Today)
            .GetAwaiter().GetResult();
        Check.True(error is null && report is not null, "сверка выполнена: " + error);
        Check.Same(5, Convert.ToInt32(report!["yookassa_count"]), "платежей в ЮKassa");
        Check.Same(4, Convert.ToInt32(report["local_count"]), "платежей в Триаде");
        Check.Same(1, Convert.ToInt32(report["ok_count"]), "сходится один платёж");
        Check.Same(5, Convert.ToInt32(report["problem_count"]), "расхождений пять");
        var items = (List<Dictionary<string, object?>>)report["items"]!;
        var byId = items.ToDictionary(i => Convert.ToString(i["provider_payment_id"])!, i => i);
        Check.Same("not_credited", Convert.ToString(byId["p-notcredited"]["problem"]),
            "оплаченный в ЮKassa, но не зачтённый платёж найден");
        Check.Same("not_confirmed", Convert.ToString(byId["p-notconfirmed"]["problem"]),
            "зачтённый без подтверждения ЮKassa платёж найден");
        Check.Same("amount_mismatch", Convert.ToString(byId["p-amount"]["problem"]),
            "несовпадение суммы найдено");
        Check.Same("not_in_triada", Convert.ToString(byId["p-extra"]["problem"]),
            "платёж ЮKassa без записи в Триаде найден");
        Check.True(Convert.ToBoolean(byId["p-extra"]["can_pull"]),
            "платёж ЮKassa с учеником можно подтянуть");
        Check.True(!Convert.ToBoolean(byId["p-anon"]["can_pull"]),
            "платёж без ученика нельзя подтянуть автоматически");
        Check.True(Convert.ToString(byId["p-anon"]["note"])!.Contains("вручную"),
            "подсказка советует зачислить вручную");
    });
}

static void OnlinePaymentDailyReconcile()
{
    using var t = new TestDb();
    var c = t.Connection;
    var owner = Owner(c);
    EnableOnline(t);
    var student = AddStudent(c, "Ученик Дневная Сверка");
    var list = "{\"type\":\"list\",\"next_cursor\":null,\"items\":[" +
        PayJson("p-day", "succeeded", true, 350, student.ToString(), "Оплата без записи") + "]}";
    using var mock = new HttpMock((method, path, body) =>
        method == "GET" && path.StartsWith("/v3/payments?")
            ? (200, list)
            : (404, "{\"description\":\"not found\"}"));
    WithYooKassa(mock, () =>
    {
        OnlinePayments.RunDailyReconcileAsync(c, NullLogger.Instance).GetAwaiter().GetResult();
        Check.Same(Db.Today(), Convert.ToString(c.Scalar(
            "SELECT value FROM settings WHERE key='online_reconcile_day'")), "день сверки записан");
        Check.Same(1L, c.Long("""
            SELECT COUNT(*) FROM notifications
            WHERE user_id=@u AND title='Сверка онлайн-платежей с ЮKassa' AND dedupe_key=@k
            """, ("@u", owner), ("@k", $"online-reconcile:{Db.Today()}:{owner}")),
            "владелец получил уведомление о расхождениях");
        var text = Convert.ToString(c.Scalar("""
            SELECT body FROM notifications
            WHERE user_id=@u AND title='Сверка онлайн-платежей с ЮKassa' LIMIT 1
            """, ("@u", owner))) ?? "";
        Check.True(text.Contains("расхождений: 1") && text.Contains("Сверка с ЮKassa"),
            "в уведомлении указано число расхождений и где смотреть: " + text);
        var admin = c.Long("SELECT id FROM users WHERE role='admin' AND active=1 ORDER BY id LIMIT 1");
        Check.True(admin > 0, "в тестовой базе есть администратор");
        Check.Same(1L, c.Long("""
            SELECT COUNT(*) FROM notifications
            WHERE user_id=@u AND title='Сверка онлайн-платежей с ЮKassa'
            """, ("@u", admin)), "администратор получил уведомление о расхождениях");

        var calls = mock.Count("GET", "/v3/payments");
        OnlinePayments.RunDailyReconcileAsync(c, NullLogger.Instance).GetAwaiter().GetResult();
        Check.Same(calls, mock.Count("GET", "/v3/payments"),
            "повторный запуск в тот же день не обращается к ЮKassa");
        Check.Same(2L, c.Long("SELECT COUNT(*) FROM notifications WHERE title='Сверка онлайн-платежей с ЮKassa'"),
            "повторных уведомлений нет");

        // новый день без расхождений: день отмечен, уведомления нет
        list = "{\"type\":\"list\",\"next_cursor\":null,\"items\":[]}";
        c.Exec("DELETE FROM settings WHERE key='online_reconcile_day'");
        c.Exec("DELETE FROM notifications WHERE title='Сверка онлайн-платежей с ЮKassa'");
        OnlinePayments.RunDailyReconcileAsync(c, NullLogger.Instance).GetAwaiter().GetResult();
        Check.Same(Db.Today(), Convert.ToString(c.Scalar(
            "SELECT value FROM settings WHERE key='online_reconcile_day'")), "день сверки записан и без расхождений");
        Check.Same(0L, c.Long("SELECT COUNT(*) FROM notifications WHERE title='Сверка онлайн-платежей с ЮKassa'"),
            "без расхождений уведомления нет");
    });
}

static void OnlinePaymentInvoiceAndDebt()
{
    using var t = new TestDb();
    var c = t.Connection;
    var owner = Owner(c);
    EnableOnline(t);
    var student = AddStudent(c, "Ученик Оплата Счёта");
    var tariff = AddTariff(c, "8 занятий · счёт", 4400, 8, 30);
    var today = DateTime.Today;
    AddSubscription(c, student, tariff, null, today, today.AddDays(30), 4400, 0, "active");
    var sub = c.Long("SELECT MAX(id) FROM subscriptions WHERE student_id=@s", ("@s", student));
    var invoiceId = c.Insert("invoices", new Dictionary<string, object?>
    {
        ["student_id"] = student, ["title"] = "Форма школы · футболка", ["amount"] = 1500d,
        ["due_on"] = Db.Today(), ["status"] = "open", ["created_by"] = owner, ["created_at"] = Db.Now()
    });

    var created = new Dictionary<string, double>();
    var next = 0;
    using var mock = new HttpMock((method, path, body) =>
    {
        if (method == "POST" && path == "/v3/payments")
        {
            using var doc = JsonDocument.Parse(body);
            var amount = double.Parse(doc.RootElement.GetProperty("amount").GetProperty("value").GetString()!,
                CultureInfo.InvariantCulture);
            var id = "pay-link-" + (++next);
            created[id] = amount;
            return (200, JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["id"] = id, ["status"] = "pending",
                ["confirmation"] = new Dictionary<string, object?> { ["confirmation_url"] = "https://yookassa.test/pay/" + id }
            }));
        }
        if (method == "GET" && path.StartsWith("/v3/payments/"))
        {
            var id = path["/v3/payments/".Length..];
            if (!created.TryGetValue(id, out var amount))
                return (404, "{\"description\":\"not found\"}");
            return (200, PayJson(id, "succeeded", true, amount, student.ToString()));
        }
        return (404, "{\"description\":\"not found\"}");
    });
    WithYooKassa(mock, () =>
    {
        // счёт
        Check.Near(1500, OnlinePayments.InvoiceLeft(c, invoiceId), "остаток по счёту до оплаты");
        var (invoiceLink, invoiceError) = OnlinePayments.CreateLinkAsync(c, owner,
            "http://127.0.0.1/#/me-payments", student, 1500, "Оплата счёта: Форма школы · футболка",
            invoiceId, null, "", 48).GetAwaiter().GetResult();
        Check.True(invoiceError is null && invoiceLink is not null, "ссылка на счёт создана: " + invoiceError);
        Check.Same("waiting", Convert.ToString(invoiceLink!["status"]), "ссылка на счёт ждёт оплаты");
        Check.True(Convert.ToString(invoiceLink["confirmation_url"])!.Contains("yookassa.test"),
            "ссылка ведёт на страницу оплаты");
        var invoiceIdOnline = Convert.ToInt64(invoiceLink["id"]);
        var (paidInvoice, invoiceSyncError, _) = OnlinePayments.SyncAsync(c, invoiceIdOnline, 0)
            .GetAwaiter().GetResult();
        Check.True(invoiceSyncError is null && Convert.ToString(paidInvoice!["status"]) == "succeeded",
            "платёж по счёту зачтён: " + invoiceSyncError);
        Check.Same("paid", Convert.ToString(c.Scalar("SELECT status FROM invoices WHERE id=@id", ("@id", invoiceId))),
            "счёт закрыт после оплаты");
        Check.Near(0, OnlinePayments.InvoiceLeft(c, invoiceId), "остаток по счёту после оплаты");
        Check.Same(1L, c.Long("SELECT COUNT(*) FROM payments WHERE invoice_id=@id AND amount=1500",
            ("@id", invoiceId)), "платёж привязан к счёту");

        // долг по абонементу: частичная оплата уменьшает остаток
        Check.Near(4400, OnlinePayments.SubscriptionLeft(Row(c, sub)), "долг по абонементу до оплаты");
        var (subLink, subError) = OnlinePayments.CreateLinkAsync(c, owner,
            "http://127.0.0.1/#/me-payments", student, 2000, "Оплата абонемента: 8 занятий · счёт",
            null, sub, "", 48).GetAwaiter().GetResult();
        Check.True(subError is null && subLink is not null, "ссылка на долг абонемента создана: " + subError);
        var (paidSub, subSyncError, _) = OnlinePayments.SyncAsync(c, Convert.ToInt64(subLink!["id"]), 0)
            .GetAwaiter().GetResult();
        Check.True(subSyncError is null && Convert.ToString(paidSub!["status"]) == "succeeded",
            "платёж по долгу абонемента зачтён: " + subSyncError);
        Check.Near(2000, Convert.ToDouble(Row(c, sub)["amount_paid"]), "оплата абонемента выросла на 2000");
        Check.Near(2400, OnlinePayments.SubscriptionLeft(Row(c, sub)), "остаток долга по абонементу уменьшился");
        Check.Same(1L, c.Long("SELECT COUNT(*) FROM payments WHERE subscription_id=@id AND amount=2000",
            ("@id", sub)), "платёж привязан к абонементу");
    });
}

static void OnlinePaymentDuplicateGuards()
{
    using var t = new TestDb();
    var c = t.Connection;
    var owner = Owner(c);
    EnableOnline(t);
    var student = AddStudent(c, "Ученик Без Дублей");
    var tariff = AddTariff(c, "8 занятий · дубли", 2000, 8, 30);
    var today = DateTime.Today;
    AddSubscription(c, student, tariff, null, today, today.AddDays(30), 2000, 0, "active");

    var next = 0;
    using var mock = new HttpMock((method, path, body) =>
        method == "POST" && path == "/v3/payments"
            ? (200, JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["id"] = "pay-guard-" + (++next), ["status"] = "pending",
                ["confirmation"] = new Dictionary<string, object?> { ["confirmation_url"] = "https://yookassa.test/pay" }
            }))
            : (404, "{\"description\":\"not found\"}"));
    WithYooKassa(mock, () =>
    {
        var onlineId = AddOnline(c, student, 100, "waiting", "pay-guard");
        Check.True(OnlinePayments.ClaimManualSync(c, onlineId), "первая ручная проверка разрешена");
        Check.True(!OnlinePayments.ClaimManualSync(c, onlineId), "повторная проверка сразу отклоняется");
        c.Exec("UPDATE online_payments SET sync_requested_at=@at WHERE id=@id",
            ("@at", DateTime.Now.AddSeconds(-OnlinePayments.ManualSyncCooldownSeconds - 5)
                .ToString("yyyy-MM-dd HH:mm:ss")), ("@id", onlineId));
        Check.True(OnlinePayments.ClaimManualSync(c, onlineId), "после паузы проверка снова разрешена");

        // одна ссылка на весь долг: повторный запрос возвращает уже созданную
        var debt = OnlinePayments.TotalDebt(c, student);
        Check.Near(2000, debt, "долг ученика");
        var (first, firstError) = OnlinePayments.GetOrCreateDebtLinkAsync(c, owner,
            "http://127.0.0.1/#/me-payments", student, debt).GetAwaiter().GetResult();
        var (second, secondError) = OnlinePayments.GetOrCreateDebtLinkAsync(c, owner,
            "http://127.0.0.1/#/me-payments", student, debt).GetAwaiter().GetResult();
        Check.True(firstError is null && secondError is null && first is not null && second is not null,
            "ссылка на долг создана: " + (firstError ?? secondError));
        Check.Same(Convert.ToInt64(first!["id"]), Convert.ToInt64(second!["id"]), "повтор возвращает ту же ссылку");
        Check.Same(1, mock.Count("POST", "/v3/payments"), "в ЮKassa создан один платёж");
        Check.Same(1L, c.Long("""
            SELECT COUNT(*) FROM online_payments
            WHERE student_id=@s AND status='waiting' AND amount=@a
            """, ("@s", student), ("@a", debt)), "вторая ссылка на долг не создана");
    });
}

static void OnlinePaymentDebtReminder()
{
    using var t = new TestDb();
    var c = t.Connection;
    var owner = Owner(c);
    EnableOnline(t);
    Check.Same("1", OnlinePayments.Setting(c, "online_reminders_enabled"), "напоминания включены по умолчанию");
    var student = AddStudent(c, "Ученик Долг Напоминание");
    var tariff = AddTariff(c, "8 занятий · напоминание", 5000, 8, 30);
    var today = DateTime.Today;
    AddSubscription(c, student, tariff, null, today, today.AddDays(30), 5000, 0, "active");

    using var mock = new HttpMock((method, path, body) =>
    {
        if (method == "POST" && path == "/v3/payments")
            return (200, "{\"id\":\"pay-debt\",\"status\":\"pending\",\"paid\":false," +
                "\"confirmation\":{\"confirmation_url\":\"https://yookassa.test/pay\"}}");
        if (method == "GET" && path.StartsWith("/v3/payments?"))
            return (200, "{\"type\":\"list\",\"next_cursor\":null,\"items\":[]}");
        return (404, "{\"description\":\"not found\"}");
    });
    WithYooKassa(mock, () =>
    {
        var worker = new ReminderWorker(t.Db, NullLogger<ReminderWorker>.Instance);
        void Remind() => worker.RunDebtRemindersAsync(CancellationToken.None).GetAwaiter().GetResult();
        long Reminders(string pattern) =>
            c.Long("SELECT COUNT(*) FROM notifications WHERE dedupe_key LIKE @k", ("@k", pattern));
        var dayKey = $"online-debt-reminder:{student}:{Db.Today()}";

        Remind();
        Check.Same(1L, Reminders(dayKey + "%"), "семья получила напоминание о долге");
        var body = Convert.ToString(c.Scalar("""
            SELECT body FROM notifications
            WHERE user_id=@u AND title='Напоминаем об оплате' AND dedupe_key LIKE @k LIMIT 1
            """, ("@u", student), ("@k", dayKey + "%"))) ?? "";
        Check.True(body.Contains("5000") && body.Contains("Ссылка на оплату: https://yookassa.test/pay"),
            "в напоминании есть сумма долга и ссылка: " + body);
        var link = c.Row("""
            SELECT * FROM online_payments
            WHERE student_id=@s AND status='waiting' AND amount=5000
            """, ("@s", student));
        Check.True(link is not null, "для напоминания создана ссылка на весь долг");
        Check.Same("Оплата задолженности", Convert.ToString(link!["description"]), "назначение ссылки на долг");

        // повтор в тот же день не создаёт вторую ссылку и второе напоминание
        Remind();
        Check.Same(1L, Reminders($"online-debt-reminder:{student}:%"), "повтор в тот же день не шлёт второе напоминание");
        Check.Same(1, mock.Count("POST", "/v3/payments"), "вторая ссылка на долг не создаётся");

        // недавнее напоминание держит интервал из настройки, старое — не мешает
        c.Exec("DELETE FROM notifications WHERE dedupe_key LIKE @k", ("@k", $"online-debt-reminder:{student}:%"));
        c.Exec("""
            INSERT INTO notifications(user_id, kind, title, body, dedupe_key, link, created_at)
            VALUES(@u, 'info', 'Напоминаем об оплате', 'old', @k, '#/me-payments', @at)
            """, ("@u", student),
            ("@k", $"online-debt-reminder:{student}:{today.AddDays(-3):yyyy-MM-dd}"),
            ("@at", Stamp(DateTime.Now.AddDays(-3))));
        Remind();
        Check.Same(0L, Reminders(dayKey + "%"), "напоминание в пределах интервала не уходит");
        c.Exec("UPDATE settings SET value='2' WHERE key='online_reminder_days'");
        Remind();
        Check.Same(1L, Reminders(dayKey + "%"), "после интервала напоминание уходит снова");
        Check.Same(1, mock.Count("POST", "/v3/payments"),
            "повторное напоминание использует уже созданную ссылку");

        // выключенная настройка останавливает напоминания
        c.Exec("DELETE FROM notifications WHERE dedupe_key LIKE @k", ("@k", $"online-debt-reminder:{student}:%"));
        c.Exec("UPDATE settings SET value='0' WHERE key='online_reminders_enabled'");
        Remind();
        Check.Same(0L, Reminders($"online-debt-reminder:{student}:%"), "при выключенной настройке напоминаний нет");

        // одну и ту же ссылку не отправляем дважды в один день
        var (row, error) = OnlinePayments.GetOrCreateDebtLinkAsync(c, owner,
            "http://127.0.0.1/#/me-payments", student, 5000).GetAwaiter().GetResult();
        Check.True(error is null && row is not null, "ссылка на долг доступна: " + error);
        Check.Same(1, OnlinePayments.NotifyLink(c, row!, "https://yookassa.test/pay"), "первая отправка ссылки");
        Check.Same(0, OnlinePayments.NotifyLink(c, row!, "https://yookassa.test/pay"),
            "повторная отправка ссылки в тот же день запрещена");
    });
}

static void OnlinePaymentPart2Migration()
{
    using var t = new TestDb();
    var c = t.Connection;
    // база выпуска 1: флаги выключены, маркера миграции нет
    c.Exec("DELETE FROM settings WHERE key='online_part2_enabled'");
    c.Exec("UPDATE settings SET value='0' WHERE key IN ('online_reminders_enabled','online_autopay_enabled')");
    Schema.Apply(c);
    Check.Same("1", OnlinePayments.Setting(c, "online_reminders_enabled"), "миграция включила напоминания");
    Check.Same("1", OnlinePayments.Setting(c, "online_autopay_enabled"), "миграция включила автоплатёж");
    Check.Same("1", OnlinePayments.Setting(c, "online_part2_enabled"), "маркер миграции поставлен");

    // выбор школы после обновления не сбрасывается: миграция выполняется один раз
    c.Exec("UPDATE settings SET value='0' WHERE key='online_autopay_enabled'");
    Schema.Apply(c);
    Check.Same("0", OnlinePayments.Setting(c, "online_autopay_enabled"), "повторный запуск не включает выключенное");
}

static void OnlinePaymentSavedCardAndAutopay()
{
    using var t = new TestDb();
    var c = t.Connection;
    EnableOnline(t);
    Check.Same("1", OnlinePayments.Setting(c, "online_autopay_enabled"), "автоплатёж включён по умолчанию");
    var student = AddStudent(c, "Ученик Карта Автоплатёж");
    c.Exec("UPDATE students SET can_pay=1 WHERE user_id=@s", ("@s", student));
    var tariff = AddTariff(c, "8 занятий · автоплатёж", 4400, 8, 30);
    var today = DateTime.Today;
    AddSubscription(c, student, tariff, null, today, today.AddDays(30), 4400, 0, "active");
    var sub = c.Long("SELECT MAX(id) FROM subscriptions WHERE student_id=@s", ("@s", student));
    var token = AddSession(c, student, "127.0.0.1");

    string SavedJson(string id) => "{\"id\":\"" + id + "\",\"status\":\"succeeded\",\"paid\":true," +
        "\"amount\":{\"value\":\"1000.00\",\"currency\":\"RUB\"}," +
        "\"description\":\"Оплата обучения\",\"created_at\":\"2026-12-29T10:00:00.000Z\"," +
        $"\"metadata\":{{\"student_id\":\"{student}\"}}," +
        "\"payment_method\":{\"id\":\"pm-1\",\"saved\":true,\"type\":\"bank_card\",\"title\":\"Карта *4242\"}}";
    var posts = new List<string>();
    var autoNumber = 0;
    using var mock = new HttpMock((method, path, body) =>
    {
        if (method == "GET" && path.StartsWith("/v3/payments/pay-auto-"))
            return (200, SavedJson(path["/v3/payments/".Length..]));
        if (method == "POST" && path == "/v3/payments")
        {
            lock (posts) posts.Add(body);
            autoNumber++;
            return (200, $"{{\"id\":\"pay-auto-{autoNumber}\",\"status\":\"pending\",\"paid\":false," +
                "\"confirmation\":{\"confirmation_url\":\"https://yookassa.test/pay\"}}");
        }
        return (404, "{\"description\":\"not found\"}");
    });
    WithYooKassa(mock, () =>
    {
        WithApi(t, async baseUrl =>
        {
            using var http = new HttpClient { BaseAddress = new Uri(baseUrl) };
            http.DefaultRequestHeaders.Add("Cookie", AuthService.CookieName + "=" + token);
            async Task<(int Status, string Body)> PostJson(string path, string json)
            {
                var res = await http.PostAsync(path, new StringContent(json, Encoding.UTF8, "application/json"));
                return ((int)res.StatusCode, await res.Content.ReadAsStringAsync());
            }
            int AutoPosts() { lock (posts) return posts.Count(p => p.Contains("\"payment_method_id\":\"pm-1\"")); }

            // без сохранённой карты автоплатёж не включается
            var noCard = await PostJson($"/api/me/subscriptions/{sub}/autopay", "{\"enabled\":true}");
            Check.Same(400, noCard.Status, "без сохранённой карты автоплатёж не включается: " + noCard.Body);
            Check.Same(0L, c.Long("SELECT autopay FROM subscriptions WHERE id=@id", ("@id", sub)),
                "отказ не включает автоплатёж");

            // оплата из кабинета с галочкой «Запомнить карту»: ЮKassa получает save_payment_method
            var created = await PostJson("/api/me/online-payments",
                $"{{\"studentId\":{student},\"subscriptionId\":{sub},\"amount\":1000,\"save_method\":true}}");
            Check.Same(200, created.Status, "оплата с сохранением карты создана: " + created.Body);
            string sentCreate;
            lock (posts) sentCreate = posts.LastOrDefault() ?? "";
            Check.True(sentCreate.Contains("\"save_payment_method\":true"),
                "ЮKassa просят сохранить карту: " + sentCreate);
            var onlineId = c.Long("SELECT MAX(id) FROM online_payments WHERE student_id=@s", ("@s", student));
            Check.Same(1L, c.Long("SELECT save_method FROM online_payments WHERE id=@id", ("@id", onlineId)),
                "признак сохранения карты записан");
            var (paid, error, _) = OnlinePayments.SyncAsync(c, onlineId, 0).GetAwaiter().GetResult();
            Check.True(error is null && Convert.ToString(paid!["status"]) == "succeeded",
                "платёж с сохранением карты зачтён: " + error);
            var method = c.Row("SELECT * FROM saved_payment_methods WHERE student_id=@s", ("@s", student));
            Check.True(method is not null, "карта сохранена за учеником");
            Check.Same("pm-1", Convert.ToString(method!["method_id"]), "номер способа оплаты сохранён");
            Check.Same("Карта *4242", Convert.ToString(method["title"]), "название карты сохранено");
            var paidBody = Convert.ToString(c.Scalar("""
                SELECT body FROM notifications WHERE user_id=@u AND title='Оплата получена' ORDER BY id DESC LIMIT 1
                """, ("@u", student))) ?? "";
            Check.True(paidBody.Contains("Карта сохранена"), "семья получила подтверждение сохранения карты: " + paidBody);

            // кабинет показывает карту и включает автоплатёж
            var cards = await http.GetStringAsync($"/api/me/payment-methods?studentId={student}");
            Check.True(cards.Contains("Карта *4242"), "кабинет показывает сохранённую карту: " + cards);
            var on = await PostJson($"/api/me/subscriptions/{sub}/autopay", "{\"enabled\":true}");
            Check.Same(200, on.Status, "автоплатёж включается через кабинет: " + on.Body);
            Check.Same(1L, c.Long("SELECT autopay FROM subscriptions WHERE id=@id", ("@id", sub)), "автоплатёж включён");

            // оплата была вчера: сегодня автоплатёж вправе списать остаток долга
            c.Exec("UPDATE online_payments SET created_at=@at WHERE id=@id",
                ("@at", Stamp(DateTime.Now.AddDays(-1))), ("@id", onlineId));

            // автоплатёж: долг по абонементу списывается с сохранённой карты без ссылки на оплату
            OnlinePayments.RunAutopayAsync(c, NullLogger.Instance).GetAwaiter().GetResult();
            var auto = c.Row("SELECT * FROM online_payments WHERE subscription_id=@id AND autopay=1", ("@id", sub));
            Check.True(auto is not null, "автоплатёж создал платёж");
            Check.Same("waiting", Convert.ToString(auto!["status"]), "автоплатёж ждёт подтверждения ЮKassa");
            var debtNow = OnlinePayments.SubscriptionLeft(Row(c, sub));
            Check.True(debtNow > 0.005, "у абонемента остался долг для автоплатежа");
            Check.Near(debtNow, Convert.ToDouble(auto["amount"]), "сумма автоплатежа — весь долг по абонементу");
            Check.Same(1, AutoPosts(), "в ЮKassa отправлен один запрос автоплатежа");
            string sent;
            lock (posts) sent = posts.LastOrDefault() ?? "";
            Check.True(sent.Contains("\"payment_method_id\":\"pm-1\""), "автоплатёж использует сохранённую карту: " + sent);
            Check.True(!sent.Contains("\"confirmation\""), "автоплатежу не нужна страница оплаты");

            // повтор в тот же день не создаёт второй автоплатёж
            OnlinePayments.RunAutopayAsync(c, NullLogger.Instance).GetAwaiter().GetResult();
            Check.Same(1L, c.Long("SELECT COUNT(*) FROM online_payments WHERE subscription_id=@id AND autopay=1",
                ("@id", sub)), "повтор в тот же день не создаёт второй автоплатёж");
            Check.Same(1, AutoPosts(), "в ЮKassa не ушёл второй запрос автоплатежа");

            // выключенная настройка останавливает автоплатежи и запрещает их включать
            c.Exec("DELETE FROM online_payments WHERE id=@id", ("@id", Convert.ToInt64(auto["id"])));
            c.Exec("UPDATE settings SET value='0' WHERE key='online_autopay_enabled'");
            OnlinePayments.RunAutopayAsync(c, NullLogger.Instance).GetAwaiter().GetResult();
            Check.Same(0L, c.Long("SELECT COUNT(*) FROM online_payments WHERE subscription_id=@id AND autopay=1",
                ("@id", sub)), "при выключенной настройке автоплатёж не создаётся");
            c.Exec("UPDATE settings SET value='1' WHERE key='online_autopay_enabled'");
            var off = await PostJson($"/api/me/subscriptions/{sub}/autopay", "{\"enabled\":false}");
            Check.Same(200, off.Status, "автоплатёж выключается через кабинет: " + off.Body);

            // удаление карты выключает автоплатежи и закрывает их включение
            c.Exec("UPDATE subscriptions SET autopay=1 WHERE id=@id", ("@id", sub));
            var methodId = Convert.ToInt64(method["id"]);
            var removed = await PostJson($"/api/me/payment-methods/{methodId}/remove", "{}");
            Check.Same(200, removed.Status, "карта удаляется через кабинет: " + removed.Body);
            Check.Same(0L, c.Long("SELECT COUNT(*) FROM saved_payment_methods WHERE student_id=@s", ("@s", student)),
                "сохранённая карта удалена");
            Check.Same(0L, c.Long("SELECT autopay FROM subscriptions WHERE id=@id", ("@id", sub)),
                "удаление карты выключило автоплатёж");
            var afterRemove = await PostJson($"/api/me/subscriptions/{sub}/autopay", "{\"enabled\":true}");
            Check.Same(400, afterRemove.Status, "без карты автоплатёж снова не включается: " + afterRemove.Body);
        });
    });
}

static class Check
{
    public static void True(bool condition, string what)
    {
        if (!condition) throw new InvalidOperationException(what);
    }

    public static void Same(object? expected, object? actual, string what)
    {
        var e = Convert.ToString(expected, CultureInfo.InvariantCulture);
        var a = Convert.ToString(actual, CultureInfo.InvariantCulture);
        if (!string.Equals(e, a, StringComparison.Ordinal))
            throw new InvalidOperationException($"{what}: ожидалось «{e}», получено «{a}»");
    }

    public static void Near(double expected, double actual, string what, double epsilon = 0.005)
    {
        if (Math.Abs(expected - actual) > epsilon)
            throw new InvalidOperationException($"{what}: ожидалось {expected}, получено {actual}");
    }

    public static T Throws<T>(Action action, string what) where T : Exception
    {
        try
        {
            action();
        }
        catch (T ex)
        {
            return ex;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"{what}: получено {ex.GetType().Name} вместо {typeof(T).Name}: {ex.Message}");
        }
        throw new InvalidOperationException($"{what}: исключение {typeof(T).Name} не возникло");
    }
}

/// <summary>Локальный HTTP-сервер для тестов: отвечает по заданной функции и считает запросы.</summary>
sealed class HttpMock : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;
    private readonly Func<string, string, string, (int Status, string Body)> _handler;
    private readonly List<(string Method, string Path)> _requests = new();

    public string BaseUrl { get; }

    public HttpMock(Func<string, string, string, (int Status, string Body)> handler)
    {
        _handler = handler;
        _listener.Start();
        BaseUrl = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";
        _loop = Task.Run(AcceptLoopAsync);
    }

    public int Count(string method, string pathPrefix)
    {
        lock (_requests) return _requests.Count(r => r.Method == method && r.Path.StartsWith(pathPrefix, StringComparison.Ordinal));
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
            catch { break; }
            _ = Task.Run(() => HandleAsync(client));
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                var stream = client.GetStream();
                var buffer = new List<byte>();
                var one = new byte[1];
                while (buffer.Count < 65536)
                {
                    var n = await stream.ReadAsync(one);
                    if (n == 0) return;
                    buffer.Add(one[0]);
                    if (buffer.Count >= 4 && buffer[^4] == 13 && buffer[^3] == 10 && buffer[^2] == 13 && buffer[^1] == 10)
                        break;
                }
                var lines = Encoding.ASCII.GetString(buffer.ToArray()).Split("\r\n");
                var requestLine = lines[0].Split(' ');
                var method = requestLine[0];
                var path = requestLine.Length > 1 ? requestLine[1] : "/";
                var contentLength = 0;
                foreach (var line in lines)
                    if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                        int.TryParse(line["Content-Length:".Length..].Trim(), out contentLength);
                var bodyBytes = new byte[contentLength];
                var read = 0;
                while (read < contentLength)
                {
                    var n = await stream.ReadAsync(bodyBytes.AsMemory(read, contentLength - read));
                    if (n == 0) break;
                    read += n;
                }
                var body = Encoding.UTF8.GetString(bodyBytes, 0, read);
                lock (_requests) _requests.Add((method, path));
                (int Status, string Body) reply;
                try { reply = _handler(method, path, body); }
                catch { reply = (500, "{\"description\":\"mock error\"}"); }
                var bytes = Encoding.UTF8.GetBytes(reply.Body);
                var head = $"HTTP/1.1 {reply.Status} {(reply.Status == 200 ? "OK" : "Error")}\r\n" +
                    "Content-Type: application/json\r\n" +
                    $"Content-Length: {bytes.Length}\r\nConnection: close\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(head));
                await stream.WriteAsync(bytes);
                await stream.FlushAsync();
            }
            catch { /* соединение закрыто клиентом */ }
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _listener.Stop();
        try { _loop.Wait(2000); } catch { }
        _cts.Dispose();
    }
}

sealed class TestDb : IDisposable
{
    public string Dir { get; }
    public Db Db { get; }
    public SqliteConnection Connection { get; }

    public TestDb()
    {
        Dir = Path.Combine(Path.GetTempPath(), "triada-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Dir);
        // Db при первом создании печатает данные служебных пользователей — в тестах это шум.
        var output = Console.Out;
        Console.SetOut(TextWriter.Null);
        try { Db = new Db(Dir); }
        finally { Console.SetOut(output); }
        Connection = Db.Open();
    }

    public void Dispose()
    {
        Connection.Dispose();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(Dir, true); } catch { /* временная папка, очистится позже */ }
    }
}
