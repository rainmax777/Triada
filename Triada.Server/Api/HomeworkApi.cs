using System.Globalization;
using Microsoft.Data.Sqlite;
using Triada.Auth;
using Triada.Data;

namespace Triada.Api;

/// <summary>
/// Домашние задания: преподаватель даёт задание группе или одному ученику,
/// ученик или родитель отмечает выполнение. Задание группы видят все её
/// активные ученики, даже если преподаватель потом сменился.
/// </summary>
public static class HomeworkApi
{
    public static void Map(WebApplication app)
    {
        app.MapGet("/api/trainer/homework", (HttpContext ctx, Db db) =>
        {
            var user = ctx.Require("owner", "admin", "trainer");
            var studentId = QueryId(ctx, "studentId");
            var groupId = QueryId(ctx, "groupId");
            using var c = db.Open();
            var args = new List<(string Name, object? Value)>();
            var where = new List<string> { "1=1" };
            if (studentId is > 0)
            {
                where.Add("""
                    (h.student_id=@s OR (h.group_id IS NOT NULL AND EXISTS (
                        SELECT 1 FROM enrollments e WHERE e.group_id=h.group_id AND e.student_id=@s)))
                    """);
                args.Add(("@s", studentId));
            }
            if (groupId is > 0) { where.Add("h.group_id=@g"); args.Add(("@g", groupId)); }
            if (user.IsTrainer)
            {
                where.Add("""
                    ((h.group_id IS NOT NULL AND EXISTS (SELECT 1 FROM groups g WHERE g.id=h.group_id
                        AND (g.trainer_id=@t OR instr(',' || g.trainer_ids || ',', ',' || @t || ',') > 0)))
                     OR (h.student_id IS NOT NULL AND EXISTS (SELECT 1 FROM enrollments e JOIN groups g ON g.id=e.group_id
                        WHERE e.student_id=h.student_id AND e.active=1
                          AND (g.trainer_id=@t OR instr(',' || g.trainer_ids || ',', ',' || @t || ',') > 0))))
                    """);
                args.Add(("@t", user.Id));
            }
            else if (user.IsAdmin && !user.IsDeveloper)
            {
                where.Add(AdminScopeSql(user, c, args));
            }
            args.Add(("@viewerStudent", studentId ?? 0));
            var rows = c.Rows($"""
                SELECT h.*, u.full_name AS created_by_name,
                       g.name AS group_name, su.full_name AS student_name,
                       (SELECT COUNT(*) FROM homework_done d WHERE d.homework_id=h.id AND d.done=1
                          AND (h.student_id IS NOT NULL OR EXISTS (
                               SELECT 1 FROM enrollments e WHERE e.group_id=h.group_id
                                 AND e.student_id=d.student_id AND e.active=1))) AS done_count,
                       (CASE WHEN h.group_id IS NOT NULL
                             THEN (SELECT COUNT(*) FROM enrollments e WHERE e.group_id=h.group_id AND e.active=1)
                             ELSE 1 END) AS total_count,
                       (SELECT GROUP_CONCAT(du.full_name, ', ') FROM homework_done d JOIN users du ON du.id=d.student_id
                         WHERE d.homework_id=h.id AND d.done=1) AS done_names,
                       (SELECT GROUP_CONCAT(du.full_name || ': ' || d.comment, '; ') FROM homework_done d
                          JOIN users du ON du.id=d.student_id
                         WHERE d.homework_id=h.id AND d.done=1 AND d.comment<>'') AS done_notes,
                       (SELECT d.done FROM homework_done d WHERE d.homework_id=h.id AND d.student_id=@viewerStudent) AS student_done,
                       (SELECT d.marked_at FROM homework_done d WHERE d.homework_id=h.id AND d.student_id=@viewerStudent) AS student_marked_at
                FROM homework h
                LEFT JOIN users u ON u.id=h.created_by
                LEFT JOIN groups g ON g.id=h.group_id
                LEFT JOIN users su ON su.id=h.student_id
                WHERE {string.Join(" AND ", where)}
                ORDER BY h.created_at DESC, h.id DESC LIMIT 100
                """, args.ToArray());
            return Api.Ok(rows);
        });

        app.MapPost("/api/trainer/homework", async (HttpContext ctx, Db db) =>
        {
            var user = ctx.Require("owner", "admin", "trainer");
            var body = await Api.Body(ctx);
            var groupId = body.LngOrNull("groupId");
            var studentId = body.LngOrNull("studentId");
            if ((groupId is null) == (studentId is null))
                return Api.Fail("Выберите что-то одно: группу или ученика");
            var title = body.Str("title").Trim();
            if (title.Length < 2) return Api.Fail("Укажите название задания");
            if (title.Length > 200) return Api.Fail("Название слишком длинное (до 200 символов)");
            var description = body.Str("description").Trim();
            if (description.Length > 2000) return Api.Fail("Описание слишком длинное (до 2000 символов)");
            var dueOn = body.Str("due_on").Trim();
            if (dueOn.Length > 0 && !DateTime.TryParseExact(dueOn, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out _))
                return Api.Fail("Неверная дата срока");

            using var c = db.Open();
            string targetName;
            if (groupId is long gid)
            {
                var group = c.Row("SELECT id, name, location_id FROM groups WHERE id=@id", ("@id", gid));
                if (group is null) return Api.Fail("Группа не найдена", 404);
                if (user.IsTrainer && !TrainerOwnsGroup(c, user.Id, gid))
                    return Api.Fail("Это не ваша группа", 403);
                if (user.IsAdmin && !user.IsDeveloper && !AdminScope.CanAccessLocation(user, c,
                        group["location_id"] is null ? null : Convert.ToInt64(group["location_id"])))
                    return Api.Fail("Группа недоступна администратору", 403);
                targetName = Convert.ToString(group["name"]) ?? "";
            }
            else
            {
                if (!SearchApi.CanSeeStudent(user, c, studentId!.Value))
                    return Api.Fail("Ученик недоступен", 403);
                targetName = Convert.ToString(c.Scalar("SELECT full_name FROM users WHERE id=@id", ("@id", studentId.Value))) ?? "";
            }

            var id = c.Insert("homework", new Dictionary<string, object?>
            {
                ["group_id"] = groupId,
                ["student_id"] = studentId,
                ["title"] = title,
                ["description"] = description,
                ["due_on"] = dueOn,
                ["created_by"] = user.Id,
                ["created_at"] = Db.Now()
            });

            var dueText = dueOn.Length > 0 ? $" Срок: {dueOn}." : "";
            if (groupId is long targetGroup)
                Notify.GroupFamily(c, targetGroup, "homework", "info", "Новое домашнее задание",
                    $"{targetName}: {title}.{dueText}", $"homework:{id}", "#/me-homework");
            else
                Notify.StudentFamily(c, studentId!.Value, "homework", "info", "Новое домашнее задание",
                    $"{targetName}: {title}.{dueText}", $"homework:{id}", "#/me-homework");
            Audit.Write(c, user.Id, "homework_add", "homework", id, $"{targetName}: {title}");
            return Api.Ok(new { id });
        });

        app.MapDelete("/api/trainer/homework/{id:long}", (HttpContext ctx, Db db, long id) =>
        {
            var user = ctx.Require("owner", "admin", "trainer");
            using var c = db.Open();
            var hw = c.Row("SELECT * FROM homework WHERE id=@id", ("@id", id));
            if (hw is null) return Api.Fail("Задание не найдено", 404);
            if (!CanManage(user, c, hw)) return Api.Fail("Задание недоступно", 403);
            c.Exec("DELETE FROM homework WHERE id=@id", ("@id", id));
            Audit.Write(c, user.Id, "homework_delete", "homework", id, (string?)hw["title"] ?? "");
            return Api.Ok(new { ok = true });
        });

        // ---------- задания в личном кабинете ----------
        app.MapGet("/api/me/homework", (HttpContext ctx, Db db) =>
        {
            var studentId = MeApi.ResolveStudent(ctx, db, QueryId(ctx, "studentId"));
            if (studentId == 0) return Api.Ok(Array.Empty<object>());
            using var c = db.Open();
            var rows = c.Rows("""
                SELECT h.*, u.full_name AS created_by_name, g.name AS group_name,
                       d.done, d.comment, d.marked_at, mu.full_name AS marked_by_name
                FROM homework h
                LEFT JOIN users u ON u.id=h.created_by
                LEFT JOIN groups g ON g.id=h.group_id
                LEFT JOIN homework_done d ON d.homework_id=h.id AND d.student_id=@s
                LEFT JOIN users mu ON mu.id=d.marked_by
                WHERE h.student_id=@s
                   OR (h.group_id IS NOT NULL AND EXISTS (
                        SELECT 1 FROM enrollments e WHERE e.group_id=h.group_id AND e.student_id=@s AND e.active=1))
                ORDER BY h.created_at DESC, h.id DESC LIMIT 100
                """, ("@s", studentId));
            return Api.Ok(rows);
        });

        app.MapPost("/api/me/homework/{id:long}/done", async (HttpContext ctx, Db db, long id) =>
        {
            var user = ctx.Require("student", "parent", "owner");
            var body = await Api.Body(ctx);
            var studentId = MeApi.ResolveStudent(ctx, db, body.LngOrNull("studentId"));
            if (studentId == 0) return Api.Fail("Ученик не найден", 404);
            var done = body.Bool("done");
            var comment = body.ContainsKey("comment") ? body.Str("comment").Trim() : null;
            if (comment is { Length: > 500 }) return Api.Fail("Комментарий слишком длинный (до 500 символов)");

            using var c = db.Open();
            var hw = c.Row("SELECT id, group_id, student_id FROM homework WHERE id=@id", ("@id", id));
            if (hw is null) return Api.Fail("Задание не найдено", 404);
            var visible = (hw["student_id"] is not null && Convert.ToInt64(hw["student_id"]) == studentId)
                          || (hw["group_id"] is not null && c.Long(
                              "SELECT COUNT(*) FROM enrollments WHERE group_id=@g AND student_id=@s AND active=1",
                              ("@g", hw["group_id"]!), ("@s", studentId)) > 0);
            if (!visible) return Api.Fail("Задание недоступно", 403);

            SaveDone(c, id, studentId, done, comment, user.Id);
            Audit.Write(c, user.Id, "homework_done", "homework", id,
                $"{studentId}: {(done ? "сделано" : "не сделано")}" +
                (string.IsNullOrEmpty(comment) ? "" : " · " + comment));
            return Api.Ok(new { ok = true, done = done ? 1 : 0, comment = comment ?? "" });
        });
    }

