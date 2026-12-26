using Microsoft.Data.Sqlite;
using Triada.Data;

namespace Triada.Data;

/// <summary>Внутренние уведомления и напоминания сотрудникам, ученикам и родителям.</summary>
public static class Notify
{
    /// <summary>Событие каталога: ключ, понятное название, подсказка и роли по умолчанию.</summary>
    public sealed record Event(string Key, string Title, string Hint, string[] Roles);

    /// <summary>
    /// Каталог событий. Порядок задаёт вид матрицы в «Настройке сообщений»;
    /// роли по умолчанию можно сузить (но не расширить) настройками.
    /// </summary>
    public static readonly Event[] Events =
    {
        new("monitoring", "Мониторинг ПК", "Память, процессор, свободное место на диске", new[] { "owner", "developer" }),
        new("backup", "Резервные копии", "Копия не создана или устарела", new[] { "owner", "developer" }),
        new("attendance", "Не отмечены посещения", "Занятия без отметок; преподаватель видит только свои", new[] { "owner", "admin", "trainer" }),
        new("attendance_confirm", "Подтверждение посещений", "Напоминание ученику и родителям о прошедших занятиях без подтверждения", new[] { "student", "parent" }),
        new("requests", "Заявки на оплату", "Заявки ждут решения", new[] { "owner", "admin" }),
        new("freezes", "Заморозка абонемента", "Заявки на заморозку и решения администратора", new[] { "owner", "admin", "student", "parent" }),
        new("homework", "Домашние задания", "Новое задание от преподавателя", new[] { "student", "parent" }),
        new("subscriptions", "Абонементы заканчиваются", "Напоминания ученику, родителям и сотрудникам", new[] { "owner", "admin" }),
        new("trials", "Пробные занятия", "Пробные на сегодня", new[] { "owner", "admin" }),
        new("payments", "Оплаты приняты", "Ученику и родителям после внесения оплаты", new[] { "student", "parent" }),
        new("online_payments", "Онлайн-оплаты", "Оплата в кабинете прошла, не прошла или отменена", new[] { "owner", "admin" }),
        new("lessons", "Отмена занятий", "Форс-мажор и отменённые занятия", new[] { "student", "parent", "trainer" }),
        new("announcements", "Объявления", "Новое объявление школы", new[] { "student", "parent", "trainer" }),
        new("test", "Тестовые сообщения", "Проверка доставки из «Настройки сообщений»", new[] { "owner", "admin", "developer", "trainer", "student", "parent" }),
        new("general", "Прочие служебные", "Смена роли, назначения, прочие сообщения", new[] { "owner", "admin", "developer", "trainer" })
    };

    public static Event? Find(string key)
        => Events.FirstOrDefault(e => string.Equals(e.Key, key, StringComparison.OrdinalIgnoreCase));

    public static bool Enabled(SqliteConnection c)
        => Value(c, "notify_enabled", "1") != "0";

    /// <summary>Подтверждение посещений прошедших занятий: галочка в настройках школы.
    /// Настройки нет — считаем, что включено.</summary>
    public static bool ConfirmEnabled(SqliteConnection c)
        => Value(c, "attendance_confirm_enabled", "1") != "0";

    public static string Value(SqliteConnection c, string key, string fallback)
    {
        var value = c.Scalar("SELECT value FROM settings WHERE key=@k", ("@k", key));
        return value is null ? fallback : Convert.ToString(value) ?? fallback;
    }

    public static int Int(SqliteConnection c, string key, int fallback)
        => int.TryParse(Value(c, key, ""), out var n) ? Math.Clamp(n, 0, 3650) : fallback;

    /// <summary>Сколько уведомлений храним у человека: 0 — без ограничения.</summary>
    public static int KeepLimit(SqliteConnection c) => Int(c, "notify_keep", 200);

    /// <summary>Автоматическое ограничение: оставляет только последние уведомления человека.</summary>
    public static int Trim(SqliteConnection c, long userId)
    {
        var keep = KeepLimit(c);
        if (keep <= 0 || userId <= 0) return 0;
        var total = Convert.ToInt64(c.Scalar("SELECT COUNT(*) FROM notifications WHERE user_id=@u",
            ("@u", userId)) ?? 0L);
        if (total <= keep) return 0;
        return c.Exec("""
            DELETE FROM notifications
            WHERE user_id=@u AND id NOT IN (
              SELECT id FROM notifications WHERE user_id=@u ORDER BY id DESC LIMIT @n)
            """, ("@u", userId), ("@n", keep));
    }

    /// <summary>Та же уборка сразу для всех: вызывается после смены ограничения.</summary>
    public static int TrimAll(SqliteConnection c, int keep)
    {
        if (keep <= 0) return 0;
        return c.Exec("""
            DELETE FROM notifications WHERE id IN (
              SELECT id FROM (
                SELECT id, ROW_NUMBER() OVER (PARTITION BY user_id ORDER BY id DESC) AS rn
                FROM notifications
              ) WHERE rn > @n)
            """, ("@n", keep));
    }

