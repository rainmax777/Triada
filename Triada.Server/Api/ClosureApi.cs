using System.Text;
using Microsoft.Data.Sqlite;
using Triada.Data;

namespace Triada.Api;

/// <summary>Форс-мажор по площадке: пауза занятий, блокировка расписания и пересчёт абонементов при возобновлении.</summary>
public static class ClosureApi
{
    public static void Map(WebApplication app)
    {
        app.MapGet("/api/admin/closures", (HttpContext ctx, Db db) =>
        {
            ctx.Require("owner");
            using var c = db.Open();
            return Api.Ok(c.Rows("""
                SELECT sc.*, loc.name AS location_name, u.full_name AS created_by_name
                FROM school_closures sc
                LEFT JOIN locations loc ON loc.id=sc.location_id
                LEFT JOIN users u ON u.id=sc.created_by
                ORDER BY sc.id DESC LIMIT 100
                """));
        });

        app.MapGet("/api/admin/closures/export", (HttpContext ctx, Db db) =>
        {
            ctx.RequireExport("owner");
            using var c = db.Open();
            var rows = c.Rows("""
                SELECT sc.*, loc.name AS location_name, u.full_name AS created_by_name
                FROM school_closures sc
                LEFT JOIN locations loc ON loc.id=sc.location_id
                LEFT JOIN users u ON u.id=sc.created_by
                ORDER BY sc.id DESC
                """);
            var sb = new StringBuilder();
            sb.AppendLine("Площадка;Начало;Окончание;Причина;Статус;Дней;Отменено занятий;Абонементов;Создано;Дата возобновления");
            foreach (var r in rows)
            {
                sb.AppendLine(string.Join(";", new object?[]
                {
                    (string?)r["location_name"] ?? "Вся школа",
                    r["starts_on"], r["ends_on"], r["reason"],
                    (string?)r["status"] == "active" ? "Приостановлено" : "Возобновлено",
                    r["days_shifted"], r["lessons_cancelled"], r["subscriptions_extended"],
                    r["created_at"], r["resumed_at"]
                }.Select(Csv)));
            }
            var bytes = Encoding.UTF8.GetBytes("\uFEFF" + sb);
            return Results.File(bytes, "text/csv; charset=utf-8",
                $"triada-force-majeure-{DateTime.Now:yyyy-MM-dd}.csv");
        });

        app.MapPost("/api/admin/closures", async (HttpContext ctx, Db db) =>
        {
            var owner = ctx.Require("owner");
            var body = await Api.Body(ctx);
            var reason = body.Str("reason").Trim();
            if (reason.Length == 0) return Api.Fail("Укажите причину приостановки");
            if (reason.Length > 500) return Api.Fail("Причина слишком длинная (максимум 500 символов)");
            var locationId = body.LngOrNull("location_id");
            if (locationId is null) return Api.Fail("Выберите площадку");

            var now = Db.Now();
            var today = Db.Today();
            using var c = db.Open();
            var location = c.Row("SELECT id, name FROM locations WHERE id=@id AND active=1",
                ("@id", locationId.Value));
            if (location is null) return Api.Fail("Площадка не найдена", 404);
            var locationName = (string?)location["name"] ?? "";

            if (c.Long("""
                    SELECT COUNT(*) FROM school_closures
                    WHERE status='active' AND (location_id=@loc OR location_id IS NULL)
                    """, ("@loc", locationId.Value)) > 0)
                return Api.Fail("На этой площадке занятия уже приостановлены. Сначала возобновите их.");

            using var tx = c.BeginTransaction();
            var id = c.Insert("school_closures", new Dictionary<string, object?>
            {
                ["starts_on"] = today,
                ["location_id"] = locationId.Value,
                ["paused_at"] = now,
                ["ends_on"] = "",
                ["reason"] = reason,
                ["status"] = "active",
                ["days_shifted"] = 0,
                ["lessons_cancelled"] = 0,
                ["subscriptions_extended"] = 0,
                ["created_by"] = owner.Id,
                ["created_at"] = now
            });

            var cancelled = c.Exec("""
                UPDATE lessons
                SET status='cancelled',
                    cancelled_by_closure=@id,
                    closure_previous_notice=notice,
                    notice=CASE WHEN notice='' THEN @notice ELSE notice || char(10) || @notice END,
                    updated_at=@now
                WHERE status='planned' AND datetime(starts_at) >= datetime(@now)
                  AND (
                    location_id=@loc
                    OR (location_id IS NULL AND group_id IN (SELECT id FROM groups WHERE location_id=@loc))
                  )
                """,
                ("@id", id), ("@notice", $"Форс-мажор: {reason}. Занятие отменено."),
                ("@now", now), ("@loc", locationId.Value));

            // Продлеваем только абонементы учеников этой площадки: их основная площадка
            // или хотя бы одна активная группа привязаны к закрытой площадке.
            c.Exec("""
                INSERT OR IGNORE INTO closure_subscriptions(closure_id, subscription_id)
                SELECT @id, sub.id
                FROM subscriptions sub
                WHERE sub.status IN ('active','frozen') AND sub.ends_on <> '' AND sub.ends_on >= @today
                  AND (
                    EXISTS (SELECT 1 FROM students st
                            WHERE st.user_id=sub.student_id AND st.location_id=@loc)
                    OR EXISTS (SELECT 1 FROM enrollments e JOIN groups g ON g.id=e.group_id
                               WHERE e.student_id=sub.student_id AND e.active=1 AND g.location_id=@loc)
                  )
                """, ("@id", id), ("@today", today), ("@loc", locationId.Value));
            var subscriptions = c.Long("SELECT COUNT(*) FROM closure_subscriptions WHERE closure_id=@id", ("@id", id));

            var announcementId = c.Insert("announcements", new Dictionary<string, object?>
            {
                ["title"] = $"Занятия приостановлены на площадке «{locationName}» с {DateTime.Today:dd.MM.yyyy}",
                ["body"] = "Уважаемые ученики, родители и преподаватели!\n\n" +
                           $"Занятия на площадке «{locationName}» приостановлены с {DateTime.Today:dd.MM.yyyy}.\n\n" +
                           $"Причина: {reason}\n\n" +
                           $"Отменено будущих занятий на этой площадке: {cancelled}. " +
                           $"Сроки абонементов учеников этой площадки будут пересчитаны после возобновления занятий. " +
                           $"О дате возобновления сообщим дополнительно.",
                ["audience"] = "all",
                ["pinned"] = 1,
                ["created_by"] = owner.Id,
                ["created_at"] = now
            });
            c.Update("school_closures", id, new Dictionary<string, object?>
            {
                ["lessons_cancelled"] = cancelled,
                ["announcement_id"] = announcementId
            });
            // ученикам и родителям площадки — сразу, а не только когда откроют объявления
            Notify.LocationFamily(c, "lessons", locationId.Value, "alert",
                $"Занятия приостановлены: «{locationName}»",
                $"С {DateTime.Today:dd.MM.yyyy} занятия приостановлены. Причина: {reason}. " +
                $"Отменено занятий: {cancelled}. Сроки абонементов пересчитаем после возобновления.",
                $"closure-start:{id}");
            tx.Commit();

            Audit.Write(c, owner.Id, "closure_start", "school_closure", id,
                $"{locationName}: {today}: lessons={cancelled}, subscriptions={subscriptions}");
            return Api.Ok(new
            {
                id,
                location_id = locationId,
                location_name = locationName,
                lessons_cancelled = cancelled,
                subscriptions_waiting = subscriptions
            });
        });

        app.MapPost("/api/admin/closures/{id:long}/resume", (HttpContext ctx, Db db, long id) =>
        {
            var owner = ctx.Require("owner");
            using var c = db.Open();
            using var tx = c.BeginTransaction();
            var result = ResumeCore(c, id, owner.Id);
            if (!result.ok) return Api.Fail(result.error, result.status);
            tx.Commit();
            return Api.Ok(new
            {
                ok = true,
                days_shifted = result.days,
                lessons_cancelled = result.lessons,
                subscriptions_extended = result.subscriptions
            });
        });

        app.MapDelete("/api/admin/closures/history", (HttpContext ctx, Db db) =>
        {
            var owner = ctx.Require("owner");
            using var c = db.Open();
            var completed = c.Long("SELECT COUNT(*) FROM school_closures WHERE status <> 'active'");
            if (completed == 0) return Api.Ok(new { deleted = 0 });

            using var tx = c.BeginTransaction();
            // У завершённых записей больше нет сценария возобновления; ссылки в занятиях
            // очищаем, чтобы история не оставляла висячих идентификаторов.
            c.Exec("""
                UPDATE lessons
                SET cancelled_by_closure=NULL, closure_previous_notice=''
                WHERE cancelled_by_closure IN (SELECT id FROM school_closures WHERE status <> 'active')
                """);
            var deleted = c.Exec("DELETE FROM school_closures WHERE status <> 'active'");
            tx.Commit();
            Audit.Write(c, owner.Id, "closure_history_clear", "school_closure", null, $"deleted={deleted}");
            return Api.Ok(new { deleted });
        });
    }

