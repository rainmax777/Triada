using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Triada.Auth;
using Triada.Data;

namespace Triada.Api;

/// <summary>Полный доступ владельца: люди, справочники, расписание, настройки, отчёты.</summary>
public static class AdminApi
{
    private static readonly Dictionary<string, string> MainSettingsDefaults = new()
    {
        ["school_name"] = "ТриадА",
        ["school_tagline"] = "Школа танцев и ударного искусства",
        ["phone"] = "+7 (977) 930-30-06",
        ["site"] = "88triada88.orgs.biz",
        ["payment_details"] = "Перевод по СБП: +7 (977) 930-30-06 (получатель — школа ТриадА). В комментарии укажите фамилию ученика и период абонемента.",
        ["sbp_payment_url"] = "https://qr.nspk.ru/AS1A000FPGGBTSVS84VRQ60HL0EB9DHJ?type=01&bank=100000000111&crc=5547",
        ["subscription_warning_days"] = "7",
        ["attendance_confirm_enabled"] = "1",
        ["absent_deducts_lesson"] = "0",
        ["force_password_change"] = "1",
        ["auto_discount_enabled"] = "1",
        ["auto_discount_percent"] = "5",
        ["auto_discount_min_paid"] = "2",
        ["auto_discount_window_days"] = "180",
        ["auto_discount_grace_days"] = "7",
        ["alert_disk_free_gb"] = "5",
        ["alert_memory_percent"] = "90",
        ["alert_cpu_percent"] = "90",
        ["privacy_screenshot_days"] = "180",
        ["media_max_files"] = "50",
        ["media_max_mb"] = "500"
    };

    private sealed record Resource(string Table, string[] Columns, string ListSql, string OrderBy = "id DESC", string? DateExpr = null, int Limit = 500);

    private static readonly HashSet<string> AdminResources = new(StringComparer.OrdinalIgnoreCase)
        { "invoices", "announcements" };

    // право «Сотрудники, роли и права других» позволяет администратору управлять
    // любой ролью, как владельцу; без него он видит и меняет только учеников и родителей
    private static bool CanManageRole(CurrentUser user, string role)
        => user.IsOwner || role is "student" or "parent"
           || (user.IsAdmin && user.Can("staff") && role is not "owner");

    private static readonly Dictionary<string, Resource> Resources = new(StringComparer.OrdinalIgnoreCase)
    {
        ["directions"] = new("directions", new[] { "name", "color", "description", "active" },
            "SELECT * FROM directions", "name COLLATE ru"),
        ["locations"] = new("locations", new[] { "name", "city", "address", "note", "active" },
            "SELECT * FROM locations", "name COLLATE ru"),
        ["groups"] = new("groups", new[] { "name", "direction_id", "trainer_id", "location_id", "level", "capacity", "note", "active" },
            """
            SELECT g.*, d.name AS direction_name, d.color AS direction_color,
                   u.full_name AS trainer_name,
                   COALESCE(NULLIF((SELECT GROUP_CONCAT(tu.full_name, ', ')
                       FROM users tu WHERE instr(',' || g.trainer_ids || ',', ',' || tu.id || ',') > 0), ''), u.full_name) AS trainer_names,
                   l.name AS location_name,
                   (SELECT COUNT(*) FROM enrollments e WHERE e.group_id=g.id AND e.active=1) AS students_count
            FROM groups g
            LEFT JOIN directions d ON d.id=g.direction_id
            LEFT JOIN users u ON u.id=g.trainer_id
            LEFT JOIN locations l ON l.id=g.location_id
            """, "name COLLATE ru"),
        ["tariffs"] = new("tariffs", new[] { "name", "direction_id", "kind", "duration_min", "auto_groups", "price", "lessons_count", "duration_days", "freeze_days", "description", "active" },
            """
            SELECT t.*, (SELECT COUNT(*) FROM group_tariffs gt WHERE gt.tariff_id=t.id) AS groups_count,
                   (SELECT GROUP_CONCAT(gt.group_id, ',') FROM group_tariffs gt WHERE gt.tariff_id=t.id) AS group_ids
            FROM tariffs t
            """, "name COLLATE ru"),
        ["enrollments"] = new("enrollments", new[] { "student_id", "group_id", "started_on", "ended_on", "active" },
            """
            SELECT e.*, u.full_name AS student_name, g.name AS group_name, d.color AS direction_color
            FROM enrollments e JOIN users u ON u.id=e.student_id JOIN groups g ON g.id=e.group_id
            LEFT JOIN directions d ON d.id=g.direction_id
            """, "student_name COLLATE ru"),
        ["schedule_slots"] = new("schedule_slots", new[] { "group_id", "trainer_id", "location_id", "weekday", "start_time", "duration_min", "room", "valid_from", "valid_to", "active" },
            """
            SELECT s.*, g.name AS group_name, u.full_name AS trainer_name,
                   COALESCE(NULLIF((SELECT GROUP_CONCAT(tu.full_name, ', ')
                       FROM users tu WHERE instr(',' || s.trainer_ids || ',', ',' || tu.id || ',') > 0), ''), u.full_name) AS trainer_names,
                   l.name AS location_name, d.color AS direction_color
            FROM schedule_slots s LEFT JOIN groups g ON g.id=s.group_id
            LEFT JOIN users u ON u.id=s.trainer_id LEFT JOIN locations l ON l.id=s.location_id
            LEFT JOIN directions d ON d.id=g.direction_id
            """, "weekday, start_time"),
        ["lessons"] = new("lessons", new[] { "group_id", "trainer_id", "location_id", "starts_at", "duration_min", "topic", "status", "price_single", "note", "notice" },
            """
            SELECT l.*, g.name AS group_name, d.name AS direction_name, d.color AS direction_color,
                   u.full_name AS trainer_name,
                   COALESCE(NULLIF((SELECT GROUP_CONCAT(tu.full_name, ', ')
                       FROM users tu WHERE instr(',' || l.trainer_ids || ',', ',' || tu.id || ',') > 0), ''), u.full_name) AS trainer_names,
                   loc.name AS location_name,
                   (SELECT COUNT(*) FROM enrollments e WHERE e.group_id=l.group_id AND e.active=1) AS students_count,
                   (SELECT COUNT(*) FROM attendance a WHERE a.lesson_id=l.id AND a.status IN ('present','late')) AS attended_count,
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
            LEFT JOIN users u ON u.id=l.trainer_id LEFT JOIN locations loc ON loc.id=l.location_id
            """, "starts_at", "substr(starts_at,1,10)", 800),
        ["invoices"] = new("invoices", new[] { "student_id", "subscription_id", "title", "amount", "due_on", "status", "comment" },
            """
            SELECT i.*, u.full_name AS student_name, u.phone AS student_phone
            FROM invoices i JOIN users u ON u.id=i.student_id
            """, "due_on DESC"),
        ["expenses"] = new("expenses", new[] { "category", "title", "amount", "spent_on", "location_id", "trainer_id", "comment" },
            """
            SELECT e.*, l.name AS location_name, u.full_name AS trainer_name
            FROM expenses e LEFT JOIN locations l ON l.id=e.location_id LEFT JOIN users u ON u.id=e.trainer_id
            """, "spent_on DESC", "spent_on"),
        ["announcements"] = new("announcements", new[] { "title", "body", "audience", "group_id", "location_id", "pinned" },
            "SELECT a.*, g.name AS group_name, l.name AS location_name FROM announcements a LEFT JOIN groups g ON g.id=a.group_id LEFT JOIN locations l ON l.id=a.location_id",
            "pinned DESC, created_at DESC")
    };

    /// <summary>
    /// Ученик без родителя оплачивает сам: флажок в карточке включается сам,
    /// чтобы карточка показывала то же, что получает ученик. С родителем оплата
    /// остаётся выключенной, пока её не включат вручную.
    /// </summary>
    private static void NormalizeCanPay(SqliteConnection c, long studentId)
    {
        var parents = c.Long("SELECT COUNT(*) FROM parent_links WHERE student_id=@s", ("@s", studentId));
        if (parents > 0) return;
        c.Exec("UPDATE students SET can_pay=1 WHERE user_id=@s", ("@s", studentId));
    }

