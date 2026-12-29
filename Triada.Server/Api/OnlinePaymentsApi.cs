using System.Data;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Triada.Auth;
using Triada.Data;

namespace Triada.Api;

/// <summary>Онлайн-оплата через ЮKassa: платёж создаётся в сервисе, статус перепроверяется в сервисе.</summary>
public static class OnlinePaymentsApi
{
    public static void Map(WebApplication app)
    {
        // Кабинет: создать платёж и получить ссылку на страницу оплаты ЮKassa.
        app.MapPost("/api/me/online-payments", async (HttpContext ctx, Db db) =>
        {
            var user = ctx.Require("student", "parent");
            // у ученика с родителем оплата по умолчанию закрыта: платит родитель
            if (user.IsStudent && !user.CanPay)
                return Api.Fail("Оплату вносит родитель. Включить оплату ученику может администратор школы.", 403);
            var body = await Api.Body(ctx);
            var studentId = MeApi.ResolveStudent(ctx, db, body.LngOrNull("studentId"));
            if (studentId == 0) return Api.Fail("Ученик не найден");
            using var c = db.Open();
            if (!OnlinePayments.Ready(c))
                return Api.Fail("Онлайн-оплата не подключена. Обратитесь к администратору школы.", 400);

            var tariffId = body.LngOrNull("tariffId");
            var groupId = body.LngOrNull("groupId");
            var invoiceId = body.LngOrNull("invoiceId");
            var subscriptionId = body.LngOrNull("subscriptionId");
            var description = "Оплата обучения";
            var amount = body.Dbl("amount");
            double? leftMax = null; // сколько осталось оплатить по счёту или абонементу
            if (tariffId is not null)
            {
                var offer = MeApi.SubscriptionOffer(c, studentId, tariffId, groupId);
                description = $"Оплата обучения: {offer["tariff_name"]} · {offer["group_name"]}";
                amount = Convert.ToDouble(offer["price"]);
                invoiceId = null;
                subscriptionId = null;
            }
            else if (invoiceId is not null)
            {
                // открытый счёт ученика: сумма не больше остатка по счёту
                var inv = c.Row("SELECT * FROM invoices WHERE id=@id AND student_id=@s",
                    ("@id", invoiceId), ("@s", studentId))
                    ?? throw new ApiException("Счёт не найден", 404);
                if (Convert.ToString(inv["status"]) != "open")
                    throw new ApiException("Счёт уже оплачен или отменён");
                var left = OnlinePayments.InvoiceLeft(c, invoiceId.Value);
                if (left <= 0.01) throw new ApiException("Счёт уже оплачен");
                leftMax = left;
                description = $"Оплата счёта: {inv["title"]}";
                subscriptionId = inv["subscription_id"] is null ? null : Convert.ToInt64(inv["subscription_id"]);
            }
            else if (subscriptionId is not null)
            {
                // долг по действующему абонементу: сумма не больше остатка долга
                var sub = c.Row("""
                    SELECT s.id, s.price, s.amount_paid, s.status, t.name AS tariff_name, g.name AS group_name
                    FROM subscriptions s
                    LEFT JOIN tariffs t ON t.id=s.tariff_id
                    LEFT JOIN groups g ON g.id=s.group_id
                    WHERE s.id=@id AND s.student_id=@s
                    """, ("@id", subscriptionId), ("@s", studentId))
                    ?? throw new ApiException("Абонемент не найден", 404);
                if (Convert.ToString(sub["status"]) is not ("active" or "frozen"))
                    throw new ApiException("Этот абонемент уже не действует");
                var left = OnlinePayments.SubscriptionLeft(sub);
                if (left <= 0.01) throw new ApiException("Абонемент уже оплачен");
                leftMax = left;
                description = "Оплата абонемента: " + OnlinePayments.SubscriptionTitle(sub);
            }
            if (leftMax is not null && amount > leftMax + 0.01)
                throw new ApiException($"Сумма больше остатка: {leftMax:0.##} ₽");
            if (amount <= 0) return Api.Fail("Укажите сумму");
            if (amount > 500000) return Api.Fail("Слишком большая сумма");
            amount = Math.Round(amount, 2);

            // чек 54-ФЗ: контакт берём из формы, иначе из профиля плательщика;
            // проверяем до создания заявки, чтобы не оставлять лишнюю заявку при ошибке
            var receiptContact = OnlinePayments.ReceiptsEnabled(c)
                ? OnlinePayments.ResolveReceiptContact(c, user.RealId, body.Str("contact"))
                : "";

            // один ключ на открытую форму: повтор после обрыва связи вернёт тот же ответ
            var idemResponse = ClaimIdem(c, ctx, user.Id, "online_payment",
                "Платёж уже создаётся. Попробуйте через минуту.", out var idemKey);
            if (idemResponse is not null) return idemResponse;

            long onlineId = 0;
            long requestId = 0;
            Dictionary<string, object?>? existing;
            try
            {
                // Блокировка на запись: два одновременных запроса не создадут два платежа.
                using var tx = c.BeginTransaction(IsolationLevel.Serializable, deferred: false);
                // уже ожидающий платёж на ту же группу, тариф и сумму не дублируем.
                // «Создаётся» считаем живым только несколько минут: если сервер упал
                // посреди создания, старый черновик не должен блокировать оплату навсегда.
                existing = c.Row("""
                    SELECT * FROM online_payments
                    WHERE student_id=@s
                      AND (status IN ('waiting','processing')
                           OR (status='pending' AND created_at>=@fresh))
                      AND COALESCE(tariff_id,0)=COALESCE(@t,0)
                      AND COALESCE(group_id,0)=COALESCE(@g,0)
                      AND COALESCE(invoice_id,0)=COALESCE(@i,0)
                      AND COALESCE(subscription_id,0)=COALESCE(@sub,0)
                      AND ABS(amount-@a)<0.005
                      AND (@rc='' OR receipt_contact=@rc)
                    ORDER BY id DESC LIMIT 1
                    """, ("@s", studentId), ("@t", tariffId), ("@g", groupId),
                    ("@i", invoiceId), ("@sub", subscriptionId), ("@a", amount), ("@rc", receiptContact),
                    ("@fresh", DateTime.Now.AddMinutes(-5).ToString("yyyy-MM-dd HH:mm:ss")));
                if (existing is null)
                {
                    (requestId, amount) = MeApi.CreatePaymentRequest(c, user.Id, studentId,
                        tariffId, groupId, amount, "online", body.Str("comment"),
                        subscriptionId, invoiceId);
                    var requestSubscriptionId = c.Scalar("SELECT subscription_id FROM payment_requests WHERE id=@id", ("@id", requestId));
                    onlineId = c.Insert("online_payments", new Dictionary<string, object?>
                    {
                        ["student_id"] = studentId,
                        ["created_by"] = user.Id,
                        ["payment_request_id"] = requestId,
                        ["tariff_id"] = tariffId,
                        ["group_id"] = groupId,
                        ["subscription_id"] = requestSubscriptionId,
                        ["invoice_id"] = invoiceId,
                        ["amount"] = amount,
                        ["currency"] = "RUB",
                        ["provider"] = "yookassa",
                        ["receipt_contact"] = receiptContact,
                        ["status"] = "pending",
                        ["description"] = description,
                        ["created_at"] = Db.Now(),
                        ["updated_at"] = Db.Now()
                    });
                }
                tx.Commit();
            }
            catch
            {
                ReleaseIdem(c, idemKey, user.Id);
                throw;
            }

            if (existing is not null)
            {
                var url = Convert.ToString(existing["confirmation_url"]) ?? "";
                if (Convert.ToString(existing["status"]) == "waiting" && url.Length > 0)
                {
                    // возвращаем ту же ссылку на оплату, новую заявку не создаём
                    var same = new
                    {
                        id = Convert.ToInt64(existing["id"]),
                        amount = Convert.ToDouble(existing["amount"]),
                        status = "waiting",
                        confirmation_url = url
                    };
                    SaveIdem(c, idemKey, user.Id, same);
                    return Api.Ok(same);
                }
                ReleaseIdem(c, idemKey, user.Id);
                return Api.Fail("Платёж уже создаётся. Попробуйте через минуту.", 409);
            }

            var returnUrl = OnlinePayments.ReturnUrl(c, ctx.Request);

            // сохранить карту для автоплатежей (только при оплате картой; работает и без чека)
            var saveMethod = OnlinePayments.AutopayEnabled(c) && body.ContainsKey("save_method") &&
                (body["save_method"].ValueKind == JsonValueKind.True || body.Str("save_method") is "1" or "true");
            if (saveMethod) c.Exec("UPDATE online_payments SET save_method=1 WHERE id=@id", ("@id", onlineId));

            var (shopId, secret) = OnlinePayments.Credentials(c);
            var result = await YooKassa.CreatePaymentAsync(shopId, secret, amount, returnUrl, description,
                new Dictionary<string, string>
                {
                    ["student_id"] = studentId.ToString(CultureInfo.InvariantCulture),
                    ["online_payment_id"] = onlineId.ToString(CultureInfo.InvariantCulture)
                }, $"online-payment-{onlineId}", receiptContact, OnlinePayments.VatCode(c),
                savePaymentMethod: saveMethod);
            if (!result.Ok)
            {
                var error = result.Error ?? "Платёжный сервис недоступен";
                c.Exec("UPDATE online_payments SET status='failed', error=@e, updated_at=@at WHERE id=@id",
                    ("@e", error), ("@at", Db.Now()), ("@id", onlineId));
                OnlinePayments.RejectRequest(c, requestId, "Платёжный сервис не принял платёж");
                Audit.Write(c, user.Id, "online_payment_failed", "online_payment", onlineId, error);
                OnlinePayments.NotifyStaff(c, onlineId, studentId, "warning", "Онлайн-оплата не создана",
                    $"{amount:0.##} ₽ · {error}", "failed");
                ReleaseIdem(c, idemKey, user.Id);
                return Api.Fail("Не удалось создать платёж: " + error, 502);
            }

            c.Exec(@"UPDATE online_payments
                SET provider_payment_id=@p, confirmation_url=@u, status='waiting', updated_at=@at
                WHERE id=@id",
                ("@p", result.PaymentId ?? ""), ("@u", result.ConfirmationUrl ?? ""),
                ("@at", Db.Now()), ("@id", onlineId));
            Audit.Write(c, user.Id, "online_payment_create", "online_payment", onlineId, $"{amount}");
            var payload = new
            {
                id = onlineId,
                amount,
                status = "waiting",
                confirmation_url = result.ConfirmationUrl ?? ""
            };
            SaveIdem(c, idemKey, user.Id, payload);
            return Api.Ok(payload);
        });

        // Кабинет: список своих онлайн-платежей.
        app.MapGet("/api/me/online-payments", (HttpContext ctx, Db db) =>
        {
            var user = ctx.Require();
            var studentId = MeApi.ResolveStudent(ctx, db, QueryId(ctx, "studentId"));
            if (studentId == 0) return Api.Ok(Array.Empty<object>());
            using var c = db.Open();
            var rows = c.Rows("""
                SELECT id, student_id, amount, currency, provider, status, description,
                       confirmation_url, payment_id, paid_at, error, created_at, updated_at,
                       expires_at, receipt_contact, receipt_state, autopay
                FROM online_payments WHERE student_id=@s ORDER BY id DESC LIMIT 20
                """, ("@s", studentId));
            return Api.Ok(Api.MaskMoney(user, rows));
        });

        // Кабинет: проверить платёж в ЮKassa, если уведомление не дошло.
        app.MapPost("/api/me/online-payments/{id:long}/sync", async (HttpContext ctx, Db db, long id) =>
        {
            var user = ctx.Require("student", "parent", "owner");
            using var c = db.Open();
            var row = c.Row("SELECT * FROM online_payments WHERE id=@id", ("@id", id));
            if (row is null) return Api.Fail("Платёж не найден", 404);
            // проверяет доступ: ученик — только к своим платежам, родитель — к платежам своих детей
            MeApi.ResolveStudent(ctx, db, Convert.ToInt64(row["student_id"]));
            // защита от повторных ручных проверок: одну оплату проверяем не чаще раза в 10 секунд
            if (!OnlinePayments.ClaimManualSync(c, id))
                return Api.Fail(OnlinePayments.SyncTooOftenMessage, 429);
            var (updated, error, _) = await OnlinePayments.SyncAsync(c, id, 0);
            if (error is not null) return Api.Fail(error);
            if (Api.FinanceHidden(user)) Api.MaskMoney(updated!);
            return Api.Ok(updated!);
        });

        // Уведомление от ЮKassa. Вход не нужен, но тело не доверенное:
        // статус и сумму всегда перепроверяем запросом в ЮKassa.
        app.MapPost("/api/payments/yookassa/webhook", async (HttpContext ctx, Db db) =>
        {
            string raw;
            using (var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8))
                raw = await reader.ReadToEndAsync();
            if (raw.Length > 8000) raw = raw[..8000];

            var eventName = "";
            var providerId = "";
            try
            {
                using var doc = JsonDocument.Parse(raw);
                var rootEl = doc.RootElement;
                if (rootEl.ValueKind != JsonValueKind.Object) return Api.Fail("Некорректный JSON", 400);
                if (rootEl.TryGetProperty("event", out var ev) && ev.ValueKind == JsonValueKind.String)
                    eventName = ev.GetString() ?? "";
                if (rootEl.TryGetProperty("object", out var obj) && obj.ValueKind == JsonValueKind.Object &&
                    obj.TryGetProperty("id", out var oid) && oid.ValueKind == JsonValueKind.String)
                    providerId = oid.GetString() ?? "";
            }
            catch (JsonException)
            {
                return Api.Fail("Некорректный JSON", 400);
            }

            using var c = db.Open();
            var row = providerId.Length > 0
                ? c.Row("SELECT * FROM online_payments WHERE provider_payment_id=@p", ("@p", providerId))
                : null;
            // уведомление о возврате приходит с номером возврата, а не платежа
            Dictionary<string, object?>? refund = null;
            if (row is null && providerId.Length > 0)
                refund = c.Row("SELECT * FROM online_refunds WHERE provider_refund_id=@p", ("@p", providerId));
            // чужие и неизвестные уведомления не пишем в журнал: иначе любой прохожий
            // может наполнить базу. Ответ всегда 200, чтобы не раскрывать список платежей.
            if (row is null && refund is null) return Api.Ok(new { ok = true });

            var ip = ctx.Connection.RemoteIpAddress?.ToString() ?? "";
            c.Exec("""
                INSERT INTO online_payment_events(online_payment_id, online_refund_id, provider, provider_payment_id, event, status, payload, ip, created_at)
                VALUES(@op,@or,@pr,@pp,@e,@st,@pl,@ip,@at)
                """,
                ("@op", row is not null ? row["id"] : refund!["online_payment_id"]),
                ("@or", refund is not null ? refund["id"] : null),
                ("@pr", "yookassa"), ("@pp", providerId), ("@e", eventName),
                ("@st", row is not null ? Convert.ToString(row["status"]) ?? "" : Convert.ToString(refund!["status"]) ?? ""),
                ("@pl", raw.Length > 2000 ? raw[..2000] : raw), ("@ip", ip), ("@at", Db.Now()));

            var (_, error, retry) = refund is not null
                ? await OnlinePayments.SyncRefundAsync(c, Convert.ToInt64(refund["id"]), 0)
                : await OnlinePayments.SyncAsync(c, Convert.ToInt64(row!["id"]), 0);
            // при ошибке связи просим ЮKassa повторить уведомление позже;
            // ошибка сверки не исправится повтором — она остаётся в карточке платежа
            if (error is not null && retry) return Api.Fail(error, 500);
            return Api.Ok(new { ok = true });
        });

