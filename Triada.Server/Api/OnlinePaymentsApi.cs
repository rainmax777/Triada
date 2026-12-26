using System.Data;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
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
            var description = "Оплата обучения";
            var amount = body.Dbl("amount");
            if (tariffId is not null)
            {
                var offer = MeApi.SubscriptionOffer(c, studentId, tariffId, groupId);
                description = $"Оплата обучения: {offer["tariff_name"]} · {offer["group_name"]}";
                amount = Convert.ToDouble(offer["price"]);
            }
            if (amount <= 0) return Api.Fail("Укажите сумму");
            if (amount > 500000) return Api.Fail("Слишком большая сумма");
            amount = Math.Round(amount, 2);

            // чек 54-ФЗ: контакт берём из формы, иначе из профиля плательщика;
            // проверяем до создания заявки, чтобы не оставлять лишнюю заявку при ошибке
            var receiptContact = OnlinePayments.ReceiptsEnabled(c)
                ? OnlinePayments.ResolveReceiptContact(c, user.RealId, body.Str("contact"))
                : "";

            // один ключ на открытую форму: повтор после обрыва связи вернёт тот же ответ
            var idemKey = ctx.Request.Headers["Idempotency-Key"].ToString().Trim();
            var useKey = idemKey.Length is > 0 and <= 128;
            if (useKey)
            {
                var saved = c.Row("SELECT result FROM idempotency_keys WHERE key=@k AND user_id=@u",
                    ("@k", idemKey), ("@u", user.Id));
                if (saved is not null)
                {
                    var text = Convert.ToString(saved["result"]) ?? "";
                    if (text.Length == 0) return Api.Fail("Платёж уже создаётся. Попробуйте через минуту.", 409);
                    return Results.Text(text, "application/json; charset=utf-8");
                }
                var claimed = c.Exec("""
                    INSERT OR IGNORE INTO idempotency_keys(key,user_id,scope,result,created_at)
                    VALUES(@k,@u,'online_payment','',@at)
                    """, ("@k", idemKey), ("@u", user.Id), ("@at", Db.Now()));
                if (claimed == 0) return Api.Fail("Платёж уже создаётся. Попробуйте через минуту.", 409);
            }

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
                      AND ABS(amount-@a)<0.005
                      AND (@rc='' OR receipt_contact=@rc)
                    ORDER BY id DESC LIMIT 1
                    """, ("@s", studentId), ("@t", tariffId), ("@g", groupId),
                    ("@i", invoiceId), ("@a", amount), ("@rc", receiptContact),
                    ("@fresh", DateTime.Now.AddMinutes(-5).ToString("yyyy-MM-dd HH:mm:ss")));
                if (existing is null)
                {
                    (requestId, amount) = MeApi.CreatePaymentRequest(c, user.Id, studentId,
                        tariffId, groupId, amount, "online", body.Str("comment"),
                        body.LngOrNull("subscriptionId"), invoiceId);
                    var subscriptionId = c.Scalar("SELECT subscription_id FROM payment_requests WHERE id=@id", ("@id", requestId));
                    onlineId = c.Insert("online_payments", new Dictionary<string, object?>
                    {
                        ["student_id"] = studentId,
                        ["created_by"] = user.Id,
                        ["payment_request_id"] = requestId,
                        ["tariff_id"] = tariffId,
                        ["group_id"] = groupId,
                        ["subscription_id"] = subscriptionId,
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
                ReleaseIdem(c, useKey, idemKey, user.Id);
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
                    SaveIdem(c, useKey, idemKey, user.Id, same);
                    return Api.Ok(same);
                }
                ReleaseIdem(c, useKey, idemKey, user.Id);
                return Api.Fail("Платёж уже создаётся. Попробуйте через минуту.", 409);
            }

            var returnUrl = OnlinePayments.Setting(c, "online_payments_return_url").Trim();
            if (returnUrl.Length == 0)
                returnUrl = $"{ctx.Request.Scheme}://{ctx.Request.Host}/#/me-payments";

            var (shopId, secret) = OnlinePayments.Credentials(c);
            var result = await YooKassa.CreatePaymentAsync(shopId, secret, amount, returnUrl, description,
                new Dictionary<string, string>
                {
                    ["student_id"] = studentId.ToString(CultureInfo.InvariantCulture),
                    ["online_payment_id"] = onlineId.ToString(CultureInfo.InvariantCulture)
                }, $"online-payment-{onlineId}", receiptContact, OnlinePayments.VatCode(c));
            if (!result.Ok)
            {
                var error = result.Error ?? "Платёжный сервис недоступен";
                c.Exec("UPDATE online_payments SET status='failed', error=@e, updated_at=@at WHERE id=@id",
                    ("@e", error), ("@at", Db.Now()), ("@id", onlineId));
                OnlinePayments.RejectRequest(c, requestId, "Платёжный сервис не принял платёж");
                Audit.Write(c, user.Id, "online_payment_failed", "online_payment", onlineId, error);
                ReleaseIdem(c, useKey, idemKey, user.Id);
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
            SaveIdem(c, useKey, idemKey, user.Id, payload);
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
                       confirmation_url, payment_id, paid_at, error, created_at, updated_at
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
            // чужие и неизвестные уведомления не пишем в журнал: иначе любой прохожий
            // может наполнить базу. Ответ всегда 200, чтобы не раскрывать список платежей.
            if (row is null) return Api.Ok(new { ok = true });

            var ip = ctx.Connection.RemoteIpAddress?.ToString() ?? "";
            c.Exec("""
                INSERT INTO online_payment_events(online_payment_id, provider, provider_payment_id, event, status, payload, ip, created_at)
                VALUES(@op,@pr,@pp,@e,@st,@pl,@ip,@at)
                """,
                ("@op", row["id"]), ("@pr", "yookassa"), ("@pp", providerId), ("@e", eventName),
                ("@st", Convert.ToString(row["status"]) ?? ""),
                ("@pl", raw.Length > 2000 ? raw[..2000] : raw), ("@ip", ip), ("@at", Db.Now()));

            var (_, error, retry) = await OnlinePayments.SyncAsync(c, Convert.ToInt64(row["id"]), 0);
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
                       cu.full_name AS created_by_name, pu.full_name AS processed_by_name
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
            return Api.Ok(Api.MaskFor(user, rows.Take(200).ToList()));
        });

        app.MapPost("/api/admin/online-payments/{id:long}/sync", async (HttpContext ctx, Db db, long id) =>
        {
            var user = ctx.Require("owner", "admin");
            using var c = db.Open();
            var row = c.Row("SELECT * FROM online_payments WHERE id=@id", ("@id", id));
            if (row is null) return Api.Fail("Платёж не найден", 404);
            if (!AdminScope.CanAccessStudent(user, c, Convert.ToInt64(row["student_id"])))
                return Api.Fail("Платёж недоступен администратору", 403);
            var (updated, error, _) = await OnlinePayments.SyncAsync(c, id, user.Id);
            if (error is not null) return Api.Fail(error);
            return Api.Ok(Api.MaskFor(user, updated!));
        });
    }

    private static long? QueryId(HttpContext ctx, string key)
        => long.TryParse(ctx.Request.Query[key].ToString(), out var id) ? id : null;

    /// <summary>Запоминает ответ на ключ повтора и убирает старые ключи.</summary>
    private static void SaveIdem(SqliteConnection c, bool useKey, string key, long userId, object payload)
    {
        if (!useKey) return;
        c.Exec("UPDATE idempotency_keys SET result=@r WHERE key=@k AND user_id=@u",
            ("@r", JsonSerializer.Serialize(payload, Api.Json)), ("@k", key), ("@u", userId));
        c.Exec("DELETE FROM idempotency_keys WHERE created_at < @cut",
            ("@cut", DateTime.Now.AddDays(-7).ToString("yyyy-MM-dd HH:mm:ss")));
    }

    /// <summary>Снимает ключ повтора, если платёж не создан — тогда запрос можно повторить.</summary>
    private static void ReleaseIdem(SqliteConnection c, bool useKey, string key, long userId)
    {
        if (!useKey) return;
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
    /// Перепроверяет платёж в ЮKassa и зачисляет его один раз. Повторные уведомления
    /// и проверки не создают второй платёж.
    /// </summary>
    /// <summary>Retry=true — ошибку связи можно повторить позже (вебхук просит ЮKassa прислать уведомление снова).</summary>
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

        var check = await YooKassa.GetPaymentAsync(shopId, secret, providerId);
        if (!check.Ok)
        {
            var message = check.Error ?? "Платёжный сервис недоступен";
            c.Exec("UPDATE online_payments SET error=@e, updated_at=@at WHERE id=@id",
                ("@e", message), ("@at", Db.Now()), ("@id", id));
            return (Reload(c, id), message, check.Retry);
        }

        var providerStatus = check.Status ?? "";
        if (providerStatus == "canceled")
        {
            c.Exec("UPDATE online_payments SET status='canceled', error=@e, updated_at=@at WHERE id=@id AND status<>'succeeded'",
                ("@e", "Платёж отменён в ЮKassa"), ("@at", Db.Now()), ("@id", id));
            RejectRequest(c, RequestId(row), "Онлайн-оплата не завершена");
            return (Reload(c, id), null, false);
        }

        if (providerStatus != "succeeded" || !check.Paid)
        {
            c.Exec("UPDATE online_payments SET error='', updated_at=@at WHERE id=@id AND status IN ('pending','waiting','processing')",
                ("@at", Db.Now()), ("@id", id));
            return (Reload(c, id), null, false);
        }

        // сумма и валюта должны совпасть с созданным заказом
        var amount = Convert.ToDouble(row["amount"]);
        var currency = Convert.ToString(row["currency"]) ?? "RUB";
        if (check.Amount is null || Math.Abs(check.Amount.Value - amount) > 0.01 ||
            !string.Equals(check.Currency ?? "", currency, StringComparison.OrdinalIgnoreCase))
        {
            const string message = "Сумма платежа в ЮKassa не совпадает с заказом";
            c.Exec("UPDATE online_payments SET error=@e, updated_at=@at WHERE id=@id",
                ("@e", message), ("@at", Db.Now()), ("@id", id));
            return (Reload(c, id), message, false);
        }

        // зачисление атомарное: захват, платёж и смена статуса — в одной транзакции.
        // Повторный вебхук или проверка получат claimed=0 и не создадут второй платёж.
        using var tx = c.BeginTransaction();
        var claimed = c.Exec("""
            UPDATE online_payments SET status='processing', processed_by=@u, updated_at=@at
            WHERE id=@id AND status IN ('pending','waiting','processing')
            """, ("@u", processedBy), ("@at", Db.Now()), ("@id", id));
        if (claimed == 0) return (Reload(c, id), null, false);

        var studentId = Convert.ToInt64(row["student_id"]);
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
            paymentId = FinanceApi.CreatePayment(c, processedBy, studentId, amount, "online", Db.Today(),
                NullableId(row, "subscription_id"), NullableId(row, "invoice_id"),
                "Онлайн-оплата (ЮKassa)", "");
        }

        c.Exec("UPDATE online_payments SET status='succeeded', payment_id=@p, paid_at=@at, error='', updated_at=@at WHERE id=@id",
            ("@p", paymentId), ("@at", Db.Now()), ("@id", id));
        Notify.StudentFamily(c, studentId, "payments", "info", "Оплата получена",
            $"Онлайн-платёж на {amount:0.##} ₽ зачтён. Спасибо!", $"online-payment:{id}");
        Audit.Write(c, processedBy, "online_payment_paid", "online_payment", id, $"{amount}");
        tx.Commit();
        return (Reload(c, id), null, false);
    }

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

    public sealed record StatusResult(bool Ok, string? Status, bool Paid, double? Amount, string? Currency, string? Error, bool Retry = false);

    public static async Task<CreateResult> CreatePaymentAsync(string shopId, string secret, double amount,
        string returnUrl, string description, Dictionary<string, string> metadata, string idempotenceKey,
        string receiptContact = "", int vatCode = 1)
    {
        var shortDescription = description.Length > 128 ? description[..128] : description;
        var value = amount.ToString("0.00", CultureInfo.InvariantCulture);
        var payload = new Dictionary<string, object?>
        {
            ["amount"] = new Dictionary<string, object?>
            {
                ["value"] = value,
                ["currency"] = "RUB"
            },
            ["capture"] = true,
            ["confirmation"] = new Dictionary<string, object?>
            {
                ["type"] = "redirect",
                ["return_url"] = returnUrl
            },
            ["description"] = shortDescription,
            ["metadata"] = metadata
        };
        if (receiptContact.Length > 0)
        {
            // чек 54-ФЗ: одна услуга «Оплата обучения», полный расчёт, ставка НДС из настроек
            payload["receipt"] = new Dictionary<string, object?>
            {
                ["customer"] = receiptContact.Contains('@')
                    ? new Dictionary<string, object?> { ["email"] = receiptContact }
                    : new Dictionary<string, object?> { ["phone"] = receiptContact },
                ["items"] = new[]
                {
                    new Dictionary<string, object?>
                    {
                        ["description"] = shortDescription,
                        ["quantity"] = "1.00",
                        ["amount"] = new Dictionary<string, object?>
                        {
                            ["value"] = value,
                            ["currency"] = "RUB"
                        },
                        ["vat_code"] = vatCode,
                        ["payment_subject"] = "service",
                        ["payment_mode"] = "full_payment"
                    }
                }
            };
        }
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, BaseUrl + "/payments");
            request.Headers.Authorization = Basic(shopId, secret);
            request.Headers.TryAddWithoutValidation("Idempotence-Key", idempotenceKey);
            request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
            using var response = await Http.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (!response.IsSuccessStatusCode)
                return new CreateResult(false, null, null, ErrorText(root, (int)response.StatusCode));
            var id = Str(root, "id");
            var url = "";
            if (root.TryGetProperty("confirmation", out var conf) && conf.ValueKind == JsonValueKind.Object)
                url = Str(conf, "confirmation_url");
            if (id.Length == 0 || url.Length == 0)
                return new CreateResult(false, null, null, "ЮKassa не вернула ссылку на оплату");
            return new CreateResult(true, id, url, null);
        }
        catch (HttpRequestException)
        {
            return new CreateResult(false, null, null, "Нет связи с ЮKassa");
        }
        catch (TaskCanceledException)
        {
            return new CreateResult(false, null, null, "ЮKassa не ответила вовремя");
        }
        catch (JsonException)
        {
            return new CreateResult(false, null, null, "Некорректный ответ ЮKassa");
        }
    }

    public static async Task<StatusResult> GetPaymentAsync(string shopId, string secret, string paymentId)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get,
                BaseUrl + "/payments/" + Uri.EscapeDataString(paymentId));
            request.Headers.Authorization = Basic(shopId, secret);
            using var response = await Http.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (!response.IsSuccessStatusCode)
                return new StatusResult(false, null, false, null, null, ErrorText(root, (int)response.StatusCode),
                    Retry: (int)response.StatusCode is 429 or >= 500);
            var status = Str(root, "status");
            var paid = root.TryGetProperty("paid", out var paidEl) && paidEl.ValueKind == JsonValueKind.True;
            double? value = null;
            var currency = "";
            if (root.TryGetProperty("amount", out var amountEl) && amountEl.ValueKind == JsonValueKind.Object)
            {
                var raw = Str(amountEl, "value");
                if (double.TryParse(raw, NumberStyles.Any, CultureInfo.InvariantCulture, out var parsed)) value = parsed;
                currency = Str(amountEl, "currency");
            }
            return new StatusResult(true, status, paid, value, currency, null);
        }
        catch (HttpRequestException)
        {
            return new StatusResult(false, null, false, null, null, "Нет связи с ЮKassa", Retry: true);
        }
        catch (TaskCanceledException)
        {
            return new StatusResult(false, null, false, null, null, "ЮKassa не ответила вовремя", Retry: true);
        }
        catch (JsonException)
        {
            return new StatusResult(false, null, false, null, null, "Некорректный ответ ЮKassa", Retry: true);
        }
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
