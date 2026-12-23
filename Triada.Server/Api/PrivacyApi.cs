using System.Text;
using System.Text.Json;
using Triada.Auth;
using Triada.Data;

namespace Triada.Api;

/// <summary>
/// Приватность и 152-ФЗ: выгрузка персональных данных пользователя, обезличивание
/// по запросу (финансовые записи сохраняются) и ограничение срока хранения
/// скриншотов обращений об ошибках.
/// </summary>
public static class PrivacyApi
{
    public static void Map(WebApplication app)
    {
        app.MapGet("/api/admin/privacy", (HttpContext ctx, Db db) =>
        {
            ctx.Require("owner");
            using var c = db.Open();
            return Api.Ok(new
            {
                screenshot_days = Notify.Int(c, "privacy_screenshot_days", 180),
                screenshots = c.Long("SELECT COUNT(*) FROM bug_reports WHERE screenshot_file<>''"),
                reports = c.Long("SELECT COUNT(*) FROM bug_reports WHERE deleted_at=''")
            });
        });

        app.MapPost("/api/admin/privacy/cleanup", (HttpContext ctx, Db db) =>
        {
            var user = ctx.Require("owner");
            using var c = db.Open();
            var days = Notify.Int(c, "privacy_screenshot_days", 180);
            var removed = FeedbackApi.CleanupScreenshots(db, days);
            Audit.Write(c, user.RealId, "privacy_cleanup", "bug_report", null,
                $"удалено скриншотов: {removed}, срок хранения: {days} дн.");
            return Api.Ok(new { ok = true, removed, days });
        });

        // Выгрузка всех персональных данных пользователя в JSON.
        app.MapGet("/api/admin/users/{id:long}/personal-export", (HttpContext ctx, Db db, long id) =>
        {
            var user = ctx.RequireExport("owner", "admin");
            using var c = db.Open();
            var target = c.Row("SELECT id, role, full_name, login, phone, email, active, note, created_at, last_seen_at, last_ip FROM users WHERE id=@id",
                ("@id", id));
            if (target is null) return Api.Fail("Пользователь не найден", 404);
            var role = (string)target["role"]!;
            if (!AdminScope.CanAccessUser(user, c, id, role)) return Api.Fail("Пользователь недоступен", 403);

            var student = c.Row("SELECT * FROM students WHERE user_id=@id", ("@id", id));
            var trainer = c.Row("SELECT * FROM trainers WHERE user_id=@id", ("@id", id));
            var admin = c.Row("SELECT * FROM admins WHERE user_id=@id", ("@id", id));
            var children = c.Rows("""
                SELECT u.id, u.full_name, u.phone FROM parent_links pl JOIN users u ON u.id=pl.student_id
                WHERE pl.parent_id=@id
                """, ("@id", id));
            var parents = c.Rows("""
                SELECT u.id, u.full_name, u.phone, u.email FROM parent_links pl JOIN users u ON u.id=pl.parent_id
                WHERE pl.student_id=@id
                """, ("@id", id));
            var groups = c.Rows("""
                SELECT g.name, e.started_on, e.ended_on, e.active FROM enrollments e JOIN groups g ON g.id=e.group_id
                WHERE e.student_id=@id ORDER BY e.started_on
                """, ("@id", id));
            var subscriptions = c.Rows("""
                SELECT s.id, t.name AS tariff_name, s.starts_on, s.ends_on, s.lessons_total, s.lessons_left,
                       s.price, s.amount_paid, s.status
                FROM subscriptions s LEFT JOIN tariffs t ON t.id=s.tariff_id
                WHERE s.student_id=@id ORDER BY s.starts_on
                """, ("@id", id));
            var payments = c.Rows("""
                SELECT amount, method, paid_on, purpose, comment FROM payments
                WHERE student_id=@id ORDER BY paid_on
                """, ("@id", id));
            var attendance = c.Rows("""
                SELECT l.starts_at, g.name AS group_name, a.status, a.comment
                FROM attendance a JOIN lessons l ON l.id=a.lesson_id
                LEFT JOIN groups g ON g.id=l.group_id
                WHERE a.student_id=@id ORDER BY l.starts_at
                """, ("@id", id));
            var invoices = c.Rows("SELECT title, amount, due_on, status FROM invoices WHERE student_id=@id ORDER BY due_on",
                ("@id", id));
            var feedback = c.Rows("SELECT page, message, reply, created_at, deleted_at FROM bug_reports WHERE user_id=@id",
                ("@id", id));

            var payload = new
            {
                exported_at = Db.Now(),
                format = "Triada · персональные данные пользователя",
                user = target,
                student,
                trainer,
                admin,
                children,
                parents,
                groups,
                subscriptions,
                payments,
                attendance,
                invoices,
                feedback
            };
            var options = new JsonSerializerOptions(Api.Json) { WriteIndented = true };
            var json = JsonSerializer.Serialize(payload, options);
            var name = $"triada-personal-{(string)target["login"]!}-{DateTime.Now:yyyy-MM-dd}.json";
            Audit.Write(c, user.RealId, "personal_export", "user", id, name);
            return Results.File(Encoding.UTF8.GetBytes(json), "application/json; charset=utf-8", name);
        });

        // Обезличивание: персональные данные стираются, история платежей и занятий остаётся.
        app.MapPost("/api/admin/users/{id:long}/anonymize", async (HttpContext ctx, Db db, long id) =>
        {
            var owner = ctx.Require("owner");
            var body = await Api.Body(ctx);
            if (!body.Bool("confirm")) return Api.Fail("Подтвердите обезличивание");
            if (id == owner.RealId) return Api.Fail("Нельзя обезличить самого себя");
            using var c = db.Open();
            var row = c.Row("SELECT role, full_name FROM users WHERE id=@id", ("@id", id));
            if (row is null) return Api.Fail("Пользователь не найден", 404);
            var role = (string)row["role"]!;
            if (role == "owner") return Api.Fail("Нельзя обезличить владельца школы", 403);

            var oldName = (string)row["full_name"]!;
            var screenshots = c.Rows("SELECT screenshot_file FROM bug_reports WHERE user_id=@id AND screenshot_file<>''", ("@id", id))
                .Select(r => (string?)r["screenshot_file"] ?? "").Where(f => f.Length > 0).ToList();
            var (hash, salt) = AuthService.HashPassword(Convert.ToHexString(Guid.NewGuid().ToByteArray()));
            var login = $"deleted-{id}";
            using (var tx = c.BeginTransaction())
            {
                c.Exec("""
                    UPDATE users
                    SET full_name=@name, login=@login, phone='', email='', note='',
                        password_hash=@h, password_salt=@s, active=0, must_change_password=1
                    WHERE id=@id
                    """, ("@name", $"Удалённый пользователь #{id}"), ("@login", login),
                    ("@h", hash), ("@s", salt), ("@id", id));
                c.Exec("DELETE FROM sessions WHERE user_id=@id", ("@id", id));
                c.Exec("""
                    UPDATE students SET birth_date='', address='', source='', medical_note='', trial_date=''
                    WHERE user_id=@id
                    """, ("@id", id));
                c.Exec("UPDATE trainers SET bio='' WHERE user_id=@id", ("@id", id));
                c.Exec("DELETE FROM parent_links WHERE parent_id=@id OR student_id=@id", ("@id", id));
                // тексты уведомлений могут содержать имя и детали — удаляем личные уведомления
                c.Exec("DELETE FROM notifications WHERE user_id=@id", ("@id", id));
                c.Exec("DELETE FROM bug_reports WHERE user_id=@id", ("@id", id));
                tx.Commit();
            }
            var feedbackDir = Path.Combine(Path.GetDirectoryName(db.FilePath) ?? ".", "feedback");
            foreach (var file in screenshots)
            {
                try
                {
                    var path = Path.Combine(feedbackDir, Path.GetFileName(file));
                    if (File.Exists(path)) File.Delete(path);
                }
                catch { /* файл мог быть уже удалён */ }
            }
            StudentMediaApi.DeleteAllForStudent(c, db, id);
            Audit.Write(c, owner.RealId, "user_anonymize", "user", id,
                $"было: {AuthService.Cut(oldName, 80)}");
            return Api.Ok(new { ok = true, login, message = "Персональные данные удалены, история платежей и посещений сохранена" });
        });
    }
}