    public static void Map(WebApplication app)
    {
        // ---------- пользователи ----------
        app.MapGet("/api/admin/users", (HttpContext ctx, Db db) =>
        {
            var user = ctx.Require("owner", "admin");
            var role = ctx.Request.Query["role"].ToString();
            var q = ctx.Request.Query["q"].ToString().Trim();
            if (user.IsAdmin && !user.Can("staff") && role is not ("student" or "parent"))
                return Api.Fail("Администратор может просматривать только учеников и родителей", 403);
            using var c = db.Open();
            // телефон разработчику не ищется: в поиске по школе он тоже выключен
            var phoneMatch = user.IsDeveloper ? "" : " OR u.phone LIKE @like";
            var sql = $"""
                SELECT u.id, u.role, u.full_name, u.login, u.phone, u.email, u.active, u.note, u.created_at,
                       s.birth_date, s.status AS student_status, s.address, s.source, s.trial_date, s.medical_note,
                       s.can_pay, s.payment_promise_on,
                       s.location_id, loc.name AS location_name,
                       t.specialization, t.pay_type, t.pay_value, t.hired_on, t.bio,
                       a.salary AS admin_salary, a.hired_on AS admin_hired_on,
                       (SELECT GROUP_CONCAT(l.name, '; ') FROM admin_locations al JOIN locations l ON l.id=al.location_id
                          WHERE al.user_id=u.id) AS admin_locations,
                       (SELECT GROUP_CONCAT(al.location_id, ',') FROM admin_locations al
                          WHERE al.user_id=u.id) AS location_ids,
                       (SELECT GROUP_CONCAT(u2.full_name, '; ') FROM parent_links pl JOIN users u2 ON u2.id=pl.parent_id
                          WHERE pl.student_id=u.id) AS parents,
                       (SELECT GROUP_CONCAT(u2.full_name, '; ') FROM parent_links pl JOIN users u2 ON u2.id=pl.student_id
                          WHERE pl.parent_id=u.id) AS children,
                       (SELECT GROUP_CONCAT(g.name, '; ') FROM enrollments e JOIN groups g ON g.id=e.group_id
                          WHERE e.student_id=u.id AND e.active=1) AS groups,
                       (SELECT COALESCE(SUM(MAX(s2.price - s2.amount_paid,0)),0) FROM subscriptions s2
                          WHERE s2.student_id=u.id AND s2.status IN ('active','frozen','finished')) AS debt
                FROM users u
                LEFT JOIN students s ON s.user_id=u.id
                LEFT JOIN trainers t ON t.user_id=u.id
                LEFT JOIN admins a ON a.user_id=u.id
                LEFT JOIN locations loc ON loc.id=s.location_id
                WHERE (@role='' OR u.role=@role
                       -- преподаватель с доступом администратора остаётся в списке преподавателей
                       OR (@role='trainer' AND t.user_id IS NOT NULL))
                  AND (@q='' OR u.full_name LIKE @like OR u.login LIKE @like{phoneMatch})
                """;
            var args = new List<(string Name, object? Value)>
            {
                ("@role", role), ("@q", q), ("@like", "%" + q + "%")
            };
            if (user.IsAdmin)
            {
                if (role == "student") sql += AdminScope.StudentFilter(user, c, "u.id", "usr", args);
                else if (role == "parent") sql += AdminScope.ParentFilter(user, c, "u.id", "usrp", args);
            }
            // порядок не зависит от роли: строка не перескакивает после выдачи доступа
            sql += " ORDER BY u.full_name COLLATE ru, u.id";
            var rows = c.Rows(sql, args.ToArray());
            // разработчику данные видны без контактов, адреса и медицинской заметки
            foreach (var row in rows) Api.MaskPersonal(user, row);
            return Api.Ok(rows);
        });

        app.MapPost("/api/admin/users", async (HttpContext ctx, Db db) =>
        {
            var owner = ctx.Require("owner", "admin");
            var body = await Api.Body(ctx);
            var role = body.Str("role");
            if (role is not ("owner" or "admin" or "trainer" or "student" or "parent")) return Api.Fail("Неверная роль");
            if (!CanManageRole(owner, role)) return Api.Fail("Недостаточно прав для создания этой роли", 403);
            var fullName = body.Str("full_name").Trim();
            var login = body.Str("login").Trim();
            var password = body.Str("password");
            if (fullName.Length < 2) return Api.Fail("Укажите имя");
            if (!IsValidLogin(login)) return Api.Fail("Логин: 3–32 символа, латиница, цифры, точка, дефис или _");
            if (password.Length < 6) return Api.Fail("Пароль должен быть не короче 6 символов");

            using var c = db.Open();
            if (c.Long("SELECT COUNT(*) FROM users WHERE lower(login)=lower(@l)", ("@l", login)) > 0)
                return Api.Fail("Такой логин уже занят");

            // администратор может создавать только учеников и родителей; площадка
            // нового ученика должна входить в его зону доступа
            long? locationId = body.LngOrNull("location_id");
            if (role == "student" && owner.IsAdmin)
            {
                var allowed = AdminScope.LocationIds(owner, c);
                if (locationId is null && allowed is { Count: 1 })
                    locationId = allowed.First();
                else if (locationId is null && allowed is not null)
                    return Api.Fail("Выберите площадку для ученика");
                else if (locationId is not null && !AdminScope.CanAccessLocation(owner, c, locationId))
                    return Api.Fail("Эта площадка недоступна администратору", 403);
            }

            var adminLocations = role == "admin" ? ReadLocationIds(body) : new List<long>();
            if (adminLocations.Count > 0 && !LocationsExist(c, adminLocations))
                return Api.Fail("Одна из площадок не найдена");

            var (hash, salt) = Auth.AuthService.HashPassword(password);
            long id;
            using (var tx = c.BeginTransaction())
            {
                id = c.Insert("users", new Dictionary<string, object?>
                {
                    ["role"] = role, ["full_name"] = fullName, ["login"] = login,
                    ["phone"] = body.Str("phone"), ["email"] = body.Str("email"),
                    ["password_hash"] = hash, ["password_salt"] = salt,
                    ["active"] = body.ContainsKey("active") ? (body.Bool("active") ? 1 : 0) : 1,
                    ["note"] = body.Str("note"), ["created_at"] = Db.Now()
                });

                if (role == "student")
                    c.Insert("students", new Dictionary<string, object?>
                    {
                        ["user_id"] = id, ["location_id"] = locationId,
                        ["birth_date"] = body.Str("birth_date"), ["address"] = body.Str("address"),
                        ["source"] = body.Str("source"), ["trial_date"] = body.Str("trial_date"),
                        ["medical_note"] = body.Str("medical_note"), ["status"] = body.Str("status", "active"),
                        ["can_pay"] = body.Bool("can_pay") ? 1 : 0
                    });
                if (role == "trainer")
                    c.Insert("trainers", new Dictionary<string, object?>
                    {
                        ["user_id"] = id, ["specialization"] = body.Str("specialization"),
                        ["pay_type"] = body.Str("pay_type", "percent"),
                        ["pay_value"] = body.Dbl("pay_value"), ["hired_on"] = body.Str("hired_on"),
                        ["bio"] = body.Str("bio")
                    });
                if (role == "admin")
                {
                    c.Insert("admins", new Dictionary<string, object?>
                    {
                        ["user_id"] = id, ["salary"] = Math.Round(body.Dbl("salary"), 2),
                        ["hired_on"] = body.Str("hired_on"), ["note"] = body.Str("note")
                    });
                    foreach (var locId in adminLocations)
                        c.Exec("INSERT OR IGNORE INTO admin_locations(user_id,location_id) VALUES(@u,@l)",
                            ("@u", id), ("@l", locId));
                }
                if (body.TryGetValue("parent_ids", out var pids) && pids.ValueKind == JsonValueKind.Array && role == "student")
                    foreach (var p in pids.EnumerateArray())
                        if (Api.AsId(p) is long pid)
                        {
                            if (owner.IsAdmin && !AdminScope.CanAccessParent(owner, c, pid))
                                return Api.Fail("Один из родителей недоступен администратору", 403);
                            c.Exec("INSERT OR IGNORE INTO parent_links(parent_id,student_id,relation) VALUES(@p,@s,@r)",
                                ("@p", pid), ("@s", id), ("@r", ""));
                        }
                if (body.TryGetValue("student_ids", out var sids) && sids.ValueKind == JsonValueKind.Array && role == "parent")
                    foreach (var s in sids.EnumerateArray())
                        if (Api.AsId(s) is long sid)
                        {
                            if (owner.IsAdmin && !AdminScope.CanAccessStudent(owner, c, sid))
                                return Api.Fail("Один из учеников недоступен администратору", 403);
                            c.Exec("INSERT OR IGNORE INTO parent_links(parent_id,student_id,relation) VALUES(@p,@s,@r)",
                                ("@p", id), ("@s", sid), ("@r", ""));
                        }
                // ученик без родителя оплачивает сам — флажок включается сразу
                if (role == "student") NormalizeCanPay(c, id);
                tx.Commit();
            }
            Audit.Write(c, owner.Id, "user_create", "user", id, $"{role}: {fullName}");
            return Api.Ok(new { id });
        });

        app.MapPut("/api/admin/users/{id:long}", async (HttpContext ctx, Db db, long id) =>
        {
            var owner = ctx.Require("owner", "admin");
            var body = await Api.Body(ctx);
            using var c = db.Open();
            var row = c.Row("SELECT * FROM users WHERE id=@id", ("@id", id));
            if (row is null) return Api.Fail("Пользователь не найден", 404);
            var role = (string)row["role"]!;
            if (!CanManageRole(owner, role)) return Api.Fail("Недостаточно прав", 403);
            if (owner.IsAdmin && !AdminScope.CanAccessUser(owner, c, id, role))
                return Api.Fail("Пользователь недоступен администратору", 403);

            var sets = new Dictionary<string, object?>();
            if (body.ContainsKey("full_name")) sets["full_name"] = body.Str("full_name").Trim();
            if (body.ContainsKey("login"))
            {
                var login = body.Str("login").Trim();
                if (!IsValidLogin(login)) return Api.Fail("Логин: 3–32 символа, латиница, цифры, точка, дефис или _");
                if (c.Long("SELECT COUNT(*) FROM users WHERE lower(login)=lower(@l) AND id<>@id", ("@l", login), ("@id", id)) > 0)
                    return Api.Fail("Такой логин уже занят");
                sets["login"] = login;
            }
            if (body.ContainsKey("phone")) sets["phone"] = body.Str("phone");
            if (body.ContainsKey("email")) sets["email"] = body.Str("email");
            if (body.ContainsKey("note")) sets["note"] = body.Str("note");
            if (body.ContainsKey("active")) sets["active"] = body.Bool("active") ? 1 : 0;

            var adminLocations = role == "admin" && body.ContainsKey("location_ids")
                ? ReadLocationIds(body) : null;
            if (adminLocations is not null && !LocationsExist(c, adminLocations))
                return Api.Fail("Одна из площадок не найдена");
            using (var tx = c.BeginTransaction())
            {
                c.Update("users", id, sets);
                if (role == "student")
                {
                    var s = new Dictionary<string, object?>();
                    if (body.ContainsKey("birth_date")) s["birth_date"] = body.Str("birth_date");
                    if (body.ContainsKey("address")) s["address"] = body.Str("address");
                    if (body.ContainsKey("source")) s["source"] = body.Str("source");
                    if (body.ContainsKey("trial_date")) s["trial_date"] = body.Str("trial_date");
                    if (body.ContainsKey("medical_note")) s["medical_note"] = body.Str("medical_note");
                    if (body.ContainsKey("status")) s["status"] = body.Str("status");
                    if (body.ContainsKey("can_pay")) s["can_pay"] = body.Bool("can_pay") ? 1 : 0;
                    if (body.ContainsKey("payment_promise_on"))
                    {
                        var promise = body.Str("payment_promise_on").Trim();
                        if (promise.Length > 0 && !DateOnly.TryParseExact(promise, "yyyy-MM-dd",
                                CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                            return Api.Fail("Неверная дата обещанной оплаты");
                        s["payment_promise_on"] = promise;
                    }
                    if (body.ContainsKey("location_id"))
                    {
                        var loc = body.LngOrNull("location_id");
                        if (owner.IsAdmin && !AdminScope.CanAccessLocation(owner, c, loc))
                            return Api.Fail("Эта площадка недоступна администратору", 403);
                        s["location_id"] = loc;
                    }
                    if (s.Count > 0)
                        c.Exec($"UPDATE students SET {string.Join(",", s.Keys.Select(k => k + "=@" + k))} WHERE user_id=@id",
                            s.Select(kv => ("@" + kv.Key, kv.Value)).Append(("@id", (object?)id)).ToArray());
                }
                if (role == "trainer")
                {
                    var t = new Dictionary<string, object?>();
                    if (body.ContainsKey("specialization")) t["specialization"] = body.Str("specialization");
                    if (body.ContainsKey("pay_type")) t["pay_type"] = body.Str("pay_type");
                    if (body.ContainsKey("pay_value")) t["pay_value"] = body.Dbl("pay_value");
                    if (body.ContainsKey("hired_on")) t["hired_on"] = body.Str("hired_on");
                    if (body.ContainsKey("bio")) t["bio"] = body.Str("bio");
                    if (t.Count > 0)
                        c.Exec($"UPDATE trainers SET {string.Join(",", t.Keys.Select(k => k + "=@" + k))} WHERE user_id=@id",
                            t.Select(kv => ("@" + kv.Key, kv.Value)).Append(("@id", (object?)id)).ToArray());
                }
                if (role == "admin")
                {
                    if (body.ContainsKey("salary") || body.ContainsKey("hired_on") || body.ContainsKey("note"))
                    {
                        var existing = c.Row("SELECT salary, hired_on, note FROM admins WHERE user_id=@u", ("@u", id));
                        var salary = body.ContainsKey("salary") ? Math.Round(body.Dbl("salary"), 2)
                            : existing is null ? 0 : Convert.ToDouble(existing["salary"]);
                        var hiredOn = body.ContainsKey("hired_on") ? body.Str("hired_on")
                            : existing is null ? "" : (string?)existing["hired_on"] ?? "";
                        var adminNote = body.ContainsKey("note") ? body.Str("note")
                            : existing is null ? "" : (string?)existing["note"] ?? "";
                        c.Exec("""
                            INSERT INTO admins(user_id,salary,hired_on,note) VALUES(@u,@s,@h,@n)
                            ON CONFLICT(user_id) DO UPDATE SET salary=excluded.salary, hired_on=excluded.hired_on, note=excluded.note
                            """, ("@u", id), ("@s", salary), ("@h", hiredOn), ("@n", adminNote));
                    }
                    if (adminLocations is not null)
                    {
                        c.Exec("DELETE FROM admin_locations WHERE user_id=@id", ("@id", id));
                        foreach (var locId in adminLocations)
                            c.Exec("INSERT OR IGNORE INTO admin_locations(user_id,location_id) VALUES(@u,@l)",
                                ("@u", id), ("@l", locId));
                    }
                }
                if (body.TryGetValue("parent_ids", out var pids) && pids.ValueKind == JsonValueKind.Array && role == "student")
                {
                    c.Exec("DELETE FROM parent_links WHERE student_id=@s", ("@s", id));
                    foreach (var p in pids.EnumerateArray())
                        if (Api.AsId(p) is long pid)
                        {
                            if (owner.IsAdmin && !AdminScope.CanAccessParent(owner, c, pid))
                                return Api.Fail("Один из родителей недоступен администратору", 403);
                            c.Exec("INSERT OR IGNORE INTO parent_links(parent_id,student_id,relation) VALUES(@p,@s,'')",
                                ("@p", pid), ("@s", id));
                        }
                }
                if (body.TryGetValue("student_ids", out var sids) && sids.ValueKind == JsonValueKind.Array && role == "parent")
                {
                    // дети до и после правки: у отвязанного ученика оплата включается
                    var children = c.Rows("SELECT student_id FROM parent_links WHERE parent_id=@p", ("@p", id))
                        .Select(r => Convert.ToInt64(r["student_id"])).ToHashSet();
                    c.Exec("DELETE FROM parent_links WHERE parent_id=@p", ("@p", id));
                    foreach (var s in sids.EnumerateArray())
                        if (Api.AsId(s) is long sid)
                        {
                            if (owner.IsAdmin && !AdminScope.CanAccessStudent(owner, c, sid))
                                return Api.Fail("Один из учеников недоступен администратору", 403);
                            c.Exec("INSERT OR IGNORE INTO parent_links(parent_id,student_id,relation) VALUES(@p,@s,'')",
                                ("@p", id), ("@s", sid));
                            children.Add(sid);
                        }
                    foreach (var sid in children) NormalizeCanPay(c, sid);
                }
                if (role == "student") NormalizeCanPay(c, id);
                tx.Commit();
            }
            Audit.Write(c, owner.Id, "user_update", "user", id, string.Join(",", sets.Keys));
            return Api.Ok(new { ok = true });
        });

        app.MapPost("/api/admin/users/{id:long}/password", async (HttpContext ctx, Db db, long id) =>
        {
            var owner = ctx.Require("owner", "admin");
            var body = await Api.Body(ctx);
            var password = body.Str("password");
            if (password.Length < 6) return Api.Fail("Пароль должен быть не короче 6 символов");
            using var c = db.Open();
            var target = c.Row("SELECT role FROM users WHERE id=@id", ("@id", id));
            if (target is null) return Api.Fail("Пользователь не найден", 404);
            if (!CanManageRole(owner, (string)target["role"]!)) return Api.Fail("Недостаточно прав", 403);
            if (owner.IsAdmin && !AdminScope.CanAccessUser(owner, c, id, (string)target["role"]!))
                return Api.Fail("Пользователь недоступен администратору", 403);
            var (hash, salt) = Auth.AuthService.HashPassword(password);
            // пароль, заданный администратором, временный — при входе его нужно сменить
            if (c.Exec("UPDATE users SET password_hash=@h, password_salt=@s, must_change_password=1 WHERE id=@id", ("@h", hash), ("@s", salt), ("@id", id)) == 0)
                return Api.Fail("Пользователь не найден", 404);
            c.Exec("DELETE FROM sessions WHERE user_id=@id", ("@id", id));
            Audit.Write(c, owner.Id, "password_reset", "user", id, "");
            return Api.Ok(new { ok = true });
        });

        // массовый сброс паролей учеников: один общий или сгенерированный каждому
        app.MapPost("/api/admin/users/passwords/reset", async (HttpContext ctx, Db db) =>
        {
            var user = ctx.Require("owner", "admin");
            var body = await Api.Body(ctx);
            var mode = body.Str("mode", "common").Trim().ToLowerInvariant();
            if (mode is not ("common" or "random")) return Api.Fail("Неизвестный режим сброса паролей");
            var individual = mode == "random";
            var common = body.Str("password").Trim();
            if (!individual && !StudentPasswords.IsValidCommon(common))
                return Api.Fail($"Общий пароль должен быть от {StudentPasswords.MinLength} до {StudentPasswords.MaxLength} символов");

            using var c = db.Open();
            var students = StudentPasswords.Reset(c, user, individual, individual ? null : common);
            if (students.Count == 0) return Api.Fail("Нет учеников для сброса паролей");
            return Api.Ok(new { count = students.Count, mode, students });
        });

        app.MapDelete("/api/admin/users/{id:long}", (HttpContext ctx, Db db, long id) =>
        {
            var owner = ctx.Require("owner", "admin");
            if (id == owner.Id) return Api.Fail("Нельзя удалить самого себя");
            using var c = db.Open();
            var row = c.Row("SELECT role, full_name FROM users WHERE id=@id", ("@id", id));
            if (row is null) return Api.Fail("Пользователь не найден", 404);
            if (!CanManageRole(owner, (string)row["role"]!)) return Api.Fail("Недостаточно прав", 403);
            if (owner.IsAdmin && !AdminScope.CanAccessUser(owner, c, id, (string)row["role"]!))
                return Api.Fail("Пользователь недоступен администратору", 403);
            // если удаляем родителя, у его учеников оплата снова включена
            var orphaned = (string)row["role"]! == "parent"
                ? c.Rows("SELECT student_id FROM parent_links WHERE parent_id=@p", ("@p", id))
                    .Select(r => Convert.ToInt64(r["student_id"])).ToList()
                : new List<long>();
            StudentMediaApi.DeleteAllForStudent(c, db, id);
            c.Exec("DELETE FROM users WHERE id=@id", ("@id", id));
            foreach (var sid in orphaned) NormalizeCanPay(c, sid);
            Audit.Write(c, owner.Id, "user_delete", "user", id, (string)row["full_name"]!);
            return Api.Ok(new { ok = true });
        });

        // ---------- точечные права администратора и разработчика ----------
        // Владелец открывает карточку сотрудника и ставит галочки разделов: снятое
        // право закрывает раздел на сервере, даже если страница открыта по ссылке.
        app.MapGet("/api/admin/users/{id:long}/permissions", (HttpContext ctx, Db db, long id) =>
        {
            var owner = ctx.Require("owner");
            using var c = db.Open();
            var row = c.Row("SELECT role, full_name FROM users WHERE id=@id", ("@id", id));
            if (row is null) return Api.Fail("Пользователь не найден", 404);
            var role = (string)row["role"]!;
            if (role is not ("admin" or "developer"))
                return Api.Fail("Права настраиваются только для администратора и разработчика");
            var overrides = Permissions.Overrides(c, id)
                .ToDictionary(x => x.Key, x => x.Allowed, StringComparer.OrdinalIgnoreCase);
            var effective = Permissions.Load(c, id, role);
            var items = Permissions.For(role).Select(def => new
            {
                key = def.Key,
                group = def.Group,
                label = def.Label,
                allowed = effective.TryGetValue(def.Key, out var on) && on,
                overridden = overrides.ContainsKey(def.Key)
            }).ToList();
            return Api.Ok(new { id, role, name = row["full_name"], permissions = items });
        });

        app.MapPut("/api/admin/users/{id:long}/permissions", async (HttpContext ctx, Db db, long id) =>
        {
            var owner = ctx.Require("owner");
            var body = await Api.Body(ctx);
            using var c = db.Open();
            var row = c.Row("SELECT role, full_name FROM users WHERE id=@id", ("@id", id));
            if (row is null) return Api.Fail("Пользователь не найден", 404);
            var role = (string)row["role"]!;
            if (role is not ("admin" or "developer"))
                return Api.Fail("Права настраиваются только для администратора и разработчика");

            if (!body.TryGetValue("permissions", out var list) || list.ValueKind != JsonValueKind.Object)
                return Api.Fail("Нужен список прав");
            var values = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in list.EnumerateObject())
            {
                var def = Permissions.Find(item.Name);
                if (def is null || !Permissions.IsFor(role, def.Key))
                    return Api.Fail($"Неизвестное право: {item.Name}");
                values[def.Key] = item.Value.ValueKind != JsonValueKind.False;
            }
            if (values.Count == 0) return Api.Fail("Нужен список прав");

            using (var tx = c.BeginTransaction())
            {
                foreach (var (key, allowed) in values)
                    c.Exec("""
                        INSERT INTO user_permissions(user_id,permission,allowed) VALUES(@u,@p,@a)
                        ON CONFLICT(user_id,permission) DO UPDATE SET allowed=@a
                        """, ("@u", id), ("@p", key), ("@a", allowed ? 1 : 0));
                tx.Commit();
            }
            Audit.Write(c, owner.RealId, "permissions_update", "user", id,
                string.Join(", ", values.Select(x => x.Key + "=" + (x.Value ? "да" : "нет"))));
            return Api.Ok(new { ok = true });
        });

        // ---------- преподаватель ↔ администратор ----------
        // Преподаватель сохраняет профиль и группы, получая доступ администратора.
        app.MapPost("/api/admin/users/{id:long}/role", async (HttpContext ctx, Db db, long id) =>
        {
            var owner = ctx.Require("owner");
            var body = await Api.Body(ctx);
            var target = body.Str("role").Trim().ToLowerInvariant();
            if (target is not ("admin" or "trainer"))
                return Api.Fail("Переключить можно только между преподавателем и администратором");
            if (id == owner.RealId) return Api.Fail("Нельзя сменить роль самому себе");

            using var c = db.Open();
            var row = c.Row("SELECT role, full_name FROM users WHERE id=@id", ("@id", id));
            if (row is null) return Api.Fail("Пользователь не найден", 404);
            var current = (string)row["role"]!;
            if (current == target) return Api.Ok(new { ok = true, role = current });
            if (current is not ("trainer" or "admin"))
                return Api.Fail("Этот пользователь не является преподавателем или администратором");

            var name = (string)row["full_name"]!;
            var hasTrainerProfile = c.Long("SELECT COUNT(*) FROM trainers WHERE user_id=@id", ("@id", id)) > 0;
            using (var tx = c.BeginTransaction())
            {
                c.Exec("UPDATE users SET role=@r WHERE id=@id", ("@r", target), ("@id", id));
                if (target == "admin")
                {
                    c.Exec("""
                        INSERT OR IGNORE INTO admins(user_id, salary, hired_on, note)
                        VALUES(@id, 0, @today, '')
                        """, ("@id", id), ("@today", Db.Today()));
                }
                else if (!hasTrainerProfile)
                {
                    c.Exec("""
                        INSERT INTO trainers(user_id, specialization, pay_type, pay_value, hired_on, bio)
                        VALUES(@id, '', 'percent', 0, @today, '')
                        """, ("@id", id), ("@today", Db.Today()));
                }
                tx.Commit();
            }
            Audit.Write(c, owner.Id, "user_role_change", "user", id, $"{current} → {target}: {name}");
            Notify.Add(c, id, "info", target == "admin" ? "Вам выдан доступ администратора" : "Роль изменена на преподавателя",
                target == "admin"
                    ? "Доступны ученики, оплаты и расписание. Разделы владельца (зарплаты, настройки, копии) недоступны."
                    : "Открыты «Мои занятия», «Мои ученики» и зарплата преподавателя.",
                target == "admin" ? "#/students" : "#/dashboard", $"role-change:{id}:{Db.Now()}");
            return Api.Ok(new { ok = true, role = target, trainer_profile = true });
        });

        // ---------- универсальный CRUD ----------
        app.MapGet("/api/admin/res/{resource}", (HttpContext ctx, Db db, string resource) =>
        {
            var user = ctx.Require("owner", "admin");
            if (!TryResource(resource, out var res)) return Api.Fail("Неизвестный раздел", 404);
            if (user.IsAdmin && !AdminResources.Contains(resource) && !user.Can(Permissions.ResourceKey(resource)))
                return Api.Fail("Недостаточно прав", 403);
            var from = ctx.Request.Query["from"].ToString();
            var to = ctx.Request.Query["to"].ToString();
            var studentId = ctx.Request.Query["studentId"].ToString();
            var trainerId = ctx.Request.Query["trainerId"].ToString();
            var groupId = ctx.Request.Query["groupId"].ToString();
            var status = ctx.Request.Query["status"].ToString();

            using var c = db.Open();
            var sql = $"SELECT * FROM ({res.ListSql}) AS scope_row WHERE 1=1";
            var args = new List<(string, object?)>();
            if (res.DateExpr is not null && from.Length > 0) { sql += $" AND {res.DateExpr} >= @from"; args.Add(("@from", from)); }
            if (res.DateExpr is not null && to.Length > 0) { sql += $" AND {res.DateExpr} <= @to"; args.Add(("@to", to)); }
            if (studentId.Length > 0 && res.Columns.Contains("student_id")) { sql += " AND student_id=@sid"; args.Add(("@sid", long.Parse(studentId))); }
            if (trainerId.Length > 0 && res.Columns.Contains("trainer_id"))
            {
                if (res.Table is "groups" or "schedule_slots" or "lessons")
                {
                    sql += " AND (trainer_id=@tid OR instr(',' || trainer_ids || ',', ',' || @tid || ',') > 0)";
                }
                else sql += " AND trainer_id=@tid";
                args.Add(("@tid", long.Parse(trainerId)));
            }
            if (groupId.Length > 0 && res.Columns.Contains("group_id")) { sql += " AND group_id=@gid"; args.Add(("@gid", long.Parse(groupId))); }
            if (status.Length > 0 && res.Columns.Contains("status")) { sql += " AND status=@st"; args.Add(("@st", status)); }
            if (user.IsAdmin && resource.Equals("invoices", StringComparison.OrdinalIgnoreCase))
                sql += AdminScope.StudentFilter(user, c, "scope_row.student_id", "inv", args);
            if (user.IsAdmin && resource.Equals("announcements", StringComparison.OrdinalIgnoreCase))
                sql += AdminScope.LocationFilter(user, c, "scope_row.location_id", "annLoc", args);
            sql += $" ORDER BY {res.OrderBy} LIMIT {res.Limit}";

            return Api.Ok(Api.MaskFor(user, c.Rows(sql, args.ToArray())));
        });

        app.MapPost("/api/admin/res/{resource}", async (HttpContext ctx, Db db, string resource) =>
        {
            var owner = ctx.Require("owner", "admin");
            if (!TryResource(resource, out var res)) return Api.Fail("Неизвестный раздел", 404);
            if (owner.IsAdmin && !AdminResources.Contains(resource) && !owner.Can(Permissions.ResourceKey(resource)))
                return Api.Fail("Недостаточно прав", 403);
            var body = await Api.Body(ctx);
            var values = new Dictionary<string, object?>();
            foreach (var col in res.Columns)
                if (body.TryGetValue(col, out var v)) values[col] = Api.ToDb(v);
            if (values.Count == 0) return Api.Fail("Нет данных");
            if (res.Table is "lessons" or "expenses" or "invoices" or "announcements")
            {
                values["created_by"] = owner.Id;
                values["created_at"] = Db.Now();
            }

            using var c = db.Open();
            ApplyTrainerLinks(c, res, body, values);
            if (res.Table == "lessons" && values.TryGetValue("starts_at", out var startsRaw))
            {
                var startsAt = Convert.ToString(startsRaw) ?? "";
                var status = values.TryGetValue("status", out var statusRaw) ? Convert.ToString(statusRaw) : "planned";
                var locationId = values.TryGetValue("location_id", out var locRaw) && locRaw is not null
                    ? Convert.ToInt64(locRaw) : (long?)null;
                var groupId = values.TryGetValue("group_id", out var groupRaw) && groupRaw is not null
                    ? Convert.ToInt64(groupRaw) : (long?)null;
                var lessonLocation = ClosureApi.ResolveLessonLocation(c, locationId, groupId);
                if (startsAt.Length >= 10 && status != "cancelled" &&
                    ClosureApi.IsClosed(c, startsAt[..10], lessonLocation))
                    return Api.Fail("На этот день действует режим форс-мажора — занятие нельзя запланировать");
                if (status != "cancelled")
                {
                    var duration = values.TryGetValue("duration_min", out var durRaw) ? Convert.ToInt32(durRaw) : 60;
                    var trainerCsv = values.TryGetValue("trainer_ids", out var trainersRaw)
                        ? Convert.ToString(trainersRaw) ?? "" : "";
                    var conflict = OpsApi.LessonConflict(c, startsAt, duration, trainerCsv, groupId, null);
                    if (conflict is not null && OpsApi.BlockConflicts(c)) return Api.Fail(conflict);
                }
            }
            if (owner.IsAdmin && res.Table == "invoices")
            {
                var sid = values.TryGetValue("student_id", out var raw) ? Convert.ToInt64(raw) : 0;
                if (sid <= 0 || !AdminScope.CanAccessStudent(owner, c, sid))
                    return Api.Fail("Ученик недоступен администратору", 403);
            }
            if (owner.IsAdmin && res.Table == "announcements")
            {
                var allowed = AdminScope.LocationIds(owner, c);
                long? loc = values.TryGetValue("location_id", out var rawLoc) && rawLoc is not null
                    ? Convert.ToInt64(rawLoc) : null;
                if (loc is null && allowed is { Count: 1 })
                {
                    loc = allowed.First();
                    values["location_id"] = loc;
                }
                if (loc is null && allowed is not null)
                    return Api.Fail("Выберите площадку для объявления", 403);
                if (!AdminScope.CanAccessLocation(owner, c, loc))
                    return Api.Fail("Эта площадка недоступна администратору", 403);
            }
            try
            {
                var id = c.Insert(res.Table, values);
                ApplyTariffGroups(c, res, body, id);
                if (res.Table == "groups")
                    Pricing.SyncAutoBindings(c, id);
                else if (res.Table == "schedule_slots" &&
                         values.TryGetValue("group_id", out var slotGroup) && slotGroup is not null)
                    Pricing.SyncAutoBindings(c, Convert.ToInt64(slotGroup));
                Audit.Write(c, owner.Id, "create", res.Table, id, "");
                if (res.Table == "announcements")
                {
                    var title = values.TryGetValue("title", out var t) ? Convert.ToString(t) ?? "" : "";
                    var audience = values.TryGetValue("audience", out var a) ? Convert.ToString(a) ?? "all" : "all";
                    var groupId = values.TryGetValue("group_id", out var g) && g is not null
                        ? Convert.ToInt64(g) : (long?)null;
                    Notify.Announcement(c, id, title, audience, groupId);
                }
                return Api.Ok(new { id });
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
            {
                return Api.Fail("Такая запись уже существует или нарушены связи");
            }
        });

        app.MapPut("/api/admin/res/{resource}/{id:long}", async (HttpContext ctx, Db db, string resource, long id) =>
        {
            var owner = ctx.Require("owner", "admin");
            if (!TryResource(resource, out var res)) return Api.Fail("Неизвестный раздел", 404);
            if (owner.IsAdmin && !AdminResources.Contains(resource) && !owner.Can(Permissions.ResourceKey(resource)))
                return Api.Fail("Недостаточно прав", 403);
            var body = await Api.Body(ctx);
            var values = new Dictionary<string, object?>();
            foreach (var col in res.Columns)
                if (body.TryGetValue(col, out var v)) values[col] = Api.ToDb(v);
            if (values.Count == 0 && !(res.Table == "tariffs" && body.ContainsKey("group_ids")))
                return Api.Ok(new { ok = true });
            if (res.Table == "lessons") values["updated_at"] = Db.Now();
            var lessonCancelledNow = false;
            using var c = db.Open();
            ApplyTrainerLinks(c, res, body, values);
            if (res.Table == "lessons")
            {
                var old = c.Row("SELECT starts_at, status, location_id, group_id, duration_min, trainer_ids FROM lessons WHERE id=@id", ("@id", id));
                if (old is null) return Api.Fail("Занятие не найдено", 404);
                var status = values.TryGetValue("status", out var statusRaw) ? Convert.ToString(statusRaw) : Convert.ToString(old["status"]);
                lessonCancelledNow = status == "cancelled" && Convert.ToString(old["status"]) != "cancelled";
                var startsAt = values.TryGetValue("starts_at", out var startsRaw) ? Convert.ToString(startsRaw) : Convert.ToString(old["starts_at"]);
                var locationRaw = values.TryGetValue("location_id", out var newLocRaw) ? newLocRaw : old["location_id"];
                var groupRaw = values.TryGetValue("group_id", out var newGroupRaw) ? newGroupRaw : old["group_id"];
                var locationId = locationRaw is null ? (long?)null : Convert.ToInt64(locationRaw);
                var groupId = groupRaw is null ? (long?)null : Convert.ToInt64(groupRaw);
                var lessonLocation = ClosureApi.ResolveLessonLocation(c, locationId, groupId);
                if (startsAt is { Length: >= 10 } && status != "cancelled" &&
                    ClosureApi.IsClosed(c, startsAt[..10], lessonLocation))
                    return Api.Fail("На этот день действует режим форс-мажора — занятие нельзя запланировать");
                var scheduleChanged = values.ContainsKey("starts_at") || values.ContainsKey("duration_min") ||
                                      values.ContainsKey("trainer_ids") || values.ContainsKey("trainer_id") ||
                                      values.ContainsKey("group_id");
                if (status != "cancelled" && scheduleChanged)
                {
                    var duration = values.TryGetValue("duration_min", out var durRaw)
                        ? Convert.ToInt32(durRaw) : Convert.ToInt32(old["duration_min"]);
                    var trainerCsv = values.TryGetValue("trainer_ids", out var trainersRaw)
                        ? Convert.ToString(trainersRaw) ?? "" : Convert.ToString(old["trainer_ids"]) ?? "";
                    var conflict = OpsApi.LessonConflict(c, startsAt ?? "", duration, trainerCsv, groupId, id);
                    if (conflict is not null && OpsApi.BlockConflicts(c)) return Api.Fail(conflict);
                }
            }
            if (owner.IsAdmin && res.Table == "invoices")
            {
                var old = c.Row("SELECT student_id FROM invoices WHERE id=@id", ("@id", id));
                if (old is null) return Api.Fail("Счёт не найден", 404);
                if (!AdminScope.CanAccessStudent(owner, c, Convert.ToInt64(old["student_id"])))
                    return Api.Fail("Счёт недоступен администратору", 403);
                if (values.TryGetValue("student_id", out var raw) &&
                    !AdminScope.CanAccessStudent(owner, c, Convert.ToInt64(raw)))
                    return Api.Fail("Ученик недоступен администратору", 403);
            }
            if (owner.IsAdmin && res.Table == "announcements")
            {
                var old = c.Row("SELECT location_id FROM announcements WHERE id=@id", ("@id", id));
                if (old is null) return Api.Fail("Объявление не найдено", 404);
                var oldLoc = old["location_id"] is null ? (long?)null : Convert.ToInt64(old["location_id"]);
                if (!AdminScope.CanAccessLocation(owner, c, oldLoc))
                    return Api.Fail("Объявление недоступно администратору", 403);
                if (values.TryGetValue("location_id", out var rawLoc))
                {
                    var newLoc = rawLoc is null ? (long?)null : Convert.ToInt64(rawLoc);
                    if (!AdminScope.CanAccessLocation(owner, c, newLoc))
                        return Api.Fail("Эта площадка недоступна администратору", 403);
                }
            }
            long? oldSlotGroup = null;
            if (res.Table == "schedule_slots")
            {
                var oldSlot = c.Row("SELECT group_id FROM schedule_slots WHERE id=@id", ("@id", id));
                oldSlotGroup = oldSlot?["group_id"] is null ? null : Convert.ToInt64(oldSlot["group_id"]);
            }
            if (values.Count > 0) c.Update(res.Table, id, values);
            ApplyTariffGroups(c, res, body, id);
            if (res.Table == "tariffs" &&
                (values.ContainsKey("direction_id") || values.ContainsKey("duration_min") || values.ContainsKey("active")))
                Pricing.SyncAutoBindingsForTariff(c, id);
            if (res.Table == "groups")
                Pricing.SyncAutoBindings(c, id);
            else if (res.Table == "schedule_slots")
            {
                if (oldSlotGroup is not null) Pricing.SyncAutoBindings(c, oldSlotGroup.Value);
                if (values.TryGetValue("group_id", out var newSlotGroup) && newSlotGroup is not null &&
                    (oldSlotGroup is null || Convert.ToInt64(newSlotGroup) != oldSlotGroup.Value))
                    Pricing.SyncAutoBindings(c, Convert.ToInt64(newSlotGroup));
            }
            Audit.Write(c, owner.Id, "update", res.Table, id, string.Join(",", values.Keys));
            // отмена занятия не должна проходить молча: ученики и родители узнают сразу
            if (lessonCancelledNow) Notify.LessonCancelled(c, id);
            return Api.Ok(new { ok = true });
        });

        app.MapDelete("/api/admin/res/{resource}/{id:long}", (HttpContext ctx, Db db, string resource, long id) =>
        {
            var owner = ctx.Require("owner", "admin");
            if (!TryResource(resource, out var res)) return Api.Fail("Неизвестный раздел", 404);
            if (owner.IsAdmin && !AdminResources.Contains(resource) && !owner.Can(Permissions.ResourceKey(resource)))
                return Api.Fail("Недостаточно прав", 403);
            using var c = db.Open();
            if (owner.IsAdmin && res.Table == "invoices")
            {
                var old = c.Row("SELECT student_id FROM invoices WHERE id=@id", ("@id", id));
                if (old is null) return Api.Fail("Счёт не найден", 404);
                if (!AdminScope.CanAccessStudent(owner, c, Convert.ToInt64(old["student_id"])))
                    return Api.Fail("Счёт недоступен администратору", 403);
            }
            if (owner.IsAdmin && res.Table == "announcements")
            {
                var old = c.Row("SELECT location_id FROM announcements WHERE id=@id", ("@id", id));
                if (old is null) return Api.Fail("Объявление не найдено", 404);
                var loc = old["location_id"] is null ? (long?)null : Convert.ToInt64(old["location_id"]);
                if (!AdminScope.CanAccessLocation(owner, c, loc))
                    return Api.Fail("Объявление недоступно администратору", 403);
            }
            long? deletedSlotGroup = null;
            if (res.Table == "schedule_slots")
            {
                var slot = c.Row("SELECT group_id FROM schedule_slots WHERE id=@id", ("@id", id));
                deletedSlotGroup = slot?["group_id"] is null ? null : Convert.ToInt64(slot["group_id"]);
            }
            if (res.Table is "groups" or "tariffs")
            {
                var column = res.Table == "groups" ? "group_id" : "tariff_id";
                c.Exec($"DELETE FROM group_tariffs WHERE {column}=@id", ("@id", id));
            }
            // удаление будущего занятия для ученика — та же отмена, предупреждаем заранее
            if (res.Table == "lessons" && c.Long("""
                    SELECT COUNT(*) FROM lessons
                    WHERE id=@id AND datetime(starts_at) >= datetime('now','localtime','-1 hour')
                    """, ("@id", id)) > 0)
                Notify.LessonCancelled(c, id);
            c.Delete(res.Table, id);
            if (deletedSlotGroup is not null) Pricing.SyncAutoBindings(c, deletedSlotGroup.Value);
            else if (res.Table == "directions") Pricing.SyncAutoBindings(c);
            Audit.Write(c, owner.Id, "delete", res.Table, id, "");
            return Api.Ok(new { ok = true });
        });

        // ---------- генерация занятий по расписанию ----------
        app.MapPost("/api/admin/lessons/generate", async (HttpContext ctx, Db db) =>
        {
            var owner = ctx.Require("owner");
            var body = await Api.Body(ctx);
            var from = body.Str("from");
            var to = body.Str("to");
            var groupId = body.LngOrNull("group_id");
            if (!DateTime.TryParse(from, out var d1) || !DateTime.TryParse(to, out var d2))
                return Api.Fail("Укажите период");
            if (d2 < d1) return Api.Fail("Дата окончания раньше начала");
            if ((d2 - d1).TotalDays > 180) return Api.Fail("Слишком длинный период (максимум 180 дней)");

            using var c = db.Open();
            var slots = c.Rows("""
                SELECT s.*, g.name AS group_name, g.location_id AS group_location_id
                FROM schedule_slots s JOIN groups g ON g.id=s.group_id
                WHERE s.active=1 AND g.active=1 AND (@g=0 OR s.group_id=@g)
                  AND (s.valid_from='' OR s.valid_from<=@from)
                  AND (s.valid_to='' OR s.valid_to>=@to)
                """, ("@g", groupId ?? 0), ("@from", from), ("@to", to));

            var created = 0;
            var skipped = 0;
            var conflicts = 0;
            using var tx = c.BeginTransaction();
            for (var day = d1.Date; day <= d2.Date; day = day.AddDays(1))
            {
                var weekday = ((int)day.DayOfWeek + 6) % 7;
                foreach (var slot in slots)
                {
                    if (Convert.ToInt32(slot["weekday"]) != weekday) continue;
                    var slotLoc = slot["location_id"] is null ? slot["group_location_id"] : slot["location_id"];
                    var slotLocation = slotLoc is null ? (long?)null : Convert.ToInt64(slotLoc);
                    if (ClosureApi.IsClosed(c, day.ToString("yyyy-MM-dd"), slotLocation))
                    {
                        skipped++;
                        continue;
                    }
                    var startsAt = day.ToString("yyyy-MM-dd") + "T" + (string)slot["start_time"]!;
                    if (c.Long("SELECT COUNT(*) FROM lessons WHERE group_id=@g AND starts_at=@s",
                            ("@g", slot["group_id"]), ("@s", startsAt)) > 0)
                    {
                        skipped++;
                        continue;
                    }
                    var slotTrainerCsv = (string?)slot["trainer_ids"] ?? "";
                    var slotTrainerIds = TrainerLinks.Parse(slotTrainerCsv);
                    if (slotTrainerIds.Count == 0 && slot["trainer_id"] is not null)
                    {
                        slotTrainerIds.Add(Convert.ToInt64(slot["trainer_id"]));
                        slotTrainerCsv = string.Join(",", slotTrainerIds);
                    }
                    var slotConflict = OpsApi.LessonConflict(c, startsAt, Convert.ToInt32(slot["duration_min"]),
                        slotTrainerCsv, Convert.ToInt64(slot["group_id"]), null);
                    if (slotConflict is not null)
                    {
                        conflicts++;
                        skipped++;
                        continue;
                    }
                    c.Insert("lessons", new Dictionary<string, object?>
                    {
                        ["group_id"] = slot["group_id"], ["slot_id"] = slot["id"],
                        ["trainer_id"] = slotTrainerIds.Count > 0 ? slotTrainerIds[0] : null,
                        ["trainer_ids"] = slotTrainerCsv,
                        ["location_id"] = slot["location_id"],
                        ["starts_at"] = startsAt, ["duration_min"] = slot["duration_min"],
                        ["status"] = "planned", ["created_by"] = owner.Id, ["created_at"] = Db.Now()
                    });
                    created++;
                }
            }
            tx.Commit();
            Audit.Write(c, owner.Id, "lessons_generate", "lesson", null, $"{from}—{to}: +{created}, конфликтов {conflicts}");
            return Api.Ok(new { created, skipped, conflicts });
        });

        // ---------- очистка комментариев к занятиям ----------
        app.MapPost("/api/admin/lessons/clear-comments", (HttpContext ctx, Db db) =>
        {
            var owner = ctx.Require("owner");
            using var c = db.Open();
            var cleared = c.Exec("UPDATE lessons SET notice='', updated_at=@now WHERE notice<>''", ("@now", Db.Now()));
            Audit.Write(c, owner.Id, "lessons_clear_comments", "lesson", null, $"cleared={cleared}");
            return Api.Ok(new { cleared });
        });

        // ---------- замена преподавателя в конкретном занятии ----------
        app.MapPost("/api/admin/lessons/{id:long}/substitute", async (HttpContext ctx, Db db, long id) =>
        {
            var staff = ctx.Require("owner", "admin");
            var body = await Api.Body(ctx);
            using var c = db.Open();
            var lesson = c.Row("""
                SELECT id, group_id, location_id, starts_at, duration_min, status, trainer_id, trainer_ids
                FROM lessons WHERE id=@id
                """, ("@id", id));
            if (lesson is null) return Api.Fail("Занятие не найдено", 404);
            if ((string?)lesson["status"] == "cancelled") return Api.Fail("Отменённое занятие не требует замены");
            var groupId = lesson["group_id"] is null ? (long?)null : Convert.ToInt64(lesson["group_id"]);
            var locationId = lesson["location_id"] is null ? (long?)null : Convert.ToInt64(lesson["location_id"]);
            var lessonLocation = ClosureApi.ResolveLessonLocation(c, locationId, groupId);
            if (staff.IsAdmin && !AdminScope.CanAccessLocation(staff, c, lessonLocation))
                return Api.Fail("Занятие недоступно администратору", 403);

            var ids = new List<long>();
            if (body.TryGetValue("trainer_ids", out var raw) && raw.ValueKind == JsonValueKind.Array)
                foreach (var item in raw.EnumerateArray())
                    if (Api.AsId(item) is long parsed) ids.Add(parsed);
            if (ids.Count == 0 && body.LngOrNull("trainer_id") is long single) ids.Add(single);
            ids = ids.Distinct().ToList();
            if (ids.Count == 0) return Api.Fail("Выберите преподавателя");
            if (ids.Count > 5) return Api.Fail("Слишком много преподавателей");

            foreach (var trainerId in ids)
            {
                var exists = c.Long("""
                    SELECT COUNT(*) FROM users u JOIN trainers t ON t.user_id=u.id
                    WHERE u.id=@id AND u.active=1
                    """, ("@id", trainerId));
                if (exists == 0) return Api.Fail("Преподаватель не найден или отключён", 404);
            }

            var csv = string.Join(",", ids);
            var startsAt = (string)lesson["starts_at"]!;
            var duration = Convert.ToInt32(lesson["duration_min"]);
            var conflict = OpsApi.LessonConflict(c, startsAt, duration, csv, groupId, id);
            if (conflict is not null && OpsApi.BlockConflicts(c)) return Api.Fail(conflict);

            var oldTrainerIds = (string?)lesson["trainer_ids"] ?? "";
            c.Exec("""
                UPDATE lessons
                SET trainer_id=@first, trainer_ids=@csv,
                    original_trainer_id=COALESCE(original_trainer_id, trainer_id),
                    substituted_at=@at, updated_at=@at
                WHERE id=@id
                """, ("@first", ids[0]), ("@csv", csv), ("@at", Db.Now()), ("@id", id));

            var names = c.Rows($"SELECT id, full_name FROM users WHERE id IN ({string.Join(",", ids)})")
                .Select(r => (string?)r["full_name"] ?? "")
                .Where(n => n.Length > 0).ToList();
            var lessonTitle = c.Scalar("SELECT name FROM groups WHERE id=@g", ("@g", groupId ?? 0));
            foreach (var trainerId in ids)
                Notify.Add(c, trainerId, "info", "Вы назначены на занятие",
                    $"{(lessonTitle is null ? "Занятие" : $"«{lessonTitle}»")} · {startsAt.Replace('T', ' ')} · {duration} мин. Замена преподавателя.",
                    "#/calendar", $"lesson-sub:{id}:{trainerId}");
            Audit.Write(c, staff.Id, "lesson_substitute", "lesson", id,
                $"{oldTrainerIds} → {csv}");
            return Api.Ok(new { ok = true, trainer_ids = ids, trainer_names = string.Join(", ", names) });
        });

        // ---------- настройки ----------
        app.MapGet("/api/admin/settings", (HttpContext ctx, Db db) =>
        {
            ctx.Require("owner");
            using var c = db.Open();
            var values = c.Rows("SELECT key, value FROM settings ORDER BY key")
                .ToDictionary(r => (string)r["key"]!, r => (string?)r["value"] ?? "");
            // секретный ключ платёжного сервиса наружу не отдаём: только отметку, что он сохранён
            values["yookassa_secret_set"] = values.TryGetValue("yookassa_secret_key", out var secret) && secret.Length > 0 ? "1" : "0";
            values["yookassa_secret_key"] = "";
            return Api.Ok(values);
        });

        app.MapPost("/api/admin/settings", async (HttpContext ctx, Db db) =>
        {
            var owner = ctx.Require("owner");
            var body = await Api.Body(ctx);
            if (body.TryGetValue("yookassa_vat_code", out var vatEl) && vatEl.ValueKind == JsonValueKind.String &&
                !OnlinePayments.ValidVatCode(vatEl.GetString()))
                return Api.Fail("Выберите ставку НДС из списка");
            using var c = db.Open();
            foreach (var kv in body)
            {
                if (kv.Value.ValueKind != JsonValueKind.String) continue;
                if (kv.Key.Equals("yookassa_secret_set", StringComparison.OrdinalIgnoreCase)) continue;
                var value = kv.Value.GetString() ?? "";
                // пустое поле ключа не затирает сохранённый ключ
                if (kv.Key.Equals("yookassa_secret_key", StringComparison.OrdinalIgnoreCase) && value.Trim().Length == 0) continue;
                c.Exec("INSERT INTO settings(key,value) VALUES(@k,@v) ON CONFLICT(key) DO UPDATE SET value=@v",
                    ("@k", kv.Key), ("@v", value));
            }
            Audit.Write(c, owner.Id, "settings_update", "settings", null, string.Join(",", body.Keys));
            return Api.Ok(new { ok = true });
        });

        app.MapPost("/api/admin/settings/defaults", (HttpContext ctx, Db db) =>
        {
            var owner = ctx.Require("owner");
            using var c = db.Open();
            using var tx = c.BeginTransaction();
            foreach (var (key, value) in MainSettingsDefaults)
                c.Exec("INSERT INTO settings(key,value) VALUES(@k,@v) ON CONFLICT(key) DO UPDATE SET value=@v",
                    ("@k", key), ("@v", value));
            tx.Commit();
            Audit.Write(c, owner.Id, "settings_restore", "settings", null, string.Join(",", MainSettingsDefaults.Keys));
            return Api.Ok(new { ok = true, restored = MainSettingsDefaults.Keys });
        });

        // ---------- журнал и резервная копия ----------
        app.MapGet("/api/admin/audit", (HttpContext ctx, Db db) =>
        {
            ctx.Require("owner");
            List<Dictionary<string, object?>> rows;
            using (var c = db.Open())
                rows = c.Rows("""
                    SELECT a.*, u.full_name AS user_name FROM audit_log a LEFT JOIN users u ON u.id=a.user_id
                    ORDER BY a.id DESC LIMIT 300
                    """);
            // операции обслуживания пишутся в отдельный файл: откат заменяет базу
            var dataDir = Path.GetDirectoryName(db.FilePath) ?? ".";
            rows.AddRange(MaintenanceAuditStore.Read(dataDir, 300));
            return Api.Ok(rows
                .OrderByDescending(row => row.TryGetValue("at", out var at) ? Convert.ToString(at) ?? "" : "")
                .Take(300)
                .ToList());
        });

        app.MapGet("/api/admin/backup", (HttpContext ctx, Db db) =>
        {
            ctx.RequireExport("owner");
            var dir = Path.Combine(Path.GetTempPath(), "triada-backup");
            Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, $"triada-{DateTime.Now:yyyy-MM-dd-HHmm}.db");
            if (File.Exists(file)) File.Delete(file);
            using (var c = db.Open())
                c.Exec($"VACUUM INTO '{file.Replace("'", "''")}'");
            var bytes = File.ReadAllBytes(file);
            File.Delete(file);
            return Results.File(bytes, "application/octet-stream", Path.GetFileName(file));
        });
    }

    /// <summary>
    /// Синхронизирует привязку тарифа к группам: в автоматическом режиме группы
    /// подбираются по направлению и длительности занятия, иначе берётся выбор из формы.
    /// </summary>
    private static void ApplyTariffGroups(SqliteConnection c, Resource res, Dictionary<string, JsonElement> body, long tariffId)
    {
        if (res.Table != "tariffs") return;
        if (!body.ContainsKey("auto_groups") && !body.ContainsKey("group_ids")) return;

        c.Exec("DELETE FROM group_tariffs WHERE tariff_id=@t", ("@t", tariffId));
        if (c.Long("SELECT auto_groups FROM tariffs WHERE id=@t", ("@t", tariffId)) == 1)
        {
            Pricing.SyncAutoBindingsForTariff(c, tariffId);
            return;
        }
        if (!body.TryGetValue("group_ids", out var raw)) return;
        IEnumerable<long> ids;
        if (raw.ValueKind == JsonValueKind.Array)
            ids = raw.EnumerateArray().Select(Api.AsId).Where(id => id is not null).Select(id => id!.Value);
        else
            ids = (Convert.ToString(raw) ?? string.Empty)
                .Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(s => long.TryParse(s.Trim(), out var v) ? v : 0)
                .Where(v => v > 0);

        foreach (var groupId in ids.Distinct())
            if (c.Long("SELECT COUNT(*) FROM groups WHERE id=@g", ("@g", groupId)) > 0)
                c.Exec("INSERT OR IGNORE INTO group_tariffs(group_id,tariff_id,auto) VALUES(@g,@t,0)",
                    ("@g", groupId), ("@t", tariffId));
    }

    private static void ApplyTrainerLinks(SqliteConnection c, Resource res, Dictionary<string, JsonElement> body,
        Dictionary<string, object?> values)
    {
        if (res.Table is not ("groups" or "schedule_slots" or "lessons")) return;
        if (!body.ContainsKey("trainer_ids") && !body.ContainsKey("trainer_id")) return;
        var csv = TrainerLinks.FromBody(c, body);
        values["trainer_ids"] = csv;
        values["trainer_id"] = TrainerLinks.PrimaryId(csv);
    }

    private static bool TryResource(string name, out Resource resource)
        => Resources.TryGetValue(name, out resource!);

    private static List<long> ReadLocationIds(Dictionary<string, JsonElement> body)
    {
        if (!body.TryGetValue("location_ids", out var value) || value.ValueKind != JsonValueKind.Array)
            return new List<long>();
        return value.EnumerateArray()
            .Select(Api.AsId)
            .Where(id => id is not null)
            .Select(id => id!.Value)
            .Distinct()
            .ToList();
    }

    private static bool LocationsExist(SqliteConnection c, IEnumerable<long> ids)
        => ids.All(id => c.Long("SELECT COUNT(*) FROM locations WHERE id=@id", ("@id", id)) > 0);

    private static bool IsValidLogin(string login)
        => login.Length is >= 3 and <= 32 && System.Text.RegularExpressions.Regex.IsMatch(login, @"^[a-zA-Z0-9._-]+$");
}
