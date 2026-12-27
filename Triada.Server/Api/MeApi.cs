using System.Globalization;
using Microsoft.Data.Sqlite;
using Triada.Data;

namespace Triada.Api;

/// <summary>Личный кабинет ученика и родителя.</summary>
public static class MeApi
{
    public static long ResolveStudent(HttpContext ctx, Db db, long? requested)
    {
        var user = ctx.Require("student", "parent", "owner");
        using var c = db.Open();
        if (user.IsStudent)
        {
            if (requested is not null && requested != user.Id) throw new ApiException("Нет доступа к этому ученику", 403);
            return user.Id;
        }
        if (user.IsParent)
        {
            var children = c.Rows("SELECT student_id FROM parent_links WHERE parent_id=@p", ("@p", user.Id))
                .Select(r => Convert.ToInt64(r["student_id"])).ToList();
            if (requested is null) return children.FirstOrDefault();
            if (!children.Contains(requested.Value)) throw new ApiException("Нет доступа к этому ученику", 403);
            return requested.Value;
        }
        if (requested is null)
        {
            var first = c.Scalar("SELECT id FROM users WHERE role='student' ORDER BY full_name COLLATE ru LIMIT 1");
            return first is null ? 0 : Convert.ToInt64(first);
        }
        return requested.Value;
    }