    /// <summary>Отметка выполнения и короткий комментарий ученика. Без comment прежний текст сохраняется.</summary>
    public static void SaveDone(SqliteConnection c, long homeworkId, long studentId, bool done, string? comment, long markedBy)
    {
        var existing = c.Scalar("SELECT comment FROM homework_done WHERE homework_id=@h AND student_id=@s",
            ("@h", homeworkId), ("@s", studentId)) as string;
        var text = (comment ?? existing ?? "").Trim();
        if (text.Length > 500) text = text[..500];
        c.Exec("""
            INSERT INTO homework_done(homework_id, student_id, done, comment, marked_by, marked_at)
            VALUES(@h,@s,@d,@c,@u,@at)
            ON CONFLICT(homework_id, student_id) DO UPDATE SET
              done=excluded.done, comment=excluded.comment, marked_by=excluded.marked_by, marked_at=excluded.marked_at
            """, ("@h", homeworkId), ("@s", studentId), ("@d", done ? 1 : 0), ("@c", text),
            ("@u", markedBy), ("@at", Db.Now()));
    }

    /// <summary>Администратор видит задания своих учеников и своих площадок.</summary>
    private static string AdminScopeSql(CurrentUser user, SqliteConnection c, List<(string Name, object? Value)> args)
    {
        var locationIds = AdminScope.LocationIds(user, c);
        if (locationIds is null) return "1=1";
        var groupsIn = AdminScope.InClause(locationIds, "hwGroup", args);
        var students = AdminScope.StudentInScopeSql(user, c, "h.student_id", "hwStu", args);
        return $"""
            ((h.student_id IS NOT NULL AND {students})
             OR (h.group_id IS NOT NULL AND EXISTS (
                  SELECT 1 FROM groups hg WHERE hg.id=h.group_id AND hg.location_id IN ({groupsIn}))))
            """;
    }

