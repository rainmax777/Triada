using System.Text.Json;
using Triada.Data;

namespace Triada.Api;

/// <summary>
/// Подписка устройства на push-уведомления, личные настройки и проверка доставки.
/// Маршруты вне /api/ops: уведомления нужны не только сотрудникам, а любому
/// вошедшему пользователю.
/// </summary>
public static class PushApi
{
    public static void Map(WebApplication app)
    {
        // публичный ключ для applicationServerKey и число подключённых устройств
        app.MapGet("/api/push/key", (HttpContext ctx, Db db) =>
        {
            var user = ctx.Require();
            using var c = db.Open();
            return Api.Ok(new
            {
                key = PushNotifications.PublicKey(c),
                devices = PushNotifications.DeviceCount(c, user.RealId)
            });
        });

        app.MapPost("/api/push/subscribe", async (HttpContext ctx, Db db) =>
        {
            var user = ctx.Require();
            var body = await Api.Body(ctx);
            var endpoint = body.Str("endpoint").Trim();
            var p256dh = "";
            var auth = "";
            if (body.TryGetValue("keys", out var keys) && keys.ValueKind == JsonValueKind.Object)
            {
                if (keys.TryGetProperty("p256dh", out var p) && p.ValueKind == JsonValueKind.String)
                    p256dh = p.GetString() ?? "";
                if (keys.TryGetProperty("auth", out var a) && a.ValueKind == JsonValueKind.String)
                    auth = a.GetString() ?? "";
            }
            if (endpoint.Length == 0) return Api.Fail("Не передан адрес подписки");
            if (await PushNotifications.EndpointErrorAsync(endpoint, ctx.RequestAborted) is { } endpointError)
                return Api.Fail(endpointError);

            using var c = db.Open();
            // браузер присылает подписку при каждом входе: журнал пишем только новым устройством
            var existed = c.Long("SELECT COUNT(*) FROM push_subscriptions WHERE endpoint=@e AND user_id=@u",
                ("@e", endpoint), ("@u", user.RealId)) > 0;
            if (!PushNotifications.Subscribe(c, user.RealId, endpoint, p256dh, auth,
                    ctx.Request.Headers.UserAgent.ToString(), out var error))
                return Api.Fail(error);

            if (!existed)
                Audit.Write(c, user.RealId, "push_subscribe", "push", null,
                    "устройство подключено к уведомлениям");
            return Api.Ok(new { ok = true, devices = PushNotifications.DeviceCount(c, user.RealId) });
        }).AllowDeveloperWrite();

        app.MapPost("/api/push/unsubscribe", async (HttpContext ctx, Db db) =>
        {
            var user = ctx.Require();
            var body = await Api.Body(ctx);
            var endpoint = body.Str("endpoint").Trim();
            using var c = db.Open();
            var removed = PushNotifications.Unsubscribe(c, user.RealId, endpoint);
            if (removed)
                Audit.Write(c, user.RealId, "push_unsubscribe", "push", null,
                    "устройство отключено от уведомлений");
            return Api.Ok(new { ok = true, devices = PushNotifications.DeviceCount(c, user.RealId) });
        }).AllowDeveloperWrite();

        // ---------- устройства пользователя ----------

        // POST, а не GET: адрес подписки — секрет устройства и не должен попадать в журналы
        app.MapPost("/api/push/devices", async (HttpContext ctx, Db db) =>
        {
            var user = ctx.Require();
            var body = await Api.Body(ctx);
            var current = body.Str("endpoint").Trim();
            using var c = db.Open();
            var items = c.Rows("""
                SELECT id, endpoint, user_agent, created_at, last_ok FROM push_subscriptions
                WHERE user_id=@u ORDER BY id DESC
                """, ("@u", user.RealId))
                .Select(r => new
                {
                    id = Convert.ToInt64(r["id"]),
                    name = DeviceName(Convert.ToString(r["user_agent"]) ?? ""),
                    created_at = Convert.ToString(r["created_at"]) ?? "",
                    last_ok = Convert.ToString(r["last_ok"]) ?? "",
                    current = current.Length > 0 &&
                              string.Equals(Convert.ToString(r["endpoint"]), current, StringComparison.Ordinal)
                }).ToList();
            return Api.Ok(new { items, devices = items.Count });
        }).AllowDeveloperWrite();

        app.MapPost("/api/push/revoke", async (HttpContext ctx, Db db) =>
        {
            var user = ctx.Require();
            var body = await Api.Body(ctx);
            if (body.LngOrNull("id") is not long id) return Api.Fail("Не выбрано устройство");
            using var c = db.Open();
            var removed = c.Exec("DELETE FROM push_subscriptions WHERE id=@id AND user_id=@u",
                ("@id", id), ("@u", user.RealId));
            if (removed > 0)
                Audit.Write(c, user.RealId, "push_unsubscribe", "push", id, "устройство отключено из профиля");
            return Api.Ok(new { ok = removed > 0, devices = PushNotifications.DeviceCount(c, user.RealId) });
        }).AllowDeveloperWrite();

        // Квитанция от service worker: плашка показана. Превращает «доставлено»
        // из «push-служба приняла» в «на устройстве действительно появилось».
        app.MapPost("/api/push/receipt", async (HttpContext ctx, Db db, ILogger<ReceiptMarker> logger) =>
        {
            var user = ctx.Require();
            var requested = 0;
            try
            {
                var body = await Api.Body(ctx);
                // новое устройство присылает свой id подписки: показ отмечается только на нём
                var device = body.LngOrNull("device") ?? 0;
                var ids = body.TryGetValue("ids", out var arr) && arr.ValueKind == JsonValueKind.Array
                    ? arr.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Number)
                        .Select(x => x.GetInt64()).Distinct().Take(50).ToList()
                    : new List<long>();
                requested = ids.Count;
                if (ids.Count == 0)
                {
                    logger.LogInformation("Push receipt: user={User} device={Device} requested=0 saved=0 error={Error}",
                        user.RealId, device, "нет id");
                    return Api.Ok(new { ok = true, saved = 0 });
                }
                using var c = db.Open();
                // старый service worker не присылает device: правило разбора — в PushNotifications
                device = PushNotifications.ReceiptDevice(c, user.RealId, ids, device);
                var idList = string.Join(",", ids);
                var saved = 0;
                var error = "";
                if (device > 0)
                    saved = c.Exec($"""
                        UPDATE push_deliveries SET shown_at=@at
                        WHERE user_id=@u AND shown_at='' AND subscription_id=@dev
                          AND notification_id IN ({idList})
                        """, ("@at", Db.Now()), ("@u", user.RealId), ("@dev", device));
                else
                    error = "устройство неизвестно";
                // журнал нужен, чтобы видеть, доходит ли квитанция с телефона
                logger.LogInformation("Push receipt: user={User} device={Device} requested={Requested} saved={Saved} error={Error}",
                    user.RealId, device, requested, saved, error);
                return Api.Ok(new { ok = true, saved });
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Push receipt: user={User} requested={Requested} saved=0 error={Error}",
                    user.RealId, requested, ex.Message);
                return Api.Fail("Квитанция не сохранена", 500);
            }
        }).AllowDeveloperWrite();

        // ---------- личные предпочтения ----------

        app.MapGet("/api/push/prefs", (HttpContext ctx, Db db) =>
        {
            var user = ctx.Require();
            using var c = db.Open();
            var items = Notify.Events.Select(e => new
            {
                key = e.Key,
                title = e.Title,
                hint = e.Hint,
                applicable = Notify.RolesFor(c, e.Key).Contains(user.Role),
                enabled = Notify.Allows(c, e.Key, user.RealId)
            }).ToList();
            return Api.Ok(new { items });
        });

        app.MapPost("/api/push/prefs", async (HttpContext ctx, Db db) =>
        {
            var user = ctx.Require();
            var body = await Api.Body(ctx);
            var evt = body.Str("evt").Trim();
            var def = Notify.Find(evt);
            if (def is null) return Api.Fail("Неизвестное событие");
            using var c = db.Open();
            c.Exec("""
                INSERT INTO notification_prefs(user_id, evt, enabled) VALUES(@u, @e, @on)
                ON CONFLICT(user_id, evt) DO UPDATE SET enabled=excluded.enabled
                """, ("@u", user.RealId), ("@e", def.Key), ("@on", body.Bool("enabled", true) ? 1 : 0));
            Audit.Write(c, user.RealId, "notification_prefs", "push", null,
                $"{def.Key}={(body.Bool("enabled", true) ? "вкл" : "выкл")}");
            return Api.Ok(new { ok = true });
        }).AllowDeveloperWrite();

        // ---------- «Настройка сообщений» ----------

        app.MapGet("/api/admin/notifications/overview", (HttpContext ctx, Db db) =>
        {
            ctx.Require("owner");
            using var c = db.Open();
            var since = DateTime.Now.AddHours(-24).ToString("yyyy-MM-dd HH:mm:ss");

            var events = Notify.Events.Select(e => new
            {
                key = e.Key,
                title = e.Title,
                hint = e.Hint,
                defaults = e.Roles,
                enabled = Notify.RolesFor(c, e.Key)
            }).ToList();

            var roles = Notify.Roles.Select(role => new
            {
                role,
                users = c.Long("SELECT COUNT(*) FROM users WHERE role=@r AND active=1", ("@r", role)),
                ready = c.Long("""
                    SELECT COUNT(DISTINCT s.user_id) FROM push_subscriptions s
                    JOIN users u ON u.id=s.user_id WHERE u.role=@r AND u.active=1
                    """, ("@r", role))
            }).ToList();

            var recent = c.Rows("""
                SELECT id, kind, title, body, created_at, push_state, user_id,
                  (SELECT COUNT(*) FROM push_deliveries d WHERE d.notification_id=notifications.id) AS deliveries,
                  (SELECT COUNT(*) FROM push_deliveries d WHERE d.notification_id=notifications.id
                     AND d.status IN ('sent','digest')) AS delivered,
                  (SELECT COUNT(*) FROM push_deliveries d WHERE d.notification_id=notifications.id
                     AND d.status IN ('failed','gone')) AS failed,
                  (SELECT COUNT(*) FROM push_deliveries d WHERE d.notification_id=notifications.id
                     AND d.shown_at<>'') AS shown,
                  (SELECT d.error FROM push_deliveries d WHERE d.notification_id=notifications.id AND d.error<>''
                     ORDER BY d.updated_at DESC LIMIT 1) AS last_error,
                  (SELECT full_name FROM users u WHERE u.id=notifications.user_id) AS user_name
                FROM notifications ORDER BY id DESC LIMIT 15
                """);

            return Api.Ok(new
            {
                events,
                roles,
                quiet = new
                {
                    from = Notify.Int(c, "notify_quiet_from", 22),
                    to = Notify.Int(c, "notify_quiet_to", 8)
                },
                enabled = Notify.Enabled(c),
                // сколько уведомлений хранится у человека; 0 — без ограничения
                keep = Notify.KeepLimit(c),
                // без цифр в плашке: текст остаётся только в приложении
                generic = Notify.Value(c, "notify_generic", "0") == "1",
                push = new
                {
                    devices = c.Long("SELECT COUNT(*) FROM push_subscriptions"),
                    // успешная отправка лишь принята push-службой; shown — плашка реально появилась
                    shown24 = c.Long("SELECT COUNT(*) FROM push_deliveries WHERE shown_at>=@s", ("@s", since)),
                    retry = c.Long("SELECT COUNT(*) FROM push_deliveries WHERE status='retry'"),
                    sent24 = c.Long("SELECT COUNT(*) FROM push_deliveries WHERE status IN ('sent','digest') AND updated_at>=@s",
                        ("@s", since)),
                    failed24 = c.Long("SELECT COUNT(*) FROM push_deliveries WHERE status IN ('failed','gone') AND updated_at>=@s",
                        ("@s", since)),
                    pending = c.Long("SELECT COUNT(*) FROM push_deliveries WHERE status IN ('pending','held','retry')")
                },
                recent = recent.Select(r => new
                {
                    id = Convert.ToInt64(r["id"]),
                    kind = Convert.ToString(r["kind"]) ?? "info",
                    title = Convert.ToString(r["title"]) ?? "",
                    body = Convert.ToString(r["body"]) ?? "",
                    created_at = Convert.ToString(r["created_at"]) ?? "",
                    push_state = Convert.ToString(r["push_state"]) ?? "",
                    user_name = Convert.ToString(r["user_name"]) ?? "",
                    deliveries = Convert.ToInt64(r["deliveries"]),
                    delivered = Convert.ToInt64(r["delivered"]),
                    failed = Convert.ToInt64(r["failed"]),
                    shown = Convert.ToInt64(r["shown"]),
                    last_error = Convert.ToString(r["last_error"]) ?? ""
                }).ToList()
            });
        });

        app.MapPost("/api/admin/notifications/settings", async (HttpContext ctx, Db db) =>
        {
            var owner = ctx.Require("owner");
            var body = await Api.Body(ctx);
            using var c = db.Open();
            var saved = 0;

            if (body.TryGetValue("events", out var events) && events.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in events.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    var key = item.TryGetProperty("key", out var k) && k.ValueKind == JsonValueKind.String
                        ? k.GetString() ?? "" : "";
                    var def = Notify.Find(key);
                    if (def is null) continue;

                    var roles = new List<string>();
                    if (item.TryGetProperty("roles", out var list) && list.ValueKind == JsonValueKind.Array)
                        foreach (var role in list.EnumerateArray())
                            if (role.ValueKind == JsonValueKind.String &&
                                Notify.Roles.Contains(role.GetString() ?? ""))
                                roles.Add(role.GetString()!);

                    c.Exec("INSERT INTO settings(key,value) VALUES(@k,@v) " +
                           "ON CONFLICT(key) DO UPDATE SET value=excluded.value",
                        ("@k", "notify_roles_" + def.Key), ("@v", string.Join(",", roles.Distinct())));
                    saved++;
                }
            }

            // форма присылает короткие имена (quiet_from), а настройка хранится с префиксом
            foreach (var (field, setting) in new[]
                     { ("quiet_from", "notify_quiet_from"), ("quiet_to", "notify_quiet_to") })
            {
                if (!body.TryGetValue(field, out var raw)) continue;
                var text = raw.ValueKind == JsonValueKind.Number ? raw.GetRawText()
                    : raw.ValueKind == JsonValueKind.String ? raw.GetString() ?? "" : "";
                if (!int.TryParse(text, out var hour)) continue;
                c.Exec("INSERT INTO settings(key,value) VALUES(@k,@v) " +
                       "ON CONFLICT(key) DO UPDATE SET value=excluded.value",
                    ("@k", setting), ("@v", Math.Clamp(hour, 0, 23).ToString()));
            }

            if (body.ContainsKey("enabled"))
                c.Exec("INSERT INTO settings(key,value) VALUES('notify_enabled',@v) " +
                       "ON CONFLICT(key) DO UPDATE SET value=excluded.value",
                    ("@v", body.Bool("enabled", true) ? "1" : "0"));

            if (body.ContainsKey("generic"))
                c.Exec("INSERT INTO settings(key,value) VALUES('notify_generic',@v) " +
                       "ON CONFLICT(key) DO UPDATE SET value=excluded.value",
                    ("@v", body.Bool("generic", false) ? "1" : "0"));

            // автоматическое ограничение: старые уведомления сверх лимита удаляются сразу
            if (body.TryGetValue("keep", out var keepRaw))
            {
                var keepText = keepRaw.ValueKind == JsonValueKind.Number ? keepRaw.GetRawText()
                    : keepRaw.ValueKind == JsonValueKind.String ? keepRaw.GetString() ?? "" : "";
                if (int.TryParse(keepText, out var keepValue))
                {
                    var keep = Math.Clamp(keepValue, 0, 3650);
                    c.Exec("INSERT INTO settings(key,value) VALUES('notify_keep',@v) " +
                           "ON CONFLICT(key) DO UPDATE SET value=excluded.value",
                        ("@v", keep.ToString()));
                    Notify.TrimAll(c, keep);
                }
            }

            Audit.Write(c, owner.Id, "settings_update", "settings", null, $"уведомления: событий {saved}");
            return Api.Ok(new { ok = true, saved });
        });

        app.MapPost("/api/admin/notifications/resend", async (HttpContext ctx, Db db) =>
        {
            var owner = ctx.Require("owner");
            var body = await Api.Body(ctx);
            if (body.LngOrNull("id") is not long id) return Api.Fail("Не выбрано уведомление");
            using var c = db.Open();
            var row = c.Row("SELECT title FROM notifications WHERE id=@id", ("@id", id));
            if (row is null) return Api.Fail("Уведомление не найдено", 404);
            var count = PushDelivery.Resend(c, id);
            Audit.Write(c, owner.Id, "notification_resend", "notification", id, $"доставок {count}");
            return Api.Ok(new { ok = true, deliveries = count });
        });

        // «Настройка сообщений»: тестовое сообщение конкретному пользователю.
        // Запись ложится в уведомления, и PushWorker отправляет её на его устройства.
        app.MapPost("/api/admin/notifications/test", async (HttpContext ctx, Db db) =>
        {
            var owner = ctx.Require("owner");
            var body = await Api.Body(ctx);
            var userId = body.LngOrNull("user_id");
            if (userId is null) return Api.Fail("Выберите пользователя");
            var text = body.Str("text").Trim();
            if (text.Length == 0)
                text = "Проверка уведомлений: сообщение отправлено из «Настройка сообщений».";
            if (text.Length > PushNotifications.MaxBodyChars)
                return Api.Fail($"Текст до {PushNotifications.MaxBodyChars} символов");

            using var c = db.Open();
            var target = c.Row("SELECT id, full_name, role FROM users WHERE id=@id AND active=1", ("@id", userId));
            if (target is null) return Api.Fail("Пользователь не найден", 404);

            // ссылка ведёт туда, куда получатель действительно может попасть:
            // ученику и родителю — в личные уведомления, персоналу — в уведомления
            var role = Convert.ToString(target["role"]) ?? "";
            var link = Notify.LinkFor(role, "#/notifications");
            Notify.Add(c, userId.Value, "test", "Тестовое сообщение", text, link);
            var devices = PushNotifications.DeviceCount(c, userId.Value);
            Audit.Write(c, owner.Id, "notification_test", "user", userId, $"devices={devices} link={link}");
            return Api.Ok(new
            {
                ok = true,
                name = Convert.ToString(target["full_name"]) ?? "",
                link,
                devices
            });
        }).AllowDeveloperWrite();
    }

    /// <summary>Понятное имя устройства по строке браузера (полный UA в интерфейсе не нужен).</summary>
    private static string DeviceName(string userAgent)
    {
        var ua = userAgent ?? "";
        var browser = ua.Contains("YaBrowser") ? "Яндекс.Браузер"
            : ua.Contains("Edg/") ? "Microsoft Edge"
            : ua.Contains("OPR/") ? "Opera"
            : ua.Contains("Firefox") ? "Firefox"
            : ua.Contains("Chrome") ? "Chrome"
            : ua.Contains("Safari") ? "Safari"
            : "Браузер";
        var system = ua.Contains("iPhone") ? "iPhone"
            : ua.Contains("iPad") ? "iPad"
            : ua.Contains("Android") ? "Android"
            : ua.Contains("Windows") ? "Windows"
            : ua.Contains("Mac OS") ? "macOS"
            : ua.Contains("Linux") ? "Linux"
            : "";
        return system.Length > 0 ? $"{browser} · {system}" : browser;
    }

    // нужен только как типовой параметр для ILogger в minimal API
    public sealed class ReceiptMarker { }
}