    public static void Map(WebApplication app)
    {
        app.MapGet("/api/me/children", (HttpContext ctx, Db db) =>
        {
            var user = ctx.Require();
            using var c = db.Open();
            if (user.IsStudent) return Api.Ok(new[] { Api.MaskFor(user, DashboardApi.StudentSummary(c, user.Id)) });
            if (user.IsParent)
            {
                var ids = c.Rows("SELECT student_id FROM parent_links WHERE parent_id=@p", ("@p", user.Id))
                    .Select(r => Convert.ToInt64(r["student_id"]));
                return Api.Ok(ids.Select(id => Api.MaskFor(user, DashboardApi.StudentSummary(c, id))).ToList());
            }
            return Api.Ok(Array.Empty<object>());
        });

        app.MapGet("/api/me/profile", (HttpContext ctx, Db db) =>
        {
            var user = ctx.Require();
            using var c = db.Open();
            // в режиме просмотра разработчик всё равно читает свой профиль
            var id = user.RealId;
            var row = c.Row("SELECT id, role, full_name, login, phone, email, created_at FROM users WHERE id=@id", ("@id", id));
            var student = c.Row("SELECT * FROM students WHERE user_id=@id", ("@id", id));
            var children = c.Rows("""
                SELECT u.id, u.full_name, pl.relation FROM parent_links pl JOIN users u ON u.id=pl.student_id
                WHERE pl.parent_id=@id ORDER BY u.full_name COLLATE ru
                """, ("@id", id));
            return Api.Ok(new { user = row, student, children });
        });

        app.MapPut("/api/me/profile", async (HttpContext ctx, Db db) =>
        {
            var user = ctx.Require();
            var body = await Api.Body(ctx);
            using var c = db.Open();
            // свои контакты, даже если открыт кабинет другого пользователя
            var id = user.RealId;
            c.Exec("UPDATE users SET phone=@p, email=@e WHERE id=@id",
                ("@p", body.Str("phone")), ("@e", body.Str("email")), ("@id", id));
            Audit.Write(c, id, "profile_update", "user", id, "");
            return Api.Ok(new { ok = true });
        }).AllowDeveloperWrite();

        // Вид интерфейса: значок, тема и свои цвета. У каждого пользователя свои.
        app.MapPut("/api/me/ui", async (HttpContext ctx, Db db) =>
        {
            var user = ctx.Require();
            var body = await Api.Body(ctx);
            var prefs = UiPrefs.Normalize(body);
            using var c = db.Open();
            var id = user.RealId;
            c.Exec("UPDATE users SET ui_prefs=@p WHERE id=@id", ("@p", prefs), ("@id", id));
            Audit.Write(c, id, "ui_prefs_update", "user", id, "интерфейс");
            return Api.Ok(new { ok = true, uiPrefs = prefs });
        }).AllowDeveloperWrite();

        app.MapGet("/api/me/lessons", (HttpContext ctx, Db db) =>
        {
            var studentId = ResolveStudent(ctx, db, QueryId(ctx, "studentId"));
            if (studentId == 0) return Api.Ok(Array.Empty<object>());
            var from = Query(ctx, "from") ?? DateTime.Today.AddMonths(-3).ToString("yyyy-MM-dd");
            var to = Query(ctx, "to") ?? DateTime.Today.AddMonths(2).ToString("yyyy-MM-dd");
            using var c = db.Open();
            var rows = c.Rows("""
                SELECT l.id, l.starts_at, l.duration_min, l.topic, l.status, l.notice,
                       g.name AS group_name, d.name AS direction_name, d.color AS direction_color,
                       tu.full_name AS trainer_name,
                       COALESCE(NULLIF((SELECT GROUP_CONCAT(tu2.full_name, ', ')
                           FROM users tu2 WHERE instr(',' || l.trainer_ids || ',', ',' || tu2.id || ',') > 0), ''), tu.full_name) AS trainer_names,
                       loc.name AS location_name, loc.address AS location_address,
                       a.status AS attendance, a.subscription_id AS att_sub, a.comment AS attendance_comment,
                       (SELECT COUNT(*) FROM lesson_rsvp r WHERE r.lesson_id=l.id AND r.status IN ('will','late')) AS rsvp_count,
                       (SELECT COUNT(*) FROM lesson_rsvp r WHERE r.lesson_id=l.id AND r.status='will') AS rsvp_will,
                       (SELECT COUNT(*) FROM lesson_rsvp r WHERE r.lesson_id=l.id AND r.status='late') AS rsvp_late,
                       (SELECT COUNT(*) FROM lesson_rsvp r WHERE r.lesson_id=l.id AND r.status='no') AS rsvp_no,
                       (SELECT COUNT(*) FROM lesson_rsvp r WHERE r.lesson_id=l.id AND r.status='sick') AS rsvp_sick,
                       (SELECT r.status FROM lesson_rsvp r WHERE r.lesson_id=l.id AND r.student_id=@s) AS rsvp_status,
                       (SELECT r.comment FROM lesson_rsvp r WHERE r.lesson_id=l.id AND r.student_id=@s) AS rsvp_comment,
                       ac.status AS confirm_status, ac.comment AS confirm_comment, ac.updated_at AS confirm_at
                FROM lessons l
                JOIN enrollments e ON e.group_id=l.group_id AND e.student_id=@s AND e.active=1
                LEFT JOIN groups g ON g.id=l.group_id
                LEFT JOIN directions d ON d.id=g.direction_id
                LEFT JOIN users tu ON tu.id=l.trainer_id
                LEFT JOIN locations loc ON loc.id=l.location_id
                LEFT JOIN attendance a ON a.lesson_id=l.id AND a.student_id=@s
                LEFT JOIN attendance_confirm ac ON ac.lesson_id=l.id AND ac.student_id=@s
                WHERE substr(l.starts_at,1,10) >= @f AND substr(l.starts_at,1,10) <= @t
                ORDER BY l.starts_at
                """, ("@s", studentId), ("@f", from), ("@t", to));

            var subs = c.Rows("SELECT * FROM subscriptions WHERE student_id=@s AND status='active'", ("@s", studentId));
            foreach (var r in rows)
            {
                var date = ((string)r["starts_at"]!)[..10];
                var covered = subs.Any(s =>
                {
                    var startsOn = (string)s["starts_on"]!;
                    var endsOn = (string)s["ends_on"]!;
                    var total = Convert.ToInt64(s["lessons_total"]);
                    var left = Convert.ToInt64(s["lessons_left"]);
                    return string.CompareOrdinal(startsOn, date) <= 0 && string.CompareOrdinal(endsOn, date) >= 0
                           && (total == 0 || left > 0);
                });
                r["paid"] = r["att_sub"] is not null || covered ? 1 : 0;
            }
            return Api.Ok(rows);
        });

        app.MapPost("/api/me/lessons/{id:long}/rsvp", async (HttpContext ctx, Db db, long id) =>
        {
            var user = ctx.Require("student", "parent");
            var body = await Api.Body(ctx);
            var studentId = ResolveStudent(ctx, db, body.LngOrNull("studentId"));
            if (studentId == 0) return Api.Fail("Ученик не найден", 404);

            var status = body.Str("status");
            if (status is not ("will" or "no" or "late" or "sick"))
                return Api.Fail("Неверный статус подтверждения");
            var comment = body.Str("comment").Trim();
            if (comment.Length > 500) return Api.Fail("Комментарий слишком длинный (до 500 символов)");

            using var c = db.Open();
            var lesson = c.Row("SELECT id, group_id, starts_at, status FROM lessons WHERE id=@id", ("@id", id));
            if (lesson is null) return Api.Fail("Занятие не найдено", 404);
            if ((string)lesson["status"]! == "cancelled") return Api.Fail("Занятие отменено");

            if (!DateTime.TryParse((string)lesson["starts_at"]!, CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var starts) || starts <= DateTime.Now)
                return Api.Fail("Подтверждать можно только предстоящие занятия");

            var enrolled = c.Long("SELECT COUNT(*) FROM enrollments WHERE group_id=@g AND student_id=@s AND active=1",
                ("@g", lesson["group_id"]!), ("@s", studentId));
            if (enrolled == 0) return Api.Fail("Ученик не записан в эту группу", 403);

            c.Exec("""
                INSERT INTO lesson_rsvp(lesson_id, student_id, status, comment, updated_by, updated_at)
                VALUES(@l,@s,@st,@c,@u,@at)
                ON CONFLICT(lesson_id, student_id) DO UPDATE SET
                  status=excluded.status, comment=excluded.comment,
                  updated_by=excluded.updated_by, updated_at=excluded.updated_at
                """,
                ("@l", id), ("@s", studentId), ("@st", status), ("@c", comment),
                ("@u", user.Id), ("@at", Db.Now()));

            Audit.Write(c, user.Id, "lesson_rsvp", "lesson", id,
                $"{studentId}: {status}" + (comment.Length > 0 ? " · " + comment : ""));
            return Api.Ok(new { ok = true, status, comment });
        });

        // Подтверждение посещения прошедшего занятия: ученик или родитель отмечает,
        // был он на занятии или нет. Отметка преподавателя при этом не меняется.
        app.MapPost("/api/me/lessons/{id:long}/attendance-confirm", async (HttpContext ctx, Db db, long id) =>
        {
            var user = ctx.Require("student", "parent");
            var body = await Api.Body(ctx);
            var studentId = ResolveStudent(ctx, db, body.LngOrNull("studentId"));
            if (studentId == 0) return Api.Fail("Ученик не найден", 404);

            // школа может выключить подтверждение посещений в своих настройках
            var status = body.Str("status");
            if (status is not ("yes" or "no"))
                return Api.Fail("Неверный статус подтверждения");
            var comment = body.Str("comment").Trim();
            if (comment.Length > 500) return Api.Fail("Комментарий слишком длинный (до 500 символов)");

            using var c = db.Open();
            if (!Notify.ConfirmEnabled(c))
                return Api.Fail("Школа выключила подтверждение посещений");
            var lesson = c.Row("SELECT id, group_id, starts_at, status FROM lessons WHERE id=@id", ("@id", id));
            if (lesson is null) return Api.Fail("Занятие не найдено", 404);
            if ((string)lesson["status"]! == "cancelled") return Api.Fail("Занятие отменено");

            if (!DateTime.TryParse((string)lesson["starts_at"]!, CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var starts) || starts > DateTime.Now)
                return Api.Fail("Подтверждать можно только прошедшие занятия");

            var enrolled = c.Long("SELECT COUNT(*) FROM enrollments WHERE group_id=@g AND student_id=@s AND active=1",
                ("@g", lesson["group_id"]!), ("@s", studentId));
            if (enrolled == 0) return Api.Fail("Ученик не записан в эту группу", 403);

            c.Exec("""
                INSERT INTO attendance_confirm(lesson_id, student_id, status, comment, updated_at)
                VALUES(@l,@s,@st,@c,@at)
                ON CONFLICT(lesson_id, student_id) DO UPDATE SET
                  status=excluded.status, comment=excluded.comment, updated_at=excluded.updated_at
                """,
                ("@l", id), ("@s", studentId), ("@st", status), ("@c", comment), ("@at", Db.Now()));

            Audit.Write(c, user.Id, "attendance_confirm", "lesson", id,
                $"{studentId}: {status}" + (comment.Length > 0 ? " · " + comment : ""));
            return Api.Ok(new { ok = true, status, comment });
        });

        app.MapGet("/api/me/subscriptions", (HttpContext ctx, Db db) =>
        {
            var studentId = ResolveStudent(ctx, db, QueryId(ctx, "studentId"));
            if (studentId == 0) return Api.Ok(Array.Empty<object>());
            using var c = db.Open();
            var rows = c.Rows("""
                SELECT s.*, t.name AS tariff_name, t.duration_days, t.kind AS tariff_kind, g.name AS group_name
                FROM subscriptions s LEFT JOIN tariffs t ON t.id=s.tariff_id
                LEFT JOIN groups g ON g.id=s.group_id
                WHERE s.student_id=@s ORDER BY s.starts_on DESC
                """, ("@s", studentId));
            foreach (var r in rows)
            {
                var ends = (string)r["ends_on"]!;
                r["debt"] = Math.Round(Math.Max(0, Convert.ToDouble(r["price"]) - Convert.ToDouble(r["amount_paid"])), 2);
                r["days_left"] = (DateTime.Parse(ends) - DateTime.Today).Days;
                r["unlimited"] = Convert.ToInt64(r["lessons_total"]) == 0 ? 1 : 0;

                var id = Convert.ToInt64(r["id"]);
                var limit = Freezes.TariffLimit(c, id);
                var used = Freezes.UsedDays(c, id);
                var total = Convert.ToInt64(r["lessons_total"]);
                var left = Convert.ToInt64(r["lessons_left"]);
                r["freeze_days"] = limit;
                r["freeze_used"] = used;
                r["freeze_left"] = limit > 0 ? Math.Max(0, limit - used) : 0;
                var pending = c.Row("""
                    SELECT id, days, reason, created_at FROM freeze_requests
                    WHERE subscription_id=@id AND status='new' ORDER BY id DESC LIMIT 1
                    """, ("@id", id));
                r["pending_freeze"] = pending;
                r["can_freeze"] = pending is null && (string?)r["status"] == "active" && limit - used > 0
                                   && (total == 0 || left > 0) ? 1 : 0;
                r["freezes"] = Freezes.History(c, id);
                r["freeze_requests"] = c.Rows("""
                    SELECT fr.id, fr.days, fr.reason, fr.status, fr.comment,
                           fr.created_at, fr.processed_at, pu.full_name AS processed_by_name
                    FROM freeze_requests fr LEFT JOIN users pu ON pu.id=fr.processed_by
                    WHERE fr.subscription_id=@id ORDER BY fr.id DESC LIMIT 10
                    """, ("@id", id));
            }
            return Api.Ok(Api.MaskMoney(ctx.Require(), rows));
        });

        // Заморозка из кабинета создаёт заявку: администратор подтверждает её в разделе «Заявки».
        app.MapPost("/api/me/subscriptions/{id:long}/freeze", async (HttpContext ctx, Db db, long id) =>
        {
            var user = ctx.Require("student", "parent", "owner");
            var body = await Api.Body(ctx);
            var studentId = ResolveStudent(ctx, db, body.LngOrNull("studentId"));
            if (studentId == 0) return Api.Fail("Ученик не найден", 404);
            using var c = db.Open();
            var sub = c.Row("SELECT student_id FROM subscriptions WHERE id=@id", ("@id", id));
            if (sub is null) return Api.Fail("Абонемент не найден", 404);
            if (Convert.ToInt64(sub["student_id"]) != studentId)
                return Api.Fail("Нет доступа к этому абонементу", 403);

            var reason = body.Str("reason").Trim();
            if (reason.Length < 3) return Api.Fail("Укажите причину заморозки");
            if (reason.Length > 500) return Api.Fail("Причина слишком длинная (до 500 символов)");
            if (!body.ContainsKey("days")) return Api.Fail("Укажите срок заморозки в днях");
            var days = (int)body.Lng("days");
            var requestId = Freezes.CreateRequest(c, id, studentId, user.Id, days, reason);
            var studentName = Convert.ToString(c.Scalar("SELECT full_name FROM users WHERE id=@id", ("@id", studentId))) ?? "";
            Notify.Staff(c, "info", "Заявка на заморозку", $"{studentName}: {days} дн. · {reason}",
                "#/requests", evt: "freezes");
            Audit.Write(c, user.Id, "subscription_freeze_request", "subscription", id, $"{days} дн. · {reason}");
            return Api.Ok(new { id = requestId, pending = true });
        });

        // Ученик или родитель отменяет свою заявку на заморозку, пока она ждёт решения.
        app.MapPost("/api/me/freeze-requests/{id:long}/cancel", async (HttpContext ctx, Db db, long id) =>
        {
            var user = ctx.Require("student", "parent", "owner");
            var body = await Api.Body(ctx);
            var studentId = ResolveStudent(ctx, db, body.LngOrNull("studentId"));
            if (studentId == 0) return Api.Fail("Ученик не найден", 404);
            using var c = db.Open();
            var subscriptionId = Freezes.CancelRequest(c, id, studentId, user.Id);
            var studentName = Convert.ToString(c.Scalar("SELECT full_name FROM users WHERE id=@id", ("@id", studentId))) ?? "";
            Notify.Staff(c, "info", "Заявка на заморозку отменена",
                $"{studentName}: заявка #{id} отменена учеником или родителем.", "#/requests", evt: "freezes");
            return Api.Ok(new { ok = true, subscription_id = subscriptionId });
        });

        app.MapPost("/api/me/subscriptions/{id:long}/resume", async (HttpContext ctx, Db db, long id) =>
        {
            var user = ctx.Require("student", "parent", "owner");
            var body = await Api.Body(ctx);
            var studentId = ResolveStudent(ctx, db, body.LngOrNull("studentId"));
            if (studentId == 0) return Api.Fail("Ученик не найден", 404);
            using var c = db.Open();
            var sub = c.Row("SELECT student_id FROM subscriptions WHERE id=@id", ("@id", id));
            if (sub is null) return Api.Fail("Абонемент не найден", 404);
            if (Convert.ToInt64(sub["student_id"]) != studentId)
                return Api.Fail("Нет доступа к этому абонементу", 403);

            var (days, endsOn) = Freezes.Resume(c, id, user.Id);
            return Api.Ok(new { ok = true, days, ends_on = endsOn });
        });

        app.MapGet("/api/me/payments", (HttpContext ctx, Db db) =>
        {
            var user = ctx.Require();
            var studentId = ResolveStudent(ctx, db, QueryId(ctx, "studentId"));
            if (studentId == 0) return Api.Ok(Array.Empty<object>());
            using var c = db.Open();
            var rows = c.Rows("""
                SELECT p.*, t.name AS tariff_name FROM payments p
                LEFT JOIN subscriptions s ON s.id=p.subscription_id LEFT JOIN tariffs t ON t.id=s.tariff_id
                WHERE p.student_id=@s ORDER BY p.paid_on DESC, p.id DESC
                """, ("@s", studentId));
            return Api.Ok(Api.MaskMoney(user, rows));
        });

        app.MapGet("/api/me/invoices", (HttpContext ctx, Db db) =>
        {
            var user = ctx.Require();
            var studentId = ResolveStudent(ctx, db, QueryId(ctx, "studentId"));
            if (studentId == 0) return Api.Ok(Array.Empty<object>());
            using var c = db.Open();
            // остаток по счёту: сумма минус уже внесённые платежи
            var rows = c.Rows("""
                SELECT i.*,
                       COALESCE((SELECT SUM(p.amount) FROM payments p WHERE p.invoice_id=i.id),0) AS paid,
                       MAX(0, i.amount - COALESCE((SELECT SUM(p.amount) FROM payments p WHERE p.invoice_id=i.id),0)) AS left_amount
                FROM invoices i WHERE i.student_id=@s ORDER BY i.status='paid', i.due_on
                """, ("@s", studentId));
            return Api.Ok(Api.MaskMoney(user, rows));
        });

        app.MapGet("/api/me/groups", (HttpContext ctx, Db db) =>
        {
            var studentId = ResolveStudent(ctx, db, QueryId(ctx, "studentId"));
            if (studentId == 0) return Api.Ok(Array.Empty<object>());
            using var c = db.Open();
            return Api.Ok(c.Rows("""
                SELECT g.*, d.name AS direction_name, d.color AS direction_color,
                       u.full_name AS trainer_name,
                       COALESCE(NULLIF((SELECT GROUP_CONCAT(tu.full_name, ', ')
                           FROM users tu WHERE instr(',' || g.trainer_ids || ',', ',' || tu.id || ',') > 0), ''), u.full_name) AS trainer_names,
                       l.name AS location_name, l.address AS location_address,
                       e.started_on
                FROM enrollments e JOIN groups g ON g.id=e.group_id
                LEFT JOIN directions d ON d.id=g.direction_id
                LEFT JOIN users u ON u.id=g.trainer_id
                LEFT JOIN locations l ON l.id=g.location_id
                WHERE e.student_id=@s AND e.active=1
                """, ("@s", studentId)));
        });

        // тарифы, доступные ученику по группам, в которых он занимается
        app.MapGet("/api/me/tariffs", (HttpContext ctx, Db db) =>
        {
            var user = ctx.Require();
            var studentId = ResolveStudent(ctx, db, QueryId(ctx, "studentId"));
            if (studentId == 0) return Api.Ok(Array.Empty<object>());
            using var c = db.Open();
            var rows = c.Rows($"""
                SELECT g.id AS group_id, g.name AS group_name,
                       d.name AS direction_name, d.color AS direction_color,
                       t.id AS tariff_id, t.name AS tariff_name, t.kind, t.price,
                       t.lessons_count, t.duration_days, t.description
                FROM enrollments e
                JOIN groups g ON g.id=e.group_id AND g.active=1
                JOIN tariffs t ON t.active=1 AND t.kind IN ('lessons','monthly','single')
                     AND {Pricing.AvailableForGroupSql("g", "t")}
                LEFT JOIN directions d ON d.id=g.direction_id
                WHERE e.student_id=@s AND e.active=1
                ORDER BY g.name COLLATE ru,
                         CASE t.kind WHEN 'lessons' THEN 0 WHEN 'monthly' THEN 1 ELSE 2 END,
                         t.price
                """, ("@s", studentId));
            return Api.Ok(Api.MaskMoney(user, rows));
        });

        app.MapGet("/api/me/payment-requests", (HttpContext ctx, Db db) =>
        {
            var user = ctx.Require();
            var studentId = ResolveStudent(ctx, db, QueryId(ctx, "studentId"));
            if (studentId == 0) return Api.Ok(Array.Empty<object>());
            using var c = db.Open();
            var rows = c.Rows("""
                SELECT pr.*, COALESCE(pt.name, t.name) AS tariff_name, g.name AS group_name
                FROM payment_requests pr
                LEFT JOIN subscriptions s ON s.id=pr.subscription_id
                LEFT JOIN tariffs t ON t.id=s.tariff_id
                LEFT JOIN tariffs pt ON pt.id=pr.tariff_id
                LEFT JOIN groups g ON g.id=pr.group_id
                WHERE pr.student_id=@s ORDER BY pr.created_at DESC LIMIT 20
                """, ("@s", studentId));
            return Api.Ok(Api.MaskMoney(user, rows));
        });

        app.MapGet("/api/me/subscription-offer", (HttpContext ctx, Db db) =>
        {
            var studentId = ResolveStudent(ctx, db, QueryId(ctx, "studentId"));
            if (studentId == 0) return Api.Fail("Ученик не найден", 404);
            var tariffId = QueryId(ctx, "tariffId");
            var groupId = QueryId(ctx, "groupId");
            using var c = db.Open();
            return Api.Ok(SubscriptionOffer(c, studentId, tariffId, groupId));
        });

        app.MapPost("/api/me/payment-requests", async (HttpContext ctx, Db db) =>
        {
            var user = ctx.Require("student", "parent");
            // у ученика с родителем оплата по умолчанию закрыта: платит родитель
            if (user.IsStudent && !user.CanPay)
                return Api.Fail("Оплату вносит родитель. Включить оплату ученику может администратор школы.", 403);
            var body = await Api.Body(ctx);
            var studentId = ResolveStudent(ctx, db, body.LngOrNull("studentId"));
            if (studentId == 0) return Api.Fail("Ученик не найден");
            using var c = db.Open();
            var (id, _) = CreatePaymentRequest(c, user.Id, studentId,
                body.LngOrNull("tariffId"), body.LngOrNull("groupId"), body.Dbl("amount"),
                body.Str("method", "transfer"), body.Str("comment"),
                body.LngOrNull("subscriptionId"), body.LngOrNull("invoiceId"));
            return Api.Ok(new { id });
        });
    }

