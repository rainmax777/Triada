using Microsoft.Data.Sqlite;
using Triada.Data;

namespace Triada.Data;

/// <summary>Внутренние уведомления и напоминания сотрудникам.</summary>
public static class Notify
{
    public static bool Enabled(SqliteConnection c)
        => Value(c, "notify_enabled", "1") != "0";

    public static string Value(SqliteConnection c, string key, string fallback)
    {
        var value = c.Scalar("SELECT value FROM settings WHERE key=@k", ("@k", key));
        return value is null ? fallback : Convert.ToString(value) ?? fallback;
    }

    public static int Int(SqliteConnection c, string key, int fallback)
        => int.TryParse(Value(c, key, ""), out var n) ? Math.Clamp(n, 0, 3650) : fallback;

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
        }
        catch (SqliteException) { /* уведомление не должно ломать основную операцию */ }
    }

    /// <summary>Уведомляет владельца и администраторов: заявки, абонементы, объявления.</summary>
    public static int Staff(Db db, string kind, string title, string body, string link = "", string dedupeKey = "")
    {
        using var c = db.Open();
        return Staff(c, kind, title, body, link, dedupeKey);
    }

    public static int Staff(SqliteConnection c, string kind, string title, string body, string link = "", string dedupeKey = "")
        => To(c, new[] { "owner", "admin" }, kind, title, body, link, dedupeKey);

    /// <summary>Только владелец: посещения и решения, которые принимает он один.</summary>
    public static int Owner(SqliteConnection c, string kind, string title, string body, string link = "", string dedupeKey = "")
        => To(c, new[] { "owner" }, kind, title, body, link, dedupeKey);

    /// <summary>
    /// Мониторинг ПК и копий: владельцу и разработчику. Разработчик обслуживает
    /// установку, поэтому получает эти сообщения и в push.
    /// </summary>
    public static int Monitoring(SqliteConnection c, string kind, string title, string body, string link = "", string dedupeKey = "")
        => To(c, new[] { "owner", "developer" }, kind, title, body, link, dedupeKey);

    private static int To(SqliteConnection c, string[] roles, string kind, string title, string body,
        string link, string dedupeKey)
    {
        if (!Enabled(c)) return 0;
        var names = roles.Select((r, i) => (Name: "@r" + i, Value: (object?)r)).ToArray();
        var users = c.Rows($"SELECT id FROM users WHERE role IN ({string.Join(",", names.Select(n => n.Name))}) AND active=1",
                names)
            .Select(r => Convert.ToInt64(r["id"])).Distinct().ToList();
        foreach (var id in users)
            Add(c, id, kind, title, body, link, dedupeKey.Length > 0 ? $"{dedupeKey}:{id}" : "");
        return users.Count;
    }
}
