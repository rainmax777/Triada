using Microsoft.Data.Sqlite;
using Triada.Auth;
using Triada.Data;

namespace Triada.Api;

/// <summary>
/// Ограничение доступа администратора площадками. Если у администратора нет
/// привязок, он, как и раньше, видит всю школу; это сохраняет доступ уже
/// созданному администратору и позволяет владельцу при необходимости сузить его.
/// </summary>
public static class AdminScope
{
    /// <summary>null — вся школа; иначе только перечисленные площадки.</summary>
    public static HashSet<long>? LocationIds(CurrentUser user, SqliteConnection c)
    {
        if (!user.IsAdmin) return null;
        var ids = c.Rows("SELECT location_id FROM admin_locations WHERE user_id=@u", ("@u", user.Id))
            .Select(r => Convert.ToInt64(r["location_id"]))
            .ToHashSet();
        return ids.Count == 0 ? null : ids;
    }

    public static bool CanAccessLocation(CurrentUser user, SqliteConnection c, long? locationId)
    {
        var ids = LocationIds(user, c);
        if (ids is null) return true;
        return locationId is long id && ids.Contains(id);
    }

    public static string LocationFilter(CurrentUser user, SqliteConnection c, string locationExpr,
        string prefix, List<(string Name, object? Value)> args)
    {
        var ids = LocationIds(user, c);
        if (ids is null) return "";
        return $" AND {locationExpr} IN ({InClause(ids, prefix, args)})";
    }

    /// <summary>Площадка ученика или любая его группа должна входить в доступ администратора.</summary>
    public static string StudentInScopeSql(CurrentUser user, SqliteConnection c, string studentIdExpr,
        string prefix, List<(string Name, object? Value)> args)
    {
        var ids = LocationIds(user, c);
        if (ids is null) return "1=1";
        var inClause = InClause(ids, prefix, args);
        var s = "s_" + prefix;
        var e = "e_" + prefix;
        var g = "g_" + prefix;
        return $"""
            ((EXISTS (SELECT 1 FROM students {s} WHERE {s}.user_id={studentIdExpr} AND {s}.location_id IN ({inClause})))
             OR (EXISTS (SELECT 1 FROM enrollments {e} JOIN groups {g} ON {g}.id={e}.group_id
                         WHERE {e}.student_id={studentIdExpr} AND {g}.location_id IN ({inClause}))))
            """;
    }

    public static string StudentFilter(CurrentUser user, SqliteConnection c, string studentIdExpr,
        string prefix, List<(string Name, object? Value)> args)
        => " AND " + StudentInScopeSql(user, c, studentIdExpr, prefix, args);

    /// <summary>Родитель виден, если хотя бы один его ребёнок относится к площадкам администратора.</summary>
    public static string ParentFilter(CurrentUser user, SqliteConnection c, string parentIdExpr,
        string prefix, List<(string Name, object? Value)> args)
    {
        var ids = LocationIds(user, c);
        if (ids is null) return "";
        var pl = "pl_" + prefix;
        var child = ParentChildScopeSql(user, c, pl + ".student_id", prefix + "c", args);
        return $" AND EXISTS (SELECT 1 FROM parent_links {pl} WHERE {pl}.parent_id={parentIdExpr} AND {child})";
    }

    private static string ParentChildScopeSql(CurrentUser user, SqliteConnection c, string studentIdExpr,
        string prefix, List<(string Name, object? Value)> args)
        => StudentInScopeSql(user, c, studentIdExpr, prefix, args);

    public static bool CanAccessStudent(CurrentUser user, SqliteConnection c, long studentId)
    {
        var args = new List<(string Name, object? Value)>();
        var scope = StudentInScopeSql(user, c, "u.id", "access", args);
        var sql = $"SELECT COUNT(*) FROM users u WHERE u.id=@id AND u.role='student' AND {scope}";
        args.Add(("@id", studentId));
        return c.Long(sql, args.ToArray()) > 0;
    }

    public static bool CanAccessParent(CurrentUser user, SqliteConnection c, long parentId)
    {
        var args = new List<(string Name, object? Value)>();
        var filter = ParentFilter(user, c, "u.id", "accessp", args);
        var sql = $"SELECT COUNT(*) FROM users u WHERE u.id=@id AND u.role='parent'{filter}";
        args.Add(("@id", parentId));
        return c.Long(sql, args.ToArray()) > 0;
    }

    public static bool CanAccessUser(CurrentUser user, SqliteConnection c, long userId, string role)
        => role switch
        {
            "student" => CanAccessStudent(user, c, userId),
            "parent" => CanAccessParent(user, c, userId),
            _ => !user.IsAdmin
        };

    public static string InClause(IEnumerable<long> ids, string prefix, List<(string Name, object? Value)> args)
    {
        var names = new List<string>();
        var i = 0;
        foreach (var id in ids)
        {
            var name = $"@{prefix}{i++}";
            names.Add(name);
            args.Add((name, id));
        }
        return names.Count == 0 ? "NULL" : string.Join(",", names);
    }
}