    /// <summary>Заявка на оплату из кабинета: сумма берётся из выбранного тарифа или из запроса.</summary>
    public static (long Id, double Amount) CreatePaymentRequest(SqliteConnection c, long createdBy, long studentId,
        long? tariffId, long? groupId, double requestedAmount, string method, string comment,
        long? subscriptionId, long? invoiceId)
    {
        var amount = requestedAmount;
        if (tariffId is not null)
        {
            var offer = SubscriptionOffer(c, studentId, tariffId, groupId);
            amount = Convert.ToDouble(offer["price"]);
        }
        if (amount <= 0) throw new ApiException("Укажите сумму");
        if (amount > 500000) throw new ApiException("Слишком большая сумма");
        // если ни абонемент, ни счёт не выбраны, привязываем единственный активный автоматически
        if (subscriptionId is null && tariffId is null && invoiceId is null)
        {
            var active = c.Rows("SELECT id FROM subscriptions WHERE student_id=@s AND status='active' ORDER BY ends_on DESC LIMIT 2",
                ("@s", studentId));
            if (active.Count == 1) subscriptionId = Convert.ToInt64(active[0]["id"]);
        }
        amount = Math.Round(amount, 2);
        var id = c.Insert("payment_requests", new Dictionary<string, object?>
        {
            ["student_id"] = studentId,
            ["created_by"] = createdBy,
            ["tariff_id"] = tariffId,
            ["group_id"] = groupId,
            ["amount"] = amount,
            ["subscription_id"] = subscriptionId,
            ["invoice_id"] = invoiceId,
            ["method"] = method,
            ["comment"] = comment,
            ["status"] = "new",
            ["created_at"] = Db.Now()
        });
        Audit.Write(c, createdBy, "payment_request", "payment_request", id, $"Сумма {amount}");
        return (id, amount);
    }