    private static (bool ok, string error, int status, int days, int lessons, int subscriptions) ResumeCore(
        SqliteConnection c, long id, long actorId)
    {
        var closure = c.Row("""
            SELECT sc.*, loc.name AS location_name
            FROM school_closures sc LEFT JOIN locations loc ON loc.id=sc.location_id
            WHERE sc.id=@id
            """, ("@id", id));
        if (closure is null) return (false, "Приостановка не найдена", 404, 0, 0, 0);
        if ((string?)closure["status"] != "active") return (false, "Занятия уже возобновлены", 400, 0, 0, 0);

        var now = Db.Now();
        var today = Db.Today();
        var pausedAt = DateTime.TryParse((string?)closure["paused_at"], out var p)
            ? p
            : DateTime.TryParse((string?)closure["created_at"], out var created) ? created : DateTime.Today;
        var days = Math.Max(1, (DateTime.Today - pausedAt.Date).Days);
        var locationName = (string?)closure["location_name"];
        var place = locationName is null ? "в школе" : $"на площадке «{locationName}»";

        // Сначала считаем, сколько занятий уже прошло во время паузы: они останутся отменёнными.
        var remaining = (int)c.Long("""
            SELECT COUNT(*) FROM lessons
            WHERE cancelled_by_closure=@id AND status='cancelled' AND datetime(starts_at) < datetime(@now)
            """, ("@id", id), ("@now", now));

        c.Exec("""
            UPDATE lessons
            SET status = CASE WHEN datetime(starts_at) < datetime(@now) THEN 'cancelled' ELSE 'planned' END,
                notice = CASE WHEN datetime(starts_at) < datetime(@now) THEN notice ELSE '' END,
                cancelled_by_closure=NULL,
                closure_previous_notice='',
                updated_at=@now
            WHERE cancelled_by_closure=@id
            """, ("@id", id), ("@now", now));

        var shift = $"+{days} days";
        var extended = c.Exec("""
            UPDATE subscriptions
            SET starts_on = CASE
                    WHEN starts_on <> '' AND starts_on >= @start AND starts_on <= @today
                        THEN date(starts_on, @shift)
                    ELSE starts_on END,
                ends_on = date(ends_on, @shift),
                frozen_from = CASE WHEN frozen_from <> '' THEN date(frozen_from, @shift) ELSE '' END,
                frozen_until = CASE WHEN frozen_until <> '' THEN date(frozen_until, @shift) ELSE '' END
            WHERE id IN (SELECT subscription_id FROM closure_subscriptions WHERE closure_id=@id)
              AND ends_on <> ''
            """, ("@id", id), ("@start", (string?)closure["starts_on"] ?? today),
            ("@today", today), ("@shift", shift));

        var reason = (string?)closure["reason"] ?? "";
        var announcementId = c.Insert("announcements", new Dictionary<string, object?>
        {
            ["title"] = $"Занятия возобновлены {place} с {DateTime.Today:dd.MM.yyyy}",
            ["body"] = $"Занятия {place} возобновлены с {DateTime.Today:dd.MM.yyyy}.\n\n" +
                       $"Причина приостановки: {reason}\n\n" +
                       $"Сроки абонементов продлены на {days} дн. " +
                       $"Прошедшие во время паузы занятия остались отменёнными, будущие занятия снова открыты по расписанию.",
            ["audience"] = "all",
            ["pinned"] = 1,
            ["created_by"] = actorId > 0 ? actorId : null,
            ["created_at"] = now
        });

        if (closure["announcement_id"] is not null)
            c.Exec("UPDATE announcements SET pinned=0 WHERE id=@id", ("@id", closure["announcement_id"]));
        c.Update("school_closures", id, new Dictionary<string, object?>
        {
            ["status"] = "resumed",
            ["ends_on"] = today,
            ["resumed_at"] = now,
            ["days_shifted"] = days,
            ["lessons_cancelled"] = remaining,
            ["subscriptions_extended"] = extended,
            ["resume_announcement_id"] = announcementId
        });

        Audit.Write(c, actorId, "closure_resume", "school_closure", id,
            $"{closure["starts_on"]}—{today}: days={days}, remaining={remaining}, subs={extended}");
        return (true, "", 200, days, remaining, extended);
    }

    private static string Csv(object? value)
    {
        var text = Convert.ToString(value) ?? "";
        return "\"" + text.Replace("\"", "\"\"") + "\"";
    }

    /// <summary>Активная пауза для конкретной площадки. Пауза без площадки — общая.</summary>
    public static bool IsClosed(SqliteConnection c, string date, long? locationId) =>
        c.Long("""
            SELECT COUNT(*) FROM school_closures
            WHERE status='active' AND starts_on<=@d
              AND (location_id IS NULL OR location_id=@loc)
            """, ("@d", date), ("@loc", locationId ?? 0)) > 0;

    /// <summary>Площадка занятия: явная у занятия, иначе площадка его группы.</summary>
    public static long? ResolveLessonLocation(SqliteConnection c, long? locationId, long? groupId)
    {
        if (locationId is long explicitLocation) return explicitLocation;
        if (groupId is not long group) return null;
        var row = c.Row("SELECT location_id FROM groups WHERE id=@id", ("@id", group));
        return row?["location_id"] is null ? null : Convert.ToInt64(row["location_id"]);
    }
}