        // Администратор и владелец: список онлайн-платежей и проверка статуса.
        app.MapGet("/api/admin/online-payments", (HttpContext ctx, Db db) =>
        {
            var user = ctx.Require("owner", "admin");
            using var c = db.Open();
            var args = new List<(string, object?)>();
            var sql = """
                SELECT op.*, u.full_name AS student_name, u.phone AS student_phone,
                       cu.full_name AS created_by_name, pu.full_name AS processed_by_name,
                       COALESCE((SELECT SUM(r.amount) FROM online_refunds r
                                  WHERE r.online_payment_id=op.id
                                    AND r.status IN ('pending','processing','succeeded')), 0) AS refunded_amount
                FROM online_payments op
                JOIN users u ON u.id=op.student_id
                LEFT JOIN users cu ON cu.id=op.created_by
                LEFT JOIN users pu ON pu.id=op.processed_by
                WHERE 1=1
                """;
            // status=active — все ожидающие платежи: создаётся, ждёт оплаты, обрабатывается
            var status = ctx.Request.Query["status"].ToString().Trim();
            if (status == "active") sql += " AND op.status IN ('pending','waiting','processing')";
            else if (status.Length > 0) { sql += " AND op.status=@st"; args.Add(("@st", status)); }
            var q = ctx.Request.Query["q"].ToString().Trim();
            sql += AdminScope.StudentFilter(user, c, "op.student_id", "online", args);
            sql += " ORDER BY op.id DESC";
            var rows = c.Rows(sql, args.ToArray());
            if (q.Length > 0)
            {
                static string Text(Dictionary<string, object?> r, string key) =>
                    r.TryGetValue(key, out var v) && v is not null ? Convert.ToString(v) ?? "" : "";
                rows = rows.Where(row =>
                    Text(row, "student_name").IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0 ||
                    Text(row, "student_phone").IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
            }
            var list = rows.Take(200).ToList();
            foreach (var item in list)
            {
                var refunds = c.Rows("""
                    SELECT r.*, cu.full_name AS created_by_name, pu.full_name AS processed_by_name
                    FROM online_refunds r
                    LEFT JOIN users cu ON cu.id=r.created_by
                    LEFT JOIN users pu ON pu.id=r.processed_by
                    WHERE r.online_payment_id=@id ORDER BY r.id
                    """, ("@id", item["id"]));
                item["refunds"] = Api.MaskFor(user, refunds);
            }
            return Api.Ok(Api.MaskFor(user, list));
        });

        // Администратор и владелец: ссылка на оплату для родителя — ученик, назначение и сумма.
        app.MapPost("/api/admin/online-payments/link", async (HttpContext ctx, Db db) =>
        {
            var user = ctx.Require("owner", "admin");
            var body = await Api.Body(ctx);
            var studentId = body.LngOrNull("student_id") ?? 0;
            if (studentId <= 0) return Api.Fail("Выберите ученика");
            var amount = Math.Round(body.Dbl("amount"), 2);
            if (amount > 500000) return Api.Fail("Слишком большая сумма");
            var invoiceId = body.LngOrNull("invoice_id");
            var subscriptionId = body.LngOrNull("subscription_id");
            var purpose = body.Str("purpose").Trim();
            if (purpose.Length > 128) return Api.Fail("Назначение слишком длинное: до 128 символов");
            using var c = db.Open();
            if (!OnlinePayments.Ready(c))
                return Api.Fail("Онлайн-оплата не подключена. Настройте ЮKassa в разделе «Настройки».", 400);
            if (c.Row("SELECT id FROM users WHERE id=@id AND role='student' AND active=1", ("@id", studentId)) is null)
                return Api.Fail("Ученик не найден", 404);
            if (!AdminScope.CanAccessStudent(user, c, studentId))
                return Api.Fail("Ученик недоступен администратору", 403);

            // привязка к счёту или абонементу: сумма не больше остатка, назначение по умолчанию
            double? leftMax = null;
            if (invoiceId is not null)
            {
                var inv = c.Row("SELECT * FROM invoices WHERE id=@id AND student_id=@s",
                    ("@id", invoiceId), ("@s", studentId));
                if (inv is null) return Api.Fail("Счёт не найден", 404);
                if (Convert.ToString(inv["status"]) != "open") return Api.Fail("Счёт уже оплачен или отменён");
                var left = OnlinePayments.InvoiceLeft(c, invoiceId.Value);
                if (left <= 0.01) return Api.Fail("Счёт уже оплачен");
                leftMax = left;
                if (purpose.Length == 0) purpose = $"Оплата счёта: {inv["title"]}";
                subscriptionId = inv["subscription_id"] is null ? subscriptionId : Convert.ToInt64(inv["subscription_id"]);
            }
            else if (subscriptionId is not null)
            {
                var sub = c.Row("""
                    SELECT s.id, s.price, s.amount_paid, s.status, t.name AS tariff_name, g.name AS group_name
                    FROM subscriptions s
                    LEFT JOIN tariffs t ON t.id=s.tariff_id
                    LEFT JOIN groups g ON g.id=s.group_id
                    WHERE s.id=@id AND s.student_id=@s
                    """, ("@id", subscriptionId), ("@s", studentId));
                if (sub is null) return Api.Fail("Абонемент не найден", 404);
                if (Convert.ToString(sub["status"]) is not ("active" or "frozen"))
                    return Api.Fail("Этот абонемент уже не действует");
                var left = OnlinePayments.SubscriptionLeft(sub);
                if (left <= 0.01) return Api.Fail("Абонемент уже оплачен");
                leftMax = left;
                if (purpose.Length == 0) purpose = "Оплата абонемента: " + OnlinePayments.SubscriptionTitle(sub);
            }
            if (leftMax is not null)
            {
                if (amount <= 0) amount = leftMax.Value;
                if (amount > leftMax.Value + 0.01) return Api.Fail($"Сумма больше остатка: {leftMax.Value:0.##} ₽");
            }
            if (amount <= 0) return Api.Fail("Укажите сумму");
            if (purpose.Length == 0) purpose = "Оплата обучения";
            var expiresHours = body.LngOrNull("expires_hours") ?? 0;
            if (expiresHours <= 0)
            {
                var settingHours = OnlinePayments.Setting(c, "online_link_hours").Trim();
                expiresHours = int.TryParse(settingHours, out var h) && h is >= 1 and <= 168 ? h : OnlinePayments.DefaultLinkHours;
            }
            if (expiresHours is < 1 or > 168) return Api.Fail("Срок ссылки — от 1 до 168 часов");

            // чек 54-ФЗ: контакт из формы, иначе контакт родителя или ученика
            var contact = body.Str("contact").Trim();
            var receiptContact = OnlinePayments.ReceiptsEnabled(c)
                ? OnlinePayments.ResolveReceiptContact(c, 0, contact.Length > 0 ? contact : OnlinePayments.StudentContact(c, studentId))
                : "";

            // один ключ на открытое окно: повтор после обрыва связи вернёт ту же ссылку
            var idemResponse = ClaimIdem(c, ctx, user.Id, "online_link",
                "Ссылка уже создаётся. Попробуйте через минуту.", out var idemKey);
            if (idemResponse is not null) return idemResponse;

            Dictionary<string, object?>? created;
            string? error;
            try
            {
                (created, error) = await OnlinePayments.CreateLinkAsync(c, user.Id,
                    OnlinePayments.ReturnUrl(c, ctx.Request), studentId, amount, purpose,
                    invoiceId, subscriptionId, receiptContact, (int)expiresHours);
            }
            catch
            {
                ReleaseIdem(c, idemKey, user.Id);
                throw;
            }
            var onlineId = created is null ? 0 : Convert.ToInt64(created["id"]);
            if (error is not null)
            {
                Audit.Write(c, user.Id, "online_payment_link_failed", "online_payment",
                    created is null ? null : onlineId, error);
                ReleaseIdem(c, idemKey, user.Id);
                return Api.Fail("Не удалось создать ссылку на оплату: " + error, 502);
            }
            Audit.Write(c, user.Id, "online_payment_link", "online_payment", onlineId, $"{amount}");
            var payload = new
            {
                id = onlineId,
                student_id = studentId,
                amount,
                status = "waiting",
                description = purpose,
                confirmation_url = Convert.ToString(created!["confirmation_url"]) ?? "",
                expires_at = Convert.ToString(created["expires_at"]) ?? ""
            };
            SaveIdem(c, idemKey, user.Id, payload);
            return Api.Ok(payload);
        });

        // Администратор и владелец: варианты привязки ссылки — открытые счета и долги по абонементам.
        app.MapGet("/api/admin/students/{id:long}/online-link-options", (HttpContext ctx, Db db, long id) =>
        {
            var user = ctx.Require("owner", "admin");
            using var c = db.Open();
            if (!AdminScope.CanAccessStudent(user, c, id)) return Api.Fail("Ученик недоступен администратору", 403);
            var invoices = c.Rows("""
                SELECT i.id, i.title,
                       MAX(i.amount - (SELECT COALESCE(SUM(p.amount),0) FROM payments p WHERE p.invoice_id=i.id), 0) AS left_amount
                FROM invoices i
                WHERE i.student_id=@s AND i.status='open' AND i.subscription_id IS NULL
                ORDER BY i.due_on, i.id
                """, ("@s", id)).Where(r => Convert.ToDouble(r["left_amount"]) > 0.005).ToList();
            var subs = c.Rows("""
                SELECT s.id, MAX(s.price - s.amount_paid, 0) AS debt, t.name AS tariff_name, g.name AS group_name
                FROM subscriptions s
                LEFT JOIN tariffs t ON t.id=s.tariff_id
                LEFT JOIN groups g ON g.id=s.group_id
                WHERE s.student_id=@s AND s.status IN ('active','frozen')
                ORDER BY s.ends_on, s.id
                """, ("@s", id)).Where(r => Convert.ToDouble(r["debt"]) > 0.005).ToList();
            foreach (var r in subs)
            {
                r["title"] = OnlinePayments.SubscriptionTitle(r);
                r.Remove("tariff_name"); r.Remove("group_name");
            }
            return Api.Ok(new { invoices = Api.MaskMoney(user, invoices), subscriptions = Api.MaskMoney(user, subs) });
        });

        // Администратор и владелец: отправить ссылку родителю (уведомление в кабинете и приложении).
        app.MapPost("/api/admin/online-payments/{id:long}/notify", (HttpContext ctx, Db db, long id) =>
        {
            var user = ctx.Require("owner", "admin");
            using var c = db.Open();
            var row = c.Row("SELECT * FROM online_payments WHERE id=@id", ("@id", id));
            if (row is null) return Api.Fail("Платёж не найден", 404);
            var studentId = Convert.ToInt64(row["student_id"]);
            if (!AdminScope.CanAccessStudent(user, c, studentId))
                return Api.Fail("Платёж недоступен администратору", 403);
            var url = (Convert.ToString(row["confirmation_url"]) ?? "").Trim();
            if (Convert.ToString(row["status"]) != "waiting" || url.Length == 0)
                return Api.Fail("Ссылка уже не действует — создайте новую");
            var expiresAt = Convert.ToString(row["expires_at"]) ?? "";
            if (expiresAt.Length > 0 && string.CompareOrdinal(Db.Now(), expiresAt) > 0)
                return Api.Fail("Срок ссылки истёк — создайте новую");
            var sent = OnlinePayments.NotifyLink(c, row, url);
            if (sent == 0) return Api.Fail("Не удалось отправить: уведомление уже отправлено сегодня или уведомления отключены", 400);
            Audit.Write(c, user.Id, "online_payment_link_notify", "online_payment", id, "sent");
            return Api.Ok(new { sent });
        });

        // Администратор и владелец: отменить ссылку (пока по ней не заплатили).
        app.MapPost("/api/admin/online-payments/{id:long}/cancel", async (HttpContext ctx, Db db, long id) =>
        {
            var user = ctx.Require("owner", "admin");
            using var c = db.Open();
            var row = c.Row("SELECT * FROM online_payments WHERE id=@id", ("@id", id));
            if (row is null) return Api.Fail("Платёж не найден", 404);
            if (!AdminScope.CanAccessStudent(user, c, Convert.ToInt64(row["student_id"])))
                return Api.Fail("Платёж недоступен администратору", 403);
            var status = Convert.ToString(row["status"]) ?? "";
            if (status is not ("pending" or "waiting" or "processing"))
                return Api.Fail("Платёж уже нельзя отменить");
            var (updated, error, _) = await OnlinePayments.CancelAsync(c, id, user.Id, "Ссылка отменена администратором");
            if (error is not null) return Api.Fail(error);
            Audit.Write(c, user.Id, "online_payment_link_cancel", "online_payment", id, "");
            return Api.Ok(Api.MaskFor(user, updated!));
        });

        // Администратор и владелец: напомнить о долге со ссылкой на оплату.
        app.MapPost("/api/admin/online-payments/remind", async (HttpContext ctx, Db db) =>
        {
            var user = ctx.Require("owner", "admin");
            var body = await Api.Body(ctx);
            var studentId = body.LngOrNull("student_id") ?? 0;
            if (studentId <= 0) return Api.Fail("Выберите ученика");
            using var c = db.Open();
            if (!OnlinePayments.Ready(c))
                return Api.Fail("Онлайн-оплата не подключена. Настройте ЮKassa в разделе «Настройки».", 400);
            if (!AdminScope.CanAccessStudent(user, c, studentId))
                return Api.Fail("Ученик недоступен администратору", 403);
            var debt = OnlinePayments.TotalDebt(c, studentId);
            if (debt <= 0.01) return Api.Fail("У ученика нет долга");
            var (row, error) = await OnlinePayments.GetOrCreateDebtLinkAsync(c, user.Id,
                OnlinePayments.ReturnUrl(c, ctx.Request), studentId, debt);
            if (error is not null) return Api.Fail(error);
            var url = (Convert.ToString(row!["confirmation_url"]) ?? "").Trim();
            if (url.Length == 0) return Api.Fail("Ссылка уже не действует — попробуйте ещё раз");
            var sent = OnlinePayments.NotifyLink(c, row!, url);
            if (sent == 0) return Api.Fail("Не удалось отправить: уведомление уже отправлено сегодня или уведомления отключены", 400);
            Audit.Write(c, user.Id, "online_payment_remind", "online_payment", Convert.ToInt64(row!["id"]), "sent");
            return Api.Ok(new
            {
                id = Convert.ToInt64(row!["id"]), amount = Convert.ToDouble(row!["amount"]),
                confirmation_url = url, sent
            });
        });

        // Администратор и владелец: отчёт по онлайн-оплате за месяц.
        app.MapGet("/api/admin/online-payments/report", (HttpContext ctx, Db db) =>
        {
            var user = ctx.Require("owner", "admin");
            var month = ctx.Request.Query["month"].ToString().Trim();
            if (!DateTime.TryParseExact(month, "yyyy-MM", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start))
                start = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
            var args = new List<(string, object?)>
            {
                ("@from", start.ToString("yyyy-MM-dd")),
                ("@to", start.AddMonths(1).ToString("yyyy-MM-dd"))
            };
            using var c = db.Open();
            var scope = AdminScope.StudentFilter(user, c, "op.student_id", "onlineRep", args);
            // ссылки от администратора и напоминания: без заявки и не автоплатёж
            const string link = "op.payment_request_id IS NULL AND op.autopay=0";
            var r = c.Row($"""
                SELECT COALESCE(SUM(CASE WHEN op.status='succeeded' THEN 1 ELSE 0 END),0) AS succeeded_count,
                       COALESCE(SUM(CASE WHEN op.status='succeeded' THEN op.amount ELSE 0 END),0) AS succeeded_amount,
                       COALESCE(SUM(CASE WHEN op.status IN ('pending','waiting','processing') THEN 1 ELSE 0 END),0) AS waiting_count,
                       COALESCE(SUM(CASE WHEN op.status IN ('pending','waiting','processing') THEN op.amount ELSE 0 END),0) AS waiting_amount,
                       COALESCE(SUM(CASE WHEN op.status='canceled' THEN 1 ELSE 0 END),0) AS canceled_count,
                       COALESCE(SUM(CASE WHEN op.status='failed' THEN 1 ELSE 0 END),0) AS failed_count,
                       COALESCE(SUM(CASE WHEN {link} THEN 1 ELSE 0 END),0) AS links_count,
                       COALESCE(SUM(CASE WHEN {link} AND op.status='succeeded' THEN 1 ELSE 0 END),0) AS links_paid,
                       COALESCE(SUM(CASE WHEN {link} AND op.status IN ('pending','waiting','processing') THEN 1 ELSE 0 END),0) AS links_waiting,
                       COALESCE(SUM((SELECT COALESCE(SUM(rf.amount),0) FROM online_refunds rf
                                      WHERE rf.online_payment_id=op.id
                                        AND rf.status IN ('pending','processing','succeeded'))),0) AS refunded_amount
                FROM online_payments op
                WHERE op.created_at>=@from AND op.created_at<@to{scope}
                """, args.ToArray());
            long N(string key) => Convert.ToInt64(r?[key] ?? 0L);
            double M(string key) => Math.Round(Convert.ToDouble(r?[key] ?? 0d), 2);
            return Api.Ok(new
            {
                month = start.ToString("yyyy-MM"),
                succeeded_count = N("succeeded_count"),
                succeeded_amount = Api.Money(user, M("succeeded_amount")),
                waiting_count = N("waiting_count"),
                waiting_amount = Api.Money(user, M("waiting_amount")),
                canceled_count = N("canceled_count"),
                failed_count = N("failed_count"),
                links_count = N("links_count"),
                links_paid = N("links_paid"),
                links_waiting = N("links_waiting"),
                refunded_amount = Api.Money(user, M("refunded_amount"))
            });
        });

        // Кабинет: сохранённые карты для автоплатежей.
        app.MapGet("/api/me/payment-methods", (HttpContext ctx, Db db) =>
        {
            var studentId = MeApi.ResolveStudent(ctx, db, QueryId(ctx, "studentId"));
            if (studentId == 0) return Api.Ok(Array.Empty<object>());
            using var c = db.Open();
            var rows = c.Rows("SELECT id, title, created_at FROM saved_payment_methods WHERE student_id=@s",
                ("@s", studentId));
            return Api.Ok(rows);
        });

        // Кабинет: удалить сохранённую карту и выключить автоплатежи ученика.
        app.MapPost("/api/me/payment-methods/{id:long}/remove", (HttpContext ctx, Db db, long id) =>
        {
            var user = ctx.Require("student", "parent", "owner");
            using var c = db.Open();
            var row = c.Row("SELECT student_id FROM saved_payment_methods WHERE id=@id", ("@id", id));
            if (row is null) return Api.Fail("Карта не найдена", 404);
            var studentId = Convert.ToInt64(row["student_id"]);
            MeApi.ResolveStudent(ctx, db, studentId);
            c.Exec("DELETE FROM saved_payment_methods WHERE id=@id", ("@id", id));
            c.Exec("UPDATE subscriptions SET autopay=0 WHERE student_id=@s", ("@s", studentId));
            Audit.Write(c, user.Id, "payment_method_delete", "student", studentId, "");
            return Api.Ok(new { ok = true });
        });

        // Кабинет: включить или выключить автоплатёж по абонементу.
        app.MapPost("/api/me/subscriptions/{id:long}/autopay", async (HttpContext ctx, Db db, long id) =>
        {
            var user = ctx.Require("student", "parent", "owner");
            if (user.IsStudent && !user.CanPay)
                return Api.Fail("Оплату вносит родитель. Включить оплату ученику может администратор школы.", 403);
            var body = await Api.Body(ctx);
            var enabled = body.ContainsKey("enabled") &&
                (body["enabled"].ValueKind == JsonValueKind.True || body.Str("enabled") is "1" or "true");
            using var c = db.Open();
            var sub = c.Row("SELECT * FROM subscriptions WHERE id=@id", ("@id", id));
            if (sub is null) return Api.Fail("Абонемент не найден", 404);
            var studentId = Convert.ToInt64(sub["student_id"]);
            MeApi.ResolveStudent(ctx, db, studentId);
            if (enabled)
            {
                if (!OnlinePayments.AutopayEnabled(c))
                    return Api.Fail("Автоплатёж пока отключён", 400);
                if (!OnlinePayments.Ready(c))
                    return Api.Fail("Онлайн-оплата не подключена. Обратитесь к администратору школы.", 400);
                if (Convert.ToString(sub["status"]) is not ("active" or "frozen"))
                    return Api.Fail("Автоплатёж доступен только для действующего абонемента");
                if (c.Long("SELECT COUNT(*) FROM saved_payment_methods WHERE student_id=@s", ("@s", studentId)) == 0)
                    return Api.Fail("Сначала оплатите онлайн картой и отметьте «Запомнить карту для автоплатежей»");
            }
            c.Exec("UPDATE subscriptions SET autopay=@e WHERE id=@id", ("@e", enabled ? 1 : 0), ("@id", id));
            Audit.Write(c, user.Id, "subscription_autopay", "subscription", id, enabled ? "1" : "0");
            return Api.Ok(new { id, autopay = enabled ? 1 : 0 });
        });

        // Администратор и владелец: сверка с ЮKassa за период.
        app.MapGet("/api/admin/online-payments/reconcile", async (HttpContext ctx, Db db) =>
        {
            var user = ctx.Require("owner", "admin");
            if (!DateTime.TryParseExact(ctx.Request.Query["from"].ToString().Trim(), "yyyy-MM-dd",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var from) ||
                !DateTime.TryParseExact(ctx.Request.Query["to"].ToString().Trim(), "yyyy-MM-dd",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var to))
                return Api.Fail("Укажите период: дату начала и дату конца");
            if (to < from) return Api.Fail("Дата конца раньше даты начала");
            if ((to - from).TotalDays > 366) return Api.Fail("Период сверки — не больше года");
            using var c = db.Open();
            if (!OnlinePayments.Ready(c))
                return Api.Fail("Онлайн-оплата не подключена. Обратитесь к администратору школы.");
            var (report, error) = await OnlinePayments.ReconcileAsync(c, user, from, to);
            if (error is not null) return Api.Fail(error);
            return Api.Ok(Api.MaskFor(user, report!));
        });

        // Администратор и владелец: подтянуть найденную оплату из ЮKassa.
        app.MapPost("/api/admin/online-payments/reconcile/pull", async (HttpContext ctx, Db db) =>
        {
            var user = ctx.Require("owner", "admin");
            var body = await Api.Body(ctx);
            var pid = body.Str("provider_payment_id").Trim();
            if (pid.Length == 0) return Api.Fail("Не указан номер платежа ЮKassa");
            using var c = db.Open();
            var (row, error) = await OnlinePayments.PullAsync(c, user, pid);
            if (error is not null) return Api.Fail(error);
            return Api.Ok(Api.MaskFor(user, row!));
        });

        app.MapPost("/api/admin/online-payments/{id:long}/sync", async (HttpContext ctx, Db db, long id) =>
        {
            var user = ctx.Require("owner", "admin");
            using var c = db.Open();
            var row = c.Row("SELECT * FROM online_payments WHERE id=@id", ("@id", id));
            if (row is null) return Api.Fail("Платёж не найден", 404);
            if (!AdminScope.CanAccessStudent(user, c, Convert.ToInt64(row["student_id"])))
                return Api.Fail("Платёж недоступен администратору", 403);
            // защита от повторных ручных проверок: одну оплату проверяем не чаще раза в 10 секунд
            if (!OnlinePayments.ClaimManualSync(c, id))
                return Api.Fail(OnlinePayments.SyncTooOftenMessage, 429);
            var (updated, error, _) = await OnlinePayments.SyncAsync(c, id, user.Id);
            if (error is not null) return Api.Fail(error);
            return Api.Ok(Api.MaskFor(user, updated!));
        });

        // Администратор и владелец: вернуть деньги через ЮKassa — полностью или частично.
        app.MapPost("/api/admin/online-payments/{id:long}/refund", async (HttpContext ctx, Db db, long id) =>
        {
            var user = ctx.Require("owner", "admin");
            var body = await Api.Body(ctx);
            var amount = Math.Round(body.Dbl("amount"), 2);
            var reason = body.Str("reason").Trim();
            if (reason.Length > 500) return Api.Fail("Причина слишком длинная (до 500 символов)");
            using var c = db.Open();
            var row = c.Row("SELECT * FROM online_payments WHERE id=@id", ("@id", id));
            if (row is null) return Api.Fail("Платёж не найден", 404);
            if (!AdminScope.CanAccessStudent(user, c, Convert.ToInt64(row["student_id"])))
                return Api.Fail("Платёж недоступен администратору", 403);
            if (amount <= 0) return Api.Fail("Укажите сумму возврата");
            if (Convert.ToString(row["status"]) != "succeeded")
                return Api.Fail("Возврат возможен только по оплаченному платежу");
            if ((Convert.ToString(row["provider_payment_id"]) ?? "").Length == 0)
                return Api.Fail("Платёж ещё не создан в ЮKassa");

            long refundId = 0;
            // Блокировка на запись: два одновременных возврата не превысят сумму платежа.
            using (var tx = c.BeginTransaction(IsolationLevel.Serializable, deferred: false))
            {
                var fresh = c.Row("SELECT * FROM online_payments WHERE id=@id", ("@id", id));
                if (fresh is null || Convert.ToString(fresh["status"]) != "succeeded")
                {
                    tx.Rollback();
                    return Api.Fail("Возврат возможен только по оплаченному платежу");
                }
                // в сумму уже возвращённого входят и возвраты в обработке: второй возврат не создаст лишний
                var reserved = c.Num("""
                    SELECT COALESCE(SUM(amount),0) FROM online_refunds
                    WHERE online_payment_id=@id AND status IN ('pending','processing','succeeded')
                    """, ("@id", id));
                var left = Math.Round(Convert.ToDouble(fresh["amount"]) - reserved, 2);
                if (left <= 0.005)
                {
                    tx.Rollback();
                    return Api.Fail("По этому платежу всё уже возвращено");
                }
                if (amount > left + 0.005)
                {
                    tx.Rollback();
                    return Api.Fail($"Можно вернуть не больше {left:0.##} ₽");
                }
                refundId = c.Insert("online_refunds", new Dictionary<string, object?>
                {
                    ["online_payment_id"] = id,
                    ["provider"] = "yookassa",
                    ["amount"] = amount,
                    ["currency"] = Convert.ToString(fresh["currency"]) ?? "RUB",
                    ["status"] = "pending",
                    ["reason"] = reason,
                    ["created_by"] = user.Id,
                    ["created_at"] = Db.Now(),
                    ["updated_at"] = Db.Now()
                });
                tx.Commit();
            }
            Audit.Write(c, user.Id, "online_refund_create", "online_refund", refundId, $"{amount}");

            // создаём возврат в ЮKassa; при обрыве связи строка остаётся pending,
            // повторная проверка отправит тот же запрос с тем же ключом повтора
            var (refundRow, _, _) = await OnlinePayments.SyncRefundAsync(c, refundId, user.Id);
            return Api.Ok(Api.MaskFor(user, refundRow!));
        });

        // Администратор и владелец: проверить статус возврата в ЮKassa.
        app.MapPost("/api/admin/online-payments/refunds/{id:long}/sync", async (HttpContext ctx, Db db, long id) =>
        {
            var user = ctx.Require("owner", "admin");
            using var c = db.Open();
            var refund = c.Row("SELECT * FROM online_refunds WHERE id=@id", ("@id", id));
            if (refund is null) return Api.Fail("Возврат не найден", 404);
            var payment = c.Row("SELECT student_id FROM online_payments WHERE id=@id",
                ("@id", Convert.ToInt64(refund["online_payment_id"])));
            if (payment is null) return Api.Fail("Платёж не найден", 404);
            if (!AdminScope.CanAccessStudent(user, c, Convert.ToInt64(payment["student_id"])))
                return Api.Fail("Платёж недоступен администратору", 403);
            var (row, error, _) = await OnlinePayments.SyncRefundAsync(c, id, user.Id);
            if (error is not null) return Api.Fail(error);
            return Api.Ok(Api.MaskFor(user, row!));
        });
    }

