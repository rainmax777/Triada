using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Data.Sqlite;
using Triada.Auth;
using Triada.Data;

namespace Triada.Api;

/// <summary>
/// Операционные функции: уведомления, конфликты расписания, пробные и лист ожидания,
/// сверка оплат, аналитика, импорт занятий из Excel, мониторинг и самопроверка.
/// </summary>
public static class OpsApi
{
    public static void Map(WebApplication app)
    {
        // ---------- уведомления ----------
        // /api/ops — выбранный кабинет, /api/me — своя учётная запись разработчика.
        // Свои уведомления можно отмечать и чистить; чужой кабинет остаётся только для чтения.
        MapNotifications(app, "/api/ops/notifications", user => user.Id, withCount: true, allowDeveloperWrite: false);
        MapNotifications(app, "/api/me/notifications", user => user.RealId, withCount: true, allowDeveloperWrite: true);

        // ---------- мониторинг сервера ----------
        app.MapGet("/api/ops/monitoring", (HttpContext ctx, Db db) =>
        {
            var user = ctx.Require("owner", "admin");
            using var c = db.Open();
            return Api.Ok(Monitoring(db, c, user.Id));
        });

        // ---------- все зарегистрированные пользователи: онлайн, активность, IP ----------
        app.MapGet("/api/ops/users", (HttpContext ctx, Db db) =>
        {
            ctx.Require("owner", "admin");
            using var c = db.Open();
            return Api.Ok(UsersOverview(c));
        });

        // ---------- конфликты расписания ----------
        app.MapGet("/api/ops/conflicts", (HttpContext ctx, Db db) =>
        {
            ctx.Require("owner", "admin");
            var from = ctx.Request.Query["from"].ToString();
            var to = ctx.Request.Query["to"].ToString();
            using var c = db.Open();
            var items = Conflicts(c, from, to);
            return Api.Ok(new { count = items.Count, items });
        });

        // ---------- лист ожидания ----------
        app.MapGet("/api/ops/waitlist", (HttpContext ctx, Db db) =>
        {
            var user = ctx.Require("owner", "admin");
            using var c = db.Open();
            return Api.Ok(Api.MaskFor(user, c.Rows("""
                SELECT w.*, u.full_name AS student_name, u.phone AS student_phone,
                       g.name AS group_name, g.capacity,
                       (SELECT COUNT(*) FROM enrollments e WHERE e.group_id=g.id AND e.active=1) AS enrolled,
                       l.name AS location_name
                FROM waitlist w
                JOIN users u ON u.id=w.student_id
                JOIN groups g ON g.id=w.group_id
                LEFT JOIN locations l ON l.id=g.location_id
                ORDER BY CASE w.status WHEN 'waiting' THEN 0 WHEN 'offered' THEN 1 ELSE 2 END, w.id
                """)));
        });

        app.MapPost("/api/ops/waitlist", async (HttpContext ctx, Db db) =>
        {
            var user = ctx.Require("owner", "admin");
            var body = await Api.Body(ctx);
            var studentId = body.LngOrNull("student_id");
            var groupId = body.LngOrNull("group_id");
            if (studentId is null) return Api.Fail("Выберите ученика");
            if (groupId is null) return Api.Fail("Выберите группу");
            using var c = db.Open();
            if (c.Long("SELECT COUNT(*) FROM users WHERE id=@id AND role='student'", ("@id", studentId)) == 0)
                return Api.Fail("Ученик не найден");
            if (c.Long("SELECT COUNT(*) FROM groups WHERE id=@id", ("@id", groupId)) == 0)
                return Api.Fail("Группа не найдена");
            if (c.Long("SELECT COUNT(*) FROM waitlist WHERE student_id=@s AND group_id=@g AND status IN ('waiting','offered')",
                    ("@s", studentId), ("@g", groupId)) > 0)
                return Api.Fail("Ученик уже стоит в листе ожидания этой группы");
            var id = c.Insert("waitlist", new Dictionary<string, object?>
            {
                ["student_id"] = studentId, ["group_id"] = groupId,
                ["desired_from"] = body.Str("desired_from"), ["comment"] = body.Str("comment"),
                ["status"] = "waiting", ["created_by"] = user.Id,
                ["created_at"] = Db.Now(), ["updated_at"] = Db.Now()
            });
            Audit.Write(c, user.Id, "waitlist_add", "waitlist", id, "");
            return Api.Ok(new { id });
        });

        app.MapPut("/api/ops/waitlist/{id:long}", async (HttpContext ctx, Db db, long id) =>
        {
            var user = ctx.Require("owner", "admin");
            var body = await Api.Body(ctx);
            using var c = db.Open();
            var row = c.Row("SELECT * FROM waitlist WHERE id=@id", ("@id", id));
            if (row is null) return Api.Fail("Запись не найдена", 404);
            var status = body.Str("status", Convert.ToString(row["status"]) ?? "waiting");
            if (status is not ("waiting" or "offered" or "enrolled" or "cancelled"))
                return Api.Fail("Неизвестный статус");
            c.Update("waitlist", id, new Dictionary<string, object?>
            {
                ["status"] = status,
                ["comment"] = body.TryGetValue("comment", out _) ? body.Str("comment") : row["comment"],
                ["desired_from"] = body.TryGetValue("desired_from", out _) ? body.Str("desired_from") : row["desired_from"],
                ["updated_at"] = Db.Now()
            });
            if (status == "enrolled")
            {
                var studentId = Convert.ToInt64(row["student_id"]);
                var groupId = Convert.ToInt64(row["group_id"]);
                var exists = c.Long("SELECT COUNT(*) FROM enrollments WHERE student_id=@s AND group_id=@g",
                    ("@s", studentId), ("@g", groupId)) > 0;
                if (exists)
                    c.Exec("UPDATE enrollments SET active=1, ended_on='' WHERE student_id=@s AND group_id=@g",
                        ("@s", studentId), ("@g", groupId));
                else
                    c.Insert("enrollments", new Dictionary<string, object?>
                    {
                        ["student_id"] = studentId, ["group_id"] = groupId,
                        ["started_on"] = Db.Today(), ["active"] = 1
                    });
                Notify.Add(c, user.Id, "info", "Ученик зачислен из листа ожидания",
                    $"Запись №{id} переведена в «Зачислен».", "#/groups", "");
            }
            Audit.Write(c, user.Id, "waitlist_update", "waitlist", id, status);
            return Api.Ok(new { ok = true });
        });

        app.MapDelete("/api/ops/waitlist/{id:long}", (HttpContext ctx, Db db, long id) =>
        {
            var user = ctx.Require("owner", "admin");
            using var c = db.Open();
            c.Delete("waitlist", id);
            Audit.Write(c, user.Id, "waitlist_delete", "waitlist", id, "");
            return Api.Ok(new { ok = true });
        });

        // ---------- воронка пробных ----------
        app.MapGet("/api/ops/trials", (HttpContext ctx, Db db) =>
        {
            var user = ctx.Require("owner", "admin");
            using var c = db.Open();
            var items = Api.MaskFor(user, c.Rows("""
                SELECT t.*, d.name AS direction_name, d.color AS direction_color,
                       l.name AS location_name, u.full_name AS student_name,
                       (SELECT COUNT(*) FROM subscriptions s
                         WHERE s.student_id=t.student_id AND s.status IN ('active','frozen')) AS has_subscription
                FROM trials t
                LEFT JOIN directions d ON d.id=t.direction_id
                LEFT JOIN locations l ON l.id=t.location_id
                LEFT JOIN users u ON u.id=t.student_id
                ORDER BY CASE t.status WHEN 'new' THEN 0 WHEN 'scheduled' THEN 1 WHEN 'attended' THEN 2 ELSE 3 END,
                         t.scheduled_at DESC, t.id DESC
                """));
            var funnel = new[] { "new", "scheduled", "attended", "converted", "declined" }
                .Select(s => new
                {
                    status = s,
                    count = items.Count(i => Convert.ToString(i["status"]) == s)
                }).ToList();
            var total = items.Count;
            var converted = funnel.First(f => f.status == "converted").count;
            return Api.Ok(new
            {
                funnel,
                total,
                conversion_percent = total > 0 ? Math.Round(converted * 100.0 / total, 1) : 0,
                items
            });
        });

        app.MapPost("/api/ops/trials", async (HttpContext ctx, Db db) =>
        {
            var user = ctx.Require("owner", "admin");
            var body = await Api.Body(ctx);
            var name = body.Str("name").Trim();
            if (name.Length < 2) return Api.Fail("Укажите имя и телефон пробного ученика");
            using var c = db.Open();
            var id = c.Insert("trials", new Dictionary<string, object?>
            {
                ["name"] = name, ["phone"] = body.Str("phone"),
                ["direction_id"] = body.LngOrNull("direction_id"),
                ["location_id"] = body.LngOrNull("location_id"),
                ["scheduled_at"] = body.Str("scheduled_at"),
                ["status"] = NormalizeTrialStatus(body.Str("status", "new")),
                ["comment"] = body.Str("comment"),
                ["created_by"] = user.Id, ["created_at"] = Db.Now(), ["updated_at"] = Db.Now()
            });
            Audit.Write(c, user.Id, "trial_add", "trial", id, name);
            return Api.Ok(new { id });
        });

        app.MapPut("/api/ops/trials/{id:long}", async (HttpContext ctx, Db db, long id) =>
        {
            var user = ctx.Require("owner", "admin");
            var body = await Api.Body(ctx);
            using var c = db.Open();
            var row = c.Row("SELECT * FROM trials WHERE id=@id", ("@id", id));
            if (row is null) return Api.Fail("Заявка не найдена", 404);
            var values = new Dictionary<string, object?>();
            if (body.TryGetValue("name", out _)) values["name"] = body.Str("name");
            if (body.TryGetValue("phone", out _)) values["phone"] = body.Str("phone");
            if (body.TryGetValue("direction_id", out _)) values["direction_id"] = body.LngOrNull("direction_id");
            if (body.TryGetValue("location_id", out _)) values["location_id"] = body.LngOrNull("location_id");
            if (body.TryGetValue("scheduled_at", out _)) values["scheduled_at"] = body.Str("scheduled_at");
            if (body.TryGetValue("status", out _)) values["status"] = NormalizeTrialStatus(body.Str("status"));
            if (body.TryGetValue("comment", out _)) values["comment"] = body.Str("comment");
            if (body.TryGetValue("student_id", out _)) values["student_id"] = body.LngOrNull("student_id");
            values["updated_at"] = Db.Now();
            c.Update("trials", id, values);
            Audit.Write(c, user.Id, "trial_update", "trial", id, body.Str("status"));

            // «Пришёл» на пробном: сразу предлагаем сотрудникам оформить абонемент.
            var oldStatus = Convert.ToString(row["status"]) ?? "";
            var newStatus = Convert.ToString(values.GetValueOrDefault("status", row["status"])) ?? "";
            var offer = newStatus == "attended" && oldStatus != "attended";
            if (offer)
            {
                var name = Convert.ToString(values.GetValueOrDefault("name", row["name"])) ?? "";
                var phone = (Convert.ToString(values.GetValueOrDefault("phone", row["phone"])) ?? "").Trim();
                Notify.Staff(c, "info", "Пробное пройдено — предложите абонемент",
                    $"{name}{(phone.Length > 0 ? ", " + phone : "")} был на пробном занятии. " +
                    "Оформите абонемент в ближайшие 2 дня.",
                    "#/students", $"trial-offer:{id}", "trials");
            }
            return Api.Ok(new { ok = true, offer_subscription = offer });
        });

        app.MapDelete("/api/ops/trials/{id:long}", (HttpContext ctx, Db db, long id) =>
        {
            var user = ctx.Require("owner", "admin");
            using var c = db.Open();
            c.Delete("trials", id);
            Audit.Write(c, user.Id, "trial_delete", "trial", id, "");
            return Api.Ok(new { ok = true });
        });

        // ---------- сверка оплат ----------
        app.MapGet("/api/ops/reconciliation", (HttpContext ctx, Db db) =>
        {
            var user = ctx.Require("owner", "admin");
            var from = ctx.Request.Query["from"].ToString();
            var to = ctx.Request.Query["to"].ToString();
            using var c = db.Open();
            return Api.Ok(Reconciliation(c, user, from, to));
        });

        // ---------- аналитика удержания и загрузки ----------
        app.MapGet("/api/ops/analytics", (HttpContext ctx, Db db) =>
        {
            ctx.Require("owner", "admin");
            using var c = db.Open();
            var months = Math.Clamp(int.TryParse(ctx.Request.Query["months"], out var m) ? m : 6, 3, 24);
            var viewer = ctx.Require("owner", "admin");
            return Api.Ok(Analytics(c, viewer, months));
        });

        // ---------- самопроверка (деньги, абонементы, восстановление) ----------
        app.MapGet("/api/ops/selfcheck", (HttpContext ctx, Db db) =>
        {
            ctx.Require("owner");
            return Api.Ok(SelfCheck(db));
        });

        // ---------- импорт занятий из Excel ----------
        app.MapGet("/api/ops/import/template", (HttpContext ctx) =>
        {
            ctx.Require("owner");
            var csv = "Дата;Время;Группа;Преподаватель;Площадка;Тема;Длительность\n" +
                      "01.12.2026;18:00;Breaking · начинающие;Риваль;Тверская;Новый трюк;60\n";
            var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(csv)).ToArray();
            return Results.File(bytes, "text/csv; charset=utf-8", "triada-shablon-importa.csv");
        });

