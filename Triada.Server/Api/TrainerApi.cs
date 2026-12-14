using Triada.Data;

namespace Triada.Api;

public static class TrainerApi
{
    public static void Map(WebApplication app)
    {
        app.MapGet("/api/trainer/lessons", (HttpContext ctx, Db db) =>
        {
            var user = ctx.Require("trainer", "owner", "admin");
            var from = ctx.Request.Query["from"].ToString();
            var to = ctx.Request.Query["to"].ToString();
            if (from.Length == 0) from = DateTime.Today.AddMonths(-2).ToString("yyyy-MM-dd");
            if (to.Length == 0) to = DateTime.Today.AddMonths(1).ToString("yyyy-MM-dd");

            using var c = db.Open();
            long? trainerFilter;
            if ((user.IsOwner || user.IsAdmin) && long.TryParse(ctx.Request.Query["trainerId"], out var tid))
                trainerFilter = tid;
            else if (user.IsOwner || user.IsAdmin)
                trainerFilter = null; // владелец и администратор видят занятия всей школы
            else
                trainerFilter = user.Id;
            var trainerWhere = trainerFilter is null
                ? "1=1"
                : "(l.trainer_id=@t OR instr(',' || l.trainer_ids || ',', ',' || @t || ',') > 0)";
            var rows = c.Rows($"""
                SELECT l.*, g.name AS group_name, d.name AS direction_name, d.color AS direction_color,
                       COALESCE(NULLIF((SELECT GROUP_CONCAT(tu.full_name, ', ')
                           FROM users tu WHERE instr(',' || l.trainer_ids || ',', ',' || tu.id || ',') > 0), ''),
                           (SELECT full_name FROM users WHERE id=l.trainer_id)) AS trainer_names,
                       loc.name AS location_name, loc.address AS location_address,
                       (SELECT COUNT(*) FROM enrollments e WHERE e.group_id=l.group_id AND e.active=1) AS students_count,
                       (SELECT COUNT(*) FROM attendance a WHERE a.lesson_id=l.id AND a.status IN ('present','late')) AS attended_count,
                       (SELECT COUNT(*) FROM attendance a WHERE a.lesson_id=l.id AND a.status='absent') AS absent_count,
                       (SELECT COUNT(*) FROM attendance a WHERE a.lesson_id=l.id) AS marked_count,
                       (SELECT COUNT(*) FROM lesson_rsvp r WHERE r.lesson_id=l.id AND r.status IN ('will','late')) AS rsvp_count,
                       (SELECT COUNT(*) FROM lesson_rsvp r WHERE r.lesson_id=l.id AND r.status='will') AS rsvp_will,
                       (SELECT COUNT(*) FROM lesson_rsvp r WHERE r.lesson_id=l.id AND r.status='late') AS rsvp_late,
                       (SELECT COUNT(*) FROM lesson_rsvp r WHERE r.lesson_id=l.id AND r.status='no') AS rsvp_no,
                       (SELECT COUNT(*) FROM lesson_rsvp r WHERE r.lesson_id=l.id AND r.status='sick') AS rsvp_sick,
                       (SELECT COUNT(*) FROM attendance_confirm cc
                          JOIN attendance a2 ON a2.lesson_id=cc.lesson_id AND a2.student_id=cc.student_id
                        WHERE cc.lesson_id=l.id AND cc.status='no' AND a2.status IN ('present','late')) AS confirm_mismatch
                FROM lessons l LEFT JOIN groups g ON g.id=l.group_id
                LEFT JOIN directions d ON d.id=g.direction_id
                LEFT JOIN locations loc ON loc.id=l.location_id
                WHERE {trainerWhere}
                  AND substr(l.starts_at,1,10) >= @f AND substr(l.starts_at,1,10) <= @to
                ORDER BY l.starts_at
                """, trainerFilter is null
                    ? new[] { ("@f", (object?)from), ("@to", (object?)to) }
                    : new[] { ("@t", (object?)trainerFilter), ("@f", (object?)from), ("@to", (object?)to) });
            return Api.Ok(rows);
        });

        app.MapGet("/api/trainer/lessons/{id:long}", (HttpContext ctx, Db db, long id) =>
        {
            var user = ctx.Require("trainer", "owner", "admin");
            using var c = db.Open();
            AttendanceService.EnsureLessonOwned(c, id, user.Id, user.IsOwner || user.IsAdmin);
            var lesson = c.Row("""
                SELECT l.*, g.name AS group_name, g.capacity, d.name AS direction_name, d.color AS direction_color,
                       COALESCE(NULLIF((SELECT GROUP_CONCAT(tu.full_name, ', ')
                           FROM users tu WHERE instr(',' || l.trainer_ids || ',', ',' || tu.id || ',') > 0), ''),
                           (SELECT full_name FROM users WHERE id=l.trainer_id)) AS trainer_names,
                       loc.name AS location_name, loc.address AS location_address,
                       (SELECT COUNT(*) FROM lesson_rsvp r WHERE r.lesson_id=l.id AND r.status IN ('will','late')) AS rsvp_count,
                       (SELECT COUNT(*) FROM lesson_rsvp r WHERE r.lesson_id=l.id AND r.status='will') AS rsvp_will,
                       (SELECT COUNT(*) FROM lesson_rsvp r WHERE r.lesson_id=l.id AND r.status='late') AS rsvp_late,
                       (SELECT COUNT(*) FROM lesson_rsvp r WHERE r.lesson_id=l.id AND r.status='no') AS rsvp_no,
                       (SELECT COUNT(*) FROM lesson_rsvp r WHERE r.lesson_id=l.id AND r.status='sick') AS rsvp_sick
                FROM lessons l LEFT JOIN groups g ON g.id=l.group_id
                LEFT JOIN directions d ON d.id=g.direction_id
                LEFT JOIN locations loc ON loc.id=l.location_id
                WHERE l.id=@id
                """, ("@id", id));
            if (lesson is null) return Api.Fail("Занятие не найдено", 404);

            var students = c.Rows("""
                SELECT u.id, u.full_name, u.phone, a.status AS attendance, a.comment AS attendance_comment,
                       r.status AS rsvp_status, r.comment AS rsvp_comment,
                       cc.status AS confirm_status, cc.comment AS confirm_comment,
                       (SELECT s.id FROM subscriptions s WHERE s.student_id=u.id AND s.status IN ('active','frozen')
                          ORDER BY s.ends_on DESC LIMIT 1) AS subscription_id,
                       (SELECT s.ends_on FROM subscriptions s WHERE s.student_id=u.id AND s.status IN ('active','frozen')
                          ORDER BY s.ends_on DESC LIMIT 1) AS sub_ends_on,
                       (SELECT s.lessons_left FROM subscriptions s WHERE s.student_id=u.id AND s.status IN ('active','frozen')
                          ORDER BY s.ends_on DESC LIMIT 1) AS lessons_left,
                       (SELECT s.lessons_total FROM subscriptions s WHERE s.student_id=u.id AND s.status IN ('active','frozen')
                          ORDER BY s.ends_on DESC LIMIT 1) AS lessons_total,
                       (SELECT COALESCE(SUM(MAX(s.price - s.amount_paid,0)),0) FROM subscriptions s
                          WHERE s.student_id=u.id AND s.status IN ('active','frozen')) AS debt,
                       (SELECT GROUP_CONCAT(u2.full_name || ' · ' || u2.phone, '; ')
                          FROM parent_links pl JOIN users u2 ON u2.id=pl.parent_id WHERE pl.student_id=u.id) AS parents
                FROM enrollments e JOIN users u ON u.id=e.student_id
                LEFT JOIN attendance a ON a.lesson_id=@id AND a.student_id=u.id
                LEFT JOIN lesson_rsvp r ON r.lesson_id=@id AND r.student_id=u.id
                LEFT JOIN attendance_confirm cc ON cc.lesson_id=@id AND cc.student_id=u.id
                WHERE e.group_id=@g AND e.active=1
                UNION
                SELECT u.id, u.full_name, u.phone, a.status, a.comment, NULL, NULL, NULL, NULL,
                       a.subscription_id, NULL, NULL, NULL, 0, NULL
                FROM attendance a JOIN users u ON u.id=a.student_id
                WHERE a.lesson_id=@id AND u.id NOT IN (
                    SELECT student_id FROM enrollments WHERE group_id=@g AND active=1)
                """, ("@id", id), ("@g", lesson["group_id"] ?? 0));
            Api.MaskFor(user, students);
            return Api.Ok(new { lesson, students });
        });

        app.MapPost("/api/trainer/lessons/{id:long}/attendance", async (HttpContext ctx, Db db, long id) =>
        {
            var user = ctx.Require("trainer", "owner", "admin");
            var body = await Api.Body(ctx);
            using var c = db.Open();
            AttendanceService.EnsureLessonOwned(c, id, user.Id, user.IsOwner || user.IsAdmin);

            if (!body.TryGetValue("marks", out var marksEl) || marksEl.ValueKind != System.Text.Json.JsonValueKind.Array)
                return Api.Fail("Нужен список отметок");

            var results = new List<Dictionary<string, object?>>();
            using var tx = c.BeginTransaction();
            foreach (var m in marksEl.EnumerateArray())
            {
                if (m.ValueKind != System.Text.Json.JsonValueKind.Object) continue;
                var studentId = Api.AsId(m.TryGetProperty("student_id", out var sid) ? sid : default);
                if (studentId is null) continue;
                var status = m.TryGetProperty("status", out var st) && st.ValueKind == System.Text.Json.JsonValueKind.String
                    ? st.GetString()! : "present";
                var comment = m.TryGetProperty("comment", out var cm) && cm.ValueKind == System.Text.Json.JsonValueKind.String
                    ? cm.GetString()! : "";
                results.Add(AttendanceService.Mark(c, id, studentId.Value, status, user.Id));
                c.Exec("UPDATE attendance SET comment=@c WHERE lesson_id=@l AND student_id=@s",
                    ("@c", comment), ("@l", id), ("@s", studentId.Value));
            }
            tx.Commit();
            Audit.Write(c, user.Id, "attendance", "lesson", id, $"Отмечено: {results.Count}");
            return Api.Ok(new
            {
                results,
                unpaid = results.Count(r => Convert.ToInt64(r["unpaid_warning"]) == 1),
                unpaid_amount = Math.Round(results.Sum(r => Convert.ToDouble(r.GetValueOrDefault("unpaid_amount") ?? 0d)), 2)
            });
        });

        app.MapPut("/api/trainer/lessons/{id:long}", async (HttpContext ctx, Db db, long id) =>
        {
            var user = ctx.Require("trainer", "owner", "admin");
            var body = await Api.Body(ctx);
            using var c = db.Open();
            AttendanceService.EnsureLessonOwned(c, id, user.Id, user.IsOwner || user.IsAdmin);
            var sets = new Dictionary<string, object?>();
            if (body.ContainsKey("topic")) sets["topic"] = body.Str("topic");
            if (body.ContainsKey("note")) sets["note"] = body.Str("note");
            if (body.ContainsKey("status"))
            {
                var status = body.Str("status");
                if (status is not ("planned" or "done" or "cancelled")) return Api.Fail("Неверный статус занятия");
                sets["status"] = status;
            }
            if (sets.Count == 0) return Api.Ok(new { ok = true });
            var wasCancelled = Convert.ToString(c.Scalar("SELECT status FROM lessons WHERE id=@id", ("@id", id))) == "cancelled";
            c.Update("lessons", id, sets);
            Audit.Write(c, user.Id, "lesson_update", "lesson", id, string.Join(",", sets.Keys));
            if (!wasCancelled && Convert.ToString(sets.GetValueOrDefault("status")) == "cancelled")
                Notify.LessonCancelled(c, id);
            return Api.Ok(new { ok = true });
        });

        app.MapGet("/api/trainer/students", (HttpContext ctx, Db db) =>
        {
            var user = ctx.Require("trainer", "owner", "admin");
            using var c = db.Open();
            long trainerId;
            if ((user.IsOwner || user.IsAdmin) && long.TryParse(ctx.Request.Query["trainerId"], out var tid))
                trainerId = tid;
            else
                trainerId = user.Id;
            var rows = c.Rows("""
                SELECT u.id, u.full_name, u.phone, u.active,
                       GROUP_CONCAT(DISTINCT g.name) AS groups,
                       GROUP_CONCAT(DISTINCT d.name) AS directions,
                       (SELECT COUNT(*) FROM attendance a JOIN lessons l ON l.id=a.lesson_id
                          WHERE a.student_id=u.id AND (l.trainer_id=@t OR instr(',' || l.trainer_ids || ',', ',' || @t || ',') > 0)
                            AND a.status IN ('present','late')) AS visits,
                       (SELECT MAX(l.starts_at) FROM attendance a JOIN lessons l ON l.id=a.lesson_id
                          WHERE a.student_id=u.id AND (l.trainer_id=@t OR instr(',' || l.trainer_ids || ',', ',' || @t || ',') > 0)
                            AND a.status IN ('present','late')) AS last_visit,
                       (SELECT GROUP_CONCAT(u2.full_name || ' · ' || u2.phone, '; ')
                          FROM parent_links pl JOIN users u2 ON u2.id=pl.parent_id WHERE pl.student_id=u.id) AS parents
                FROM users u
                JOIN enrollments e ON e.student_id=u.id AND e.active=1
                JOIN groups g ON g.id=e.group_id AND (g.trainer_id=@t OR instr(',' || g.trainer_ids || ',', ',' || @t || ',') > 0)
                LEFT JOIN directions d ON d.id=g.direction_id
                GROUP BY u.id ORDER BY u.full_name COLLATE ru
                """, ("@t", trainerId));
            Api.MaskFor(user, rows);
            return Api.Ok(rows);
        });

        app.MapGet("/api/trainer/groups", (HttpContext ctx, Db db) =>
        {
            var user = ctx.Require("trainer", "owner", "admin");
            using var c = db.Open();
            long trainerId;
            if ((user.IsOwner || user.IsAdmin) && long.TryParse(ctx.Request.Query["trainerId"], out var tid))
                trainerId = tid;
            else
                trainerId = user.Id;
            return Api.Ok(c.Rows("""
                SELECT g.*, d.name AS direction_name, d.color AS direction_color, l.name AS location_name,
                       (SELECT COUNT(*) FROM enrollments e WHERE e.group_id=g.id AND e.active=1) AS students_count
                FROM groups g LEFT JOIN directions d ON d.id=g.direction_id LEFT JOIN locations l ON l.id=g.location_id
                WHERE (g.trainer_id=@t OR instr(',' || g.trainer_ids || ',', ',' || @t || ',') > 0) AND g.active=1 ORDER BY g.name COLLATE ru
                """, ("@t", trainerId)));
        });

        app.MapGet("/api/trainer/salary", (HttpContext ctx, Db db) =>
        {
            var user = ctx.Require("trainer", "owner", "admin");
            var month = ctx.Request.Query["month"].ToString();
            if (month.Length == 0) month = DateTime.Now.ToString("yyyy-MM");
            using var c = db.Open();
            long trainerId;
            if ((user.IsOwner || user.IsAdmin) && long.TryParse(ctx.Request.Query["trainerId"], out var tid))
                trainerId = tid;
            else
                trainerId = user.Id;
            return Api.Ok(Salary.ForTrainer(c, trainerId, month));
        });
    }
}