    private static long? QueryId(HttpContext ctx, string key)
        => long.TryParse(ctx.Request.Query[key].ToString(), out var id) ? id : null;

    /// <summary>
    /// Занимает ключ повтора: null — можно создавать; иначе готовый ответ
    /// (сохранённый результат или отказ «уже создаётся»). Пустой key — ключа нет.
    /// </summary>
    private static IResult? ClaimIdem(SqliteConnection c, HttpContext ctx, long userId, string scope,
        string busyMessage, out string key)
    {
        key = ctx.Request.Headers["Idempotency-Key"].ToString().Trim();
        if (key.Length is 0 or > 128) { key = ""; return null; }
        var saved = c.Row("SELECT result FROM idempotency_keys WHERE key=@k AND user_id=@u",
            ("@k", key), ("@u", userId));
        if (saved is not null)
        {
            var text = Convert.ToString(saved["result"]) ?? "";
            return text.Length == 0 ? Api.Fail(busyMessage, 409) : Results.Text(text, "application/json; charset=utf-8");
        }
        var claimed = c.Exec("""
            INSERT OR IGNORE INTO idempotency_keys(key,user_id,scope,result,created_at)
            VALUES(@k,@u,@s,'',@at)
            """, ("@k", key), ("@u", userId), ("@s", scope), ("@at", Db.Now()));
        return claimed == 0 ? Api.Fail(busyMessage, 409) : null;
    }