    /// <summary>Роли, которым сейчас положено событие: настройка матрицы или роли каталога.</summary>
    public static string[] RolesFor(SqliteConnection c, string evt)
    {
        var saved = Value(c, "notify_roles_" + evt, "").Trim();
        if (saved.Length == 0) return Find(evt)?.Roles ?? Array.Empty<string>();
        var roles = saved.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(Roles.Contains).Distinct().ToArray();
        return roles.Length > 0 ? roles : Array.Empty<string>();
    }

    public static readonly string[] Roles = { "owner", "admin", "developer", "trainer", "student", "parent" };

    /// <summary>Личная настройка: нет строки — событие включено, 0 — выключено самим человеком.</summary>
    public static bool Allows(SqliteConnection c, string evt, long userId)
    {
        var value = c.Scalar("SELECT enabled FROM notification_prefs WHERE user_id=@u AND evt=@e",
            ("@u", userId), ("@e", evt));
        return value is null || Convert.ToInt64(value) != 0;
    }

    /// <summary>Добавляет уведомление; dedupe_key не даёт повторять одно и то же.</summary>
    public static void Add(SqliteConnection c, long userId, string kind, string title, string body,
        string link = "", string dedupeKey = "")
    {
        if (userId <= 0) return;
        try
        {
            c.Exec("""
                INSERT OR IGNORE INTO notifications(user_id, kind, title, body, link, dedupe_key, created_at)
                VALUES(@u, @k, @t, @b, @l, @d, @n)
                """,
                ("@u", userId), ("@k", kind), ("@t", title), ("@b", body), ("@l", link),
                ("@d", dedupeKey), ("@n", Db.Now()));
            Trim(c, userId);
            PushSignal.Pulse();
        }
        catch (SqliteException) { /* уведомление не должно ломать основную операцию */ }
    }

    /// <summary>Ссылка по роли: разделы персонала остальным ролям недоступны,
    /// но личный кабинет («#/me…») открыт всегда.</summary>
    public static string LinkFor(string role, string staffLink)
        => role is "owner" or "admin" or "developer" ? staffLink
           : staffLink.StartsWith("#/me", StringComparison.Ordinal) ? staffLink
           : "#/notifications";

    /// <summary>Уведомление по событию: роли берутся из матрицы, личные отказы учитываются.</summary>
    public static int Send(SqliteConnection c, string evt, string[] roles, string kind, string title, string body,
        string link = "", string dedupeKey = "")
    {
        if (!Enabled(c)) return 0;
        var audience = RolesFor(c, evt);
        var allowed = roles.Where(r => audience.Contains(r)).Distinct().ToArray();
        if (allowed.Length == 0) return 0;

        var names = allowed.Select((r, i) => (Name: "@r" + i, Value: (object?)r)).ToArray();
        var users = c.Rows($"SELECT id, role FROM users WHERE role IN ({string.Join(",", names.Select(n => n.Name))}) AND active=1",
                names)
            .Select(r => (Id: Convert.ToInt64(r["id"]), Role: Convert.ToString(r["role"]) ?? ""))
            .ToList();

        var sent = 0;
        foreach (var (id, role) in users)
        {
            if (!Allows(c, evt, id)) continue;
            Add(c, id, kind, title, body, LinkFor(role, link),
                dedupeKey.Length > 0 ? $"{dedupeKey}:{id}" : "");
            sent++;
        }
        return sent;
    }

    /// <summary>Уведомление конкретным пользователям (например, ученику и его родителям).</summary>
    public static int SendUsers(SqliteConnection c, string evt, IEnumerable<long> userIds, string kind,
        string title, string body, string link = "#/notifications", string dedupeKey = "")
    {
        if (!Enabled(c)) return 0;
        var audience = RolesFor(c, evt);
        if (audience.Length == 0) return 0;
        var sent = 0;
        foreach (var id in userIds.Distinct())
        {
            var role = Convert.ToString(c.Scalar("SELECT role FROM users WHERE id=@id AND active=1", ("@id", id))) ?? "";
            if (role.Length == 0 || !audience.Contains(role)) continue;
            if (!Allows(c, evt, id)) continue;
            Add(c, id, kind, title, body, LinkFor(role, link), dedupeKey.Length > 0 ? $"{dedupeKey}:{id}" : "");
            sent++;
        }
        return sent;
    }

    /// <summary>Ученик и его родители.</summary>
    public static int StudentFamily(SqliteConnection c, long studentId, string evt, string kind, string title,
        string body, string dedupeKey = "", string link = "#/notifications")
    {
        var ids = new List<long> { studentId };
        ids.AddRange(c.Rows("SELECT parent_id FROM parent_links WHERE student_id=@s", ("@s", studentId))
            .Select(r => Convert.ToInt64(r["parent_id"])));
        return SendUsers(c, evt, ids, kind, title, body, link, dedupeKey);
    }

