using Microsoft.Data.Sqlite;
using Triada.Data;

namespace Triada.Auth;

/// <summary>Право в карточке администратора или разработчика.</summary>
public sealed record PermissionDef(string Key, string Group, string Label, bool AdminDefault, bool DeveloperDefault);

/// <summary>
/// Точечные права администраторов и разработчиков. Владелец включает и выключает
/// их в карточке сотрудника («Права»); умолчания повторяют прежние правила ролей,
/// поэтому без отметок владельца доступ не меняется. Отметки хранятся в
/// user_permissions, а действующие права попадают в CurrentUser на каждом запросе:
/// снятый раздел закрывается на сервере, а не только в меню.
/// </summary>
public static class Permissions
{
    public static readonly IReadOnlyList<PermissionDef> All = new PermissionDef[]
    {
        new("students", "Администратор", "Ученики и родители: карточки, поиск, пароли", true, false),
        new("invoices", "Администратор", "Счета и оплаты по ним", true, false),
        new("announcements", "Администратор", "Объявления", true, false),
        new("finance", "Администратор", "Платежи, абонементы и заявки на оплату", true, false),
        new("ops", "Администратор", "Пробные, конфликты, лист ожидания и аналитика", true, false),
        new("trainer", "Администратор", "Занятия и ученики преподавателя", true, false),
        new("references", "Администратор", "Справочники, группы, расписание и форс-мажор", false, false),
        new("staff", "Администратор", "Сотрудники, роли и права других", false, false),
        new("exports", "Администратор", "Выгрузки и Excel", false, false),
        new("personal", "Администратор", "Выгрузка персональных данных человека", true, false),
        new("settings", "Администратор", "Настройки школы, журнал и приватность", false, false),
        new("backups", "Администратор", "Копии и восстановление базы", false, false),
        new("updates", "Администратор", "Обновление и откат сборки", false, false),
        new("dev.contacts", "Разработчик", "Телефоны и email в данных школы", false, false),
        new("dev.personal", "Разработчик", "Адрес и медицинские заметки", false, false),
        new("dev.finance", "Разработчик", "Финансы: платежи, суммы, зарплаты и расходы", false, false),
        new("dev.exports", "Разработчик", "Выгрузки и копии данных", false, false),
        new("dev.write", "Разработчик", "Запись школьных данных", false, false)
    };

    private static readonly Dictionary<string, PermissionDef> ByKey =
        All.ToDictionary(def => def.Key, StringComparer.OrdinalIgnoreCase);

    public static PermissionDef? Find(string key) => ByKey.TryGetValue(key, out var def) ? def : null;

    /// <summary>Право относится к этой роли: разделы — администратору, dev.* — разработчику.</summary>
    /// <remarks>
    /// «Операции» у администратора закрыты: раздел доступен только владельцу.
    /// </remarks>
    public static bool IsFor(string role, string key)
        => Find(key) is { } def &&
           (role == "developer") == def.Key.StartsWith("dev.", StringComparison.OrdinalIgnoreCase) &&
           !(role == "admin" && key.Equals("ops", StringComparison.OrdinalIgnoreCase));

    public static IEnumerable<PermissionDef> For(string role) => All.Where(def => IsFor(role, def.Key));

    /// <summary>Раздел школы, к которому относится маршрут; null — общий маршрут.</summary>
    public static string? ForPath(PathString path)
    {
        var p = path.Value ?? "";
        if (p.Length == 0) return null;
        static bool Is(string value, string prefix)
            => value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);

        // у пользователей сначала узкие маршруты: смена роли и выгрузка персональных данных
        if (Is(p, "/api/admin/users/") && p.EndsWith("/role", StringComparison.OrdinalIgnoreCase)) return "staff";
        if (Is(p, "/api/admin/users/") && p.EndsWith("/personal-export", StringComparison.OrdinalIgnoreCase))
            return "personal";
        if (Is(p, "/api/admin/users/") && p.EndsWith("/anonymize", StringComparison.OrdinalIgnoreCase))
            return "settings";
        if (Is(p, "/api/admin/users")) return "students";
        if (Is(p, "/api/admin/res/"))
        {
            var rest = p["/api/admin/res/".Length..];
            var slash = rest.IndexOf('/');
            return ResourceKey(slash >= 0 ? rest[..slash] : rest);
        }
        if (Is(p, "/api/admin/lessons")) return "references";
        if (Is(p, "/api/admin/payments") || Is(p, "/api/admin/subscriptions") ||
            Is(p, "/api/admin/requests") || Is(p, "/api/admin/freeze-requests") ||
            Is(p, "/api/admin/online-payments") ||
            Is(p, "/api/admin/finance")) return "finance";
        if (Is(p, "/api/students/")) return "students";
        if (Is(p, "/api/admin/export")) return "exports";
        if (Is(p, "/api/admin/closures")) return "references";
        if (Is(p, "/api/admin/settings") || Is(p, "/api/admin/audit") || Is(p, "/api/admin/privacy"))
            return "settings";
        if (Is(p, "/api/admin/backup")) return "backups";
        if (Is(p, "/api/admin/releases") || Is(p, "/api/admin/update")) return "updates";
        if (Is(p, "/api/ops")) return "ops";
        if (Is(p, "/api/trainer")) return "trainer";
        return null;
    }

    /// <summary>Раздел универсального CRUD: счета и объявления — свои права, остальное — справочники.</summary>
    public static string ResourceKey(string resource) => resource.ToLowerInvariant() switch
    {
        "invoices" => "invoices",
        "announcements" => "announcements",
        "expenses" => "finance",
        _ => "references"
    };

    /// <summary>Действующие права: умолчание роли, поверх — отметки владельца.</summary>
    public static Dictionary<string, bool> Load(SqliteConnection c, long userId, string role)
    {
        var result = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var developer = role == "developer";
        foreach (var def in All)
            result[def.Key] = IsFor(role, def.Key) && (developer ? def.DeveloperDefault : def.AdminDefault);
        if (role is not ("admin" or "developer")) return result;
        // права, не относящиеся к роли, не применяем даже если они есть в базе
        foreach (var (key, allowed) in Overrides(c, userId))
            if (result.ContainsKey(key) && IsFor(role, key)) result[key] = allowed;
        return result;
    }

    /// <summary>Сохранённые владельцем отметки: только они, без умолчаний роли.</summary>
    public static IEnumerable<(string Key, bool Allowed)> Overrides(SqliteConnection c, long userId)
    {
        foreach (var row in c.Rows("SELECT permission, allowed FROM user_permissions WHERE user_id=@u",
                     ("@u", userId)))
            yield return (Convert.ToString(row["permission"]) ?? "", Convert.ToInt64(row["allowed"]) != 0);
    }
}
