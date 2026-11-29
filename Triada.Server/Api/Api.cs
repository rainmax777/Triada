using System.Text.Json;
using Triada.Auth;

namespace Triada.Api;

public static class Api
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static IResult Ok(object? data) => Results.Json(data, Json);
    public static IResult Fail(string message, int status = 400) =>
        Results.Json(new { error = message }, Json, statusCode: status);

    public static CurrentUser? User(this HttpContext ctx) =>
        ctx.RequestServices.GetRequiredService<AuthService>().FromContext(ctx);

    public static CurrentUser Require(this HttpContext ctx, params string[] roles)
    {
        var user = RequireSession(ctx, roles);
        // с временным паролем работать нельзя, пока пользователь его не сменил
        if (user.MustChangePassword && !user.IsDeveloper)
            throw new ApiException("Сначала смените временный пароль", 403);
        return user;
    }

    /// <summary>Проверка сессии и роли без запрета на работу с временным паролем.</summary>
    public static CurrentUser RequireSession(this HttpContext ctx, params string[] roles)
    {
        var user = ctx.User();
        if (user is null) throw new ApiException("Нужно войти в систему", 401);
        if (user.IsDeveloper) return user;
        if (roles.Length > 0 && !roles.Contains(user.Role)) throw new ApiException("Недостаточно прав", 403);
        return user;
    }

    /// <summary>
    /// Маршруты обслуживания, на которые разработчику разрешена запись:
    /// обновление и откат сборки, копии и восстановление базы.
    /// Список точный — новый маршрут не получает разрешение автоматически.
    /// Изменение школьных данных остаётся запрещённым.
    /// </summary>
    private static readonly HashSet<string> DeveloperMaintenance = new(StringComparer.OrdinalIgnoreCase)
    {
        "/api/admin/update/upload",
        "/api/admin/update/install",
        "/api/admin/update/rollback",
        "/api/admin/update/delete",
        "/api/admin/releases/settings",
        "/api/admin/releases/check",
        "/api/admin/releases/install",
        "/api/admin/backups/run",
        "/api/admin/backups/upload",
        "/api/admin/backups/restore"
    };

    /// <summary>Можно ли разработчику писать по этому пути: ошибки, вход и обслуживание.</summary>
    public static bool IsDeveloperWriteAllowed(PathString path)
        => DeveloperMaintenance.Contains(path.Value ?? "")
            || path.StartsWithSegments("/api/feedback")
            || path == "/api/auth/password"
            || path == "/api/auth/logout"
            || path == "/api/auth/login";

    public static async Task<Dictionary<string, JsonElement>> Body(HttpContext ctx)
    {
        if (!ctx.Request.HasJsonContentType()) throw new ApiException("Ожидается JSON", 415);
        try
        {
            using var doc = await JsonDocument.ParseAsync(ctx.Request.Body);
            var d = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in doc.RootElement.EnumerateObject()) d[p.Name] = p.Value.Clone();
            return d;
        }
        catch (JsonException)
        {
            throw new ApiException("Некорректный JSON", 400);
        }
    }

    public static string Str(this Dictionary<string, JsonElement> d, string key, string fallback = "")
        => d.TryGetValue(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? fallback : fallback;

    public static string? StrOrNull(this Dictionary<string, JsonElement> d, string key)
        => d.TryGetValue(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    public static long Lng(this Dictionary<string, JsonElement> d, string key, long fallback = 0)
    {
        if (!d.TryGetValue(key, out var v)) return fallback;
        return v.ValueKind switch
        {
            JsonValueKind.Number when v.TryGetInt64(out var l) => l,
            JsonValueKind.String when long.TryParse(v.GetString(), out var p) => p,
            _ => fallback
        };
    }

    public static long? LngOrNull(this Dictionary<string, JsonElement> d, string key)
    {
        if (!d.TryGetValue(key, out var v) || v.ValueKind is JsonValueKind.Null) return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var l)) return l > 0 ? l : null;
        if (v.ValueKind == JsonValueKind.String && long.TryParse(v.GetString(), out var p)) return p > 0 ? p : null;
        return null;
    }

    public static double Dbl(this Dictionary<string, JsonElement> d, string key, double fallback = 0)
    {
        if (!d.TryGetValue(key, out var v)) return fallback;
        return v.ValueKind switch
        {
            JsonValueKind.Number when v.TryGetDouble(out var x) => x,
            JsonValueKind.String when double.TryParse(v.GetString(), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var x) => x,
            _ => fallback
        };
    }

    public static bool Bool(this Dictionary<string, JsonElement> d, string key, bool fallback = false)
    {
        if (!d.TryGetValue(key, out var v)) return fallback;
        return v.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number => v.TryGetInt64(out var l) && l != 0,
            _ => fallback
        };
    }

    public static object? ToDb(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.String => e.GetString(),
        JsonValueKind.Number => e.TryGetInt64(out var l) ? l : e.GetDouble(),
        JsonValueKind.True => 1L,
        JsonValueKind.False => 0L,
        JsonValueKind.Null => null,
        _ => e.GetRawText()
    };

    public static long? AsId(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.Number when e.TryGetInt64(out var l) && l > 0 => l,
        JsonValueKind.String when long.TryParse(e.GetString(), out var p) && p > 0 => p,
        _ => null
    };
}

public sealed class ApiException : Exception
{
    public int Status { get; }
    public ApiException(string message, int status = 400) : base(message) => Status = status;
}