    /// <summary>Ученики группы и их родители: задания, отмена занятия.</summary>
    public static int GroupFamily(SqliteConnection c, long groupId, string evt, string kind, string title,
        string body, string dedupeKey = "", string link = "#/notifications")
    {
        var ids = c.Rows("""
            SELECT student_id AS id FROM enrollments WHERE group_id=@g AND active=1
            UNION
            SELECT p.parent_id AS id FROM enrollments e JOIN parent_links p ON p.student_id=e.student_id
            WHERE e.group_id=@g AND e.active=1
            """, ("@g", groupId)).Select(r => Convert.ToInt64(r["id"]));
        return SendUsers(c, evt, ids, kind, title, body, link, dedupeKey);
    }

    /// <summary>Ученики и родители одной площадки: отмена занятий, форс-мажор.</summary>
    public static int LocationFamily(SqliteConnection c, string evt, long locationId, string kind,
        string title, string body, string dedupeKey = "")
    {
        var ids = c.Rows("""
            SELECT e.student_id AS id FROM enrollments e JOIN groups g ON g.id=e.group_id
            WHERE e.active=1 AND g.location_id=@l
            UNION
            SELECT p.parent_id FROM parent_links p WHERE p.student_id IN (
              SELECT e.student_id FROM enrollments e JOIN groups g ON g.id=e.group_id
              WHERE e.active=1 AND g.location_id=@l)
            """, ("@l", locationId)).Select(r => Convert.ToInt64(r["id"]));
        return SendUsers(c, evt, ids, kind, title, body, "#/notifications", dedupeKey);
    }

    /// <summary>Отмена одного занятия: ученикам группы и их родителям.</summary>
    public static int LessonCancelled(SqliteConnection c, long lessonId)
    {
        var lesson = c.Row("""
            SELECT l.id, l.starts_at, l.notice, l.group_id, g.name AS group_name
            FROM lessons l LEFT JOIN groups g ON g.id = l.group_id
            WHERE l.id=@id
            """, ("@id", lessonId));
        if (lesson is null || lesson["group_id"] is null) return 0;

        var groupName = Convert.ToString(lesson["group_name"]) ?? "";
        var startsAt = Convert.ToString(lesson["starts_at"]) ?? "";
        var when = startsAt.Length >= 16 ? startsAt[..16].Replace('T', ' ') : startsAt;
        var body = (groupName.Length > 0 ? $"«{groupName}» · {when}" : when) + " — занятие отменено.";
        var notice = (Convert.ToString(lesson["notice"]) ?? "").Trim();
        if (notice.Length > 0) body += " " + notice;

        // ключ включает время занятия: перенесённое и снова отменённое сообщение придёт заново
        return GroupFamily(c, Convert.ToInt64(lesson["group_id"]), "lessons", "warning", "Занятие отменено", body,
            $"lesson-cancelled:{lessonId}:{startsAt}", "#/notifications");
    }

    /// <summary>Объявление школы: кому именно его показывать.</summary>
    public static int Announcement(SqliteConnection c, long announcementId, string title, string audience,
        long? groupId)
    {
        const string body = "Откройте «Объявления», чтобы прочитать полностью.";
        var dedupe = $"announcement:{announcementId}";
        if (audience == "group" && groupId is long gid)
        {
            var ids = c.Rows("""
                SELECT student_id AS id FROM enrollments WHERE group_id=@g AND active=1
                UNION SELECT p.parent_id FROM enrollments e JOIN parent_links p ON p.student_id=e.student_id
                      WHERE e.group_id=@g AND e.active=1
                """, ("@g", gid)).Select(r => Convert.ToInt64(r["id"]));
            return SendUsers(c, "announcements", ids, "info", title, body, "#/notifications", dedupe);
        }
        var roles = audience switch
        {
            "trainers" => new[] { "trainer" },
            "students" => new[] { "student" },
            "parents" => new[] { "parent" },
            _ => new[] { "student", "parent", "trainer" }
        };
        return Send(c, "announcements", roles, "info", title, body, "#/notifications", dedupe);
    }

    /// <summary>Уведомляет владельца и администраторов: заявки, абонементы, объявления.</summary>
    public static int Staff(Db db, string kind, string title, string body, string link = "", string dedupeKey = "",
        string evt = "general")
    {
        using var c = db.Open();
        return Staff(c, kind, title, body, link, dedupeKey, evt);
    }

    public static int Staff(SqliteConnection c, string kind, string title, string body, string link = "",
        string dedupeKey = "", string evt = "general")
        => Send(c, evt, new[] { "owner", "admin" }, kind, title, body, link, dedupeKey);

    /// <summary>Только владелец: посещения и решения, которые принимает он один.</summary>
    public static int Owner(SqliteConnection c, string kind, string title, string body, string link = "",
        string dedupeKey = "", string evt = "general")
        => Send(c, evt, new[] { "owner" }, kind, title, body, link, dedupeKey);

    /// <summary>
    /// Мониторинг ПК и копий: владельцу и разработчику. Разработчик обслуживает
    /// установку, поэтому получает эти сообщения и в push.
    /// </summary>
    public static int Monitoring(SqliteConnection c, string kind, string title, string body, string link = "",
        string dedupeKey = "", string evt = "monitoring")
        => Send(c, evt, new[] { "owner", "developer" }, kind, title, body, link, dedupeKey);
}