    /// <summary>Запоминает ответ на ключ повтора и убирает старые ключи.</summary>
    private static void SaveIdem(SqliteConnection c, string key, long userId, object payload)
    {
        if (key.Length == 0) return;
        c.Exec("UPDATE idempotency_keys SET result=@r WHERE key=@k AND user_id=@u",
            ("@r", JsonSerializer.Serialize(payload, Api.Json)), ("@k", key), ("@u", userId));
        c.Exec("DELETE FROM idempotency_keys WHERE created_at < @cut",
            ("@cut", DateTime.Now.AddDays(-7).ToString("yyyy-MM-dd HH:mm:ss")));
    }

    /// <summary>Снимает ключ повтора, если платёж не создан — тогда запрос можно повторить.</summary>
    private static void ReleaseIdem(SqliteConnection c, string key, long userId)
    {
        if (key.Length == 0) return;
        c.Exec("DELETE FROM idempotency_keys WHERE key=@k AND user_id=@u",
            ("@k", key), ("@u", userId));
    }
}

/// <summary>Настройки и общая логика онлайн-оплаты: проверка статуса и зачисление платежа.</summary>
public static class OnlinePayments
{
    public static string Setting(SqliteConnection c, string key) =>
        Convert.ToString(c.Scalar("SELECT value FROM settings WHERE key=@k", ("@k", key))) ?? "";

    public static (string ShopId, string Secret) Credentials(SqliteConnection c) =>
        (Setting(c, "yookassa_shop_id").Trim(), Setting(c, "yookassa_secret_key").Trim());

    /// <summary>Онлайн-оплата включена и ключи магазина заполнены.</summary>
    public static bool Ready(SqliteConnection c)
    {
        if (Setting(c, "online_payments_enabled").Trim() != "1") return false;
        var (shopId, secret) = Credentials(c);
        return shopId.Length > 0 && secret.Length > 0;
    }

    /// <summary>Автоплатежи и сохранение карт. По умолчанию выключено (online_autopay_enabled=1 — включить).</summary>
    public static bool AutopayEnabled(SqliteConnection c) =>
        Setting(c, "online_autopay_enabled").Trim() == "1";

    /// <summary>Отправлять чек 54-ФЗ вместе с платежом.</summary>
    public static bool ReceiptsEnabled(SqliteConnection c) =>
        Setting(c, "yookassa_receipt_enabled").Trim() == "1";

    /// <summary>Код ставки НДС в чеке ЮKassa: число от 1 до 12 (1 — без НДС).</summary>
    public static bool ValidVatCode(string? raw) =>
        int.TryParse((raw ?? "").Trim(), out var code) && code is >= 1 and <= 12;

    /// <summary>Ставка НДС для чека. Если в настройках пусто или ошибка — без НДС (код 1).</summary>
    public static int VatCode(SqliteConnection c)
    {
        var raw = Setting(c, "yookassa_vat_code").Trim();
        return ValidVatCode(raw) ? int.Parse(raw) : 1;
    }

    /// <summary>
    /// Email или телефон для чека: из формы оплаты, иначе из профиля плательщика.
    /// Возвращает email или телефон цифрами (79000000000) — в таком виде его ждёт ЮKassa.
    /// </summary>
    public static string ResolveReceiptContact(SqliteConnection c, long userId, string requested)
    {
        var raw = requested.Trim();
        if (raw.Length == 0)
        {
            var row = c.Row("SELECT email, phone FROM users WHERE id=@id", ("@id", userId));
            if (row is not null)
            {
                raw = (Convert.ToString(row["email"]) ?? "").Trim();
                if (raw.Length == 0) raw = (Convert.ToString(row["phone"]) ?? "").Trim();
            }
        }
        if (raw.Length == 0) throw new ApiException("Укажите email или телефон для чека");

        if (raw.Contains('@'))
        {
            var at = raw.IndexOf('@');
            if (raw.Length > 254 || at == 0 || at != raw.LastIndexOf('@') ||
                raw.IndexOf('.', at) < at + 2 || raw.Any(char.IsWhiteSpace))
                throw new ApiException("Проверьте email для чека");
            return raw;
        }

        if (raw.Any(ch => !(char.IsDigit(ch) || ch is '+' or '-' or ' ' or '(' or ')')))
            throw new ApiException("Проверьте телефон для чека");
        var digits = new string(raw.Where(char.IsDigit).ToArray());
        if (digits.Length == 10) digits = "7" + digits;
        else if (digits.Length == 11 && digits[0] == '8') digits = "7" + digits[1..];
        if (digits.Length != 11 || digits[0] != '7')
            throw new ApiException("Проверьте телефон для чека: нужен номер из 11 цифр");
        return digits;
    }

    /// <summary>
    /// Контакт для чека при оплате по ссылке от администратора: сначала родитель,
    /// затем сам ученик. Пустая строка — контакта нет.
    /// </summary>
    public static string StudentContact(SqliteConnection c, long studentId)
    {
        var parent = c.Row("""
            SELECT NULLIF(TRIM(u.email),'') AS email, NULLIF(TRIM(u.phone),'') AS phone
            FROM parent_links pl JOIN users u ON u.id=pl.parent_id
            WHERE pl.student_id=@s AND u.active=1
            ORDER BY pl.parent_id LIMIT 1
            """, ("@s", studentId));
        if (parent is not null)
        {
            var email = Convert.ToString(parent["email"]) ?? "";
            var phone = Convert.ToString(parent["phone"]) ?? "";
            var contact = email.Length > 0 ? email : phone;
            if (contact.Length > 0) return contact;
        }
        return (Convert.ToString(c.Scalar(
            "SELECT COALESCE(NULLIF(TRIM(email),''), NULLIF(TRIM(phone),''), '') FROM users WHERE id=@s",
            ("@s", studentId))) ?? "").Trim();
    }

    /// <summary>Срок ссылки на оплату по умолчанию, часы.</summary>
    public const int DefaultLinkHours = 48;

    /// <summary>Контакт для чека без полных данных: почта — первая буква и домен, телефон — последние 4 цифры.</summary>
    public static string MaskContact(string contact)
    {
        var raw = (contact ?? "").Trim();
        if (raw.Length == 0) return "";
        var at = raw.IndexOf('@');
        if (at > 0) return (at == 1 ? raw[..1] : raw[..1] + "***") + raw[at..];
        var digits = new string(raw.Where(char.IsDigit).ToArray());
        return digits.Length >= 4 ? "***" + digits[^4..] : raw;
    }

    /// <summary>Куда вернуть плательщика после оплаты: из настроек или на страницу оплаты кабинета.</summary>
    public static string ReturnUrl(SqliteConnection c, HttpRequest request)
    {
        var url = Setting(c, "online_payments_return_url").Trim();
        return url.Length > 0 ? url : $"{request.Scheme}://{request.Host}/#/me-payments";
    }

    /// <summary>Общий долг ученика: долг по действующим абонементам и открытые счета без абонемента.</summary>
    public static double TotalDebt(SqliteConnection c, long studentId)
    {
        var sub = Convert.ToDouble(c.Scalar("""
            SELECT COALESCE(SUM(MAX(price - amount_paid, 0)),0) FROM subscriptions
            WHERE student_id=@s AND status IN ('active','frozen')
            """, ("@s", studentId)) ?? 0d);
        var inv = Convert.ToDouble(c.Scalar("""
            SELECT COALESCE(SUM(MAX(i.amount - (SELECT COALESCE(SUM(p.amount),0) FROM payments p
                                                    WHERE p.invoice_id=i.id), 0)),0)
            FROM invoices i
            WHERE i.student_id=@s AND i.status='open' AND i.subscription_id IS NULL
            """, ("@s", studentId)) ?? 0d);
        return Math.Round(sub + inv, 2);
    }

    /// <summary>Остаток по счёту: сумма счёта минус принятые оплаты.</summary>
    public static double InvoiceLeft(SqliteConnection c, long invoiceId) =>
        Math.Round(Convert.ToDouble(c.Scalar("""
            SELECT COALESCE(MAX(i.amount - (SELECT COALESCE(SUM(p.amount),0) FROM payments p
                                                    WHERE p.invoice_id=i.id), 0), 0)
            FROM invoices i WHERE i.id=@id
            """, ("@id", invoiceId)) ?? 0d), 2);

    /// <summary>Остаток долга по абонементу.</summary>
    public static double SubscriptionLeft(Dictionary<string, object?> sub) =>
        Math.Round(Convert.ToDouble(sub["price"]) - Convert.ToDouble(sub["amount_paid"]), 2);

    /// <summary>Название абонемента для назначения платежа: тариф и группа.</summary>
    public static string SubscriptionTitle(Dictionary<string, object?> row)
    {
        var tariff = (Convert.ToString(row.GetValueOrDefault("tariff_name")) ?? "").Trim();
        var group = (Convert.ToString(row.GetValueOrDefault("group_name")) ?? "").Trim();
        return (tariff.Length > 0 ? tariff : "абонемент") + (group.Length > 0 ? " · " + group : "");
    }

    /// <summary>Контакт для чека из карточки ученика. false — контакта нет.</summary>
    public static bool TryStudentReceiptContact(SqliteConnection c, long studentId, out string contact)
    {
        contact = "";
        if (!ReceiptsEnabled(c)) return true;
        var raw = StudentContact(c, studentId);
        if (raw.Length == 0) return false;
        contact = ResolveReceiptContact(c, 0, raw);
        return true;
    }

