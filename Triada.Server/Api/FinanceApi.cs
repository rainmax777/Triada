using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Triada.Auth;
using Triada.Data;

namespace Triada.Api;

/// <summary>Деньги: платежи, абонементы, долги, зарплаты, расходы, экспорт.</summary>
public static class FinanceApi
{
    public static void Map(WebApplication app)
    {
        // ---------- платежи ----------
        app.MapGet("/api/admin/payments", (HttpContext ctx, Db db) =>
        {
            var user = ctx.Require("owner", "admin");
            var from = ctx.Request.Query["from"].ToString();
            var to = ctx.Request.Query["to"].ToString();
            var studentId = ctx.Request.Query["studentId"].ToString();
            var sql = """
                SELECT p.*, u.full_name AS student_name, t.name AS tariff_name,
                       ru.full_name AS received_by_name
                FROM payments p JOIN users u ON u.id=p.student_id
                LEFT JOIN subscriptions s ON s.id=p.subscription_id
                LEFT JOIN tariffs t ON t.id=s.tariff_id
                LEFT JOIN users ru ON ru.id=p.received_by
                WHERE 1=1
                """;
            using var c = db.Open();
            var args = new List<(string, object?)>();
            if (from.Length > 0) { sql += " AND p.paid_on>=@from"; args.Add(("@from", from)); }
            if (to.Length > 0) { sql += " AND p.paid_on<=@to"; args.Add(("@to", to)); }
            if (studentId.Length > 0) { sql += " AND p.student_id=@s"; args.Add(("@s", long.Parse(studentId))); }
            sql += AdminScope.StudentFilter(user, c, "p.student_id", "pay", args);
            sql += " ORDER BY p.paid_on DESC, p.id DESC LIMIT 500";
            return Api.Ok(Api.MaskFor(user, c.Rows(sql, args.ToArray())));
        });

        app.MapPost("/api/admin/payments", async (HttpContext ctx, Db db) =>
        {
            var owner = ctx.Require("owner", "admin");
            var body = await Api.Body(ctx);
            var studentId = body.LngOrNull("student_id");
            var amount = body.Dbl("amount");
            if (studentId is null) return Api.Fail("Выберите ученика");
            if (amount <= 0) return Api.Fail("Сумма должна быть больше нуля");
            using var c = db.Open();
            if (!AdminScope.CanAccessStudent(owner, c, studentId.Value))
                return Api.Fail("Ученик недоступен администратору", 403);

            // Двойной клик и повторная отправка после обрыва связи не создают второй платёж.
            var idempotencyKey = ctx.Request.Headers["Idempotency-Key"].ToString().Trim();
            if (idempotencyKey.Length is > 0 and <= 128)
            {
                var existing = c.Row("SELECT result FROM idempotency_keys WHERE key=@k AND user_id=@u",
                    ("@k", idempotencyKey), ("@u", owner.Id));
                if (existing is not null)
                {
                    var saved = Convert.ToString(existing["result"]) ?? "";
                    if (saved.Length == 0) return Api.Fail("Этот платёж уже обрабатывается", 409);
                    return Results.Text(saved, "application/json; charset=utf-8");
                }
                var claimed = c.Exec("""
                    INSERT OR IGNORE INTO idempotency_keys(key,user_id,scope,result,created_at)
                    VALUES(@k,@u,'payment','',@at)
                    """, ("@k", idempotencyKey), ("@u", owner.Id), ("@at", Db.Now()));
                if (claimed == 0) return Api.Fail("Этот платёж уже обрабатывается", 409);
            }

            long id;
            try
            {
                id = CreatePayment(c, owner.Id, studentId.Value, amount, body.Str("method", "cash"),
                    body.Str("paid_on", Db.Today()), body.LngOrNull("subscription_id"), body.LngOrNull("invoice_id"),
                    body.Str("purpose"), body.Str("comment"));
            }
            catch
            {
                if (idempotencyKey.Length is > 0 and <= 128)
                    c.Exec("DELETE FROM idempotency_keys WHERE key=@k AND user_id=@u",
                        ("@k", idempotencyKey), ("@u", owner.Id));
                throw;
            }
            Audit.Write(c, owner.Id, "payment", "payment", id, $"{amount}");
            // ученик и родители узнают об оплате сразу — и в кабинете, и в push
            Notify.StudentFamily(c, studentId.Value, "payments", "info", "Оплата принята",
                $"Платёж на {amount:0.##} ₽ учтён «{Db.Today()}». Спасибо!", $"payment:{id}");
            if (idempotencyKey.Length is > 0 and <= 128)
            {
                c.Exec("UPDATE idempotency_keys SET result=@r WHERE key=@k AND user_id=@u",
                    ("@r", $"{{\"id\":{id}}}"), ("@k", idempotencyKey), ("@u", owner.Id));
                c.Exec("DELETE FROM idempotency_keys WHERE created_at < @cut",
                    ("@cut", DateTime.Now.AddDays(-7).ToString("yyyy-MM-dd HH:mm:ss")));
            }
            return Api.Ok(new { id });
        });

        app.MapPut("/api/admin/payments/{id:long}", async (HttpContext ctx, Db db, long id) =>
        {
            var owner = ctx.Require("owner", "admin");
            var body = await Api.Body(ctx);
            using var c = db.Open();
            var old = c.Row("SELECT * FROM payments WHERE id=@id", ("@id", id));
            if (old is null) return Api.Fail("Платёж не найден", 404);
            if (!AdminScope.CanAccessStudent(owner, c, Convert.ToInt64(old["student_id"])))
                return Api.Fail("Платёж недоступен администратору", 403);
            c.Update("payments", id, new Dictionary<string, object?>
            {
                ["amount"] = body.ContainsKey("amount") ? Math.Round(body.Dbl("amount"), 2) : old["amount"],
                ["method"] = body.ContainsKey("method") ? body.Str("method") : old["method"],
                ["paid_on"] = body.ContainsKey("paid_on") ? body.Str("paid_on") : old["paid_on"],
                ["purpose"] = body.ContainsKey("purpose") ? body.Str("purpose") : old["purpose"],
                ["comment"] = body.ContainsKey("comment") ? body.Str("comment") : old["comment"]
            });
            RecalcSubscription(c, old["subscription_id"] is null ? null : Convert.ToInt64(old["subscription_id"]));
            RecalcInvoice(c, old["invoice_id"] is null ? null : Convert.ToInt64(old["invoice_id"]));
            Audit.Write(c, owner.Id, "payment_update", "payment", id, "");
            return Api.Ok(new { ok = true });
        });

        app.MapDelete("/api/admin/payments/{id:long}", (HttpContext ctx, Db db, long id) =>
        {
            var owner = ctx.Require("owner", "admin");
            using var c = db.Open();
            var old = c.Row("SELECT * FROM payments WHERE id=@id", ("@id", id));
            if (old is null) return Api.Fail("Платёж не найден", 404);
            if (!AdminScope.CanAccessStudent(owner, c, Convert.ToInt64(old["student_id"])))
                return Api.Fail("Платёж недоступен администратору", 403);
            c.Exec("DELETE FROM payments WHERE id=@id", ("@id", id));
            RecalcSubscription(c, old["subscription_id"] is null ? null : Convert.ToInt64(old["subscription_id"]));
            RecalcInvoice(c, old["invoice_id"] is null ? null : Convert.ToInt64(old["invoice_id"]));
            Audit.Write(c, owner.Id, "payment_delete", "payment", id, $"{old["amount"]}");
            return Api.Ok(new { ok = true });
        });

        // ---------- абонементы ----------
        // Данные для формы абонемента одним запросом: активные группы ученика, тарифы и его действующие абонементы.
        app.MapGet("/api/admin/subscriptions/form-data", (HttpContext ctx, Db db) =>
        {
            var user = ctx.Require("owner", "admin");
            if (!long.TryParse(ctx.Request.Query["studentId"].ToString(), out var studentId) || studentId <= 0)
                return Api.Fail("Выберите ученика");
            using var c = db.Open();
            if (!AdminScope.CanAccessStudent(user, c, studentId))
                return Api.Fail("Ученик недоступен администратору", 403);
            var groups = c.Rows($"""
                SELECT g.id, g.name,
                       (SELECT GROUP_CONCAT(gt.tariff_id, ',') FROM group_tariffs gt WHERE gt.group_id=g.id) AS tariff_ids,
                       (SELECT GROUP_CONCAT(t.id, ',') FROM tariffs t
                         WHERE t.active=1 AND {Pricing.AvailableForGroupSql("g", "t")}) AS available_tariff_ids
                FROM enrollments e JOIN groups g ON g.id=e.group_id
                WHERE e.student_id=@id AND e.active=1 AND g.active=1
                ORDER BY g.name COLLATE ru
                """, ("@id", studentId));
            var tariffs = Api.MaskMoney(user, c.Rows("SELECT * FROM tariffs WHERE active=1 ORDER BY name COLLATE ru"));
            var subscriptions = Api.MaskMoney(user, c.Rows("""
                SELECT s.id, s.status, s.starts_on, s.ends_on, s.lessons_left, s.lessons_total,
                       s.price, s.amount_paid, MAX(s.price - s.amount_paid, 0) AS debt,
                       t.name AS tariff_name, g.name AS group_name
                FROM subscriptions s
                LEFT JOIN tariffs t ON t.id=s.tariff_id
                LEFT JOIN groups g ON g.id=s.group_id
                WHERE s.student_id=@id AND s.status IN ('active','frozen')
                ORDER BY s.ends_on, s.id
                """, ("@id", studentId)));
            return Api.Ok(new { groups, tariffs, subscriptions });
        });

        app.MapGet("/api/admin/subscriptions", (HttpContext ctx, Db db) =>
        {
            var user = ctx.Require("owner", "admin");
            var status = ctx.Request.Query["status"].ToString();
            var studentId = ctx.Request.Query["studentId"].ToString();
            var search = ctx.Request.Query["q"].ToString();
            var sort = ctx.Request.Query["sort"].ToString();
            var paged = int.TryParse(ctx.Request.Query["page"].ToString(), out var page) && page > 0;
            var pageSize = int.TryParse(ctx.Request.Query["pageSize"].ToString(), out var ps) && ps > 0
                ? Math.Min(ps, 200) : 100;
            var sql = """
                SELECT s.*, u.full_name AS student_name, u.phone AS student_phone, t.name AS tariff_name,
                       t.duration_days, COALESCE(t.freeze_days, 0) AS freeze_days,
                       (SELECT COALESCE(SUM(f.days),0) FROM subscription_freezes f
                         WHERE f.subscription_id=s.id AND f.ends_on<>'') AS freeze_used,
                       g.name AS group_name, MAX(s.price - s.amount_paid, 0) AS debt
                FROM subscriptions s JOIN users u ON u.id=s.student_id
                LEFT JOIN tariffs t ON t.id=s.tariff_id LEFT JOIN groups g ON g.id=s.group_id
                WHERE (@status='' OR s.status=@status) AND (@sid=0 OR s.student_id=@sid)
                """;
            using var c = db.Open();
            var args = new List<(string, object?)>
            {
                ("@status", status), ("@sid", long.TryParse(studentId, out var sid) ? sid : 0)
            };
            sql += AdminScope.StudentFilter(user, c, "s.student_id", "sub", args);
            sql += " ORDER BY s.starts_on DESC, s.id DESC";
            var rows = FilterAndSortSubscriptions(c.Rows(sql, args.ToArray()), search, sort);
            if (!paged) return Api.Ok(Api.MaskFor(user, rows));
            var total = rows.Count;
            var lastPage = Math.Max(1, (int)Math.Ceiling(total / (double)pageSize));
            var current = Math.Min(page, lastPage);
            var items = rows.Skip((current - 1) * pageSize).Take(pageSize).ToList();
            return Api.Ok(new
            {
                items = Api.MaskFor(user, items), total, page = current, page_size = pageSize
            });
        });

        app.MapPost("/api/admin/subscriptions", async (HttpContext ctx, Db db) =>
        {
            var owner = ctx.Require("owner", "admin");
            var body = await Api.Body(ctx);
            var studentId = body.LngOrNull("student_id");
            if (studentId is null) return Api.Fail("Выберите ученика");
            using var c = db.Open();
            if (!AdminScope.CanAccessStudent(owner, c, studentId.Value))
                return Api.Fail("Ученик недоступен администратору", 403);
            var id = CreateSubscription(c, owner.Id, studentId.Value, body);
            Audit.Write(c, owner.Id, "subscription_create", "subscription", id, "");
            return Api.Ok(new { id });
        });

        app.MapPut("/api/admin/subscriptions/{id:long}", async (HttpContext ctx, Db db, long id) =>
        {
            var owner = ctx.Require("owner", "admin");
            var body = await Api.Body(ctx);
            using var c = db.Open();
            var row = c.Row("SELECT * FROM subscriptions WHERE id=@id", ("@id", id));
            if (row is null) return Api.Fail("Абонемент не найден", 404);
            if (!AdminScope.CanAccessStudent(owner, c, Convert.ToInt64(row["student_id"])))
                return Api.Fail("Абонемент недоступен администратору", 403);
            var sets = new Dictionary<string, object?>();
            foreach (var key in new[] { "starts_on", "ends_on", "status", "comment", "purchased_on" })
                if (body.ContainsKey(key)) sets[key] = body.Str(key);
            if (body.ContainsKey("group_id")) sets["group_id"] = body.LngOrNull("group_id");
            if (body.ContainsKey("lessons_total")) sets["lessons_total"] = body.Lng("lessons_total");
            if (body.ContainsKey("lessons_left")) sets["lessons_left"] = body.Lng("lessons_left");
            if (body.ContainsKey("amount_paid")) sets["amount_paid"] = Math.Round(body.Dbl("amount_paid"), 2);

            var currentStatus = (string?)row["status"] ?? "";
            if (body.ContainsKey("status") && body.Str("status") == "frozen" && currentStatus != "frozen")
                return Api.Fail("Для заморозки используйте кнопку «Заморозить» — так сохранятся срок и история");
            if (currentStatus == "frozen" && body.ContainsKey("status") && body.Str("status") != "frozen")
                return Api.Fail("Сначала возобновите абонемент кнопкой «Возобновить»");

            var hasBase = body.ContainsKey("base_price") || body.ContainsKey("price");
            var hasDiscount = body.ContainsKey("discount_percent");
            if (hasBase || hasDiscount)
            {
                var currentBase = Convert.ToDouble(row["base_price"]);
                if (currentBase <= 0) currentBase = Convert.ToDouble(row["price"]);
                var basePrice = body.ContainsKey("base_price") ? body.Dbl("base_price")
                    : body.ContainsKey("price") ? body.Dbl("price")
                    : currentBase;
                if (basePrice < 0) return Api.Fail("Цена не может быть отрицательной");

                var requested = hasDiscount ? body.Dbl("discount_percent")
                    : Convert.ToDouble(row["discount_percent"]);
                if (hasDiscount && !Discounts.IsValidIndividual(requested))
                    return Api.Fail("Скидка должна быть 0 или от 5 до 100% с шагом 5%");

                double discountPercent;
                string discountType;
                if (hasDiscount)
                {
                    var startsOn = body.ContainsKey("starts_on") ? body.Str("starts_on")
                        : (string?)row["starts_on"] ?? Db.Today();
                    var tariffId = row["tariff_id"] is null ? (long?)null : Convert.ToInt64(row["tariff_id"]);
                    (_, discountPercent, discountType) = Discounts.Resolve(
                        c, Convert.ToInt64(row["student_id"]), startsOn, tariffId, basePrice, requested);
                }
                else
                {
                    discountPercent = Convert.ToDouble(row["discount_percent"]);
                    discountType = (string?)row["discount_type"] ?? "";
                }

                sets["base_price"] = Math.Round(basePrice, 2);
                sets["discount_percent"] = discountPercent;
                sets["discount_type"] = discountType;
                sets["price"] = Discounts.FinalPrice(basePrice, discountPercent);
            }
            if (sets.Count > 0) c.Update("subscriptions", id, sets);
            Audit.Write(c, owner.Id, "subscription_update", "subscription", id, string.Join(",", sets.Keys));
            return Api.Ok(new { ok = true });
        });

        // ---------- заморозка абонемента ----------
        app.MapGet("/api/admin/subscriptions/{id:long}/freezes", (HttpContext ctx, Db db, long id) =>
        {
            var user = ctx.Require("owner", "admin");
            using var c = db.Open();
            var sub = c.Row("SELECT student_id FROM subscriptions WHERE id=@id", ("@id", id));
            if (sub is null) return Api.Fail("Абонемент не найден", 404);
            if (!AdminScope.CanAccessStudent(user, c, Convert.ToInt64(sub["student_id"])))
                return Api.Fail("Абонемент недоступен администратору", 403);
            return Api.Ok(new
            {
                freeze_days = Freezes.TariffLimit(c, id),
                freeze_used = Freezes.UsedDays(c, id),
                items = Freezes.History(c, id)
            });
        });

        app.MapPost("/api/admin/subscriptions/{id:long}/freeze", async (HttpContext ctx, Db db, long id) =>
        {
            var owner = ctx.Require("owner", "admin");
            var body = await Api.Body(ctx);
            using var c = db.Open();
            var sub = c.Row("SELECT student_id FROM subscriptions WHERE id=@id", ("@id", id));
            if (sub is null) return Api.Fail("Абонемент не найден", 404);
            if (!AdminScope.CanAccessStudent(owner, c, Convert.ToInt64(sub["student_id"])))
                return Api.Fail("Абонемент недоступен администратору", 403);

            var reason = body.Str("reason").Trim();
            if (reason.Length > 500) return Api.Fail("Причина слишком длинная (до 500 символов)");
            var limit = Freezes.TariffLimit(c, id);
            var days = body.ContainsKey("days")
                ? (int)body.Lng("days")
                : Math.Max(0, limit - Freezes.UsedDays(c, id));
            var startsOn = body.Str("starts_on");
            DateTime? start = DateTime.TryParse(startsOn, out var parsed) ? parsed : null;
            var freezeId = Freezes.Start(c, id, days, reason, owner.Id, start);
            return Api.Ok(new { id = freezeId });
        });

        app.MapPost("/api/admin/subscriptions/{id:long}/resume", (HttpContext ctx, Db db, long id) =>
        {
            var owner = ctx.Require("owner", "admin");
            using var c = db.Open();
            var sub = c.Row("SELECT student_id FROM subscriptions WHERE id=@id", ("@id", id));
            if (sub is null) return Api.Fail("Абонемент не найден", 404);
            if (!AdminScope.CanAccessStudent(owner, c, Convert.ToInt64(sub["student_id"])))
                return Api.Fail("Абонемент недоступен администратору", 403);
            var (days, endsOn) = Freezes.Resume(c, id, owner.Id);
            return Api.Ok(new { ok = true, days, ends_on = endsOn });
        });

        app.MapDelete("/api/admin/subscriptions/{id:long}", (HttpContext ctx, Db db, long id) =>
        {
            var owner = ctx.Require("owner", "admin");
            using var c = db.Open();
            var row = c.Row("SELECT student_id FROM subscriptions WHERE id=@id", ("@id", id));
            if (row is null) return Api.Fail("Абонемент не найден", 404);
            if (!AdminScope.CanAccessStudent(owner, c, Convert.ToInt64(row["student_id"])))
                return Api.Fail("Абонемент недоступен администратору", 403);
            c.Exec("UPDATE payments SET subscription_id=NULL WHERE subscription_id=@id", ("@id", id));
            c.Exec("UPDATE invoices SET subscription_id=NULL WHERE subscription_id=@id", ("@id", id));
            c.Exec("DELETE FROM subscriptions WHERE id=@id", ("@id", id));
            Audit.Write(c, owner.Id, "subscription_delete", "subscription", id, "");
            return Api.Ok(new { ok = true });
        });

        // ---------- заявки на оплату ----------
        app.MapGet("/api/admin/requests", (HttpContext ctx, Db db) =>
        {
            var user = ctx.Require("owner", "admin");
            var status = ctx.Request.Query["status"].ToString();
            using var c = db.Open();
            var args = new List<(string, object?)> { ("@st", status) };
            var sql = """
                SELECT pr.*, u.full_name AS student_name, u.phone AS student_phone,
                       COALESCE(pt.name, t.name) AS tariff_name, pt.price AS tariff_price,
                       g.name AS group_name, cu.full_name AS created_by_name
                FROM payment_requests pr JOIN users u ON u.id=pr.student_id
                LEFT JOIN subscriptions s ON s.id=pr.subscription_id LEFT JOIN tariffs t ON t.id=s.tariff_id
                LEFT JOIN tariffs pt ON pt.id=pr.tariff_id LEFT JOIN groups g ON g.id=pr.group_id
                LEFT JOIN users cu ON cu.id=pr.created_by
                WHERE (@st='' OR pr.status=@st)
                """;
            sql += AdminScope.StudentFilter(user, c, "pr.student_id", "req", args);
            sql += " ORDER BY pr.created_at DESC LIMIT 200";
            return Api.Ok(Api.MaskFor(user, c.Rows(sql, args.ToArray())));
        });

        app.MapPost("/api/admin/requests/{id:long}/confirm", async (HttpContext ctx, Db db, long id) =>
        {
            var owner = ctx.Require("owner", "admin");
            var body = await Api.Body(ctx);
            using var c = db.Open();
            var req = c.Row("SELECT * FROM payment_requests WHERE id=@id", ("@id", id));
            if (req is null) return Api.Fail("Заявка не найдена", 404);
            if ((string)req["status"]! != "new") return Api.Fail("Заявка уже обработана");
            if (!AdminScope.CanAccessStudent(owner, c, Convert.ToInt64(req["student_id"])))
                return Api.Fail("Заявка недоступна администратору", 403);

            var amount = body.ContainsKey("amount") ? body.Dbl("amount") : Convert.ToDouble(req["amount"]);
            var method = body.Str("method", (string)req["method"]!);
            var paymentId = ConfirmRequest(c, owner.Id, req, amount, method,
                body.Str("paid_on", Db.Today()), body.Str("comment"));
            return Api.Ok(new { payment_id = paymentId });
        });

        app.MapPost("/api/admin/requests/{id:long}/reject", async (HttpContext ctx, Db db, long id) =>
        {
            var owner = ctx.Require("owner", "admin");
            var body = await Api.Body(ctx);
            using var c = db.Open();
            var req = c.Row("SELECT student_id FROM payment_requests WHERE id=@id", ("@id", id));
            if (req is null) return Api.Fail("Заявка не найдена", 404);
            if (!AdminScope.CanAccessStudent(owner, c, Convert.ToInt64(req["student_id"])))
                return Api.Fail("Заявка недоступна администратору", 403);
            c.Exec("UPDATE payment_requests SET status='rejected', processed_by=@u, processed_at=@at, comment=@c WHERE id=@id",
                ("@u", owner.Id), ("@at", Db.Now()), ("@c", body.Str("comment")), ("@id", id));
            Audit.Write(c, owner.Id, "request_reject", "payment_request", id, "");
            return Api.Ok(new { ok = true });
        });

        // ---------- заявки на заморозку абонемента ----------
        app.MapGet("/api/admin/freeze-requests", (HttpContext ctx, Db db) =>
        {
            var user = ctx.Require("owner", "admin");
            var status = ctx.Request.Query["status"].ToString();
            using var c = db.Open();
            var args = new List<(string, object?)> { ("@st", status) };
            var sql = """
                SELECT fr.*, u.full_name AS student_name, u.phone AS student_phone,
                       t.name AS tariff_name, g.name AS group_name, cu.full_name AS created_by_name,
                       pu.full_name AS processed_by_name,
                       s.ends_on AS sub_ends_on, s.lessons_left, s.lessons_total, s.status AS sub_status
                FROM freeze_requests fr
                JOIN users u ON u.id=fr.student_id
                JOIN subscriptions s ON s.id=fr.subscription_id
                LEFT JOIN tariffs t ON t.id=s.tariff_id
                LEFT JOIN groups g ON g.id=s.group_id
                LEFT JOIN users cu ON cu.id=fr.created_by
                LEFT JOIN users pu ON pu.id=fr.processed_by
                WHERE (@st='' OR fr.status=@st)
                """;
            sql += AdminScope.StudentFilter(user, c, "fr.student_id", "frq", args);
            sql += " ORDER BY fr.created_at DESC, fr.id DESC LIMIT 200";
            return Api.Ok(Api.MaskFor(user, c.Rows(sql, args.ToArray())));
        });

        app.MapPost("/api/admin/freeze-requests/{id:long}/confirm", (HttpContext ctx, Db db, long id) =>
        {
            var owner = ctx.Require("owner", "admin");
            using var c = db.Open();
            var (found, error) = LoadFreezeRequest(c, owner, id);
            if (error is not null) return error;
            var req = found!;
            var studentId = Convert.ToInt64(req["student_id"]);
            var days = Convert.ToInt32(req["days"]);
            var freezeId = Freezes.ApproveRequest(c, req, owner.Id);
            Notify.StudentFamily(c, studentId, "freezes", "info", "Абонемент заморожен",
                $"Заморозка на {days} дн. подтверждена администратором.", $"freeze-confirmed:{id}", "#/me-subscriptions");
            Audit.Write(c, owner.Id, "freeze_request_confirm", "freeze_request", id, $"заморозка #{freezeId}");
            return Api.Ok(new { ok = true, freeze_id = freezeId });
        });

        app.MapPost("/api/admin/freeze-requests/{id:long}/reject", async (HttpContext ctx, Db db, long id) =>
        {
            var owner = ctx.Require("owner", "admin");
            var body = await Api.Body(ctx);
            using var c = db.Open();
            var (found, error) = LoadFreezeRequest(c, owner, id);
            if (error is not null) return error;
            var req = found!;
            var comment = body.Str("comment").Trim();
            if (comment.Length > 500) return Api.Fail("Комментарий слишком длинный (до 500 символов)");
            if (comment.Length == 0) comment = "Заморозка не согласована";
            var studentId = Freezes.RejectRequest(c, req, owner.Id, comment);
            Notify.StudentFamily(c, studentId, "freezes", "warning",
                "Заявка на заморозку отклонена", comment,
                $"freeze-rejected:{id}", "#/me-subscriptions");
            Audit.Write(c, owner.Id, "freeze_request_reject", "freeze_request", id, comment);
            return Api.Ok(new { ok = true });
        });

        // ---------- финансовая сводка ----------
        app.MapGet("/api/admin/finance", (HttpContext ctx, Db db) =>
        {
            var user = ctx.Require("owner");
            var from = ctx.Request.Query["from"].ToString();
            var to = ctx.Request.Query["to"].ToString();
            if (from.Length == 0) from = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1).ToString("yyyy-MM-dd");
            if (to.Length == 0) to = DateTime.Today.ToString("yyyy-MM-dd");

            using var c = db.Open();
            var income = c.Num("SELECT COALESCE(SUM(amount),0) FROM payments WHERE paid_on BETWEEN @f AND @t", ("@f", from), ("@t", to));
            var expenses = c.Num("SELECT COALESCE(SUM(amount),0) FROM expenses WHERE spent_on BETWEEN @f AND @t", ("@f", from), ("@t", to));
            var byMethod = c.Rows("""
                SELECT method, COUNT(*) AS count, COALESCE(SUM(amount),0) AS amount FROM payments
                WHERE paid_on BETWEEN @f AND @t GROUP BY method ORDER BY amount DESC
                """, ("@f", from), ("@t", to));
            var byCategory = c.Rows("""
                SELECT category, COUNT(*) AS count, COALESCE(SUM(amount),0) AS amount FROM expenses
                WHERE spent_on BETWEEN @f AND @t GROUP BY category ORDER BY amount DESC
                """, ("@f", from), ("@t", to));
            var byMonth = c.Rows("""
                WITH RECURSIVE m(d) AS (
                    SELECT date(@f,'start of month')
                    UNION ALL SELECT date(d,'+1 month') FROM m WHERE d < date(@t,'start of month')
                )
                SELECT strftime('%Y-%m', d) AS month,
                    (SELECT COALESCE(SUM(amount),0) FROM payments p WHERE p.paid_on LIKE strftime('%Y-%m', d) || '%') AS income,
                    (SELECT COALESCE(SUM(amount),0) FROM expenses e WHERE e.spent_on LIKE strftime('%Y-%m', d) || '%') AS expenses
                FROM m
                """, ("@f", from), ("@t", to));
            var debtors = DashboardApi.Debtors(c);
            return Api.Ok(new
            {
                from,
                to,
                income = Api.Money(user, income),
                expenses = Api.Money(user, expenses),
                profit = Api.Money(user, income - expenses),
                payments_count = c.Long("SELECT COUNT(*) FROM payments WHERE paid_on BETWEEN @f AND @t", ("@f", from), ("@t", to)),
                avg_payment = Api.Money(user, c.Num("SELECT COALESCE(AVG(amount),0) FROM payments WHERE paid_on BETWEEN @f AND @t", ("@f", from), ("@t", to))),
                debt_total = Api.Money(user, debtors.Sum(d => Convert.ToDouble(d["total_debt"]))),
                debtors_count = debtors.Count,
                by_method = Api.MaskMoney(user, byMethod),
                by_category = Api.MaskMoney(user, byCategory),
                by_month = Api.MaskMoney(user, byMonth)
            });
        });

