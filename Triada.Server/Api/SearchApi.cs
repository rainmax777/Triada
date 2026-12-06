using Microsoft.Data.Sqlite;
using Triada.Auth;
using Triada.Data;

namespace Triada.Api;

/// <summary>
/// Быстрый поиск по школе и карточка ученика для быстрых действий.
/// Сотрудник ищет учеников, родителей и преподавателей; преподаватель —
/// только своих учеников. Результаты ограничены видимой ему областью.
/// </summary>
public static class SearchApi
{
    public static void Map(WebApplication app)
    {
        app.MapGet("/api/search", (HttpContext ctx, Db db) =>
        {
            var user = ctx.Require();
            if (!user.IsDeveloper && !user.IsOwner && !user.IsAdmin && !user.IsTrainer)
                return Api.Fail("Поиск доступен сотрудникам школы", 403);
            var q = ctx.Request.Query["q"].ToString().Trim();
            if (q.Length < 2) return Api.Ok(new { students = Array.Empty<object>(), parents = Array.Empty<object>(), trainers = Array.Empty<object>() });
            if (q.Length > 80) q = q[..80];

            using var c = db.Open();
            var like = "%" + q + "%";
            // разработчик ищет кабинет по ФИО и логину: телефон — персональные данные
            var phoneMatch = user.IsDeveloper ? "" : " OR u.phone LIKE @like";

            var studentArgs = new List<(string Name, object? Value)> { ("@like", like) };
            var studentWhere = "";
            if (user.IsAdmin) studentWhere += AdminScope.StudentFilter(user, c, "u.id", "srch", studentArgs);
            else if (user.IsTrainer) studentWhere += TrainerStudentScope(user.Id);

            var students = c.Rows($"""
                SELECT u.id, u.full_name, u.phone, u.login, s.status AS student_status,
                       l.name AS location_name,
                       (SELECT GROUP_CONCAT(g.name, ' · ') FROM enrollments e JOIN groups g ON g.id=e.group_id
                         WHERE e.student_id=u.id AND e.active=1) AS groups,
                       (SELECT COALESCE(SUM(MAX(s2.price - s2.amount_paid, 0)), 0) FROM subscriptions s2
                         WHERE s2.student_id=u.id AND s2.status IN ('active','frozen','finished')) AS debt
                FROM users u
                JOIN students s ON s.user_id=u.id
                LEFT JOIN locations l ON l.id=s.location_id
                WHERE u.active=1 AND (u.full_name LIKE @like OR u.login LIKE @like{phoneMatch})
                {studentWhere}
                ORDER BY u.full_name COLLATE ru LIMIT 8
                """, studentArgs.ToArray());

            object[] parents = [];
            object[] trainers = [];
            if (!user.IsTrainer)
            {
                var parentArgs = new List<(string Name, object? Value)> { ("@like", like) };
                var parentWhere = user.IsAdmin ? AdminScope.ParentFilter(user, c, "u.id", "srchp", parentArgs) : "";
                parents = c.Rows($"""
                    SELECT u.id, u.full_name, u.phone, u.email,
                           (SELECT GROUP_CONCAT(c.full_name, ' · ') FROM parent_links pl JOIN users c ON c.id=pl.student_id
                             WHERE pl.parent_id=u.id) AS children
                    FROM users u
                    WHERE u.active=1 AND u.role='parent'
                      AND (u.full_name LIKE @like OR u.login LIKE @like{phoneMatch})
                    {parentWhere}
                    ORDER BY u.full_name COLLATE ru LIMIT 8
                    """, parentArgs.ToArray()).Cast<object>().ToArray();

                var trainerArgs = new List<(string Name, object? Value)> { ("@like", like) };
                var trainerWhere = "";
                if (user.IsAdmin)
                {
                    var ids = AdminScope.LocationIds(user, c);
                    if (ids is not null)
                    {
                        var inClause = AdminScope.InClause(ids, "srcht", trainerArgs);
                        trainerWhere = $"""
                            AND EXISTS (SELECT 1 FROM groups g WHERE
                                (g.trainer_id=u.id OR instr(',' || g.trainer_ids || ',', ',' || u.id || ',') > 0)
                                AND g.location_id IN ({inClause}))
                            """;
                    }
                }
                trainers = c.Rows($"""
                    SELECT u.id, u.full_name, u.phone, t.specialization,
                           (SELECT GROUP_CONCAT(g.name, ' · ') FROM groups g
                             WHERE g.active=1 AND (g.trainer_id=u.id OR instr(',' || g.trainer_ids || ',', ',' || u.id || ',') > 0)) AS groups
                    FROM users u JOIN trainers t ON t.user_id=u.id
                    WHERE u.active=1 AND (u.full_name LIKE @like OR u.login LIKE @like{phoneMatch})
                    {trainerWhere}
                    ORDER BY u.full_name COLLATE ru LIMIT 8
                    """, trainerArgs.ToArray()).Cast<object>().ToArray();
            }

            // телефоны и почта в выдаче разработчика скрыты
            if (user.IsDeveloper)
            {
                foreach (var r in students) Api.MaskContacts(r);
                foreach (var r in parents.OfType<Dictionary<string, object?>>()) Api.MaskContacts(r);
                foreach (var r in trainers.OfType<Dictionary<string, object?>>()) Api.MaskContacts(r);
            }
            return Api.Ok(new { students, parents, trainers });
        });

        app.MapGet("/api/search/student/{id:long}", (HttpContext ctx, Db db, long id) =>
        {
            var user = ctx.Require();
            using var c = db.Open();
            if (!CanSeeStudent(user, c, id))
                return Api.Fail("Ученик недоступен", 403);

            var student = c.Row("""
                SELECT u.id, u.full_name, u.login, u.phone, u.email, u.active, u.note,
                       s.birth_date, s.status AS student_status, s.address, s.medical_note,
                       l.name AS location_name
                FROM users u JOIN students s ON s.user_id=u.id
                LEFT JOIN locations l ON l.id=s.location_id
                WHERE u.id=@id
                """, ("@id", id));
            if (student is null) return Api.Fail("Ученик не найден", 404);
            if (user.IsDeveloper)
            {
                Api.MaskContacts(student);
                student["address"] = Api.MaskText(Convert.ToString(student["address"]));
                student["medical_note"] = Api.MaskText(Convert.ToString(student["medical_note"]));
            }

            var groups = c.Rows("""
                SELECT g.id, g.name, d.name AS direction_name
                FROM enrollments e JOIN groups g ON g.id=e.group_id
                LEFT JOIN directions d ON d.id=g.direction_id
                WHERE e.student_id=@id AND e.active=1 ORDER BY g.name COLLATE ru
                """, ("@id", id));

            var subs = c.Rows("""
                SELECT s.id, s.status, s.starts_on, s.ends_on, s.lessons_left, s.lessons_total,
                       s.price, s.amount_paid, MAX(s.price - s.amount_paid, 0) AS debt,
                       t.name AS tariff_name, g.name AS group_name
                FROM subscriptions s
                LEFT JOIN tariffs t ON t.id=s.tariff_id
                LEFT JOIN groups g ON g.id=s.group_id
                WHERE s.student_id=@id AND s.status IN ('active','frozen')
                ORDER BY s.ends_on, s.id
                """, ("@id", id));
            var debt = c.Num("""
                SELECT COALESCE(SUM(MAX(price - amount_paid, 0)), 0) FROM subscriptions
                WHERE student_id=@id AND status IN ('active','frozen','finished')
                """, ("@id", id));
            var refund = c.Num("""
                SELECT COALESCE(SUM(MAX(amount_paid - price, 0)), 0) FROM subscriptions
                WHERE student_id=@id AND status IN ('active','frozen','finished')
                """, ("@id", id));

            var visits = c.Rows("""
                SELECT l.starts_at, l.topic, g.name AS group_name, a.status
                FROM attendance a
                JOIN lessons l ON l.id=a.lesson_id
                LEFT JOIN groups g ON g.id=l.group_id
                WHERE a.student_id=@id
                ORDER BY l.starts_at DESC LIMIT 8
                """, ("@id", id));

            var payments = c.Rows("""
                SELECT p.amount, p.method, p.paid_on, p.purpose
                FROM payments p WHERE p.student_id=@id
                ORDER BY p.paid_on DESC, p.id DESC LIMIT 5
                """, ("@id", id));

            return Api.Ok(new
            {
                student,
                groups,
                subscriptions = subs,
                debt = Math.Round(debt, 2),
                prepaid = Math.Round(refund, 2),
                visits,
                payments
            });
        });
    }

    private static bool CanSeeStudent(CurrentUser user, SqliteConnection c, long studentId)
    {
        if (user.IsDeveloper) return true;
        if (user.IsOwner) return true;
        if (user.IsAdmin) return AdminScope.CanAccessStudent(user, c, studentId);
        if (user.IsTrainer)
            return c.Long($"""
                SELECT COUNT(*) FROM users u WHERE u.id=@id AND u.role='student' AND {TrainerStudentScope(user.Id)}
                """, ("@id", studentId)) > 0;
        return false;
    }

    /// <summary>Ученик занимается в группе преподавателя.</summary>
    private static string TrainerStudentScope(long trainerId) => $"""
        EXISTS (SELECT 1 FROM enrollments te JOIN groups tg ON tg.id=te.group_id
                WHERE te.student_id=u.id AND te.active=1
                  AND (tg.trainer_id={trainerId} OR instr(',' || tg.trainer_ids || ',', ',{trainerId},') > 0))
        """;
}