    /// <summary>
    /// Создаёт онлайн-платёж: ссылка от администратора, напоминание о долге
    /// или автоплатёж с сохранённой карты (paymentMethodId).
    /// </summary>
    public static async Task<(Dictionary<string, object?>? Row, string? Error)> CreateLinkAsync(
        SqliteConnection c, long createdBy, string returnUrl, long studentId, double amount, string purpose,
        long? invoiceId, long? subscriptionId, string receiptContact, int expiresHours,
        bool autopay = false, string paymentMethodId = "")
    {
        var onlineId = c.Insert("online_payments", new Dictionary<string, object?>
        {
            ["student_id"] = studentId,
            ["created_by"] = createdBy,
            ["invoice_id"] = invoiceId,
            ["subscription_id"] = subscriptionId,
            ["amount"] = amount,
            ["currency"] = "RUB",
            ["provider"] = "yookassa",
            ["receipt_contact"] = receiptContact,
            ["status"] = "pending",
            ["description"] = purpose,
            ["autopay"] = autopay ? 1 : 0,
            ["expires_at"] = expiresHours > 0 ? DateTime.Now.AddHours(expiresHours).ToString("yyyy-MM-dd HH:mm:ss") : "",
            ["created_at"] = Db.Now(),
            ["updated_at"] = Db.Now()
        });
        var (shopId, secret) = Credentials(c);
        var result = await YooKassa.CreatePaymentAsync(shopId, secret, amount, returnUrl, purpose,
            new Dictionary<string, string>
            {
                ["student_id"] = studentId.ToString(CultureInfo.InvariantCulture),
                ["online_payment_id"] = onlineId.ToString(CultureInfo.InvariantCulture)
            }, $"online-payment-{onlineId}", receiptContact, VatCode(c), paymentMethodId);
        if (!result.Ok)
        {
            var error = result.Error ?? "Платёжный сервис недоступен";
            c.Exec("UPDATE online_payments SET status='failed', error=@e, updated_at=@at WHERE id=@id",
                ("@e", error), ("@at", Db.Now()), ("@id", onlineId));
            return (Reload(c, onlineId), error);
        }
        c.Exec(@"UPDATE online_payments
            SET provider_payment_id=@p, confirmation_url=@u, status='waiting', updated_at=@at
            WHERE id=@id",
            ("@p", result.PaymentId ?? ""), ("@u", result.ConfirmationUrl ?? ""),
            ("@at", Db.Now()), ("@id", onlineId));
        return (Reload(c, onlineId), null);
    }

    /// <summary>Текст просьбы оплатить по ссылке для уведомления родителю.</summary>
    public static string PayLinkText(SqliteConnection c, string description, double amount, string url)
    {
        var school = Setting(c, "school_name").Trim();
        var sb = new StringBuilder();
        sb.Append("Просим оплатить занятия");
        if (school.Length > 0) sb.Append($" в школе «{school}»");
        sb.Append($" — {description}, {amount:0.##} ₽.");
        if (url.Length > 0) sb.Append($" Ссылка на оплату: {url}");
        return sb.ToString();
    }

    /// <summary>Уведомляет ученика и родителей о ссылке на оплату (не чаще одного раза в день на ссылку).</summary>
    public static int NotifyLink(SqliteConnection c, Dictionary<string, object?> row, string url)
    {
        var id = Convert.ToInt64(row["id"]);
        var studentId = Convert.ToInt64(row["student_id"]);
        var description = (Convert.ToString(row["description"]) ?? "Оплата обучения").Trim();
        var amount = Convert.ToDouble(row["amount"]);
        var text = PayLinkText(c, description, amount, url);
        var dayKey = Db.Today().Replace("-", "");
        var key = $"online-link-notify:{id}:{dayKey}";
        // одну и ту же ссылку не шлём повторно в тот же день
        if (c.Long("SELECT COUNT(*) FROM notifications WHERE dedupe_key LIKE @p", ("@p", key + ":%")) > 0) return 0;
        return Notify.StudentFamily(c, studentId, "payments", "info", "Просьба оплатить", text,
            key, "#/me-payments");
    }

    /// <summary>Ожидающая ссылка ученика на всю задолженность или новая ссылка для напоминания.</summary>
    public static async Task<(Dictionary<string, object?>? Row, string? Error)> GetOrCreateDebtLinkAsync(
        SqliteConnection c, long createdBy, string returnUrl, long studentId, double debt)
    {
        var existing = c.Row("""
            SELECT * FROM online_payments
            WHERE student_id=@s AND status='waiting' AND confirmation_url<>''
              AND ABS(amount-@a)<0.01
              AND (expires_at='' OR expires_at>@now)
            ORDER BY id DESC LIMIT 1
            """, ("@s", studentId), ("@a", debt), ("@now", Db.Now()));
        if (existing is not null) return (existing, null);
        if (!TryStudentReceiptContact(c, studentId, out var contact))
            return (null, "У ученика и родителя нет email или телефона для чека — добавьте контакт в карточке");
        var (row, error) = await CreateLinkAsync(c, createdBy, returnUrl, studentId, debt,
            "Оплата задолженности", null, null, contact, 72);
        return (row, error is null ? null : "Не удалось создать ссылку: " + error);
    }

    private static void MarkCanceled(SqliteConnection c, Dictionary<string, object?> row, long actorId, string reason)
    {
        var id = Convert.ToInt64(row["id"]);
        c.Exec("UPDATE online_payments SET status='canceled', error=@e, updated_at=@at WHERE id=@id AND status<>'succeeded'",
            ("@e", reason), ("@at", Db.Now()), ("@id", id));
        RejectRequest(c, RequestId(row), "Онлайн-оплата не завершена");
        NotifyStaff(c, id, Convert.ToInt64(row["student_id"]), "info", "Ссылка на оплату закрыта",
            $"{Convert.ToDouble(row["amount"]):0.##} ₽ · {reason}", "canceled");
        Audit.Write(c, actorId, "online_payment_cancel", "online_payment", id, reason);
    }

    /// <summary>
    /// Отменяет неоплаченный платёж (истёк срок ссылки или администратор закрыл ссылку).
    /// Если в ЮKassa платёж уже оплачен — зачисляет его. Retry=true — связь, попробовать позже.
    /// </summary>
    public static async Task<(Dictionary<string, object?>? Row, string? Error, bool Retry)> CancelAsync(
        SqliteConnection c, long id, long actorId, string reason)
    {
        var row = Reload(c, id);
        if (row is null) return (null, "Платёж не найден", false);
        var status = Convert.ToString(row["status"]) ?? "";
        if (status == "succeeded") return (row, "Платёж уже оплачен", false);
        if (status is not ("pending" or "waiting" or "processing")) return (row, "Платёж уже нельзя отменить", false);
        var providerId = Convert.ToString(row["provider_payment_id"]) ?? "";
        if (providerId.Length == 0) { MarkCanceled(c, row, actorId, reason); return (Reload(c, id), null, false); }
        var (shopId, secret) = Credentials(c);
        if (shopId.Length == 0 || secret.Length == 0) return (row, "ЮKassa не настроена", false);
        // сначала узнаём статус в ЮKassa: возможно, уже оплачен
        var check = await YooKassa.GetPaymentInfoAsync(shopId, secret, providerId);
        if (!check.Ok || check.Payment is null)
            return (row, check.Error ?? "Платёжный сервис недоступен", check.Retry);
        if (check.Payment.Status == "succeeded" && check.Payment.Paid)
        {
            var (paid, error, _) = await SyncAsync(c, id, actorId);
            return (paid, error ?? "Платёж уже оплачен и зачтён", false);
        }
        if (check.Payment.Status == "canceled") { MarkCanceled(c, row, actorId, reason); return (Reload(c, id), null, false); }
        var cancel = await YooKassa.CancelPaymentAsync(shopId, secret, providerId, $"online-cancel-{id}");
        if (!cancel.Ok) return (row, cancel.Error, false);
        if (cancel.Status == "succeeded")
        {
            var (paid, error, _) = await SyncAsync(c, id, actorId);
            return (paid, error, false);
        }
        MarkCanceled(c, row, actorId, reason);
        return (Reload(c, id), null, false);
    }

    /// <summary>Закрывает ссылки с истёкшим сроком. Возвращает число обработанных.</summary>
    public static async Task<int> ExpireLinksAsync(SqliteConnection c, CancellationToken ct = default)
    {
        var ids = c.Rows("""
            SELECT id FROM online_payments
            WHERE status IN ('pending','waiting','processing') AND expires_at<>'' AND expires_at<=@now
            ORDER BY id LIMIT 50
            """, ("@now", Db.Now())).Select(r => Convert.ToInt64(r["id"])).ToList();
        var done = 0;
        foreach (var id in ids)
        {
            if (ct.IsCancellationRequested) break;
            try
            {
                var (_, error, _) = await CancelAsync(c, id, 0, "Срок ссылки истёк");
                if (error is null) done++;
            }
            catch { /* повторим в следующем цикле */ }
        }
        return done;
    }

    /// <summary>
    /// Автоплатежи раз в день: абонементы с включённым автоплатежом и долгом
    /// списывают долг с сохранённой карты. Ошибки уходят сотрудникам.
    /// </summary>
    public static async Task RunAutopayAsync(SqliteConnection c, ILogger logger)
    {
        if (!Ready(c) || !AutopayEnabled(c)) return;
        var today = Db.Today();
        if (Setting(c, "autopay_day") == today) return;
        c.Exec("INSERT INTO settings(key,value) VALUES('autopay_day',@v) ON CONFLICT(key) DO UPDATE SET value=@v",
            ("@v", today));
        var returnUrl = Setting(c, "online_payments_return_url").Trim();
        var subs = c.Rows("""
            SELECT s.id, s.student_id, MAX(s.price - s.amount_paid, 0) AS debt,
                   t.name AS tariff_name, g.name AS group_name
            FROM subscriptions s
            LEFT JOIN tariffs t ON t.id=s.tariff_id
            LEFT JOIN groups g ON g.id=s.group_id
            WHERE s.autopay=1 AND s.status='active' AND (s.price - s.amount_paid) > 0.005
            """);
        foreach (var s in subs)
        {
            var subId = Convert.ToInt64(s["id"]);
            var sid = Convert.ToInt64(s["student_id"]);
            var debt = Math.Round(Convert.ToDouble(s["debt"]), 2);
            var method = c.Row("SELECT method_id FROM saved_payment_methods WHERE student_id=@s", ("@s", sid));
            if (debt <= 0.005 || method is null) continue;
            // один автоплатёж на абонемент в день (включая ручную оплату)
            if (c.Long("""
                SELECT COUNT(*) FROM online_payments
                WHERE subscription_id=@id AND created_at>=@today
                  AND status IN ('pending','waiting','processing','succeeded')
                """, ("@id", subId), ("@today", today)) > 0) continue;
            var contact = "";
            try
            {
                if (!TryStudentReceiptContact(c, sid, out contact))
                {
                    logger.LogWarning("Autopay: student {Student} has no contact for receipt", sid);
                    continue;
                }
            }
            catch (ApiException ex)
            {
                logger.LogWarning("Autopay: student {Student} receipt contact: {Error}", sid, ex.Message);
                continue;
            }
            var description = "Автоплатёж: " + SubscriptionTitle(s);
            if (description.Length > 128) description = description[..128];
            var (row, error) = await CreateLinkAsync(c, sid, returnUrl, sid, debt, description,
                null, subId, contact, 0, autopay: true,
                paymentMethodId: Convert.ToString(method["method_id"]) ?? "");
            if (error is not null)
            {
                logger.LogWarning("Autopay subscription {Sub}: {Error}", subId, error);
                NotifyStaff(c, Convert.ToInt64(row?["id"] ?? 0L), sid, "warning", "Автоплатёж не создан",
                    $"{debt:0.##} ₽ · {error}", $"autopay-create-failed:{subId}:{today}");
            }
        }
    }

    /// <summary>Пауза между ручными проверками одного платежа, секунды.</summary>
    public const int ManualSyncCooldownSeconds = 10;
    public const string SyncTooOftenMessage = "Платёж только что проверен. Повторите через несколько секунд.";

    /// <summary>
    /// Занимает слот ручной проверки: true — можно идти в ЮKassa, false — платёж уже
    /// проверяли меньше 10 секунд назад. Строка обновляется одним запросом, поэтому
    /// два одновременных нажатия не пройдут оба.
    /// </summary>
    public static bool ClaimManualSync(SqliteConnection c, long id)
    {
        var cutoff = DateTime.Now.AddSeconds(-ManualSyncCooldownSeconds).ToString("yyyy-MM-dd HH:mm:ss");
        return c.Exec("""
            UPDATE online_payments SET sync_requested_at=@now
            WHERE id=@id AND (sync_requested_at='' OR sync_requested_at<=@cutoff)
            """, ("@now", Db.Now()), ("@cutoff", cutoff), ("@id", id)) > 0;
    }