        app.MapGet("/api/admin/debtors", (HttpContext ctx, Db db) =>
        {
            var user = ctx.Require("owner", "admin");
            using var c = db.Open();
            return Api.Ok(Api.MaskFor(user, DashboardApi.Debtors(c, AdminScope.LocationIds(user, c))));
        });

        app.MapGet("/api/admin/salary", (HttpContext ctx, Db db) =>
        {
            var user = ctx.Require("owner");
            var month = ctx.Request.Query["month"].ToString();
            if (month.Length == 0) month = DateTime.Now.ToString("yyyy-MM");
            using var c = db.Open();
            var rows = Salary.ForMonth(c, month);
            var totals = new
            {
                accrued = rows.Sum(r => Convert.ToDouble(r["accrued"])),
                paid = rows.Sum(r => Convert.ToDouble(r["paid"])),
                balance = rows.Sum(r => Convert.ToDouble(r["balance"]))
            };
            return Api.Ok(new
            {
                month,
                rows = Api.MaskMoney(user, rows),
                totals = new
                {
                    accrued = Api.Money(user, totals.accrued),
                    paid = Api.Money(user, totals.paid),
                    balance = Api.Money(user, totals.balance)
                }
            });
        });

        // ---------- экспорт CSV ----------
        app.MapGet("/api/admin/export", (HttpContext ctx, Db db) =>
        {
            ctx.RequireExport("owner");
            var type = ctx.Request.Query["type"].ToString();
            var from = ctx.Request.Query["from"].ToString();
            var to = ctx.Request.Query["to"].ToString();
            var month = ctx.Request.Query["month"].ToString();
            if (from.Length == 0) from = new DateTime(DateTime.Today.Year, 1, 1).ToString("yyyy-MM-dd");
            if (to.Length == 0) to = DateTime.Today.ToString("yyyy-MM-dd");
            if (month.Length == 0) month = DateTime.Now.ToString("yyyy-MM");

            using var c = db.Open();
            (string Name, string[] Headers, List<object?[]> Rows) data = type switch
            {
                "payments" => ("payments",
                    new[] { "Дата", "Ученик", "Сумма", "Способ", "Назначение", "Абонемент", "Комментарий" },
                    c.Rows("""
                        SELECT p.paid_on, u.full_name, p.amount, p.method, p.purpose, t.name AS tariff_name, p.comment
                        FROM payments p JOIN users u ON u.id=p.student_id
                        LEFT JOIN subscriptions s ON s.id=p.subscription_id LEFT JOIN tariffs t ON t.id=s.tariff_id
                        WHERE p.paid_on BETWEEN @f AND @t ORDER BY p.paid_on
                        """, ("@f", from), ("@t", to))
                        .Select(r => new object?[] { r["paid_on"], r["full_name"], r["amount"], r["method"], r["purpose"], r["tariff_name"], r["comment"] }).ToList()),
                "expenses" => ("expenses",
                    new[] { "Дата", "Категория", "Название", "Сумма", "Площадка", "Преподаватель", "Комментарий" },
                    c.Rows("""
                        SELECT e.spent_on, e.category, e.title, e.amount, l.name AS location_name, u.full_name AS trainer_name, e.comment
                        FROM expenses e LEFT JOIN locations l ON l.id=e.location_id LEFT JOIN users u ON u.id=e.trainer_id
                        WHERE e.spent_on BETWEEN @f AND @t ORDER BY e.spent_on
                        """, ("@f", from), ("@t", to))
                        .Select(r => new object?[] { r["spent_on"], r["category"], r["title"], r["amount"], r["location_name"], r["trainer_name"], r["comment"] }).ToList()),
                "debtors" => ("debtors",
                    new[] { "Ученик", "Телефон", "Долг по абонементам", "Долг по счетам", "Неоплаченных занятий", "Итого долг", "Абонемент до" },
                    DashboardApi.Debtors(c)
                        .Select(r => new object?[] { r["full_name"], r["phone"], r["sub_debt"], r["invoice_debt"], r["unpaid_lessons"], r["total_debt"], r["sub_ends"] }).ToList()),
                "students" => ("students",
                    new[] { "Ученик", "Телефон", "Статус", "Группы", "Абонемент до", "Остаток занятий", "Долг" },
                    c.Rows("""
                        SELECT u.full_name, u.phone, s.status,
                          (SELECT GROUP_CONCAT(g.name, ', ') FROM enrollments e JOIN groups g ON g.id=e.group_id
                             WHERE e.student_id=u.id AND e.active=1) AS groups,
                          (SELECT sub.ends_on FROM subscriptions sub WHERE sub.student_id=u.id AND sub.status='active'
                             ORDER BY sub.ends_on DESC LIMIT 1) AS sub_ends,
                          (SELECT sub.lessons_left FROM subscriptions sub WHERE sub.student_id=u.id AND sub.status='active'
                             ORDER BY sub.ends_on DESC LIMIT 1) AS lessons_left,
                          (SELECT COALESCE(SUM(MAX(sub.price - sub.amount_paid,0)),0) FROM subscriptions sub
                             WHERE sub.student_id=u.id AND sub.status IN ('active','frozen','finished')) AS debt
                        FROM users u JOIN students s ON s.user_id=u.id WHERE u.active=1 ORDER BY u.full_name COLLATE ru
                        """)
                        .Select(r => new object?[] { r["full_name"], r["phone"], r["status"], r["groups"], r["sub_ends"], r["lessons_left"], r["debt"] }).ToList()),
                "attendance" => ("attendance",
                    new[] { "Дата", "Время", "Группа", "Ученик", "Преподаватель", "Статус" },
                    c.Rows("""
                        SELECT substr(l.starts_at,1,10) AS d, substr(l.starts_at,12,5) AS t, g.name AS group_name,
                               u.full_name AS student_name, tr.full_name AS trainer_name, a.status
                        FROM attendance a JOIN lessons l ON l.id=a.lesson_id JOIN users u ON u.id=a.student_id
                        LEFT JOIN groups g ON g.id=l.group_id LEFT JOIN users tr ON tr.id=l.trainer_id
                        WHERE substr(l.starts_at,1,10) BETWEEN @f AND @t ORDER BY l.starts_at, u.full_name COLLATE ru
                        """, ("@f", from), ("@t", to))
                        .Select(r => new object?[] { r["d"], r["t"], r["group_name"], r["student_name"], r["trainer_name"],
                            r["status"] switch { "present" => "Был", "late" => "Опоздал", "absent" => "Прогул", "excused" => "Уважительная", _ => r["status"] } }).ToList()),
                "salary" => ("salary",
                    new[] { "Сотрудник", "Роль", "Тип оплаты", "Ставка", "Занятий", "База платежей", "Начислено", "Выплачено", "Остаток" },
                    Salary.ForMonth(c, month)
                        .Select(r => new object?[] { r["trainer_name"], (string?)r["kind"] == "admin" ? "Администратор" : "Преподаватель",
                            r["pay_type"], r["pay_value"], r["lessons_done"],
                            r["payments_base"], r["accrued"], r["paid"], r["balance"] }).ToList()),
                _ => ("export", new[] { "Нет данных" }, new List<object?[]>())
            };

            var sb = new StringBuilder();
            sb.AppendLine(string.Join(";", data.Headers.Select(Csv)));
            foreach (var row in data.Rows)
                sb.AppendLine(string.Join(";", row.Select(Csv)));
            var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(sb.ToString())).ToArray();
            return Results.File(bytes, "text/csv; charset=utf-8", $"triada-{data.Name}-{DateTime.Now:yyyy-MM-dd}.csv");
        });
    }

    private static string Csv(object? value)
    {
        var s = value switch
        {
            null => "",
            double d => d.ToString("0.00", CultureInfo.InvariantCulture).Replace('.', ','),
            _ => value.ToString() ?? ""
        };
        if (s.Contains(';') || s.Contains('"') || s.Contains('\n')) s = "\"" + s.Replace("\"", "\"\"") + "\"";
        return s;
    }

    /// <summary>Подтверждение заявки на оплату: платёж, продление абонемента и закрытие заявки.
    /// Используется и при ручном подтверждении, и при успешной онлайн-оплате.</summary>
    public static long ConfirmRequest(SqliteConnection c, long processedBy, Dictionary<string, object?> req,
        double amount, string method, string paidOn, string comment, string purpose = "Оплата по заявке ученика")
    {
        var id = Convert.ToInt64(req["id"]);
        var studentId = Convert.ToInt64(req["student_id"]);
        var subscriptionId = req["subscription_id"] is null ? (long?)null : Convert.ToInt64(req["subscription_id"]);
        if (req["tariff_id"] is not null)
        {
            subscriptionId = CreateRenewalSubscription(c, processedBy, studentId,
                Convert.ToInt64(req["tariff_id"]),
                req["group_id"] is null ? (long?)null : Convert.ToInt64(req["group_id"]),
                amount, paidOn);
        }
        else if (subscriptionId is null && req["invoice_id"] is null)
        {
            var active = c.Rows("SELECT id FROM subscriptions WHERE student_id=@s AND status='active' ORDER BY ends_on DESC LIMIT 2",
                ("@s", studentId));
            if (active.Count == 1) subscriptionId = Convert.ToInt64(active[0]["id"]);
        }
        var paymentId = CreatePayment(c, processedBy, studentId, amount, method, paidOn, subscriptionId,
            req["invoice_id"] is null ? null : Convert.ToInt64(req["invoice_id"]), purpose, comment);
        c.Exec("UPDATE payment_requests SET status='confirmed', processed_by=@u, processed_at=@at, payment_id=@p WHERE id=@id",
            ("@u", processedBy), ("@at", Db.Now()), ("@p", paymentId), ("@id", id));
        Audit.Write(c, processedBy, "request_confirm", "payment_request", id, $"{amount}");
        return paymentId;
    }

    public static long CreatePayment(SqliteConnection c, long ownerId, long studentId, double amount, string method,
        string paidOn, long? subscriptionId, long? invoiceId, string purpose, string comment)
    {
        if (amount <= 0) throw new ApiException("Сумма должна быть больше нуля");
        if (subscriptionId is null && invoiceId is null)
            return AllocatePayment(c, ownerId, studentId, amount, method, paidOn, purpose, comment);

        return InsertPayment(c, ownerId, studentId, amount, method, paidOn, subscriptionId, invoiceId, purpose, comment);
    }

    private static long InsertPayment(SqliteConnection c, long ownerId, long studentId, double amount, string method,
        string paidOn, long? subscriptionId, long? invoiceId, string purpose, string comment)
    {
        // оплата счёта абонемента засчитывается и в абонемент
        if (subscriptionId is null && invoiceId is not null)
        {
            var linked = c.Scalar("SELECT subscription_id FROM invoices WHERE id=@id", ("@id", invoiceId));
            if (linked is not null) subscriptionId = Convert.ToInt64(linked);
        }
        var id = c.Insert("payments", new Dictionary<string, object?>
        {
            ["student_id"] = studentId, ["subscription_id"] = subscriptionId, ["invoice_id"] = invoiceId,
            ["amount"] = Math.Round(amount, 2), ["method"] = method, ["paid_on"] = paidOn,
            ["purpose"] = purpose, ["comment"] = comment, ["received_by"] = ownerId,
            ["created_at"] = Db.Now()
        });
        RecalcSubscription(c, subscriptionId);
        RecalcInvoice(c, invoiceId);
        return id;
    }

    /// <summary>
    /// Оплата без привязки закрывает долги ученика: сначала открытые счета без абонемента (в том числе разовые
    /// посещения), затем недоплаченные абонементы; остаток остаётся предоплатой.
    /// </summary>
    private static long AllocatePayment(SqliteConnection c, long ownerId, long studentId, double amount,
        string method, string paidOn, string purpose, string comment)
    {
        var left = Math.Round(amount, 2);
        long? first = null;

        foreach (var inv in c.Rows("""
            SELECT i.id, i.title, i.amount,
                   COALESCE((SELECT SUM(p.amount) FROM payments p WHERE p.invoice_id=i.id),0) AS paid
            FROM invoices i WHERE i.student_id=@s AND i.status='open' AND i.subscription_id IS NULL
            ORDER BY i.due_on, i.id
            """, ("@s", studentId)))
        {
            if (left <= 0.01) break;
            var due = Math.Round(Convert.ToDouble(inv["amount"]) - Convert.ToDouble(inv["paid"]), 2);
            if (due <= 0.01) continue;
            var part = Math.Round(Math.Min(left, due), 2);
            var id = InsertPayment(c, ownerId, studentId, part, method, paidOn, null, Convert.ToInt64(inv["id"]),
                purpose.Length > 0 ? purpose : Convert.ToString(inv["title"]) ?? "", comment);
            first ??= id;
            left = Math.Round(left - part, 2);
        }

        foreach (var sub in c.Rows("""
            SELECT id, price, amount_paid FROM subscriptions
            WHERE student_id=@s AND status IN ('active','frozen','finished') AND price - amount_paid > 0.01
            ORDER BY ends_on, id
            """, ("@s", studentId)))
        {
            if (left <= 0.01) break;
            var due = Math.Round(Convert.ToDouble(sub["price"]) - Convert.ToDouble(sub["amount_paid"]), 2);
            if (due <= 0.01) continue;
            var part = Math.Round(Math.Min(left, due), 2);
            var id = InsertPayment(c, ownerId, studentId, part, method, paidOn, Convert.ToInt64(sub["id"]), null,
                purpose.Length > 0 ? purpose : "Абонемент", comment);
            first ??= id;
            left = Math.Round(left - part, 2);
        }

        if (left > 0.01 || first is null)
        {
            var rest = left > 0.01 ? left : Math.Round(amount, 2);
            var id = InsertPayment(c, ownerId, studentId, rest, method, paidOn, null, null,
                purpose.Length > 0 ? purpose : "Предоплата", comment);
            first ??= id;
        }

        return first.Value;
    }

    /// <summary>
    /// Возврат онлайн-платежа: отрицательная запись в payments с теми же абонементом и счётом,
    /// что у исходного платежа. Пересчёт уменьшает оплату абонемента и открывает счёт снова,
    /// а доход за месяц уменьшается на сумму возврата.
    /// </summary>
    public static long RefundPayment(SqliteConnection c, long ownerId, long studentId, long? originalPaymentId,
        double amount, string paidOn, string comment)
    {
        if (amount <= 0) throw new ApiException("Сумма возврата должна быть больше нуля");
        long? subscriptionId = null;
        long? invoiceId = null;
        if (originalPaymentId is not null)
        {
            var original = c.Row("SELECT student_id, subscription_id, invoice_id FROM payments WHERE id=@id",
                ("@id", originalPaymentId));
            if (original is not null && Convert.ToInt64(original["student_id"]) == studentId)
            {
                if (original["subscription_id"] is not null) subscriptionId = Convert.ToInt64(original["subscription_id"]);
                if (original["invoice_id"] is not null) invoiceId = Convert.ToInt64(original["invoice_id"]);
            }
        }
        return InsertPayment(c, ownerId, studentId, -Math.Round(amount, 2), "online", paidOn,
            subscriptionId, invoiceId, "Возврат онлайн-оплаты", comment);
    }

    public static void RecalcSubscription(SqliteConnection c, long? subscriptionId)
    {
        if (subscriptionId is null) return;
        var paid = c.Num("""
            SELECT COALESCE(SUM(amount),0) FROM payments
            WHERE subscription_id=@id OR invoice_id IN (SELECT id FROM invoices WHERE subscription_id=@id)
            """, ("@id", subscriptionId));
        c.Exec("UPDATE subscriptions SET amount_paid=@p WHERE id=@id", ("@p", Math.Round(paid, 2)), ("@id", subscriptionId));
    }

    public static void RecalcInvoice(SqliteConnection c, long? invoiceId)
    {
        if (invoiceId is null) return;
        var inv = c.Row("SELECT amount, status FROM invoices WHERE id=@id", ("@id", invoiceId));
        if (inv is null) return;
        var paid = c.Num("SELECT COALESCE(SUM(amount),0) FROM payments WHERE invoice_id=@id", ("@id", invoiceId));
        var status = (string)inv["status"]!;
        if (status == "cancelled") return;
        c.Exec("UPDATE invoices SET status=@s WHERE id=@id",
            ("@s", paid + 0.01 >= Convert.ToDouble(inv["amount"]) ? "paid" : "open"), ("@id", invoiceId));
    }

    /// <summary>Новая заявка на заморозку, доступная администратору; иначе готовая ошибка ответа.</summary>
    private static (Dictionary<string, object?>? Row, IResult? Error) LoadFreezeRequest(
        SqliteConnection c, CurrentUser owner, long id)
    {
        var req = c.Row("SELECT * FROM freeze_requests WHERE id=@id", ("@id", id));
        if (req is null) return (null, Api.Fail("Заявка не найдена", 404));
        if ((string)req["status"]! != "new") return (null, Api.Fail("Заявка уже обработана"));
        if (!AdminScope.CanAccessStudent(owner, c, Convert.ToInt64(req["student_id"])))
            return (null, Api.Fail("Заявка недоступна администратору", 403));
        return (req, null);
    }

    /// <summary>Поиск по ученику и телефону и сортировка списка абонементов на сервере.</summary>
    public static List<Dictionary<string, object?>> FilterAndSortSubscriptions(
        List<Dictionary<string, object?>> rows, string? search, string? sort)
    {
        static string Text(Dictionary<string, object?> row, string key) =>
            row.TryGetValue(key, out var v) && v is not null ? Convert.ToString(v) ?? "" : "";

        static double Number(Dictionary<string, object?> row, string key) =>
            row.TryGetValue(key, out var v) && v is not null ? Convert.ToDouble(v) : 0d;

        var q = (search ?? "").Trim();
        if (q.Length > 0)
            rows = rows.Where(row =>
                Text(row, "student_name").IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0 ||
                Text(row, "student_phone").IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0).ToList();

        return (sort ?? "").Trim() switch
        {
            "student_asc" => rows.OrderBy(r => Text(r, "student_name"), Db.NameComparer).ToList(),
            "student_desc" => rows.OrderByDescending(r => Text(r, "student_name"), Db.NameComparer).ToList(),
            "ends_asc" => rows.OrderBy(r => Text(r, "ends_on"), StringComparer.Ordinal).ToList(),
            "ends_desc" => rows.OrderByDescending(r => Text(r, "ends_on"), StringComparer.Ordinal).ToList(),
            "debt_desc" => rows.OrderByDescending(r => Number(r, "debt")).ToList(),
            "price_desc" => rows.OrderByDescending(r => Number(r, "price")).ToList(),
            "status" => rows.OrderBy(r => Text(r, "status"), StringComparer.Ordinal).ToList(),
            _ => rows
        };
    }

    /// <summary>Группа должна существовать, быть активной, а ученик — быть в неё записан.</summary>
    private static void CheckGroupAccess(SqliteConnection c, long studentId, long groupId, int status = 400)
    {
        var group = c.Row("SELECT active FROM groups WHERE id=@id", ("@id", groupId))
                    ?? throw new ApiException("Группа не найдена", 404);
        if (Convert.ToInt64(group["active"]) != 1)
            throw new ApiException("Группа не активна", status);
        var enrolled = c.Long("SELECT COUNT(*) FROM enrollments WHERE group_id=@g AND student_id=@s AND active=1",
            ("@g", groupId), ("@s", studentId));
        if (enrolled == 0)
            throw new ApiException("Ученик не записан в выбранную группу", status);
    }

    public static long CreateSubscription(SqliteConnection c, long ownerId, long studentId, Dictionary<string, JsonElement> body)
    {
        var tariffId = body.LngOrNull("tariff_id");
        Dictionary<string, object?>? tariff = tariffId is null
            ? null
            : c.Row("SELECT * FROM tariffs WHERE id=@id", ("@id", tariffId));

        var groupId = body.LngOrNull("group_id");
        if (groupId is not null)
        {
            CheckGroupAccess(c, studentId, groupId.Value);
            if (tariffId is not null && !Pricing.TariffAvailableForGroup(c, groupId.Value, tariffId.Value))
                throw new ApiException("Этот тариф не привязан к выбранной группе");
        }

        var startsOn = body.Str("starts_on", Db.Today());
        if (!DateTime.TryParse(startsOn, out var start)) throw new ApiException("Неверная дата начала");
        var duration = body.ContainsKey("duration_days") ? (int)body.Lng("duration_days")
            : tariff is null ? 30 : Convert.ToInt32(tariff["duration_days"]);
        var endsOn = body.Str("ends_on");
        if (endsOn.Length == 0) endsOn = start.AddDays(duration).ToString("yyyy-MM-dd");
        if (!DateTime.TryParse(endsOn, out var endDate)) throw new ApiException("Неверная дата окончания");
        if (endDate < start) throw new ApiException("Дата окончания раньше даты начала");
        var status = body.Str("status", "active");
        if (status == "active") CheckNoActiveSubscription(c, studentId, groupId, start, endDate);

        var total = body.ContainsKey("lessons_total") ? (int)body.Lng("lessons_total")
            : tariff is null ? 0 : Convert.ToInt32(tariff["lessons_count"]);
        var basePrice = body.ContainsKey("base_price") ? body.Dbl("base_price")
            : body.ContainsKey("price") ? body.Dbl("price")
            : tariff is null ? 0 : Convert.ToDouble(tariff["price"]);
        if (basePrice < 0) throw new ApiException("Цена не может быть отрицательной");
        var requestedDiscount = body.ContainsKey("discount_percent") ? body.Dbl("discount_percent") : 0;
        if (!Discounts.IsValidIndividual(requestedDiscount))
            throw new ApiException("Скидка должна быть 0 или от 5 до 100% с шагом 5%");
        var (_, discountPercent, discountType) = Discounts.Resolve(
            c, studentId, start.ToString("yyyy-MM-dd"), tariffId, basePrice, requestedDiscount);
        var price = Discounts.FinalPrice(basePrice, discountPercent);
        var paid = body.Dbl("amount_paid");

        var id = c.Insert("subscriptions", new Dictionary<string, object?>
        {
            ["student_id"] = studentId, ["tariff_id"] = tariffId,
            ["group_id"] = groupId,
            ["purchased_on"] = body.Str("purchased_on", Db.Today()),
            ["starts_on"] = start.ToString("yyyy-MM-dd"), ["ends_on"] = endsOn,
            ["lessons_total"] = total, ["lessons_left"] = body.ContainsKey("lessons_left") ? body.Lng("lessons_left") : total,
            ["base_price"] = Math.Round(basePrice, 2), ["price"] = Math.Round(price, 2),
            ["discount_percent"] = discountPercent, ["discount_type"] = discountType,
            ["amount_paid"] = Math.Round(paid, 2),
            ["status"] = status, ["comment"] = body.Str("comment"),
            ["created_by"] = ownerId, ["created_at"] = Db.Now()
        });

        if (body.Bool("create_invoice") && price - paid > 0)
            c.Insert("invoices", new Dictionary<string, object?>
            {
                ["student_id"] = studentId, ["subscription_id"] = id,
                ["title"] = tariff is null ? "Абонемент" : (string)tariff["name"]!,
                ["amount"] = Math.Round(price - paid, 2), ["due_on"] = endsOn,
                ["status"] = "open", ["created_by"] = ownerId, ["created_at"] = Db.Now()
            });

        if (paid > 0)
            CreatePayment(c, ownerId, studentId, paid, body.Str("method", "cash"),
                body.Str("purchased_on", Db.Today()), id, null,
                tariff is null ? "Абонемент" : (string)tariff["name"]!, "Оплата при оформлении");
        return id;
    }

    /// <summary>Не даёт оформить второй действующий абонемент на те же даты.
    /// Если группа выбрана, проверяются абонементы этой группы (и без группы);
    /// если группа не выбрана — любой действующий абонемент ученика.</summary>
    public static void CheckNoActiveSubscription(SqliteConnection c, long studentId, long? groupId,
        DateTime start, DateTime end)
    {
        var row = c.Row("""
            SELECT s.id, s.ends_on, COALESCE(t.name, 'Абонемент') AS tariff_name
            FROM subscriptions s LEFT JOIN tariffs t ON t.id=s.tariff_id
            WHERE s.student_id=@s AND s.status IN ('active','frozen')
              AND s.starts_on<=@to AND s.ends_on>=@from
              AND (@g=0 OR s.group_id=@g OR s.group_id IS NULL)
            ORDER BY s.ends_on DESC LIMIT 1
            """,
            ("@s", studentId), ("@from", start.ToString("yyyy-MM-dd")),
            ("@to", end.ToString("yyyy-MM-dd")), ("@g", groupId ?? 0L));
        if (row is null) return;
        throw new ApiException(
            $"У ученика уже есть действующий абонемент «{row["tariff_name"]}» до {row["ends_on"]}. " +
            "Укажите дату начала после окончания или выберите другую группу.");
    }

    /// <summary>Новый абонемент по заявке ученика. Если по этой группе уже есть действующий,
    /// новый становится продлением и начинается на следующий день после его окончания.</summary>
    public static long CreateRenewalSubscription(SqliteConnection c, long ownerId, long studentId,
        long tariffId, long? groupId, double amount, string paidOn)
    {
        var tariff = c.Row("SELECT * FROM tariffs WHERE id=@id AND active=1", ("@id", tariffId))
            ?? throw new ApiException("Тариф не найден", 404);
        if (groupId is not null)
        {
            CheckGroupAccess(c, studentId, groupId.Value, 403);
            if (!Pricing.TariffAvailableForGroup(c, groupId.Value, tariffId))
                throw new ApiException("Этот тариф не привязан к выбранной группе");
        }

        var today = Db.Today();
        var currentEnd = groupId is null ? null : c.Scalar("""
            SELECT MAX(ends_on) FROM subscriptions
            WHERE student_id=@s AND status IN ('active','frozen') AND ends_on>=@today
              AND (
                group_id=@g
                OR (group_id IS NULL
                    AND tariff_id IN (SELECT id FROM tariffs
                        WHERE direction_id=(SELECT direction_id FROM groups WHERE id=@g))
                    AND (SELECT COUNT(DISTINCT e.group_id) FROM enrollments e
                         JOIN groups x ON x.id=e.group_id
                         WHERE e.student_id=@s AND e.active=1
                           AND x.direction_id=(SELECT direction_id FROM groups WHERE id=@g)) = 1)
              )
            """, ("@s", studentId), ("@g", groupId), ("@today", today)) as string;
        var startsOn = string.IsNullOrWhiteSpace(currentEnd)
            ? today
            : DateTime.Parse(currentEnd).AddDays(1).ToString("yyyy-MM-dd");
        var start = DateTime.Parse(startsOn);
        var duration = Convert.ToInt32(tariff["duration_days"]);
        var endsOn = start.AddDays(duration).ToString("yyyy-MM-dd");
        var total = Convert.ToInt32(tariff["lessons_count"]);
        var basePrice = Convert.ToDouble(tariff["price"]);
        var (_, discountPercent, discountType) = Discounts.Resolve(c, studentId, startsOn, tariffId, basePrice, 0);
        var price = Discounts.FinalPrice(basePrice, discountPercent);

        var id = c.Insert("subscriptions", new Dictionary<string, object?>
        {
            ["student_id"] = studentId, ["tariff_id"] = tariffId, ["group_id"] = groupId,
            ["purchased_on"] = paidOn, ["starts_on"] = startsOn, ["ends_on"] = endsOn,
            ["lessons_total"] = total, ["lessons_left"] = total,
            ["base_price"] = Math.Round(basePrice, 2), ["price"] = Math.Round(price, 2),
            ["discount_percent"] = discountPercent, ["discount_type"] = discountType,
            ["amount_paid"] = Math.Round(Math.Max(0, amount), 2), ["status"] = "active",
            ["comment"] = string.IsNullOrWhiteSpace(currentEnd) ? "Оформлен по заявке ученика" : "Продление по заявке ученика",
            ["created_by"] = ownerId, ["created_at"] = Db.Now()
        });
        return id;
    }
}