    private static bool TrainerOwnsGroup(SqliteConnection c, long trainerId, long groupId) =>
        c.Long("""
            SELECT COUNT(*) FROM groups
            WHERE id=@g AND (trainer_id=@t OR instr(',' || trainer_ids || ',', ',' || @t || ',') > 0)
            """, ("@g", groupId), ("@t", trainerId)) > 0;

    private static bool CanManage(CurrentUser user, SqliteConnection c, Dictionary<string, object?> hw)
    {
        if (user.IsOwner) return true;
        if (user.IsTrainer)
        {
            if (hw["group_id"] is not null && TrainerOwnsGroup(c, user.Id, Convert.ToInt64(hw["group_id"]))) return true;
            if (hw["student_id"] is not null)
                return c.Long($"""
                    SELECT COUNT(*) FROM users u WHERE u.id=@id AND u.role='student' AND {SearchApi.TrainerStudentScope(user.Id)}
                    """, ("@id", Convert.ToInt64(hw["student_id"]))) > 0;
            return false;
        }
        if (user.IsAdmin)
        {
            if (hw["group_id"] is not null)
            {
                var locationId = c.Scalar("SELECT location_id FROM groups WHERE id=@g", ("@g", hw["group_id"]!));
                return locationId is null
                       || AdminScope.CanAccessLocation(user, c, Convert.ToInt64(locationId));
            }
            return AdminScope.CanAccessStudent(user, c, Convert.ToInt64(hw["student_id"]));
        }
        return false;
    }

    private static long? QueryId(HttpContext ctx, string key)
        => long.TryParse(ctx.Request.Query[key].ToString(), out var id) && id > 0 ? id : null;
}