    /// <summary>
    /// Перепроверяет платёж в ЮKassa и зачисляет его один раз; повторные уведомления
    /// и проверки не создают второй платёж. Retry=true — ошибку связи можно повторить позже
    /// (вебхук просит ЮKassa прислать уведомление снова).
    /// </summary>
    public static async Task<(Dictionary<string, object?>? Row, string? Error, bool Retry)> SyncAsync(
        SqliteConnection c, long id, long processedBy)
    {
        var row = c.Row("SELECT * FROM online_payments WHERE id=@id", ("@id", id));
        if (row is null) return (null, "Платёж не найден", false);
        if (Convert.ToString(row["status"]) == "succeeded") return (row, null, false);

        var providerId = Convert.ToString(row["provider_payment_id"]) ?? "";
        if (providerId.Length == 0) return (row, "Платёж ещё не создан в ЮKassa", false);

        var (shopId, secret) = Credentials(c);
        if (shopId.Length == 0 || secret.Length == 0) return (row, "ЮKassa не настроена", false);

        var check = await YooKassa.GetPaymentInfoAsync(shopId, secret, providerId);
        if (!check.Ok || check.Payment is null)
        {
            var message = check.Error ?? "Платёжный сервис недоступен";
            c.Exec("UPDATE online_payments SET error=@e, updated_at=@at WHERE id=@id",
                ("@e", message), ("@at", Db.Now()), ("@id", id));
            return (Reload(c, id), message, check.Retry);
        }
        var pay = check.Payment;
        var providerStatus = pay.Status;
        if (providerStatus == "canceled")
        {
            c.Exec("UPDATE online_payments SET status='canceled', error=@e, updated_at=@at WHERE id=@id AND status<>'succeeded'",
                ("@e", "Платёж отменён в ЮKassa"), ("@at", Db.Now()), ("@id", id));
            RejectRequest(c, RequestId(row), "Онлайн-оплата не завершена");
            NotifyStaff(c, id, Convert.ToInt64(row["student_id"]), "info", "Онлайн-оплата не завершена",
                $"{Convert.ToDouble(row["amount"]):0.##} ₽ · платёж отменён в ЮKassa", "canceled");
            if (Convert.ToInt64(row["autopay"] ?? 0L) == 1)
                Notify.StudentFamily(c, Convert.ToInt64(row["student_id"]), "payments", "warning", "Автоплатёж не прошёл",
                    $"Онлайн-оплата на {Convert.ToDouble(row["amount"]):0.##} ₽ не прошла. Оплатите вручную в разделе «Оплата».",
                    $"autopay-failed:{id}", "#/me-payments");
            return (Reload(c, id), null, false);
        }

        if (providerStatus != "succeeded" || !pay.Paid)
        {
            c.Exec("UPDATE online_payments SET error='', updated_at=@at WHERE id=@id AND status IN ('pending','waiting','processing')",
                ("@at", Db.Now()), ("@id", id));
            return (Reload(c, id), null, false);
        }

        // сумма и валюта должны совпасть с созданным заказом
        var amount = Convert.ToDouble(row["amount"]);
        var currency = Convert.ToString(row["currency"]) ?? "RUB";
        if (pay.Amount is null || Math.Abs(pay.Amount.Value - amount) > 0.01 ||
            !string.Equals(pay.Currency ?? "", currency, StringComparison.OrdinalIgnoreCase))
        {
            const string message = "Сумма платежа в ЮKassa не совпадает с заказом";
            c.Exec("UPDATE online_payments SET error=@e, updated_at=@at WHERE id=@id",
                ("@e", message), ("@at", Db.Now()), ("@id", id));
            NotifyStaff(c, id, Convert.ToInt64(row["student_id"]), "warning", "Онлайн-оплата: нужна проверка",
                $"{message}: {amount:0.##} ₽", "error");
            return (Reload(c, id), message, false);
        }

        // зачисление атомарное: захват, платёж и смена статуса — в одной транзакции.
        // Повторный вебхук или проверка получат claimed=0 и не создадут второй платёж.
        using var tx = c.BeginTransaction();
        var claimed = c.Exec("""
            UPDATE online_payments SET status='processing', processed_by=@u, updated_at=@at
            WHERE id=@id AND status IN ('pending','waiting','processing','canceled')
            """, ("@u", processedBy), ("@at", Db.Now()), ("@id", id));
        if (claimed == 0) return (Reload(c, id), null, false);

        var studentId = Convert.ToInt64(row["student_id"]);
        var description = (Convert.ToString(row["description"]) ?? "").Trim();
        var req = RequestId(row) is { } requestId
            ? c.Row("SELECT * FROM payment_requests WHERE id=@id", ("@id", requestId))
            : null;
        long paymentId;
        if (req is not null && Convert.ToString(req["status"]) == "new")
        {
            paymentId = FinanceApi.ConfirmRequest(c, processedBy, req, amount, "online", Db.Today(),
                "Онлайн-оплата (ЮKassa)", "Онлайн-оплата");
        }
        else if (req is not null && req["payment_id"] is not null)
        {
            // заявку уже подтвердили вручную: второй платёж не создаём
            paymentId = Convert.ToInt64(req["payment_id"]);
        }
        else
        {
            // платёж без заявки (ссылка от администратора): назначение ссылки становится назначением оплаты
            paymentId = FinanceApi.CreatePayment(c, processedBy, studentId, amount, "online", Db.Today(),
                NullableId(row, "subscription_id"), NullableId(row, "invoice_id"),
                description.Length > 0 ? description : "Онлайн-оплата (ЮKassa)", "");
        }

        var receiptState = ReceiptsEnabled(c) ? pay.ReceiptRegistration : "";
        c.Exec("UPDATE online_payments SET status='succeeded', payment_id=@p, paid_at=@at, error='', receipt_state=@rs, updated_at=@at WHERE id=@id",
            ("@p", paymentId), ("@rs", receiptState), ("@at", Db.Now()), ("@id", id));
        // сохранённая карта для автоплатежей: одна на ученика, ЮKassa вернула payment_method с id
        var savedCard = false;
        if (Convert.ToInt64(row["save_method"] ?? 0L) == 1 && pay.PaymentMethodSaved && pay.PaymentMethodId.Length > 0)
        {
            c.Exec("DELETE FROM saved_payment_methods WHERE student_id=@s", ("@s", studentId));
            c.Exec("""
                INSERT INTO saved_payment_methods(student_id, method_id, title, created_at)
                VALUES(@s, @m, @t, @at)
                """, ("@s", studentId), ("@m", pay.PaymentMethodId),
                ("@t", pay.PaymentMethodTitle.Length > 0 ? pay.PaymentMethodTitle : "Банковская карта"), ("@at", Db.Now()));
            savedCard = true;
        }
        // чек 54-ФЗ: сообщаем, куда он придёт; ошибку регистрации чека показываем сотрудникам
        var contact = (Convert.ToString(row["receipt_contact"]) ?? "").Trim();
        var receiptText = receiptState switch
        {
            "succeeded" => contact.Length > 0 ? $" Чек придёт на {MaskContact(contact)}." : " Чек отправлен.",
            "canceled" => " Чек не зарегистрирован. Обратитесь в школу.",
            _ => ""
        };
        var savedText = savedCard ? " Карта сохранена для автоплатежей." : "";
        // подтверждение семье плательщика и уведомление владельцу с администраторами
        var what = description.Length > 0 ? $" ({description})" : "";
        Notify.StudentFamily(c, studentId, "payments", "info", "Оплата получена",
            $"Онлайн-платёж на {amount:0.##} ₽{what} зачтён. Спасибо!{receiptText}{savedText}", $"online-payment:{id}", "#/me-payments");
        NotifyStaff(c, id, studentId, "info", "Онлайн-оплата получена",
            $"Онлайн-платёж на {amount:0.##} ₽ зачтён", "paid");
        if (receiptState == "canceled")
            NotifyStaff(c, id, studentId, "warning", "Чек не зарегистрирован",
                $"Онлайн-оплата на {amount:0.##} ₽ прошла, но ЮKassa не зарегистрировала чек{(contact.Length > 0 ? $" (контакт: {contact})" : "")}. Проверьте настройки чека.",
                "receipt-canceled");
        Audit.Write(c, processedBy, "online_payment_paid", "online_payment", id, $"{amount}");
        tx.Commit();
        return (Reload(c, id), null, false);
    }

    /// <summary>
    /// Перепроверяет возврат в ЮKassa и учитывает его один раз. Если возврат ещё не создан
    /// в ЮKassa (обрыв связи при создании), отправляет запрос снова с тем же ключом повтора:
    /// ЮKassa вернёт тот же возврат и не сделает второй.
    /// </summary>
    public static async Task<(Dictionary<string, object?>? Row, string? Error, bool Retry)> SyncRefundAsync(
        SqliteConnection c, long refundId, long processedBy)
    {
        var refund = c.Row("SELECT * FROM online_refunds WHERE id=@id", ("@id", refundId));
        if (refund is null) return (null, "Возврат не найден", false);
        var status = Convert.ToString(refund["status"]) ?? "";
        if (status is "succeeded" or "canceled" or "failed") return (refund, null, false);

        var payment = c.Row("SELECT * FROM online_payments WHERE id=@id",
            ("@id", Convert.ToInt64(refund["online_payment_id"])));
        if (payment is null) return (refund, "Платёж не найден", false);
        var providerPaymentId = Convert.ToString(payment["provider_payment_id"]) ?? "";
        if (providerPaymentId.Length == 0) return (refund, "Платёж ещё не создан в ЮKassa", false);
        var (shopId, secret) = Credentials(c);
        if (shopId.Length == 0 || secret.Length == 0) return (refund, "ЮKassa не настроена", false);

        var amount = Convert.ToDouble(refund["amount"]);
        var providerRefundId = Convert.ToString(refund["provider_refund_id"]) ?? "";
        if (providerRefundId.Length == 0)
        {
            // чек на возврат нужен, если чек был при оплате
            var receiptContact = ReceiptsEnabled(c) ? (Convert.ToString(payment["receipt_contact"]) ?? "") : "";
            var created = await YooKassa.CreateRefundAsync(shopId, secret, providerPaymentId, amount,
                "Возврат оплаты обучения", $"online-refund-{refundId}", receiptContact, VatCode(c));
            if (!created.Ok)
            {
                var createdError = created.Error ?? "Платёжный сервис недоступен";
                if (!created.Retry)
                {
                    // ЮKassa точно отказала: сумма снова доступна для нового возврата
                    c.Exec("UPDATE online_refunds SET status='failed', error=@e, updated_at=@at WHERE id=@id AND status IN ('pending','processing')",
                        ("@e", createdError), ("@at", Db.Now()), ("@id", refundId));
                    Audit.Write(c, processedBy, "online_refund_failed", "online_refund", refundId, createdError);
                    return (ReloadRefund(c, refundId), createdError, false);
                }
                c.Exec("UPDATE online_refunds SET error=@e, updated_at=@at WHERE id=@id",
                    ("@e", createdError), ("@at", Db.Now()), ("@id", refundId));
                return (ReloadRefund(c, refundId), createdError, true);
            }
            providerRefundId = created.Id ?? "";
            c.Exec("""
                UPDATE online_refunds SET provider_refund_id=@p, status='processing', error='', updated_at=@at
                WHERE id=@id AND status IN ('pending','processing')
                """, ("@p", providerRefundId), ("@at", Db.Now()), ("@id", refundId));
        }
        if (providerRefundId.Length == 0) return (ReloadRefund(c, refundId), "ЮKassa не вернула номер возврата", false);

        var check = await YooKassa.GetRefundAsync(shopId, secret, providerRefundId);
        if (!check.Ok)
        {
            var message = check.Error ?? "Платёжный сервис недоступен";
            c.Exec("UPDATE online_refunds SET error=@e, updated_at=@at WHERE id=@id",
                ("@e", message), ("@at", Db.Now()), ("@id", refundId));
            return (ReloadRefund(c, refundId), message, check.Retry);
        }
        if (check.Status == "canceled")
        {
            c.Exec("UPDATE online_refunds SET status='canceled', error=@e, updated_at=@at WHERE id=@id AND status IN ('pending','processing')",
                ("@e", "Возврат отменён в ЮKassa"), ("@at", Db.Now()), ("@id", refundId));
            return (ReloadRefund(c, refundId), null, false);
        }
        if (check.Status != "succeeded")
        {
            c.Exec("UPDATE online_refunds SET status='processing', error='', updated_at=@at WHERE id=@id AND status IN ('pending','processing')",
                ("@at", Db.Now()), ("@id", refundId));
            return (ReloadRefund(c, refundId), null, false);
        }
        if (check.Amount is not null && Math.Abs(check.Amount.Value - amount) > 0.01)
        {
            const string message = "Сумма возврата в ЮKassa не совпадает с заявленной";
            c.Exec("UPDATE online_refunds SET error=@e, updated_at=@at WHERE id=@id",
                ("@e", message), ("@at", Db.Now()), ("@id", refundId));
            return (ReloadRefund(c, refundId), message, false);
        }

        // учёт возврата атомарный: повторный вебхук или проверка не спишут сумму дважды
        using var tx = c.BeginTransaction();
        var claimed = c.Exec("""
            UPDATE online_refunds SET status='processing', processed_by=@u, updated_at=@at
            WHERE id=@id AND status IN ('pending','processing')
            """, ("@u", processedBy), ("@at", Db.Now()), ("@id", refundId));
        if (claimed == 0) return (ReloadRefund(c, refundId), null, false);

        var reason = (Convert.ToString(refund["reason"]) ?? "").Trim();
        var refundPaymentId = FinanceApi.RefundPayment(c, processedBy, Convert.ToInt64(payment["student_id"]),
            NullableId(payment, "payment_id"), amount, Db.Today(),
            reason.Length > 0 ? reason : "Возврат через администратора");
        c.Exec("UPDATE online_refunds SET status='succeeded', payment_id=@p, error='', updated_at=@at WHERE id=@id",
            ("@p", refundPaymentId), ("@at", Db.Now()), ("@id", refundId));
        Audit.Write(c, processedBy, "online_refund", "online_refund", refundId, $"{amount}");
        tx.Commit();
        return (ReloadRefund(c, refundId), null, false);
    }

