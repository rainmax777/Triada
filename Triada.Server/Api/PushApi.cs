using System.Text.Json;
using Triada.Data;

namespace Triada.Api;

/// <summary>
/// Подписка устройства на push-уведомления. Маршруты вне /api/ops: уведомления
/// нужны не только сотрудникам, а любому вошедшему пользователю.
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
            var target = c.Row("SELECT id, full_name FROM users WHERE id=@id AND active=1", ("@id", userId));
            if (target is null) return Api.Fail("Пользователь не найден", 404);

            Notify.Add(c, userId.Value, "test", "Тестовое сообщение", text, "#/ops");
            var devices = PushNotifications.DeviceCount(c, userId.Value);
            Audit.Write(c, owner.Id, "notification_test", "user", userId, $"devices={devices}");
            return Api.Ok(new
            {
                ok = true,
                name = Convert.ToString(target["full_name"]) ?? "",
                devices
            });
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
    }
}