        app.MapPost("/api/ops/import/lessons", async (HttpContext ctx, Db db) =>
        {
            var user = ctx.Require("owner");
            if (!ctx.Request.HasFormContentType) return Api.Fail("Выберите файл Excel (.xlsx) или CSV");
            var form = await ctx.Request.ReadFormAsync(ctx.RequestAborted);
            var file = form.Files.GetFile("file");
            if (file is null || file.Length == 0) return Api.Fail("Выберите файл");
            if (file.Length > 10L * 1024 * 1024) return Api.Fail("Файл слишком большой (максимум 10 МБ)");

            List<List<string>> rows;
            string parseError;
            var ext = Path.GetExtension(file.FileName).ToLowerInvariant();
            await using (var stream = file.OpenReadStream())
            {
                if (ext is ".xlsx" or ".xlsm")
                    rows = ReadXlsx(stream, out parseError);
                else
                    rows = ReadCsv(stream, out parseError);
            }
            if (parseError.Length > 0) return Api.Fail(parseError);

            using var c = db.Open();
            var result = ImportLessons(c, user.Id, rows);
            c.Insert("import_log", new Dictionary<string, object?>
            {
                ["user_id"] = user.Id, ["file_name"] = file.FileName,
                ["rows"] = rows.Count, ["created"] = result.created, ["skipped"] = result.skipped,
                ["errors"] = string.Join(" | ", result.errors.Take(20)), ["at"] = Db.Now()
            });
            Audit.Write(c, user.Id, "excel_import", "lesson", null,
                $"{file.FileName}: +{result.created}, пропущено {result.skipped}");
            return Api.Ok(new
            {
                rows = rows.Count,
                created = result.created,
                skipped = result.skipped,
                errors = result.errors.Take(50).ToList()
            });
        });
    }

    private static string NormalizeTrialStatus(string status) => status switch
    {
        "scheduled" or "attended" or "converted" or "declined" => status,
        _ => "new"
    };

    // ======================= конфликты =======================
    private static List<Dictionary<string, object?>> Conflicts(SqliteConnection c, string from, string to)
    {
        var args = new List<(string, object?)>();
        var range = "";
        if (from.Length > 0) { range += " AND substr(a.starts_at,1,10)>=@from"; args.Add(("@from", from)); }
        if (to.Length > 0) { range += " AND substr(a.starts_at,1,10)<=@to"; args.Add(("@to", to)); }

        var pairs = c.Rows($"""
            SELECT a.id AS a_id, a.starts_at AS a_start, a.duration_min AS a_dur,
                   a.group_id AS a_group, a.location_id AS a_location, a.trainer_ids AS a_trainers,
                   a.trainer_id AS a_trainer, a.status AS a_status,
                   b.id AS b_id, b.starts_at AS b_start, b.duration_min AS b_dur,
                   b.group_id AS b_group, b.location_id AS b_location, b.trainer_ids AS b_trainers,
                   b.trainer_id AS b_trainer, b.status AS b_status,
                   ga.name AS a_group_name, gb.name AS b_group_name,
                   la.name AS a_location_name, lb.name AS b_location_name,
                   (SELECT GROUP_CONCAT(tu.full_name, ', ') FROM users tu
                     WHERE instr(',' || a.trainer_ids || ',', ',' || tu.id || ',') > 0) AS a_trainer_names,
                   (SELECT GROUP_CONCAT(tu.full_name, ', ') FROM users tu
                     WHERE instr(',' || b.trainer_ids || ',', ',' || tu.id || ',') > 0) AS b_trainer_names
            FROM lessons a JOIN lessons b ON a.id < b.id
            LEFT JOIN groups ga ON ga.id=a.group_id
            LEFT JOIN groups gb ON gb.id=b.group_id
            LEFT JOIN locations la ON la.id=a.location_id
            LEFT JOIN locations lb ON lb.id=b.location_id
            WHERE a.status<>'cancelled' AND b.status<>'cancelled'
              AND datetime(a.starts_at) < datetime(b.starts_at, '+' || b.duration_min || ' minutes')
              AND datetime(b.starts_at) < datetime(a.starts_at, '+' || a.duration_min || ' minutes')
              {range}
            ORDER BY a.starts_at
            """, args.ToArray());

        var items = new List<Dictionary<string, object?>>();
        foreach (var p in pairs)
        {
            var aTrainers = TrainerLinks.Parse(Convert.ToString(p["a_trainers"]));
            if (aTrainers.Count == 0 && p["a_trainer"] is not null) aTrainers.Add(Convert.ToInt64(p["a_trainer"]));
            var bTrainers = TrainerLinks.Parse(Convert.ToString(p["b_trainers"]));
            if (bTrainers.Count == 0 && p["b_trainer"] is not null) bTrainers.Add(Convert.ToInt64(p["b_trainer"]));
            var sameTrainer = aTrainers.Intersect(bTrainers).ToList();
            var sameGroup = p["a_group"] is not null && p["b_group"] is not null &&
                            Convert.ToInt64(p["a_group"]) == Convert.ToInt64(p["b_group"]);
            if (sameTrainer.Count == 0 && !sameGroup) continue;

            items.Add(new Dictionary<string, object?>
            {
                ["type"] = sameTrainer.Count > 0 ? "trainer" : "group",
                ["reason"] = sameTrainer.Count > 0
                    ? "Преподаватель занят в двух занятиях одновременно"
                    : "Две группы одновременно в одном зале",
                ["a_id"] = p["a_id"], ["b_id"] = p["b_id"],
                ["a_start"] = p["a_start"], ["b_start"] = p["b_start"],
                ["a_duration"] = p["a_dur"], ["b_duration"] = p["b_dur"],
                ["a_group_name"] = p["a_group_name"], ["b_group_name"] = p["b_group_name"],
                ["a_trainer_names"] = p["a_trainer_names"], ["b_trainer_names"] = p["b_trainer_names"],
                ["location_name"] = p["a_location_name"] ?? p["b_location_name"]
            });
        }
        return items;
    }

    /// <summary>Текстовое описание конфликта для ручного занятия или null.</summary>
    public static string? LessonConflict(SqliteConnection c, string startsAt, int durationMin,
        string trainerCsv, long? groupId, long? excludeId)
    {
        if (startsAt.Length < 16) return null;
        var trainers = TrainerLinks.Parse(trainerCsv);
        if (trainers.Count == 0 && groupId is null) return null;
        var absent = AbsenceApi.Conflict(c, startsAt, trainers);
        if (absent is not null) return absent;
        var rows = c.Rows("""
            SELECT l.id, l.starts_at, l.duration_min, l.trainer_id, l.trainer_ids, l.group_id, g.name AS group_name,
                   (SELECT GROUP_CONCAT(tu.full_name, ', ') FROM users tu
                     WHERE instr(',' || l.trainer_ids || ',', ',' || tu.id || ',') > 0) AS trainer_names
            FROM lessons l LEFT JOIN groups g ON g.id=l.group_id
            WHERE l.status<>'cancelled' AND l.id<>@id
              AND datetime(l.starts_at) < datetime(@start, '+' || @dur || ' minutes')
              AND datetime(@start) < datetime(l.starts_at, '+' || l.duration_min || ' minutes')
            """, ("@id", excludeId ?? 0), ("@start", startsAt), ("@dur", Math.Max(5, durationMin)));

        foreach (var row in rows)
        {
            var other = TrainerLinks.Parse(Convert.ToString(row["trainer_ids"]));
            if (other.Count == 0 && row["trainer_id"] is not null) other.Add(Convert.ToInt64(row["trainer_id"]));
            if (other.Intersect(trainers).Any())
                return $"Конфликт расписания: преподаватель уже ведёт «{row["group_name"]}» в " +
                       $"{(DateTime.TryParse(Convert.ToString(row["starts_at"]), out var d) ? d.ToString("HH:mm dd.MM") : Convert.ToString(row["starts_at"]))}";
            if (groupId is not null && row["group_id"] is not null && Convert.ToInt64(row["group_id"]) == groupId)
                return $"Конфликт расписания: у группы «{row["group_name"]}» уже есть занятие в это время";
        }
        return null;
    }

    public static bool BlockConflicts(SqliteConnection c)
        => Notify.Value(c, "conflict_block", "1") != "0";

    // ======================= сверка =======================
    private static object Reconciliation(SqliteConnection c, CurrentUser user, string from, string to)
    {
        var filter = "";
        var args = new List<(string, object?)>();
        if (from.Length > 0) { filter += " AND p.paid_on>=@from"; args.Add(("@from", from)); }
        if (to.Length > 0) { filter += " AND p.paid_on<=@to"; args.Add(("@to", to)); }

        var totals = c.Row($"""
            SELECT COALESCE(SUM(p.amount),0) AS payments,
                   COALESCE(SUM(CASE WHEN p.subscription_id IS NOT NULL THEN p.amount ELSE 0 END),0) AS linked,
                   COALESCE(SUM(CASE WHEN p.subscription_id IS NULL AND p.invoice_id IS NULL THEN p.amount ELSE 0 END),0) AS unlinked,
                   COUNT(*) AS count
            FROM payments p WHERE 1=1{filter}
            """, args.ToArray());

        var expected = c.Num("SELECT COALESCE(SUM(price),0) FROM subscriptions WHERE status IN ('active','finished','frozen')");
        var allocated = c.Num("SELECT COALESCE(SUM(amount_paid),0) FROM subscriptions WHERE status IN ('active','finished','frozen')");
        var openInvoices = c.Num("SELECT COALESCE(SUM(amount),0) FROM invoices WHERE status='open' AND subscription_id IS NULL");

        var subs = c.Rows("""
            SELECT s.id, u.full_name AS student_name, t.name AS tariff_name, g.name AS group_name,
                   s.starts_on, s.ends_on, s.price, s.amount_paid, s.status,
                   COALESCE((SELECT SUM(p.amount) FROM payments p WHERE p.subscription_id=s.id),0) AS paid_payments,
                   (SELECT COUNT(*) FROM payments p WHERE p.subscription_id=s.id) AS payment_count
            FROM subscriptions s
            JOIN users u ON u.id=s.student_id
            LEFT JOIN tariffs t ON t.id=s.tariff_id
            LEFT JOIN groups g ON g.id=s.group_id
            WHERE s.status IN ('active','finished','frozen')
            ORDER BY s.ends_on DESC
            """).Select(r =>
        {
            var price = Convert.ToDouble(r["price"]);
            var paid = Convert.ToDouble(r["paid_payments"]);
            var diff = Math.Round(paid - price, 2);
            r["diff"] = diff;
            r["payment_diff"] = Math.Round(paid - Convert.ToDouble(r["amount_paid"]), 2);
            return r;
        }).ToList();

        var unlinked = c.Rows($"""
            SELECT p.id, p.paid_on, p.amount, p.method, p.purpose, u.full_name AS student_name
            FROM payments p JOIN users u ON u.id=p.student_id
            WHERE p.subscription_id IS NULL AND p.invoice_id IS NULL{filter}
            ORDER BY p.paid_on DESC LIMIT 200
            """, args.ToArray());

        var mismatches = c.Rows("""
            SELECT p.id, p.paid_on, p.amount, p.student_id, u.full_name AS payment_student,
                   s.student_id AS subscription_student, su.full_name AS subscription_student_name
            FROM payments p
            JOIN users u ON u.id=p.student_id
            JOIN subscriptions s ON s.id=p.subscription_id
            JOIN users su ON su.id=s.student_id
            WHERE p.student_id<>s.student_id
            """);

        // проблемы ищем по цифрам — до того, как разработчику суммы заменяются на «•••»
        var problems = subs.Where(s => Math.Abs(Convert.ToDouble(s["diff"])) > 0.01 ||
                                       Math.Abs(Convert.ToDouble(s["payment_diff"])) > 0.01).ToList();
        Api.MaskFor(user, subs);
        Api.MaskFor(user, unlinked);

        return new
        {
            totals = new
            {
                payments = Api.Money(user, Convert.ToDouble(totals?["payments"] ?? 0d)),
                linked = Api.Money(user, Convert.ToDouble(totals?["linked"] ?? 0d)),
                unlinked = Api.Money(user, Convert.ToDouble(totals?["unlinked"] ?? 0d)),
                count = Convert.ToInt64(totals?["count"] ?? 0L),
                subscriptions_expected = Api.Money(user, expected),
                subscriptions_allocated = Api.Money(user, allocated),
                subscriptions_difference = Api.Money(user, allocated - expected),
                open_invoices = Api.Money(user, openInvoices),
                unlinked_count = unlinked.Count,
                mismatches_count = mismatches.Count
            },
            subscriptions = subs,
            problem_subscriptions = problems,
            unlinked,
            mismatches
        };
    }

    // ======================= аналитика =======================
    private static object Analytics(SqliteConnection c, CurrentUser user, int months)
    {
        var list = new List<object>();
        var retention = new List<object>();
        var start = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1).AddMonths(-(months - 1));

        for (var i = 0; i < months; i++)
        {
            var m = start.AddMonths(i);
            var key = m.ToString("yyyy-MM");
            var next = m.AddMonths(1).ToString("yyyy-MM");
            var newStudents = c.Long("SELECT COUNT(*) FROM users WHERE role='student' AND created_at LIKE @m", ("@m", key + "%"));
            var lessons = c.Long("SELECT COUNT(*) FROM lessons WHERE status='done' AND starts_at LIKE @m", ("@m", key + "%"));
            var visits = c.Long("""
                SELECT COUNT(*) FROM attendance a JOIN lessons l ON l.id=a.lesson_id
                WHERE a.status IN ('present','late') AND l.starts_at LIKE @m
                """, ("@m", key + "%"));
            var revenue = c.Num("SELECT COALESCE(SUM(amount),0) FROM payments WHERE paid_on LIKE @m", ("@m", key + "%"));
            var active = c.Long("""
                SELECT COUNT(DISTINCT a.student_id) FROM attendance a JOIN lessons l ON l.id=a.lesson_id
                WHERE a.status IN ('present','late') AND l.starts_at LIKE @m
                """, ("@m", key + "%"));

            var baseCount = c.Long("""
                SELECT COUNT(DISTINCT a.student_id) FROM attendance a JOIN lessons l ON l.id=a.lesson_id
                WHERE a.status IN ('present','late') AND l.starts_at >= @a AND l.starts_at < @b
                """, ("@a", m.AddMonths(-1).ToString("yyyy-MM")), ("@b", key));
            var retained = c.Long("""
                SELECT COUNT(*) FROM (
                  SELECT DISTINCT a.student_id FROM attendance a JOIN lessons l ON l.id=a.lesson_id
                  WHERE a.status IN ('present','late') AND l.starts_at >= @a AND l.starts_at < @b
                  INTERSECT
                  SELECT DISTINCT a2.student_id FROM attendance a2 JOIN lessons l2 ON l2.id=a2.lesson_id
                  WHERE a2.status IN ('present','late') AND l2.starts_at >= @b AND l2.starts_at < @c)
                """, ("@a", m.AddMonths(-1).ToString("yyyy-MM")), ("@b", key), ("@c", next));

            list.Add(new
            {
                month = key,
                new_students = newStudents,
                lessons,
                visits,
                revenue = Api.Money(user, revenue),
                active_students = active,
                retention_base = baseCount,
                retained,
                retention_percent = baseCount > 0 ? Math.Round(retained * 100.0 / baseCount, 1) : (double?)null
            });
            if (baseCount > 0)
                retention.Add(new { month = key, base_count = baseCount, retained, percent = Math.Round(retained * 100.0 / baseCount, 1) });
        }

        var load = c.Rows("""
            SELECT g.id, g.name, g.capacity, d.name AS direction_name, d.color AS direction_color,
                   l.name AS location_name,
                   (SELECT COUNT(*) FROM enrollments e WHERE e.group_id=g.id AND e.active=1) AS enrolled,
                   (SELECT COUNT(*) FROM lessons x WHERE x.group_id=g.id AND x.status='done'
                      AND x.starts_at >= date('now','-30 days')) AS lessons_30d,
                   (SELECT COUNT(*) FROM attendance a JOIN lessons x ON x.id=a.lesson_id
                      WHERE x.group_id=g.id AND x.status='done' AND x.starts_at >= date('now','-30 days')
                        AND a.status IN ('present','late')) AS visits_30d
            FROM groups g
            LEFT JOIN directions d ON d.id=g.direction_id
            LEFT JOIN locations l ON l.id=g.location_id
            WHERE g.active=1
            ORDER BY g.name COLLATE ru
            """).Select(r =>
        {
            var capacity = Convert.ToInt64(r["capacity"]);
            var enrolled = Convert.ToInt64(r["enrolled"]);
            var lessons = Convert.ToInt64(r["lessons_30d"]);
            var visits = Convert.ToInt64(r["visits_30d"]);
            r["fill_percent"] = capacity > 0 ? Math.Round(enrolled * 100.0 / capacity, 1) : (double?)null;
            r["avg_attendance"] = lessons > 0 ? Math.Round((double)visits / lessons, 1) : 0;
            return r;
        }).ToList();

        var weekLoad = Enumerable.Range(0, 7).Select(d => new
        {
            weekday = d,
            lessons = c.Long("""
                SELECT COUNT(*) FROM lessons WHERE status='done' AND starts_at >= date('now','-60 days')
                  AND CAST(strftime('%w', starts_at) AS INTEGER)=@d
                """, ("@d", d)),
            visits = c.Long("""
                SELECT COUNT(*) FROM attendance a JOIN lessons l ON l.id=a.lesson_id
                WHERE l.status='done' AND l.starts_at >= date('now','-60 days')
                  AND a.status IN ('present','late') AND CAST(strftime('%w', l.starts_at) AS INTEGER)=@d
                """, ("@d", d))
        }).ToList();

        var statuses = c.Rows("SELECT status, COUNT(*) AS n FROM students GROUP BY status")
            .ToDictionary(r => Convert.ToString(r["status"]) ?? "", r => Convert.ToInt64(r["n"]));

        return new
        {
            months = list,
            retention,
            load,
            weekday_load = weekLoad,
            students = new
            {
                active = statuses.GetValueOrDefault("active"),
                paused = statuses.GetValueOrDefault("paused"),
                left = statuses.GetValueOrDefault("left")
            },
            trials = c.Rows("SELECT status, COUNT(*) AS n FROM trials GROUP BY status")
                .ToDictionary(r => Convert.ToString(r["status"]) ?? "", r => Convert.ToInt64(r["n"]))
        };
    }

    // ======================= мониторинг =======================
    /// <summary>Окно, в котором сессия считается активной.</summary>
    public const int OnlineWindowMinutes = 5;

    // предыдущий замер процессорного времени — чтобы считать загрузку за интервал,
    // а не среднее за всё время работы процесса
    private static readonly object CpuLock = new();
    private static DateTime _cpuSampledAt = DateTime.MinValue;
    private static TimeSpan _cpuUsed;

    private static double CpuPercent(Process p)
    {
        p.Refresh();
        var at = DateTime.UtcNow;
        var used = p.TotalProcessorTime;
        lock (CpuLock)
        {
            var span = at - _cpuSampledAt;
            if (_cpuSampledAt != DateTime.MinValue && span.TotalSeconds >= 1)
            {
                var result = CpuShare(used - _cpuUsed, span);
                _cpuSampledAt = at;
                _cpuUsed = used;
                return result;
            }
            // первый запрос после запуска или слишком частые — короткое измерение
            Thread.Sleep(250);
            p.Refresh();
            var usedNow = p.TotalProcessorTime;
            var atNow = DateTime.UtcNow;
            var sampled = CpuShare(usedNow - used, atNow - at);
            _cpuSampledAt = atNow;
            _cpuUsed = usedNow;
            return sampled;
        }
    }

    /// <summary>Адрес для показа: IPv4-адрес без служебной обёртки ::ffff:.</summary>
    // ======================= список пользователей =======================
    /// <summary>Пользователь в списке мониторинга: статус, активность и адрес.</summary>
    public sealed class UserActivity
    {
        public long UserId { get; init; }
        public string FullName { get; init; } = "";
        public string Role { get; init; } = "";
        public string Login { get; init; } = "";
        public string Ip { get; init; } = "";
        public string UserAgent { get; init; } = "";
        public string LastSeenAt { get; init; } = "";
        public bool Online { get; init; }
        public long Sessions { get; init; }
    }

    /// <summary>Все активные пользователи: онлайн, последняя активность и IPv4-адрес.</summary>
    public static List<UserActivity> UsersActivity(SqliteConnection c)
    {
        var cutoff = DateTime.Now.AddMinutes(-OnlineWindowMinutes).ToString("yyyy-MM-dd HH:mm:ss");
        // самая свежая живая сессия каждого пользователя — по ней устройство, адрес и число сессий
        var rows = c.Rows("""
            WITH live AS (
                SELECT user_id, ip, user_agent, last_seen_at,
                       COUNT(*) OVER (PARTITION BY user_id) AS sessions,
                       ROW_NUMBER() OVER (PARTITION BY user_id
                                          ORDER BY last_seen_at DESC, created_at DESC) AS rn
                FROM sessions
                WHERE expires_at > @n
            )
            SELECT u.id, u.full_name, u.role, u.login,
                   MAX(u.last_seen_at, COALESCE(live.last_seen_at, '')) AS last_seen_at,
                   COALESCE(NULLIF(live.ip, ''), u.last_ip) AS ip,
                   COALESCE(live.user_agent, '') AS user_agent,
                   COALESCE(live.sessions, 0) AS sessions
            FROM users u
            LEFT JOIN live ON live.user_id = u.id AND live.rn = 1
            WHERE u.active = 1
            """, ("@n", Db.Now()));

        return rows.Select(r =>
        {
            var seen = Convert.ToString(r["last_seen_at"]) ?? "";
            return new UserActivity
            {
                UserId = Convert.ToInt64(r["id"]),
                FullName = Convert.ToString(r["full_name"]) ?? "",
                Role = Convert.ToString(r["role"]) ?? "",
                Login = Convert.ToString(r["login"]) ?? "",
                Ip = Ipv4(Convert.ToString(r["ip"]) ?? ""),
                UserAgent = Convert.ToString(r["user_agent"]) ?? "",
                LastSeenAt = seen,
                Online = seen.Length > 0 && string.CompareOrdinal(seen, cutoff) >= 0,
                Sessions = Convert.ToInt64(r["sessions"])
            };
        })
        // сначала те, кто сейчас работает, затем по свежести активности
        .OrderByDescending(x => x.Online)
        .ThenByDescending(x => x.LastSeenAt)
        .ThenBy(x => x.FullName)
        .ToList();
    }

    /// <summary>Ответ /api/ops/users — в том виде, в котором он уходит клиенту.</summary>
    public static object UsersOverview(SqliteConnection c)
    {
        var items = UsersActivity(c);
        return new
        {
            window_minutes = OnlineWindowMinutes,
            online = items.Count(x => x.Online),
            total = items.Count,
            items = items.Select(x => new
            {
                user_id = x.UserId,
                full_name = x.FullName,
                role = x.Role,
                login = x.Login,
                ip = x.Ip,
                user_agent = x.UserAgent,
                last_seen_at = x.LastSeenAt,
                online = x.Online,
                sessions = x.Sessions
            })
        };
    }

    private static string Ipv4(string ip)
    {
        if (string.IsNullOrWhiteSpace(ip)) return "";
        if (!IPAddress.TryParse(ip, out var addr)) return ip;
        if (addr.IsIPv4MappedToIPv6) addr = addr.MapToIPv4();
        // локальный вход через IPv6-петлю показываем привычным 127.0.0.1
        if (IPAddress.IsLoopback(addr) && addr.ToString() != "127.0.0.1") return "127.0.0.1";
        return addr.ToString();
    }

    private static double CpuShare(TimeSpan used, TimeSpan span)
    {
        if (span.TotalSeconds <= 0 || Environment.ProcessorCount <= 0) return 0;
        var share = used.TotalSeconds / (span.TotalSeconds * Environment.ProcessorCount) * 100;
        return Math.Round(Math.Clamp(share, 0, 100), 1);
    }

    /// <summary>
    /// Уведомления одного человека. id берётся из выбранного кабинета (/api/ops)
    /// или из своей учётной записи (/api/me), поэтому код общий.
    /// </summary>
    private static void MapNotifications(WebApplication app, string path,
        Func<CurrentUser, long> ownerId, bool withCount, bool allowDeveloperWrite)
    {
        app.MapGet(path, (HttpContext ctx, Db db) =>
        {
            var user = ctx.Require();
            var id = ownerId(user);
            using var c = db.Open();
            var rows = c.Rows("""
                SELECT n.*,
                  (SELECT COUNT(*) FROM push_deliveries d WHERE d.notification_id=n.id) AS deliveries,
                  (SELECT COUNT(*) FROM push_deliveries d WHERE d.notification_id=n.id
                     AND d.status IN ('sent','digest')) AS delivered,
                  (SELECT COUNT(*) FROM push_deliveries d WHERE d.notification_id=n.id
                     AND d.shown_at<>'') AS shown
                FROM notifications n WHERE n.user_id=@u
                ORDER BY (n.read_at='') DESC, n.id DESC LIMIT 100
                """, ("@u", id));
            return Api.Ok(new
            {
                // считаем по всей таблице, а не только по загруженным 100 записям
                unread = UnreadNotifications(c, id),
                total = c.Long("SELECT COUNT(*) FROM notifications WHERE user_id=@u", ("@u", id)),
                items = rows
            });
        });

        // счётчик для значка приложения: без загрузки списка
        if (withCount)
            app.MapGet(path + "/count", (HttpContext ctx, Db db) =>
            {
                var user = ctx.Require();
                using var c = db.Open();
                return Api.Ok(new { unread = UnreadNotifications(c, ownerId(user)) });
            });

        var read = app.MapPost(path + "/read", async (HttpContext ctx, Db db) =>
        {
            var user = ctx.Require();
            var id = ownerId(user);
            var body = await Api.Body(ctx);
            using var c = db.Open();
            if (body.Bool("all")) c.Exec("UPDATE notifications SET read_at=@n WHERE user_id=@u AND read_at=''",
                ("@n", Db.Now()), ("@u", id));
            else if (body.LngOrNull("id") is long notificationId)
                c.Exec("UPDATE notifications SET read_at=@n WHERE id=@id AND user_id=@u",
                    ("@n", Db.Now()), ("@id", notificationId), ("@u", id));
            return Api.Ok(new { ok = true });
        });
        if (allowDeveloperWrite) read.AllowDeveloperWrite();

        // очистка: человек удаляет все свои уведомления одной кнопкой
        var clear = app.MapPost(path + "/clear", (HttpContext ctx, Db db) =>
        {
            var user = ctx.Require();
            using var c = db.Open();
            var deleted = c.Exec("DELETE FROM notifications WHERE user_id=@u", ("@u", ownerId(user)));
            return Api.Ok(new { ok = true, deleted });
        });
        if (allowDeveloperWrite) clear.AllowDeveloperWrite();
    }

    /// <summary>Непрочитанные уведомления конкретного пользователя (выбранного профиля).</summary>
    public static long UnreadNotifications(SqliteConnection c, long userId)
        => c.Long("SELECT COUNT(*) FROM notifications WHERE user_id=@u AND read_at=''",
            ("@u", userId));

    private static object Monitoring(Db db, SqliteConnection c, long userId)
    {
        var p = Process.GetCurrentProcess();
        var uptime = DateTime.Now - p.StartTime;
        var cpu = CpuPercent(p);
        // показатели всей машины: время с включения ПК, загрузка ЦП и память
        var machine = MachineStats.Read();
        var bootedAt = DateTime.Now.AddSeconds(-machine.UptimeSeconds);
        var machineMemoryUsed = Math.Max(0, machine.MemoryTotalBytes - machine.MemoryFreeBytes);

        long diskTotal = 0, diskFree = 0;
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(db.FilePath)) ?? "/";
            var drive = new DriveInfo(root);
            diskTotal = drive.TotalSize;
            diskFree = drive.AvailableFreeSpace;
        }
        catch { }

        var dbSize = new FileInfo(db.FilePath).Length;
        var wal = new FileInfo(db.FilePath + "-wal");
        if (wal.Exists) dbSize += wal.Length;

        var backup = BackupStore.ReadStatus(db);
        var alerts = new List<string>();
        var backupHours = Notify.Int(c, "backup_alert_hours", 36);
        var diskLimitGb = Math.Clamp(Notify.Int(c, "alert_disk_free_gb", 5), 1, 1000);
        var memoryLimit = Math.Clamp(Notify.Int(c, "alert_memory_percent", 90), 50, 100);
        var cpuLimit = Math.Clamp(Notify.Int(c, "alert_cpu_percent", 90), 50, 100);
        if (backup.LastError.Length > 0) alerts.Add("Копия не создана: " + backup.LastError);
        if (backup.LastSuccessAt.Length == 0) alerts.Add("Проверенных резервных копий ещё нет");
        else if (DateTime.TryParse(backup.LastSuccessAt, out var at) && (DateTime.Now - at).TotalHours > backupHours)
            alerts.Add($"Последняя копия была {(DateTime.Now - at).TotalHours:0} ч назад (порог {backupHours} ч)");
        if (backup.ExternalDir.Length > 0 && backup.ExternalError.Length > 0)
            alerts.Add("Внешняя копия: " + backup.ExternalError);
        if (backup.ExternalDir.Length == 0) alerts.Add("Внешняя копия не настроена");
        if (diskTotal > 0 && diskFree < diskLimitGb * 1024L * 1024 * 1024)
            alerts.Add($"Мало места на диске: свободно {Math.Round(diskFree / 1024d / 1024 / 1024, 1)} ГБ (порог {diskLimitGb} ГБ)");
        if (machine.MemoryLoadPercent >= memoryLimit)
            alerts.Add($"Память компьютера загружена на {machine.MemoryLoadPercent}% (порог {memoryLimit}%)");
        if (machine.CpuPercent is double machineCpu && machineCpu >= cpuLimit)
            alerts.Add($"Процессор компьютера загружен на {machineCpu:0.#}% (порог {cpuLimit}%)");
        var unmarked = c.Long("""
            SELECT COUNT(*) FROM lessons WHERE status='planned'
              AND datetime(starts_at) < datetime('now','-1 day')
            """);
        if (unmarked > 0) alerts.Add($"Не отмечено посещений: {unmarked}");

        return new
        {
            machine = Environment.MachineName,
            os = Environment.OSVersion.ToString(),
            app_uptime_hours = Math.Round(uptime.TotalHours, 1),
            app_uptime_seconds = Math.Max(0, (long)uptime.TotalSeconds),
            app_started_at = p.StartTime.ToString("yyyy-MM-dd HH:mm:ss"),
            os_uptime_seconds = machine.UptimeSeconds,
            os_booted_at = bootedAt.ToString("yyyy-MM-dd HH:mm:ss"),
            cpu_percent = cpu,
            machine_cpu_percent = machine.CpuPercent,
            machine_memory_total_bytes = machine.MemoryTotalBytes,
            machine_memory_used_bytes = machineMemoryUsed,
            machine_memory_free_bytes = machine.MemoryFreeBytes,
            machine_memory_percent = machine.MemoryLoadPercent,
            memory_mb = Math.Round(p.WorkingSet64 / 1024d / 1024d, 1),
            private_memory_mb = Math.Round(p.PrivateMemorySize64 / 1024d / 1024d, 1),
            gc_mb = Math.Round(GC.GetTotalMemory(false) / 1024d / 1024d, 1),
            threads = p.Threads.Count,
            handles = p.HandleCount,
            processor_count = Environment.ProcessorCount,
            disk_total_bytes = diskTotal,
            disk_free_bytes = diskFree,
            db_size_bytes = dbSize,
            db_path = db.FilePath,
            users_online = c.Long("""
                SELECT COUNT(DISTINCT user_id) FROM sessions
                WHERE expires_at > @n AND last_seen_at >= @since
                """, ("@n", Db.Now()),
                ("@since", DateTime.Now.AddMinutes(-OnlineWindowMinutes).ToString("yyyy-MM-dd HH:mm:ss"))),
            active_sessions = c.Long("""
                SELECT COUNT(*) FROM sessions
                WHERE expires_at > @n AND last_seen_at >= @since
                """, ("@n", Db.Now()),
                ("@since", DateTime.Now.AddMinutes(-OnlineWindowMinutes).ToString("yyyy-MM-dd HH:mm:ss"))),
            // только уведомления текущего пользователя (выбранного профиля) — так же, как во вкладке «Уведомления»
            unread_notifications = UnreadNotifications(c, userId),
            backup = new
            {
                last_success_at = backup.LastSuccessAt,
                last_verified = backup.LastVerified,
                last_error = backup.LastError,
                external_dir = backup.ExternalDir,
                external_at = backup.ExternalAt,
                external_encrypted = backup.ExternalEncrypted,
                external_error = backup.ExternalError,
                key_set = BackupCipher.Key is not null
            },
            alerts,
            server_time = Db.Now()
        };
    }

    // ======================= самопроверка =======================
    public sealed class SelfCheckResult
    {
        public bool ok { get; init; }
        public int failed { get; init; }
        public int total { get; init; }
        public List<object> checks { get; init; } = new();
        public string checked_at { get; init; } = "";
    }

    public static SelfCheckResult SelfCheck(Db db)
    {
        var checks = new List<object>();
        var failedChecks = 0;
        void Add(string name, bool ok, string details)
        {
            if (!ok) failedChecks++;
            checks.Add(new { name, ok, details });
        }

        using var c = db.Open();
        try
        {
            var integrity = Convert.ToString(c.Scalar("PRAGMA integrity_check")) ?? "";
            Add("Целостность базы", integrity.Equals("ok", StringComparison.OrdinalIgnoreCase), integrity);
        }
        catch (Exception ex) { Add("Целостность базы", false, ex.Message); }

        var badPayments = c.Long("SELECT COUNT(*) FROM payments WHERE amount<=0");
        var orphanPayments = c.Long("""
            SELECT COUNT(*) FROM payments p LEFT JOIN subscriptions s ON s.id=p.subscription_id
            WHERE p.subscription_id IS NOT NULL AND s.id IS NULL
            """);
        Add("Платежи: суммы и связи", badPayments == 0 && orphanPayments == 0,
            $"Некорректных сумм: {badPayments}, потерянных абонементов: {orphanPayments}");

        var badSubs = c.Long("""
            SELECT COUNT(*) FROM subscriptions
            WHERE price<0 OR amount_paid<0 OR lessons_left<0
               OR (lessons_total>0 AND lessons_left>lessons_total)
               OR (starts_on<>'' AND ends_on<>'' AND ends_on<starts_on)
            """);
        var orphanSubs = c.Long("""
            SELECT COUNT(*) FROM subscriptions s LEFT JOIN users u ON u.id=s.student_id
            WHERE u.id IS NULL
            """);
        Add("Абонементы: сроки и остатки", badSubs == 0 && orphanSubs == 0,
            $"Некорректных абонементов: {badSubs}, без ученика: {orphanSubs}");

        var confirmedWithoutPayment = c.Long("""
            SELECT COUNT(*) FROM payment_requests WHERE status='confirmed' AND (payment_id IS NULL OR payment_id=0)
            """);
        var paidWithoutAmount = c.Long("SELECT COUNT(*) FROM subscriptions WHERE price>0 AND amount_paid=0 AND status='finished'");
        Add("Заявки и оплаты", confirmedWithoutPayment == 0,
            $"Подтверждённых заявок без платежа: {confirmedWithoutPayment}; завершённых без оплаты: {paidWithoutAmount}");

        var visitsWithoutLesson = c.Long("""
            SELECT COUNT(*) FROM attendance a LEFT JOIN lessons l ON l.id=a.lesson_id WHERE l.id IS NULL
            """);
        Add("Посещения: связи с занятиями", visitsWithoutLesson == 0, $"Потерянных отметок: {visitsWithoutLesson}");

        // восстановление: копия базы во временный файл и полная проверка
        var temp = Path.Combine(Path.GetTempPath(), $"triada-selfcheck-{Guid.NewGuid():N}.db");
        try
        {
            var copied = BackupStore.CopyDatabase(db.FilePath, temp, out var error);
            if (!copied) Add("Восстановление из копии", false, error);
            else
            {
                using var check = new SqliteConnection(new SqliteConnectionStringBuilder
                {
                    DataSource = temp, Mode = SqliteOpenMode.ReadOnly, Pooling = false
                }.ToString());
                check.Open();
                var ok = string.Equals(Convert.ToString(new SqliteCommand("PRAGMA integrity_check", check).ExecuteScalar()),
                    "ok", StringComparison.OrdinalIgnoreCase);
                var users = Convert.ToInt64(new SqliteCommand("SELECT COUNT(*) FROM users", check).ExecuteScalar());
                Add("Восстановление из копии", ok && users > 0,
                    ok ? $"Копия открывается, учеников и сотрудников: {users}" : "Копия не прошла integrity_check");
            }
        }
        catch (Exception ex) { Add("Восстановление из копии", false, ex.Message); }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            try { if (File.Exists(temp + "-wal")) File.Delete(temp + "-wal"); } catch { }
            try { if (File.Exists(temp + "-shm")) File.Delete(temp + "-shm"); } catch { }
        }

        return new SelfCheckResult
        {
            ok = failedChecks == 0, failed = failedChecks, total = checks.Count,
            checks = checks, checked_at = Db.Now()
        };
    }

    // ======================= импорт Excel =======================
    private sealed class ImportResult
    {
        public int created;
        public int skipped;
        public readonly List<string> errors = new();
    }

    private static ImportResult ImportLessons(SqliteConnection c, long userId, List<List<string>> rows)
    {
        var result = new ImportResult();
        var headerIndex = rows.FindIndex(r => r.Any(v =>
            Norm(v).Contains("дата") || Norm(v).Contains("date") || Norm(v).Contains("группа") || Norm(v).Contains("group")));
        if (headerIndex < 0)
        {
            result.errors.Add("Не найдена строка заголовков (нужны колонки «Дата», «Время», «Группа»)");
            return result;
        }

        var header = rows[headerIndex].Select(Norm).ToList();
        int Col(params string[] names) => header.FindIndex(h => names.Any(n => h.Contains(n)));
        var dateCol = Col("дата", "date");
        var timeCol = Col("время", "time", "начало");
        var groupCol = Col("группа", "group");
        var trainerCol = Col("преподавател", "тренер", "trainer", "педагог");
        var locationCol = Col("площад", "зал", "location");
        var topicCol = Col("тема", "topic", "название");
        var durationCol = Col("длительност", "duration", "минут");

        if (dateCol < 0 || groupCol < 0)
        {
            result.errors.Add("В заголовке нужны колонки «Дата» и «Группа»");
            return result;
        }

        var groupsList = c.Rows("SELECT id, name FROM groups WHERE active=1");
        var trainersList = c.Rows("""
            SELECT u.id, u.full_name FROM users u JOIN trainers t ON t.user_id=u.id WHERE u.active=1
            """);
        var locationsList = c.Rows("SELECT id, name FROM locations WHERE active=1");

        for (var i = headerIndex + 1; i < rows.Count; i++)
        {
            var row = rows[i];
            string Cell(int col) => col >= 0 && col < row.Count ? row[col].Trim() : "";
            if (row.All(string.IsNullOrWhiteSpace)) continue;
            var line = i + 1;
            try
            {
                var dateText = Cell(dateCol);
                if (!TryDate(dateText, out var day))
                {
                    result.errors.Add($"Строка {line}: не удалось прочитать дату «{dateText}»");
                    result.skipped++;
                    continue;
                }
                var timeText = Cell(timeCol);
                if (!TryTime(timeText, out var time))
                {
                    result.errors.Add($"Строка {line}: не удалось прочитать время «{timeText}»");
                    result.skipped++;
                    continue;
                }
                var groupName = Cell(groupCol);
                var group = groupsList.FirstOrDefault(g =>
                    string.Equals(Convert.ToString(g["name"])?.Trim(), groupName, StringComparison.OrdinalIgnoreCase));
                if (group is null)
                {
                    result.errors.Add($"Строка {line}: группа «{groupName}» не найдена");
                    result.skipped++;
                    continue;
                }

                var trainerCsv = "";
                var trainerText = Cell(trainerCol);
                if (trainerText.Length > 0)
                {
                    var ids = new List<long>();
                    foreach (var part in trainerText.Split(new[] { ',', ';', '/' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        var trainer = trainersList.FirstOrDefault(t =>
                            string.Equals(Convert.ToString(t["full_name"])?.Trim(), part, StringComparison.OrdinalIgnoreCase));
                        if (trainer is null)
                            throw new InvalidOperationException($"преподаватель «{part}» не найден");
                        ids.Add(Convert.ToInt64(trainer["id"]));
                    }
                    trainerCsv = string.Join(",", ids.Distinct());
                }

                long? locationId = null;
                var locationText = Cell(locationCol);
                if (locationText.Length > 0)
                {
                    var location = locationsList.FirstOrDefault(l =>
                        string.Equals(Convert.ToString(l["name"])?.Trim(), locationText, StringComparison.OrdinalIgnoreCase));
                    if (location is null)
                        throw new InvalidOperationException($"площадка «{locationText}» не найдена");
                    locationId = Convert.ToInt64(location["id"]);
                }

                var duration = 60;
                if (int.TryParse(Cell(durationCol), out var parsed) && parsed is >= 15 and <= 480) duration = parsed;
                var startsAt = $"{day:yyyy-MM-dd}T{time.Hours:00}:{time.Minutes:00}";
                var groupId = Convert.ToInt64(group["id"]);
                if (c.Long("SELECT COUNT(*) FROM lessons WHERE group_id=@g AND starts_at=@s",
                        ("@g", groupId), ("@s", startsAt)) > 0)
                {
                    result.skipped++;
                    result.errors.Add($"Строка {line}: занятие уже существует");
                    continue;
                }
                var conflict = LessonConflict(c, startsAt, duration, trainerCsv, groupId, null);
                if (conflict is not null)
                {
                    result.skipped++;
                    result.errors.Add($"Строка {line}: {conflict}");
                    continue;
                }

                c.Insert("lessons", new Dictionary<string, object?>
                {
                    ["group_id"] = groupId,
                    ["trainer_id"] = TrainerLinks.PrimaryId(trainerCsv),
                    ["trainer_ids"] = trainerCsv,
                    ["location_id"] = locationId,
                    ["starts_at"] = startsAt,
                    ["duration_min"] = duration,
                    ["topic"] = Cell(topicCol),
                    ["status"] = "planned",
                    ["created_by"] = userId,
                    ["created_at"] = Db.Now()
                });
                result.created++;
            }
            catch (Exception ex)
            {
                result.errors.Add($"Строка {line}: {ex.Message}");
                result.skipped++;
            }
        }
        return result;
    }

    private static string Norm(string value)
    {
        var s = (value ?? "").Trim().ToLowerInvariant().Replace('ё', 'е');
        return s.Replace(" ", "").Replace("\u00a0", "");
    }

    private static bool TryDate(string value, out DateTime date)
    {
        date = default;
        if (string.IsNullOrWhiteSpace(value)) return false;
        var formats = new[] { "dd.MM.yyyy", "d.M.yyyy", "yyyy-MM-dd", "dd/MM/yyyy", "d/M/yyyy", "dd.MM.yy", "yyyy.MM.dd" };
        if (DateTime.TryParseExact(value.Trim(), formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out date))
            return true;
        if (double.TryParse(value.Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out var serial) &&
            serial is > 20000 and < 80000)
        {
            date = DateTime.FromOADate(serial);
            return true;
        }
        return DateTime.TryParse(value, new CultureInfo("ru-RU"), DateTimeStyles.None, out date);
    }

    private static bool TryTime(string value, out TimeSpan time)
    {
        time = default;
        if (string.IsNullOrWhiteSpace(value)) return false;
        var formats = new[] { @"h\:mm", @"hh\:mm", @"h\:mm\:ss", @"hh\:mm\:ss" };
        if (TimeSpan.TryParseExact(value.Trim(), formats, CultureInfo.InvariantCulture, out time)) return true;
        if (double.TryParse(value.Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out var fraction) &&
            fraction is >= 0 and < 1)
        {
            time = TimeSpan.FromMinutes(Math.Round(fraction * 1440));
            return true;
        }
        return DateTime.TryParse(value, new CultureInfo("ru-RU"), DateTimeStyles.None, out var dt) &&
               (time = dt.TimeOfDay) >= TimeSpan.Zero;
    }

    private static List<List<string>> ReadCsv(Stream stream, out string error)
    {
        error = "";
        using var reader = new StreamReader(stream, Encoding.UTF8, true);
        var text = reader.ReadToEnd();
        if (text.Length == 0) { error = "Файл пуст"; return new(); }

        var delimiter = text.Count(ch => ch == ';') >= text.Count(ch => ch == ',') ? ';' : ',';
        var rows = new List<List<string>>();
        var field = new StringBuilder();
        var row = new List<string>();
        var quoted = false;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (quoted)
            {
                if (ch == '"' && i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
                else if (ch == '"') quoted = false;
                else field.Append(ch);
            }
            else if (ch == '"') quoted = true;
            else if (ch == delimiter) { row.Add(field.ToString()); field.Clear(); }
            else if (ch is '\r' or '\n')
            {
                if (ch == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                row.Add(field.ToString()); field.Clear();
                if (row.Any(v => v.Trim().Length > 0)) rows.Add(row);
                row = new List<string>();
            }
            else field.Append(ch);
        }
        row.Add(field.ToString());
        if (row.Any(v => v.Trim().Length > 0)) rows.Add(row);
        return rows;
    }

    private static List<List<string>> ReadXlsx(Stream stream, out string error)
    {
        error = "";
        try
        {
            using var zip = new ZipArchive(stream, ZipArchiveMode.Read, true);
            XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
            var shared = new List<string>();
            var sharedEntry = zip.GetEntry("xl/sharedStrings.xml");
            if (sharedEntry is not null)
            {
                using var s = sharedEntry.Open();
                var doc = XDocument.Load(s);
                foreach (var si in doc.Descendants(ns + "si"))
                    shared.Add(string.Concat(si.Descendants(ns + "t").Select(t => t.Value)));
            }

            var sheet = zip.Entries
                .Where(e => e.FullName.StartsWith("xl/worksheets/sheet", StringComparison.OrdinalIgnoreCase) &&
                            e.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                .OrderBy(e => e.FullName)
                .FirstOrDefault();
            if (sheet is null) { error = "В файле нет листов"; return new(); }

            using var stream2 = sheet.Open();
            var sheetDoc = XDocument.Load(stream2);
            var rows = new List<List<string>>();
            foreach (var row in sheetDoc.Descendants(ns + "row"))
            {
                var cells = new SortedDictionary<int, string>();
                foreach (var cell in row.Elements(ns + "c"))
                {
                    var reference = cell.Attribute("r")?.Value ?? "";
                    var col = ColumnIndex(reference);
                    var type = cell.Attribute("t")?.Value ?? "";
                    string value;
                    if (type == "s")
                    {
                        var raw = cell.Element(ns + "v")?.Value ?? "";
                        value = int.TryParse(raw, out var idx) && idx >= 0 && idx < shared.Count ? shared[idx] : raw;
                    }
                    else if (type == "inlineStr")
                        value = string.Concat(cell.Descendants(ns + "t").Select(t => t.Value));
                    else
                        value = cell.Element(ns + "v")?.Value ?? "";
                    cells[col] = value;
                }
                if (cells.Count == 0) continue;
                var list = new List<string>();
                var max = cells.Keys.Max();
                for (var i = 0; i <= max; i++) list.Add(cells.TryGetValue(i, out var v) ? v : "");
                rows.Add(list);
            }
            return rows;
        }
        catch (Exception ex)
        {
            error = "Не удалось прочитать Excel: " + ex.Message;
            return new();
        }
    }

    private static int ColumnIndex(string reference)
    {
        var index = 0;
        foreach (var ch in reference)
        {
            if (ch is >= 'A' and <= 'Z') index = index * 26 + (ch - 'A' + 1);
            else if (ch is >= 'a' and <= 'z') index = index * 26 + (ch - 'a' + 1);
            else break;
        }
        return Math.Max(0, index - 1);
    }
}