    /// <summary>
    /// Сверка с ЮKassa за период. Возвращает расхождения: платежи ЮKassa, которых нет в Триаде
    /// или которые не зачтены, и платежи Триады, которые ЮKassa не подтверждает.
    /// </summary>
    public static async Task<(Dictionary<string, object?>? Report, string? Error)> ReconcileAsync(
        SqliteConnection c, CurrentUser user, DateTime from, DateTime to)
    {
        var (shopId, secret) = Credentials(c);
        if (shopId.Length == 0 || secret.Length == 0) return (null, "ЮKassa не настроена");
        var fromUtc = DateTime.SpecifyKind(from.Date, DateTimeKind.Local).ToUniversalTime();
        var toUtc = DateTime.SpecifyKind(to.Date.AddDays(1), DateTimeKind.Local).ToUniversalTime();
        var list = await YooKassa.ListPaymentsAsync(shopId, secret, fromUtc, toUtc);
        if (!list.Ok) return (null, list.Error ?? "ЮKassa недоступна");
        var yoo = list.Items ?? new List<YooKassa.PaymentInfo>();
        var yooById = yoo.ToDictionary(p => p.Id, StringComparer.Ordinal);

        const string localSelect = """
            SELECT op.*, u.full_name AS student_name FROM online_payments op
            JOIN users u ON u.id=op.student_id
            """;
        static string Text(Dictionary<string, object?> r, string key) =>
            r.TryGetValue(key, out var v) && v is not null ? Convert.ToString(v) ?? "" : "";
        static double Num(Dictionary<string, object?> r, string key) => Convert.ToDouble(r[key] ?? 0d);
        string Name(long studentId) =>
            (Convert.ToString(c.Scalar("SELECT full_name FROM users WHERE id=@id", ("@id", studentId))) ?? "").Trim();
        bool Visible(long studentId) => studentId > 0 && AdminScope.CanAccessStudent(user, c, studentId);

        // локальные платежи за период (с учётом ограничения администратора по площадкам)
        var args = new List<(string, object?)>
        {
            ("@from", from.ToString("yyyy-MM-dd") + " 00:00:00"),
            ("@to", to.Date.AddDays(1).ToString("yyyy-MM-dd") + " 00:00:00")
        };
        var sql = localSelect + " WHERE op.created_at>=@from AND op.created_at<@to";
        sql += AdminScope.StudentFilter(user, c, "op.student_id", "online", args);
        var locals = c.Rows(sql + " ORDER BY op.id", args.ToArray());
        var periodProviders = locals.Select(r => Text(r, "provider_payment_id"))
            .Where(p => p.Length > 0).ToHashSet(StringComparer.Ordinal);

        // запись Триады могла быть создана чуть раньше или позже периода
        Dictionary<string, object?>? LocalOutside(string where, object value)
        {
            var row = c.Row(localSelect + " WHERE " + where, ("@v", value));
            return row is not null && Visible(Convert.ToInt64(row["student_id"])) ? row : null;
        }

        var items = new List<Dictionary<string, object?>>();
        var ok = 0;

        bool SameAmount(Dictionary<string, object?> local, YooKassa.PaymentInfo yp)
        {
            var localCurrency = Text(local, "currency");
            if (localCurrency.Length == 0) localCurrency = "RUB";
            return yp.Amount is not null && Math.Abs(yp.Amount.Value - Num(local, "amount")) <= 0.01 &&
                   string.Equals(yp.Currency ?? "", localCurrency, StringComparison.OrdinalIgnoreCase);
        }

        Dictionary<string, object?> Item(string problem, Dictionary<string, object?>? local,
            YooKassa.PaymentInfo? yp, string pid, bool canPull, string note)
        {
            var studentId = local is not null ? Convert.ToInt64(local["student_id"])
                : long.TryParse(yp?.StudentId, out var sid) && sid > 0 ? sid : 0L;
            var amount = yp?.Amount ?? (local is not null ? Num(local, "amount") : 0d);
            var created = yp is not null && yp.CreatedAt.Length > 0 ? yp.CreatedAt
                : local is not null ? Text(local, "created_at") : "";
            return new Dictionary<string, object?>
            {
                ["problem"] = problem,
                ["provider_payment_id"] = pid,
                ["provider_status"] = yp?.Status ?? "",
                ["online_payment_id"] = local?["id"],
                ["student_name"] = local is not null ? Text(local, "student_name")
                    : Visible(studentId) ? Name(studentId) : "",
                ["amount"] = Math.Round(amount, 2),
                ["description"] = yp is not null && yp.Description.Length > 0 ? yp.Description
                    : local is not null ? Text(local, "description") : "",
                ["created_at"] = created,
                ["local_status"] = local is not null ? Text(local, "status") : "",
                ["can_pull"] = canPull,
                ["note"] = note
            };
        }

        void AddNotCredited(Dictionary<string, object?> local, YooKassa.PaymentInfo yp, string pid)
        {
            var same = SameAmount(local, yp);
            items.Add(Item("not_credited", local, yp, pid, same, same
                ? "Оплата прошла в ЮKassa, но не зачтена в Триаде"
                : $"Сумма в ЮKassa {yp.Amount:0.##} не совпадает с заказом {Num(local, "amount"):0.##}"));
        }

        foreach (var row in locals)
        {
            var pid = Text(row, "provider_payment_id");
            if (pid.Length == 0) continue;
            yooById.TryGetValue(pid, out var yp);
            if (Text(row, "status") == "succeeded")
            {
                if (yp is null)
                    items.Add(Item("not_confirmed", row, null, pid, false,
                        "Платежа с этим номером нет в ЮKassa за выбранный период"));
                else if (yp.Status != "succeeded" || !yp.Paid)
                    items.Add(Item("not_confirmed", row, yp, pid, false,
                        $"В ЮKassa платёж не оплачен (статус {yp.Status})"));
                else if (!SameAmount(row, yp))
                    items.Add(Item("amount_mismatch", row, yp, pid, false,
                        $"Сумма в ЮKassa {yp.Amount:0.##}, в Триаде {Num(row, "amount"):0.##}"));
                else ok++;
            }
            else if (yp is not null && yp.Status == "succeeded" && yp.Paid)
            {
                AddNotCredited(row, yp, pid);
            }
        }

        foreach (var yp in yoo)
        {
            if (yp.Status != "succeeded" || !yp.Paid || periodProviders.Contains(yp.Id)) continue;
            // запись вне периода ищем по номеру платежа ЮKassa
            var local = LocalOutside("op.provider_payment_id=@v", yp.Id);
            if (local is not null)
            {
                if (Text(local, "status") != "succeeded") AddNotCredited(local, yp, yp.Id);
                continue;
            }
            // в Триаде платежа нет: зачесть можно, если в метаданных есть ученик
            var studentId = long.TryParse(yp.StudentId, out var sid) && sid > 0 ? sid : 0L;
            var canPull = Visible(studentId) && yp.Amount is > 0 &&
                string.Equals(yp.Currency ?? "", "RUB", StringComparison.OrdinalIgnoreCase) &&
                c.Row("SELECT id FROM users WHERE id=@id AND role='student' AND active=1", ("@id", studentId)) is not null;
            items.Add(Item("not_in_triada", null, yp, yp.Id, canPull,
                canPull ? "Оплата прошла в ЮKassa, но её нет в Триаде — можно подтянуть"
                        : "В платеже ЮKassa нет данных ученика — зачислите оплату вручную"));
        }

        return (new Dictionary<string, object?>
        {
            ["from"] = from.ToString("yyyy-MM-dd"),
            ["to"] = to.ToString("yyyy-MM-dd"),
            ["generated_at"] = Db.Now(),
            ["yookassa_count"] = yoo.Count,
            ["local_count"] = locals.Count,
            ["ok_count"] = ok,
            ["problem_count"] = items.Count,
            ["truncated"] = list.Truncated,
            ["items"] = items
        }, null);
    }

    /// <summary>
    /// Ежедневная автоматическая сверка с ЮKassa за вчерашний день.
    /// При расхождениях уведомляет владельца и администраторов.
    /// </summary>
    public static async Task RunDailyReconcileAsync(SqliteConnection c, ILogger logger)
    {
        if (!Ready(c)) return;
        var today = DateTime.Today;
        var day = today.ToString("yyyy-MM-dd");
        if (Setting(c, "online_reconcile_day").Trim() == day) return;
        var ownerId = Convert.ToInt64(c.Scalar(
            "SELECT id FROM users WHERE role='owner' AND active=1 ORDER BY id LIMIT 1") ?? 0L);
        if (ownerId <= 0) return;
        var owner = new CurrentUser(ownerId, "owner", "", "", "", "");
        var yesterday = today.AddDays(-1);
        var (report, error) = await ReconcileAsync(c, owner, yesterday, yesterday);
        if (error is not null)
        {
            logger.LogWarning("online reconcile failed: {Error}", error);
            return;
        }
        c.Exec("INSERT INTO settings(key,value) VALUES('online_reconcile_day',@v) " +
               "ON CONFLICT(key) DO UPDATE SET value=@v", ("@v", day));
        var problems = Convert.ToInt32(report!["problem_count"] ?? 0);
        if (problems <= 0) return;
        var body = $"За {yesterday:dd.MM.yyyy} расхождений: {problems}. " +
            $"В ЮKassa платежей: {report["yookassa_count"]}, в Триаде: {report["local_count"]}, " +
            $"сходится: {report["ok_count"]}." +
            (report["truncated"] is true ? " ЮKassa вернула не все платежи — проверьте период вручную." : "") +
            " Откройте «Заявки» → «Сверка с ЮKassa». Зачислить оплату можно там же кнопкой «Подтянуть оплату».";
        Notify.Staff(c, "warning", "Сверка онлайн-платежей с ЮKassa", body, "#/requests",
            $"online-reconcile:{day}", "online_payments");
    }

    /// <summary>
    /// Подтягивает оплаченный платёж ЮKassa в Триаду: зачисляет уже известный платёж
    /// или создаёт запись по ученику из метаданных платежа. Сумма и статус
    /// всегда перепроверяются в ЮKassa.
    /// </summary>
    public static async Task<(Dictionary<string, object?>? Row, string? Error)> PullAsync(
        SqliteConnection c, CurrentUser user, string providerPaymentId)
    {
        var pid = providerPaymentId.Trim();
        if (pid.Length == 0) return (null, "Не указан номер платежа ЮKassa");
        var (shopId, secret) = Credentials(c);
        if (shopId.Length == 0 || secret.Length == 0) return (null, "ЮKassa не настроена");
        var check = await YooKassa.GetPaymentInfoAsync(shopId, secret, pid);
        if (!check.Ok || check.Payment is null) return (null, check.Error ?? "Платёж не найден в ЮKassa");
        var yp = check.Payment;
        if (yp.Status != "succeeded" || !yp.Paid) return (null, "Платёж в ЮKassa ещё не оплачен");
        if (yp.Amount is null || yp.Amount <= 0 ||
            !string.Equals(yp.Currency ?? "", "RUB", StringComparison.OrdinalIgnoreCase))
            return (null, "Не удалось определить сумму платежа в ЮKassa");

        // 1. Запись с этим номером ЮKassa уже есть
        var row = c.Row("SELECT * FROM online_payments WHERE provider_payment_id=@p", ("@p", pid));
        if (row is not null)
        {
            if (!AdminScope.CanAccessStudent(user, c, Convert.ToInt64(row["student_id"])))
                return (null, "Платёж недоступен администратору");
            if (Math.Abs(Convert.ToDouble(row["amount"]) - yp.Amount.Value) > 0.01)
                return (null, "Сумма платежа в ЮKassa не совпадает с заказом");
            if ((Convert.ToString(row["status"]) ?? "") == "succeeded") return (row, null);
            var (updated, error, _) = await SyncAsync(c, Convert.ToInt64(row["id"]), user.Id);
            return (updated, error);
        }

        // 2. Записи нет — создаём по ученику из метаданных платежа
        if (!long.TryParse(yp.StudentId, out var studentId) || studentId <= 0)
            return (null, "В платеже ЮKassa нет данных ученика. Зачислите оплату вручную.");
        var student = c.Row("SELECT id FROM users WHERE id=@id AND role='student' AND active=1", ("@id", studentId));
        if (student is null) return (null, "Ученик из платежа ЮKassa не найден");
        if (!AdminScope.CanAccessStudent(user, c, studentId))
            return (null, "Платёж недоступен администратору");
        var description = yp.Description.Trim();
        if (description.Length == 0) description = "Оплата обучения";
        if (description.Length > 256) description = description[..256];
        long onlineId;
        try
        {
            onlineId = c.Insert("online_payments", new Dictionary<string, object?>
            {
                ["student_id"] = studentId,
                ["created_by"] = user.Id,
                ["amount"] = Math.Round(yp.Amount.Value, 2),
                ["currency"] = "RUB",
                ["provider"] = "yookassa",
                ["provider_payment_id"] = pid,
                ["receipt_contact"] = yp.ReceiptContact,
                ["status"] = "pending",
                ["description"] = description,
                ["error"] = "",
                ["created_at"] = Db.Now(),
                ["updated_at"] = Db.Now()
            });
        }
        catch (SqliteException)
        {
            return (null, "Платёж уже подтягивается. Обновите отчёт.");
        }
        Audit.Write(c, user.Id, "online_payment_import", "online_payment", onlineId, $"{yp.Amount.Value}");

        var (pulled, pullError, _) = await SyncAsync(c, onlineId, user.Id);
        if (pullError is not null) return (pulled, pullError);
        if (pulled is null || Convert.ToString(pulled["status"]) != "succeeded")
            return (pulled, "Не удалось зачесть платёж");
        return (pulled, null);
    }

    /// <summary>
    /// Уведомление владельцу и администраторам об онлайн-платеже: в приложении и push.
    /// Ключ повтора не даёт одному событию прийти дважды (повторный вебхук или проверка).
    /// </summary>
    public static void NotifyStaff(SqliteConnection c, long onlinePaymentId, long studentId, string kind,
        string title, string body, string eventKey)
    {
        var name = (Convert.ToString(c.Scalar("SELECT full_name FROM users WHERE id=@id", ("@id", studentId))) ?? "").Trim();
        var text = name.Length > 0 ? $"{name}: {body}" : body;
        Notify.Send(c, "online_payments", new[] { "owner", "admin" }, kind, title, text, "#/requests",
            $"online-payment-staff:{onlinePaymentId}:{eventKey}");
    }

