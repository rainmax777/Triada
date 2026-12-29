using System.Globalization;
using Triada.Api;
using Triada.Data;

namespace Triada.Data;

/// <summary>
/// Напоминания сотрудникам: окончание абонементов, неотмеченные занятия,
/// новые заявки на оплату, пробные на сегодня и состояние резервных копий.
/// </summary>
public sealed class ReminderWorker : BackgroundService
{
    private readonly Db _db;
    private readonly ILogger<ReminderWorker> _logger;

    public ReminderWorker(Db db, ILogger<ReminderWorker> logger)
    {
        _db = db;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await Task.Delay(TimeSpan.FromSeconds(20), stoppingToken); }
        catch (OperationCanceledException) { return; }

        while (!stoppingToken.IsCancellationRequested)
        {
            try { Run(); }
            catch (Exception ex) { _logger.LogError(ex, "Reminder worker error"); }
            try { await RunDebtRemindersAsync(stoppingToken); }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) { _logger.LogError(ex, "Debt reminder error"); }
            // автоплатежи — тоже раз в день, рядом с напоминаниями
            try { using var c = _db.Open(); await OnlinePayments.RunAutopayAsync(c, _logger); }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) { _logger.LogError(ex, "Autopay error"); }
            // автоматическая сверка онлайн-платежей с ЮKassa — раз в день за вчера
            try { using var c = _db.Open(); await OnlinePayments.RunDailyReconcileAsync(c, _logger); }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) { _logger.LogError(ex, "Reconcile error"); }

            try { await Task.Delay(TimeSpan.FromMinutes(10), stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>
    /// Напоминания семье о долге со ссылкой на онлайн-оплату: раз в несколько дней
    /// (настройка online_reminder_days). Повтор проверяем по журналу уведомлений.
    /// </summary>
    private async Task RunDebtRemindersAsync(CancellationToken ct)
    {
        using var c = _db.Open();
        if (!Notify.Enabled(c) || !OnlinePayments.Ready(c)) return;
        if (OnlinePayments.Setting(c, "online_reminders_enabled").Trim() != "1") return;
        var days = 5;
        if (int.TryParse(OnlinePayments.Setting(c, "online_reminder_days").Trim(), out var d) && d is >= 1 and <= 60) days = d;
        var cutoff = DateTime.Today.AddDays(-(days - 1)).ToString("yyyy-MM-dd");
        var today = Db.Today();
        var returnUrl = OnlinePayments.Setting(c, "online_payments_return_url").Trim();
        foreach (var debtRow in DashboardApi.Debtors(c))
        {
            if (ct.IsCancellationRequested) return;
            var sid = Convert.ToInt64(debtRow["id"]);
            var debt = Math.Round(Convert.ToDouble(debtRow["total_debt"]), 2);
            if (debt <= 0.01) continue;
            // уже напоминали в этом интервале — пропускаем
            if (c.Long("SELECT COUNT(*) FROM notifications WHERE dedupe_key LIKE @p AND created_at>=@cutoff",
                    ("@p", $"online-debt-reminder:{sid}:%"), ("@cutoff", cutoff)) > 0) continue;
            var url = "";
            try
            {
                if (returnUrl.Length > 0)
                {
                    var (link, _) = await OnlinePayments.GetOrCreateDebtLinkAsync(c, 0, returnUrl, sid, debt);
                    url = (Convert.ToString(link?["confirmation_url"]) ?? "").Trim();
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "debt reminder link for student {Student} failed", sid);
            }
            var body = url.Length > 0
                ? OnlinePayments.PayLinkText(c, "задолженность по обучению", debt, url)
                : $"Задолженность: {debt:0.##} ₽. Оплатите онлайн в разделе «Оплата» кабинета.";
            Notify.StudentFamily(c, sid, "payments", "info", "Напоминаем об оплате", body,
                $"online-debt-reminder:{sid}:{today}", "#/me-payments");
        }
    }

    /// <summary>Преподаватели занятия: поле trainer_id и список trainer_ids.</summary>
    private static IEnumerable<long> TrainersOf(Dictionary<string, object?> row)
    {
        var ids = new HashSet<long>();
        if (row.TryGetValue("trainer_id", out var single) && single is not null)
            if (long.TryParse(Convert.ToString(single), out var id)) ids.Add(id);
        if (row.TryGetValue("trainer_ids", out var many) && many is not null)
            foreach (var part in (Convert.ToString(many) ?? "").Split(',',
                         StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                if (long.TryParse(part, out var id)) ids.Add(id);
        return ids;
    }

    public void Run()
    {
        using var c = _db.Open();
        if (!Notify.Enabled(c)) return;
        var today = Db.Today();
        var now = DateTime.Now;
        var dayKey = today.Replace("-", "");

        var days = Notify.Int(c, "notify_subscription_days", 7);
        foreach (var row in c.Rows("""
            SELECT s.id, s.student_id, s.ends_on, s.lessons_left, u.full_name AS student_name,
                   t.name AS tariff_name, g.name AS group_name
            FROM subscriptions s JOIN users u ON u.id=s.student_id
            LEFT JOIN tariffs t ON t.id=s.tariff_id
            LEFT JOIN groups g ON g.id=s.group_id
            WHERE s.status='active' AND s.ends_on<>'' AND s.ends_on>=@today AND s.ends_on<=@limit
            """, ("@today", today), ("@limit", DateTime.Today.AddDays(days).ToString("yyyy-MM-dd"))))
        {
            var left = Convert.ToInt64(row["lessons_left"]);
            Notify.Staff(c, "warning", "Абонемент заканчивается",
                $"{row["student_name"]}: «{row["tariff_name"]}»{(row["group_name"] is null ? "" : " · " + row["group_name"])} " +
                $"до {row["ends_on"]}, осталось {left} зан.",
                "#/subscriptions", $"sub-expiring:{row["id"]}:{dayKey}", "subscriptions");
            Notify.StudentFamily(c, Convert.ToInt64(row["student_id"]), "subscriptions", "info",
                "Абонемент заканчивается",
                $"«{row["tariff_name"]}» действует до {row["ends_on"]}, осталось {left} зан. " +
                "Продлить абонемент можно у администратора школы.",
                $"sub-expiring-family:{row["id"]}:{dayKey}");
        }

        var hours = Notify.Int(c, "notify_unmarked_hours", 24);
        var overdue = c.Rows("""
            SELECT l.id, l.starts_at, g.name AS group_name,
                   CASE WHEN l.trainer_id IS NULL OR l.trainer_id=0 THEN g.trainer_id ELSE l.trainer_id END AS trainer_id,
                   CASE WHEN l.trainer_ids<>'' THEN l.trainer_ids ELSE g.trainer_ids END AS trainer_ids
            FROM lessons l LEFT JOIN groups g ON g.id=l.group_id
            WHERE l.status='planned' AND datetime(l.starts_at) < datetime(@limit)
            ORDER BY l.starts_at LIMIT 30
            """, ("@limit", now.AddHours(-hours).ToString("yyyy-MM-ddTHH:mm")));
        foreach (var row in overdue)
        {
            var body = $"Занятие «{row["group_name"]}» {row["starts_at"]}: отметьте посещения или завершите занятие.";
            var key = $"lesson-unmarked:{row["id"]}";
            // владелец и администраторы видят все занятия
            Notify.Send(c, "attendance", new[] { "owner", "admin" }, "warning",
                "Не отмечены посещения", body, "#/calendar", key);
            // преподаватель получает только свои занятия
            Notify.SendUsers(c, "attendance", TrainersOf(row), "warning",
                "Не отмечены посещения", body, "#/calendar", key);
        }

        // Ученик и родители: прошедшие занятия, которые они ещё не подтвердили.
        // Одно напоминание на ученика в день, только за последние дни.
        if (Notify.ConfirmEnabled(c))
        {
            var confirmDays = Math.Clamp(Notify.Int(c, "notify_confirm_days", 14), 1, 60);
            foreach (var row in c.Rows("""
                SELECT e.student_id, COUNT(*) AS n
                FROM lessons l JOIN enrollments e ON e.group_id=l.group_id AND e.active=1
                WHERE l.status<>'cancelled' AND l.starts_at < @now
                  AND substr(l.starts_at,1,10) >= @from
                  AND NOT EXISTS (SELECT 1 FROM attendance_confirm ac
                                  WHERE ac.lesson_id=l.id AND ac.student_id=e.student_id)
                GROUP BY e.student_id
                """, ("@now", now.ToString("yyyy-MM-ddTHH:mm")),
                ("@from", DateTime.Today.AddDays(-confirmDays).ToString("yyyy-MM-dd"))))
            {
                var n = Convert.ToInt64(row["n"]);
                Notify.StudentFamily(c, Convert.ToInt64(row["student_id"]), "attendance_confirm", "info",
                    "Подтвердите посещение занятий",
                    $"Прошедших занятий без подтверждения: {n}. Откройте «Расписание» и отметьте «Был» или «Не был».",
                    $"attendance-confirm:{row["student_id"]}:{dayKey}", link: "#/me-schedule");
            }
        }

        // Домашние задания: срок завтра и просроченные — ученику и родителям, кто ещё не отметил.
        var tomorrow = DateTime.Today.AddDays(1).ToString("yyyy-MM-dd");
        foreach (var row in c.Rows("""
            SELECT h.id, h.title, h.due_on, e.student_id
            FROM homework h JOIN enrollments e ON e.group_id=h.group_id AND e.active=1
            WHERE h.due_on=@tomorrow
              AND NOT EXISTS (SELECT 1 FROM homework_done d
                              WHERE d.homework_id=h.id AND d.student_id=e.student_id AND d.done=1)
            UNION
            SELECT h.id, h.title, h.due_on, h.student_id
            FROM homework h
            WHERE h.student_id IS NOT NULL AND h.due_on=@tomorrow
              AND NOT EXISTS (SELECT 1 FROM homework_done d
                              WHERE d.homework_id=h.id AND d.student_id=h.student_id AND d.done=1)
            """, ("@tomorrow", tomorrow)))
        {
            var sid = Convert.ToInt64(row["student_id"]);
            Notify.StudentFamily(c, sid, "homework", "info", "Срок задания завтра",
                $"«{row["title"]}» · срок {row["due_on"]}. Отметьте «Сделано», когда выполните.",
                $"homework-due:{row["id"]}:{sid}:{row["due_on"]}", "#/me-homework");
        }
        foreach (var row in c.Rows("""
            SELECT h.id, h.title, h.due_on, e.student_id
            FROM homework h JOIN enrollments e ON e.group_id=h.group_id AND e.active=1
            WHERE h.due_on<>'' AND h.due_on<@today
              AND NOT EXISTS (SELECT 1 FROM homework_done d
                              WHERE d.homework_id=h.id AND d.student_id=e.student_id AND d.done=1)
            UNION
            SELECT h.id, h.title, h.due_on, h.student_id
            FROM homework h
            WHERE h.student_id IS NOT NULL AND h.due_on<>'' AND h.due_on<@today
              AND NOT EXISTS (SELECT 1 FROM homework_done d
                              WHERE d.homework_id=h.id AND d.student_id=h.student_id AND d.done=1)
            """, ("@today", today)))
        {
            var sid = Convert.ToInt64(row["student_id"]);
            Notify.StudentFamily(c, sid, "homework", "warning", "Задание просрочено",
                $"«{row["title"]}» · срок был {row["due_on"]}. Отметьте «Сделано», когда выполните.",
                $"homework-overdue:{row["id"]}:{sid}", "#/me-homework");
        }

        foreach (var row in c.Rows("""
            SELECT COUNT(*) AS n FROM payment_requests
            WHERE status='new' AND datetime(created_at) < datetime('now','-1 day')
            """))
        {
            var n = Convert.ToInt64(row["n"]);
            if (n > 0)
                Notify.Staff(c, "info", "Заявки на оплату ждут решения",
                    $"Новых заявок больше суток: {n}.", "#/requests", $"requests-waiting:{dayKey}", "requests");
        }

        // Обещанная оплата: в назначенный день напоминаем семье, после срока — владельцу.
        foreach (var d in DashboardApi.Debtors(c))
        {
            var promise = Convert.ToString(d["promise_on"]) ?? "";
            if (promise.Length == 0) continue;
            var sid = Convert.ToInt64(d["id"]);
            var debt = Convert.ToDouble(d["total_debt"]);
            if (promise == today)
                Notify.StudentFamily(c, sid, "payments", "info", "Сегодня день оплаты",
                    $"Вы обещали оплатить занятия до {promise}. Задолженность: {debt:0.##} ₽. " +
                    "Оплатите или сообщите об оплате в разделе «Оплата».",
                    $"promise-today:{sid}:{dayKey}", link: "#/me-payments");
            else if (string.CompareOrdinal(promise, today) < 0)
                Notify.Owner(c, "warning", "Обещанная оплата не поступила",
                    $"{d["full_name"]}: обещали оплатить {promise}, долг {debt:0.##} ₽.",
                    "#/debtors", $"promise-overdue:{sid}:{dayKey}", "requests");
        }

        if (c.Long("SELECT COUNT(*) FROM trials WHERE status IN ('new','scheduled') AND scheduled_at LIKE @d",
                ("@d", today + "%")) > 0)
            Notify.Staff(c, "info", "Пробные занятия сегодня",
                "На сегодня запланированы пробные занятия. Проверьте воронку пробных.",
                "#/students", $"trials-today:{dayKey}", "trials");

        // Пробные: привязанный ученик с действующим абонементом — уже купил.
        var trialNow = Db.Now();
        c.Exec("""
            UPDATE trials SET status='converted', updated_at=@now
            WHERE status='attended' AND student_id IS NOT NULL
              AND EXISTS (SELECT 1 FROM subscriptions s
                          WHERE s.student_id=trials.student_id AND s.status IN ('active','frozen'))
            """, ("@now", trialNow));
        // Пробное пройдено, а абонемента нет два дня — напоминание владельцу.
        var trialCut = DateTime.Now.AddDays(-2).ToString("yyyy-MM-dd HH:mm:ss");
        foreach (var row in c.Rows("""
            SELECT id, name, phone, scheduled_at FROM trials
            WHERE status='attended' AND updated_at<>'' AND updated_at<=@cut
            """, ("@cut", trialCut)))
        {
            var phone = (Convert.ToString(row["phone"]) ?? "").Trim();
            var when = (Convert.ToString(row["scheduled_at"]) ?? "").Replace('T', ' ');
            Notify.Owner(c, "warning", "Пробное без абонемента",
                $"{row["name"]}{(phone.Length > 0 ? ", " + phone : "")}: пробное {when}, абонемент не оформлен. " +
                "Позвоните и предложите абонемент.",
                "#/students", $"trial-unsold:{row["id"]}", "trials");
        }

        var backup = BackupStore.ReadStatus(_db);
        var alertHours = Notify.Int(c, "backup_alert_hours", 36);
        var stale = backup.LastSuccessAt.Length == 0;
        if (!stale && DateTime.TryParse(backup.LastSuccessAt, out var at))
            stale = (now - at).TotalHours > alertHours;
        if (backup.LastError.Length > 0)
            Notify.Monitoring(c, "alert", "Резервная копия не создана",
                backup.LastError, "#/monitoring", $"backup-error:{dayKey}", "backup");
        else if (stale)
            Notify.Monitoring(c, "alert", "Резервная копия устарела",
                backup.LastSuccessAt.Length == 0
                    ? "Проверенных копий ещё нет."
                    : $"Последняя копия: {backup.LastSuccessAt}.",
                "#/monitoring", $"backup-stale:{dayKey}", "backup");
        else if (backup.ExternalDir.Length > 0 && backup.ExternalError.Length > 0)
            Notify.Monitoring(c, "alert", "Внешняя копия не создана",
                backup.ExternalError, "#/monitoring", $"backup-external:{dayKey}", "backup");

        // Компьютер и диск: пороги задаются в настройках школы.
        var diskLimitGb = Math.Clamp(Notify.Int(c, "alert_disk_free_gb", 5), 1, 1000);
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(_db.FilePath)) ?? "/";
            var drive = new DriveInfo(root);
            var freeGb = drive.AvailableFreeSpace / 1024d / 1024d / 1024d;
            if (drive.TotalSize > 0 && freeGb < diskLimitGb)
                Notify.Monitoring(c, "alert", "Мало места на диске",
                    $"Свободно {freeGb:0.#} ГБ из {drive.TotalSize / 1024d / 1024d / 1024d:0.#} ГБ (порог {diskLimitGb} ГБ). " +
                    "Проверьте резервные копии, обновления и скриншоты обращений.",
                    "#/monitoring", $"disk-low:{dayKey}");
        }
        catch { /* диск может быть недоступен */ }

        var machine = MachineStats.Read();
        var memoryLimit = Math.Clamp(Notify.Int(c, "alert_memory_percent", 90), 50, 100);
        if (machine.MemoryLoadPercent >= memoryLimit)
            Notify.Monitoring(c, "alert", "Высокая загрузка памяти",
                $"Память компьютера занята на {machine.MemoryLoadPercent}% (порог {memoryLimit}%). " +
                "Закройте лишние программы или перезагрузите ПК.",
                "#/monitoring", $"memory-high:{dayKey}");
        var cpuLimit = Math.Clamp(Notify.Int(c, "alert_cpu_percent", 90), 50, 100);
        if (machine.CpuPercent is double cpu && cpu >= cpuLimit)
            Notify.Monitoring(c, "alert", "Высокая загрузка процессора",
                $"Процессор компьютера загружен на {cpu:0.#}% (порог {cpuLimit}%).",
                "#/monitoring", $"cpu-high:{dayKey}");

        // Срок хранения скриншотов обращений: старые файлы удаляются, текст остаётся.
        var cleanupDay = Convert.ToString(c.Scalar("SELECT value FROM settings WHERE key='privacy_cleanup_day'")) ?? "";
        if (cleanupDay != dayKey)
        {
            var removed = FeedbackApi.CleanupScreenshots(_db, Notify.Int(c, "privacy_screenshot_days", 180));
            c.Exec("INSERT INTO settings(key,value) VALUES('privacy_cleanup_day',@v) ON CONFLICT(key) DO UPDATE SET value=@v",
                ("@v", dayKey));
            if (removed > 0)
                Notify.Staff(c, "info", "Очищены старые скриншоты обращений",
                    $"Удалено файлов: {removed}. Тексты обращений и ответы сохранены.",
                    "#/feedback", $"screens-clean:{dayKey}", "general");
        }

        // Самопроверка раз в неделю: итог приходит владельцу в уведомления.
        var lastCheck = Convert.ToString(c.Scalar("SELECT value FROM settings WHERE key='selfcheck_last'")) ?? "";
        var due = !DateTime.TryParseExact(lastCheck, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                      DateTimeStyles.None, out var lastDate) || (DateTime.Today - lastDate.Date).TotalDays >= 7;
        if (due)
        {
            OpsApi.SelfCheckResult? result = null;
            try { result = OpsApi.SelfCheck(_db); }
            catch (Exception ex) { _logger.LogError(ex, "Scheduled selfcheck error"); }
            if (result is not null)
            {
                c.Exec("INSERT INTO settings(key,value) VALUES('selfcheck_last',@v) " +
                       "ON CONFLICT(key) DO UPDATE SET value=@v", ("@v", today));
                // Владельцу пишем только о проблемах: при успехе уведомление лишнее.
                if (!result.ok)
                    Notify.Owner(c, "warning", "Самопроверка нашла проблемы",
                        $"Проблем: {result.failed} из {result.total}. Откройте «Мониторинг» → «Самопроверка».",
                        "#/monitoring", $"selfcheck:{today}", "monitoring");
            }
        }
    }
}
