using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Triada.Data;

namespace Triada.Data;

/// <summary>
/// Рассылает новые уведомления на подписанные устройства. Каждая пара
/// «уведомление × устройство» — отдельная попытка доставки: временные ошибки
/// повторяются с паузой, мёртвые подписки удаляются, ночные сообщения собираются
/// в одну сводку, а состояние доставки видно в «Настройке сообщений».
/// </summary>
public sealed class PushWorker : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan StartupDelay = TimeSpan.FromSeconds(3);
    private static readonly int[] BackoffMinutes = { 1, 5, 20, 60 };
    private const int MaxAttempts = 5;
    // дневной всплеск: сообщения, пришедшие друг за другом, склеиваются короткой паузой
    public const int BurstMinutes = 2;
    public const int RetainReadDays = 90;
    public const int RetainDeliveryDays = 60;
    public const int StaleDeviceDays = 180;

    private readonly Db _db;
    private readonly ILogger<PushWorker> _logger;
    private DateTime _lastHealthCheck = DateTime.MinValue;

    public PushWorker(Db db, ILogger<PushWorker> logger)
    {
        _db = db;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await Task.Delay(StartupDelay, stoppingToken); }
        catch (OperationCanceledException) { return; }

        while (!stoppingToken.IsCancellationRequested)
        {
            try { await RunAsync(stoppingToken); }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { _logger.LogWarning(ex, "Push dispatch failed"); }

            try { await PushSignal.WaitAsync(Interval, stoppingToken); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task RunAsync(CancellationToken token)
    {
        VapidKeys keys;
        using (var c = _db.Open())
        {
            if (!Notify.Enabled(c)) return;
            keys = PushNotifications.EnsureKeys(c);
            Enqueue(c);
        }

        await SendDigestsAsync(keys, token);
        await SendDueAsync(keys, token);

        if (DateTime.UtcNow - _lastHealthCheck > TimeSpan.FromMinutes(10))
        {
            _lastHealthCheck = DateTime.UtcNow;
            try { CheckHealth(); }
            catch (Exception ex) { _logger.LogWarning(ex, "Push health check failed"); }
        }
    }

    // ---------- постановка в очередь ----------

    private void Enqueue(SqliteConnection c)
    {
        // Пустой push_state — запись ещё не ставили в очередь. Час ограничивает пачку
        // после долгого простоя: всё, что старше, остаётся только в кабинете.
        var pending = c.Rows("""
            SELECT id, user_id, kind FROM notifications
            WHERE read_at='' AND push_state=''
              AND datetime(created_at) >= datetime('now','localtime','-1 hour')
            ORDER BY id LIMIT 200
            """);
        var quiet = QuietWindow(c);

        foreach (var row in pending)
        {
            var id = Convert.ToInt64(row["id"]);
            var userId = Convert.ToInt64(row["user_id"]);
            var kind = Convert.ToString(row["kind"]) ?? "info";

            var subscriptions = PushNotifications.Subscriptions(c, userId);
            // Ночью ждём конца тихих часов. Тревоги и предупреждения не ждут никогда:
            // короткая пауза для склейки остаётся только у обычных сообщений.
            var important = kind is "alert" or "warning";
            var hold = kind == "alert" ? Hold.None
                : quiet.Active ? Hold.Quiet
                : !important && HasFreshPending(c, userId) ? Hold.Burst
                : Hold.None;
            foreach (var sub in subscriptions)
                c.Exec("""
                    INSERT OR IGNORE INTO push_deliveries
                      (notification_id, subscription_id, user_id, status, next_at, created_at)
                    VALUES(@n, @s, @u, @st, @next, @at)
                    """,
                    ("@n", id), ("@s", sub.Id), ("@u", userId),
                    ("@st", hold == Hold.None ? "pending" : "held"),
                    ("@next", hold switch
                    {
                        Hold.Quiet => quiet.Until,
                        Hold.Burst => DateTime.Now.AddMinutes(BurstMinutes).ToString("yyyy-MM-dd HH:mm:ss"),
                        _ => ""
                    }), ("@at", Db.Now()));

            c.Exec("UPDATE notifications SET push_state=@v WHERE id=@id",
                ("@v", subscriptions.Count == 0 ? "nodevices" : "queued"), ("@id", id));
        }
    }

    private enum Hold { None, Quiet, Burst }

    /// <summary>У человека уже есть свежая доставка в очереди: новую ставим рядом, чтобы ушла сводкой.</summary>
    private static bool HasFreshPending(SqliteConnection c, long userId)
        => c.Long("""
            SELECT COUNT(*) FROM push_deliveries
            WHERE user_id=@u AND status IN ('pending','retry','held') AND created_at>=@since
            """,
            ("@u", userId),
            ("@since", DateTime.Now.AddMinutes(-BurstMinutes).ToString("yyyy-MM-dd HH:mm:ss"))) > 0;

    /// <summary>Тихие часы: ночные сообщения не будят, если это не алерт.</summary>
    private static (bool Active, string Until) QuietWindow(SqliteConnection c)
    {
        var from = Math.Clamp(Notify.Int(c, "notify_quiet_from", 22), 0, 23);
        var to = Math.Clamp(Notify.Int(c, "notify_quiet_to", 8), 0, 23);
        return InQuietWindow(from, to, DateTime.Now);
    }

    /// <summary>Правило окна без базы и без часов: вынесено ради тестов границ.</summary>
    public static (bool Active, string Until) InQuietWindow(int from, int to, DateTime now)
    {
        if (from == to) return (false, "");
        var start = now.Date.AddHours(from);
        var end = now.Date.AddHours(to);
        if (from < to)
            return now >= start && now < end
                ? (true, end.ToString("yyyy-MM-dd HH:mm:ss"))
                : (false, "");
        // окно через полночь: 22:00 → 08:00
        if (now >= start) return (true, end.AddDays(1).ToString("yyyy-MM-dd HH:mm:ss"));
        if (now < end) return (true, end.ToString("yyyy-MM-dd HH:mm:ss"));
        return (false, "");
    }

    // ---------- сводка за тихие часы ----------

    private async Task SendDigestsAsync(VapidKeys keys, CancellationToken token)
    {
        List<Dictionary<string, object?>> groups;
        using (var c = _db.Open())
            groups = c.Rows("""
                SELECT d.user_id, d.subscription_id, COUNT(DISTINCT d.notification_id) AS n,
                       s.endpoint, s.p256dh, s.auth
                FROM push_deliveries d
                JOIN push_subscriptions s ON s.id = d.subscription_id
                WHERE d.status='held' AND (d.next_at='' OR datetime(d.next_at) <= datetime('now','localtime'))
                GROUP BY d.user_id, d.subscription_id
                """);

        foreach (var group in groups)
        {
            var count = Convert.ToInt32(group["n"]);
            var userId = Convert.ToInt64(group["user_id"]);
            var subId = Convert.ToInt64(group["subscription_id"]);

            if (count < 2)
            {
                // одно сообщение незачем сводить — отправляем как обычно
                using var release = _db.Open();
                release.Exec("UPDATE push_deliveries SET status='pending', next_at='' WHERE user_id=@u AND subscription_id=@s AND status='held'",
                    ("@u", userId), ("@s", subId));
                continue;
            }

            List<long> notificationIds;
            List<string> titles;
            using (var c = _db.Open())
            {
                var held = c.Rows("""
                    SELECT d.notification_id, n.title FROM push_deliveries d
                    JOIN notifications n ON n.id = d.notification_id
                    WHERE d.user_id=@u AND d.subscription_id=@s AND d.status='held'
                    ORDER BY d.id
                    """, ("@u", userId), ("@s", subId));
                notificationIds = held.Select(r => Convert.ToInt64(r["notification_id"])).Distinct().ToList();
                titles = held.Select(r => Convert.ToString(r["title"]) ?? "").Take(3).ToList();
            }

            var payload = JsonSerializer.Serialize(new
            {
                id = 0,
                kind = "info",
                title = $"Накопилось уведомлений: {count}",
                body = string.Join(" · ", titles) + (count > titles.Count ? " и другие" : ""),
                link = "#/notifications",
                tag = "triada-digest"
            });

            var sub = new PushNotifications.Subscription(subId, userId,
                Convert.ToString(group["endpoint"]) ?? "", Convert.ToString(group["p256dh"]) ?? "",
                Convert.ToString(group["auth"]) ?? "");
            // сводка тоже видимая: будим телефон сразу
            var result = await PushNotifications.SendAsync(keys, sub, payload, token, "high");

            using var update = _db.Open();
            if (result.Result == PushResult.Gone)
                update.Exec("DELETE FROM push_subscriptions WHERE id=@id", ("@id", subId));
            update.Exec("""
                UPDATE push_deliveries SET status=@st, attempts=attempts+1, code=@c, error=@e,
                       next_at=@next, updated_at=@at
                WHERE user_id=@u AND subscription_id=@s AND status='held'
                """,
                ("@st", result.Result switch
                {
                    PushResult.Gone => "gone",
                    PushResult.Sent => "digest",
                    _ => "retry"
                }),
                ("@c", result.Code),
                ("@e", result.Result switch
                {
                    PushResult.Gone => "подписка больше не существует",
                    PushResult.Sent => "",
                    _ => "сводка не доставлена"
                }),
                ("@next", result.Result == PushResult.Failed
                    ? DateTime.Now.AddMinutes(5).ToString("yyyy-MM-dd HH:mm:ss") : ""),
                ("@at", Db.Now()), ("@u", userId), ("@s", subId));

            if (result.Result == PushResult.Sent)
                update.Exec("UPDATE push_subscriptions SET last_ok=@at WHERE id=@id",
                    ("@at", Db.Now()), ("@id", subId));

            foreach (var id in notificationIds) PushDelivery.Refresh(update, id);
            if (result.Result == PushResult.Sent)
                _logger.LogInformation("Push digest: {Count} уведомлений одной сводкой", notificationIds.Count);
        }
    }

    // ---------- отправка ----------

    private async Task SendDueAsync(VapidKeys keys, CancellationToken token)
    {
        List<Dictionary<string, object?>> due;
        using (var c = _db.Open())
            due = c.Rows("""
                SELECT d.id, d.notification_id, d.subscription_id, d.user_id, d.attempts,
                       n.kind, n.title, n.body, n.link,
                       s.endpoint, s.p256dh, s.auth
                FROM push_deliveries d
                JOIN notifications n ON n.id = d.notification_id
                JOIN push_subscriptions s ON s.id = d.subscription_id
                WHERE d.status IN ('pending','retry')
                  AND (d.next_at='' OR datetime(d.next_at) <= datetime('now','localtime'))
                  AND d.attempts < @max
                  AND n.read_at=''
                ORDER BY d.id LIMIT 200
                """, ("@max", MaxAttempts));

        // «Без цифр в плашке»: push-провайдер и экран блокировки видят только общий текст
        bool generic;
        using (var g = _db.Open()) generic = Notify.Value(g, "notify_generic", "0") == "1";

        var affected = new HashSet<long>();

        foreach (var row in due)
        {
            var id = Convert.ToInt64(row["id"]);
            var notificationId = Convert.ToInt64(row["notification_id"]);
            var subscriptionId = Convert.ToInt64(row["subscription_id"]);
            var userId = Convert.ToInt64(row["user_id"]);
            var attempts = Convert.ToInt32(row["attempts"]);
            var kind = Convert.ToString(row["kind"]) ?? "info";

            var payload = generic
                ? PushNotifications.Payload(notificationId, kind, "ТриадА",
                    "Новое уведомление в приложении", Convert.ToString(row["link"]) ?? "")
                : PushNotifications.Payload(notificationId, kind,
                    Convert.ToString(row["title"]) ?? "", Convert.ToString(row["body"]) ?? "",
                    Convert.ToString(row["link"]) ?? "");
            // все видимые пуши идут с высоким приоритетом: телефон не откладывает их в спящем режиме
            var urgency = "high";
            var sub = new PushNotifications.Subscription(subscriptionId, userId,
                Convert.ToString(row["endpoint"]) ?? "", Convert.ToString(row["p256dh"]) ?? "",
                Convert.ToString(row["auth"]) ?? "");

            PushResult result;
            var code = 0;
            var error = "";
            try
            {
                (result, code) = await PushNotifications.SendAsync(keys, sub, payload, token, urgency);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                result = PushResult.Failed;
                error = ex.Message;
            }

            using var c = _db.Open();
            if (result == PushResult.Gone)
            {
                c.Exec("DELETE FROM push_subscriptions WHERE id=@id", ("@id", subscriptionId));
                Store(c, id, "gone", attempts + 1, code, "подписка больше не существует", "");
            }
            else if (result == PushResult.Sent)
            {
                Store(c, id, "sent", attempts + 1, code, "", "");
                c.Exec("UPDATE push_subscriptions SET last_ok=@at WHERE id=@id",
                    ("@at", Db.Now()), ("@id", subscriptionId));
            }
            else
            {
                var nextAttempt = attempts + 1;
                if (nextAttempt >= MaxAttempts)
                {
                    Store(c, id, "failed", nextAttempt, code,
                        error.Length > 0 ? error : "push-служба отклонила отправку", "");
                }
                else
                {
                    var pause = BackoffMinutes[Math.Min(nextAttempt - 1, BackoffMinutes.Length - 1)];
                    Store(c, id, "retry", nextAttempt, code,
                        error.Length > 0 ? error : $"код ответа {code}",
                        DateTime.Now.AddMinutes(pause).ToString("yyyy-MM-dd HH:mm:ss"));
                }
            }
            affected.Add(notificationId);
        }

        if (affected.Count == 0) return;
        using var f = _db.Open();
        foreach (var notificationId in affected) PushDelivery.Refresh(f, notificationId);
        _logger.LogInformation("Push: обработано доставок {Count}", due.Count);
    }

    private static void Store(SqliteConnection c, long deliveryId, string status, int attempts, int code,
        string error, string nextAt)
        => c.Exec("""
            UPDATE push_deliveries SET status=@st, attempts=@a, code=@c, error=@e,
                   next_at=@next, updated_at=@at
            WHERE id=@id
            """,
            ("@st", status), ("@a", attempts), ("@c", code), ("@e", error.Length > 300 ? error[..300] : error),
            ("@next", nextAt), ("@at", Db.Now()), ("@id", deliveryId));

    // ---------- наблюдение за самой доставкой ----------

    /// <summary>
    /// Если push физически некому доставлять или за сутки не ушло ни одно сообщение,
    /// владелец и разработчик узнают об этом во внутренних уведомлениях.
    /// </summary>
    private void CheckHealth()
    {
        using var c = _db.Open();
        var day = Db.Today().Replace("-", "");
        Prune(c);

        // Очередь, которая не рассасывается, — признак проблемы, а не нормы
        var old = DateTime.Now.AddHours(-1).ToString("yyyy-MM-dd HH:mm:ss");
        var backlog = c.Long("""
            SELECT COUNT(*) FROM push_deliveries
            WHERE status IN ('pending','retry') AND created_at<=@o
            """, ("@o", old));
        if (backlog >= 20)
            Notify.Monitoring(c, "alert", "Очередь уведомлений не уходит",
                $"Больше часа ждут отправки: {backlog}. Проверьте интернет и подписки устройств.",
                "#/messages", "push-backlog:" + day);
        var devices = c.Long("SELECT COUNT(*) FROM push_subscriptions");
        if (devices == 0)
        {
            Notify.Monitoring(c, "alert", "Ни одно устройство не подключено к уведомлениям",
                "Push получать некому: включите уведомления в «Пароль и профиль» на телефоне или компьютере.",
                "#/messages", "push-no-devices:" + day);
            return;
        }

        var since = DateTime.Now.AddHours(-24).ToString("yyyy-MM-dd HH:mm:ss");
        var failed = c.Long("SELECT COUNT(*) FROM push_deliveries WHERE status IN ('failed','gone') AND updated_at>=@s",
            ("@s", since));
        var sent = c.Long("SELECT COUNT(*) FROM push_deliveries WHERE status IN ('sent','digest') AND updated_at>=@s",
            ("@s", since));
        if (failed > 0 && sent == 0)
            Notify.Monitoring(c, "alert", "Уведомления не доставляются",
                $"За сутки не удалось отправить ни одного push (ошибок: {failed}). Проверьте подписки устройств и интернет.",
                "#/messages", "push-broken:" + day);
    }

    /// <summary>
    /// Уборка старых данных раз в сутки: прочитанные уведомления, завершённые доставки
    /// и устройства без успешной отправки за полгода (их подписка давно не живая).
    /// </summary>
    public static void Prune(SqliteConnection c)
    {
        var day = Db.Today();
        if (Notify.Value(c, "push_pruned_on", "") == day) return;
        string Before(int days) => DateTime.Now.AddDays(-days).ToString("yyyy-MM-dd HH:mm:ss");

        c.Exec("DELETE FROM notifications WHERE read_at<>'' AND created_at<@d",
            ("@d", Before(RetainReadDays)));
        c.Exec("""
            DELETE FROM push_deliveries WHERE created_at<@d
              AND status IN ('sent','digest','failed','gone')
            """, ("@d", Before(RetainDeliveryDays)));
        c.Exec("DELETE FROM push_subscriptions WHERE last_ok<>'' AND last_ok<@d",
            ("@d", Before(StaleDeviceDays)));
        // подписки удалены выше — их доставки больше никому не нужны
        c.Exec("DELETE FROM push_deliveries WHERE subscription_id NOT IN (SELECT id FROM push_subscriptions)");
        c.Exec("INSERT INTO settings(key,value) VALUES('push_pruned_on',@v) " +
               "ON CONFLICT(key) DO UPDATE SET value=excluded.value", ("@v", day));
    }
}

/// <summary>Состояние доставки одного уведомления: сколько ушло, сколько нет.</summary>
public static class PushDelivery
{
    public static void Refresh(SqliteConnection c, long notificationId)
    {
        if (notificationId <= 0) return;
        var total = c.Long("SELECT COUNT(*) FROM push_deliveries WHERE notification_id=@n", ("@n", notificationId));
        if (total == 0) return;
        var ok = c.Long("SELECT COUNT(*) FROM push_deliveries WHERE notification_id=@n AND status IN ('sent','digest')",
            ("@n", notificationId));
        var waiting = c.Long("SELECT COUNT(*) FROM push_deliveries WHERE notification_id=@n AND status IN ('pending','held','retry')",
            ("@n", notificationId));
        var state = waiting > 0 ? "queued"
            : ok == total ? "sent"
            : ok > 0 ? "partial"
            : "failed";
        c.Exec("UPDATE notifications SET push_state=@s WHERE id=@n", ("@s", state), ("@n", notificationId));
    }

    /// <summary>Повторная отправка: сбрасывает попытки и ставит уведомление в очередь.</summary>
    public static int Resend(SqliteConnection c, long notificationId)
    {
        var reset = c.Exec("""
            UPDATE push_deliveries SET status='pending', attempts=0, code=0, error='', next_at='', updated_at=@at
            WHERE notification_id=@n
            """, ("@at", Db.Now()), ("@n", notificationId));
        c.Exec("UPDATE notifications SET push_state='queued' WHERE id=@n AND push_state<>'nodevices'",
            ("@n", notificationId));
        PushSignal.Pulse();
        return reset;
    }
}