    private static Dictionary<string, object?>? ReloadRefund(SqliteConnection c, long id) =>
        c.Row("SELECT * FROM online_refunds WHERE id=@id", ("@id", id));

    private static Dictionary<string, object?>? Reload(SqliteConnection c, long id) =>
        c.Row("SELECT * FROM online_payments WHERE id=@id", ("@id", id));

    private static long? RequestId(Dictionary<string, object?> row) => NullableId(row, "payment_request_id");

    private static long? NullableId(Dictionary<string, object?> row, string column) =>
        row[column] is null ? null : Convert.ToInt64(row[column]);

    public static void RejectRequest(SqliteConnection c, long? requestId, string comment)
    {
        if (requestId is null) return;
        c.Exec("UPDATE payment_requests SET status='rejected', processed_at=@at, comment=@c WHERE id=@id AND status='new'",
            ("@at", Db.Now()), ("@c", comment), ("@id", requestId));
    }
}

/// <summary>Запросы к API ЮKassa. Ключи магазина передаются только на сервере.</summary>
public static class YooKassa
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };

    private static string BaseUrl
    {
        get
        {
            var custom = Db.Env("TRIADA_YOOKASSA_API_URL", "").Trim();
            return (custom.Length > 0 ? custom : "https://api.yookassa.ru/v3").TrimEnd('/');
        }
    }

    public sealed record CreateResult(bool Ok, string? PaymentId, string? ConfirmationUrl, string? Error);

    public sealed record RefundResult(bool Ok, string? Id, string? Status, double? Amount, string? Currency, string? Error, bool Retry = false);

    public sealed record PaymentInfo(string Id, string Status, bool Paid, double? Amount, string? Currency,
        string Description, string CreatedAt, string StudentId, string ReceiptContact,
        string PaymentMethodId = "", bool PaymentMethodSaved = false, string PaymentMethodTitle = "",
        string ReceiptRegistration = "");

    public sealed record PaymentInfoResult(bool Ok, PaymentInfo? Payment, string? Error, bool Retry = false);

    public sealed record PaymentListResult(bool Ok, List<PaymentInfo>? Items, bool Truncated, string? Error, bool Retry = false);

    /// <summary>Ответ платёжного сервиса: документ JSON или текст ошибки. Retry — ошибку связи можно повторить.</summary>
    private sealed record Reply(JsonDocument? Doc, string? Error, bool Retry)
    {
        public bool Ok => Doc is not null;
    }

    private static async Task<Reply> SendAsync(HttpMethod method, string path, string shopId, string secret,
        object? payload = null, string idempotenceKey = "")
    {
        try
        {
            using var request = new HttpRequestMessage(method, BaseUrl + path);
            request.Headers.Authorization = Basic(shopId, secret);
            if (idempotenceKey.Length > 0) request.Headers.TryAddWithoutValidation("Idempotence-Key", idempotenceKey);
            if (payload is not null)
                request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
            using var response = await Http.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            var doc = JsonDocument.Parse(text);
            if (!response.IsSuccessStatusCode)
            {
                var code = (int)response.StatusCode;
                var error = ErrorText(doc.RootElement, code);
                doc.Dispose();
                return new Reply(null, error, code is 429 or >= 500);
            }
            return new Reply(doc, null, false);
        }
        catch (HttpRequestException) { return new Reply(null, "Нет связи с ЮKassa", true); }
        catch (TaskCanceledException) { return new Reply(null, "ЮKassa не ответила вовремя", true); }
        catch (JsonException) { return new Reply(null, "Некорректный ответ ЮKassa", true); }
    }

    /// <summary>Чек 54-ФЗ: одна услуга «Оплата обучения», полный расчёт, ставка НДС из настроек.</summary>
    private static Dictionary<string, object?> Receipt(string description, string value, string receiptContact, int vatCode) => new()
    {
        ["customer"] = receiptContact.Contains('@')
            ? new Dictionary<string, object?> { ["email"] = receiptContact }
            : new Dictionary<string, object?> { ["phone"] = receiptContact },
        ["items"] = new[]
        {
            new Dictionary<string, object?>
            {
                ["description"] = description,
                ["quantity"] = "1.00",
                ["amount"] = Money(value),
                ["vat_code"] = vatCode,
                ["payment_subject"] = "service",
                ["payment_mode"] = "full_payment"
            }
        }
    };

    private static Dictionary<string, object?> Money(string value) =>
        new() { ["value"] = value, ["currency"] = "RUB" };

    private static string Short(string description) => description.Length > 128 ? description[..128] : description;

    public static async Task<CreateResult> CreatePaymentAsync(string shopId, string secret, double amount,
        string returnUrl, string description, Dictionary<string, string> metadata, string idempotenceKey,
        string receiptContact = "", int vatCode = 1, string paymentMethodId = "", bool savePaymentMethod = false)
    {
        var shortDescription = Short(description);
        var value = amount.ToString("0.00", CultureInfo.InvariantCulture);
        var payload = new Dictionary<string, object?>
        {
            ["amount"] = Money(value),
            ["capture"] = true,
            ["description"] = shortDescription,
            ["metadata"] = metadata
        };
        if (paymentMethodId.Length > 0)
        {
            // автоплатёж с сохранённой карты: ссылка на страницу оплаты не нужна
            payload["payment_method_id"] = paymentMethodId;
        }
        else
        {
            payload["confirmation"] = new Dictionary<string, object?> { ["type"] = "redirect", ["return_url"] = returnUrl };
            if (savePaymentMethod) payload["save_payment_method"] = true;
        }
        if (receiptContact.Length > 0) payload["receipt"] = Receipt(shortDescription, value, receiptContact, vatCode);
        var reply = await SendAsync(HttpMethod.Post, "/payments", shopId, secret, payload, idempotenceKey);
        if (!reply.Ok) return new CreateResult(false, null, null, reply.Error);
        using var doc = reply.Doc!;
        var root = doc.RootElement;
        var id = Str(root, "id");
        var url = "";
        if (root.TryGetProperty("confirmation", out var conf) && conf.ValueKind == JsonValueKind.Object)
            url = Str(conf, "confirmation_url");
        if (id.Length == 0 || (paymentMethodId.Length == 0 && url.Length == 0))
            return new CreateResult(false, null, null, "ЮKassa не вернула ссылку на оплату");
        return new CreateResult(true, id, url, null);
    }

    /// <summary>Отменяет платёж в ЮKassa, пока он не оплачен (ссылка больше не действует).</summary>
    public static async Task<(bool Ok, string Status, string? Error)> CancelPaymentAsync(string shopId,
        string secret, string paymentId, string idempotenceKey)
    {
        var reply = await SendAsync(HttpMethod.Post, "/payments/" + Uri.EscapeDataString(paymentId) + "/cancel",
            shopId, secret, new Dictionary<string, object?>(), idempotenceKey);
        if (!reply.Ok) return (false, "", reply.Error);
        using var doc = reply.Doc!;
        return (true, Str(doc.RootElement, "status"), null);
    }

    /// <summary>Платёж ЮKassa целиком: статус, сумма, описание, метаданные и контакт чека.</summary>
    public static async Task<PaymentInfoResult> GetPaymentInfoAsync(string shopId, string secret, string paymentId)
    {
        var reply = await SendAsync(HttpMethod.Get, "/payments/" + Uri.EscapeDataString(paymentId), shopId, secret);
        if (!reply.Ok) return new PaymentInfoResult(false, null, reply.Error, reply.Retry);
        using var doc = reply.Doc!;
        var info = ParsePayment(doc.RootElement);
        return info is null
            ? new PaymentInfoResult(false, null, "Некорректный ответ ЮKassa")
            : new PaymentInfoResult(true, info, null);
    }

    /// <summary>Список платежей ЮKassa за период (границы — UTC). Постранично, до maxPages страниц.</summary>
    public static async Task<PaymentListResult> ListPaymentsAsync(string shopId, string secret,
        DateTime fromUtc, DateTime toUtc, int maxPages = 10)
    {
        var items = new List<PaymentInfo>();
        var cursor = "";
        var query = "/payments?created_at.gte=" +
            Uri.EscapeDataString(fromUtc.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture)) +
            "&created_at.lt=" +
            Uri.EscapeDataString(toUtc.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture)) +
            "&limit=100";
        for (var page = 0; page < maxPages; page++)
        {
            var reply = await SendAsync(HttpMethod.Get,
                query + (cursor.Length > 0 ? "&cursor=" + Uri.EscapeDataString(cursor) : ""), shopId, secret);
            if (!reply.Ok) return new PaymentListResult(false, null, false, reply.Error, reply.Retry);
            using var doc = reply.Doc!;
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("items", out var arr) &&
                arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in arr.EnumerateArray())
                {
                    var info = ParsePayment(el);
                    if (info is not null) items.Add(info);
                }
            }
            cursor = Str(root, "next_cursor");
            if (cursor.Length == 0) return new PaymentListResult(true, items, false, null);
        }
        return new PaymentListResult(true, items, true, null);
    }

    /// <summary>Создаёт возврат платежа в ЮKassa. Сумма — рубли, можно вернуть часть платежа.</summary>
    public static async Task<RefundResult> CreateRefundAsync(string shopId, string secret, string paymentId,
        double amount, string description, string idempotenceKey, string receiptContact = "", int vatCode = 1)
    {
        var shortDescription = Short(description);
        var value = amount.ToString("0.00", CultureInfo.InvariantCulture);
        var payload = new Dictionary<string, object?>
        {
            ["payment_id"] = paymentId,
            ["amount"] = Money(value),
            ["description"] = shortDescription
        };
        if (receiptContact.Length > 0) payload["receipt"] = Receipt(shortDescription, value, receiptContact, vatCode);
        var reply = await SendAsync(HttpMethod.Post, "/refunds", shopId, secret, payload, idempotenceKey);
        if (!reply.Ok) return new RefundResult(false, null, null, null, null, reply.Error, reply.Retry);
        using var doc = reply.Doc!;
        var id = Str(doc.RootElement, "id");
        if (id.Length == 0)
            return new RefundResult(false, null, null, null, null, "ЮKassa не вернула номер возврата");
        return new RefundResult(true, id, Str(doc.RootElement, "status"), null, null, null);
    }

    /// <summary>Статус возврата в ЮKassa: pending, succeeded или canceled.</summary>
    public static async Task<RefundResult> GetRefundAsync(string shopId, string secret, string refundId)
    {
        var reply = await SendAsync(HttpMethod.Get, "/refunds/" + Uri.EscapeDataString(refundId), shopId, secret);
        if (!reply.Ok) return new RefundResult(false, null, null, null, null, reply.Error, reply.Retry);
        using var doc = reply.Doc!;
        var root = doc.RootElement;
        var (value, currency) = ParseAmount(root);
        return new RefundResult(true, Str(root, "id"), Str(root, "status"), value, currency, null);
    }

    private static PaymentInfo? ParsePayment(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        var id = Str(root, "id");
        if (id.Length == 0) return null;
        var paid = root.TryGetProperty("paid", out var paidEl) && paidEl.ValueKind == JsonValueKind.True;
        var (value, currency) = ParseAmount(root);
        var studentId = "";
        if (root.TryGetProperty("metadata", out var meta) && meta.ValueKind == JsonValueKind.Object &&
            meta.TryGetProperty("student_id", out var sid))
            studentId = sid.ValueKind switch
            {
                JsonValueKind.String => sid.GetString() ?? "",
                JsonValueKind.Number => sid.GetRawText(),
                _ => ""
            };
        var contact = "";
        if (root.TryGetProperty("receipt", out var receipt) && receipt.ValueKind == JsonValueKind.Object &&
            receipt.TryGetProperty("customer", out var customer) && customer.ValueKind == JsonValueKind.Object)
        {
            contact = Str(customer, "email");
            if (contact.Length == 0) contact = Str(customer, "phone");
        }
        // сохранённая карта: ЮKassa возвращает её id и признак сохранения
        var methodId = "";
        var methodSaved = false;
        var methodTitle = "";
        if (root.TryGetProperty("payment_method", out var pm) && pm.ValueKind == JsonValueKind.Object)
        {
            methodId = Str(pm, "id");
            methodSaved = pm.TryGetProperty("saved", out var savedEl) && savedEl.ValueKind == JsonValueKind.True;
            methodTitle = Str(pm, "title");
            if (methodTitle.Length == 0 && pm.TryGetProperty("card", out var card) && card.ValueKind == JsonValueKind.Object)
            {
                var last4 = Str(card, "last4");
                if (last4.Length > 0) methodTitle = "Карта *" + last4;
            }
            if (methodTitle.Length == 0 && Str(pm, "type") == "bank_card") methodTitle = "Банковская карта";
        }
        return new PaymentInfo(id, Str(root, "status"), paid, value, currency, Str(root, "description"),
            Str(root, "created_at"), studentId, contact, methodId, methodSaved, methodTitle,
            Str(root, "receipt_registration"));
    }

    private static (double? Value, string Currency) ParseAmount(JsonElement root)
    {
        if (!root.TryGetProperty("amount", out var amountEl) || amountEl.ValueKind != JsonValueKind.Object)
            return (null, "");
        var raw = Str(amountEl, "value");
        double? value = double.TryParse(raw, NumberStyles.Any, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
        return (value, Str(amountEl, "currency"));
    }

    private static AuthenticationHeaderValue Basic(string shopId, string secret) =>
        new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{shopId}:{secret}")));

    private static string Str(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString() ?? ""
            : "";

    private static string ErrorText(JsonElement root, int code)
    {
        var description = Str(root, "description");
        if (description.Length > 0) return description;
        return code > 0 ? $"Ошибка платёжного сервиса ({code})" : "Ошибка платёжного сервиса";
    }
}