    public static Dictionary<string, object?> SubscriptionOffer(SqliteConnection c, long studentId,
        long? tariffId, long? groupId)
    {
        if (tariffId is null) throw new ApiException("Выберите тариф");
        if (groupId is null) throw new ApiException("Выберите группу");
        var tariff = c.Row("SELECT * FROM tariffs WHERE id=@id AND active=1", ("@id", tariffId))
            ?? throw new ApiException("Тариф не найден", 404);
        var kind = (string?)tariff["kind"] ?? "";
        if (kind is not ("lessons" or "monthly" or "single"))
            throw new ApiException("Этот тариф нельзя оформить как абонемент");
        var group = c.Row("SELECT g.id, g.name FROM groups g WHERE g.id=@id AND g.active=1", ("@id", groupId))
            ?? throw new ApiException("Группа не найдена", 404);
        var enrolled = c.Long("SELECT COUNT(*) FROM enrollments WHERE group_id=@g AND student_id=@s AND active=1",
            ("@g", groupId), ("@s", studentId));
        if (enrolled == 0) throw new ApiException("Ученик не записан в эту группу", 403);
        if (!Pricing.TariffAvailableForGroup(c, groupId.Value, tariffId.Value))
            throw new ApiException("Этот тариф недоступен для выбранной группы");

        var today = Db.Today();
        var currentEnd = c.Scalar("""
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
        var basePrice = Convert.ToDouble(tariff["price"]);
        var (_, discountPercent, discountType) = Discounts.Resolve(
            c, studentId, startsOn, tariffId, basePrice, 0);
        return new Dictionary<string, object?>
        {
            ["tariff_id"] = tariffId,
            ["tariff_name"] = tariff["name"],
            ["group_id"] = groupId,
            ["group_name"] = group["name"],
            ["base_price"] = Math.Round(basePrice, 2),
            ["discount_percent"] = discountPercent,
            ["discount_type"] = discountType,
            ["price"] = Discounts.FinalPrice(basePrice, discountPercent),
            ["starts_on"] = startsOn,
            ["renewal"] = string.IsNullOrWhiteSpace(currentEnd) ? 0 : 1,
            ["current_ends_on"] = currentEnd ?? ""
        };
    }

    private static string? Query(HttpContext ctx, string key)
        => ctx.Request.Query.TryGetValue(key, out var v) && v.ToString().Length > 0 ? v.ToString() : null;

    private static long? QueryId(HttpContext ctx, string key)
        => long.TryParse(Query(ctx, key), out var id) ? id : null;
}
