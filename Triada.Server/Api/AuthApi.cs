using Microsoft.Data.Sqlite;
using Triada.Auth;
using Triada.Data;

namespace Triada.Api;

public static class AuthApi
{
    public static void Map(WebApplication app)
    {
        app.MapPost("/api/auth/login", async (HttpContext ctx, AuthService auth, Db db) =>
        {
            var body = await Api.Body(ctx);
            var login = body.Str("login").Trim();
            var password = body.Str("password");
            if (login.Length == 0 || password.Length == 0) return Api.Fail("Введите логин и пароль");

            var ip = ctx.Connection.RemoteIpAddress?.ToString() ?? "local";
            var result = auth.Login(login, password, ctx.Request.Headers.UserAgent.ToString(), ip);
            if (!result.Ok)
            {
                using (var failed = db.Open())
                    Audit.Write(failed, null, "login_failed", "user", null, AuthService.Cut(login, 80));
                if (result.RetryAfter > TimeSpan.Zero)
                {
                    var seconds = (int)Math.Ceiling(result.RetryAfter.TotalSeconds);
                    ctx.Response.Headers.RetryAfter = seconds.ToString();
                    return Api.Fail($"Слишком много неудачных попыток. Повторите через {Math.Max(1, seconds / 60)} мин.", 429);
                }
                return Api.Fail("Неверный логин или пароль", 401);
            }
            var user = result.User!;

            AuthService.SetCookie(ctx, result.Token!);
            using var c = db.Open();
            c.Exec("INSERT INTO audit_log(user_id,action,entity,entity_id,details,at) VALUES(@u,'login','user',@u,'',@at)",
                ("@u", user.Id), ("@at", Db.Now()));
            return Api.Ok(user);
        }).RequireRateLimiting("login").AllowDeveloperWrite();

        app.MapPost("/api/auth/logout", (HttpContext ctx, AuthService auth, Db db) =>
        {
            var token = ctx.Request.Cookies[AuthService.CookieName];
            var user = auth.FromToken(token);
            auth.Logout(token);
            AuthService.ClearCookie(ctx.Response);
            if (user is not null)
            {
                using var c = db.Open();
                c.Exec("INSERT INTO audit_log(user_id,action,entity,entity_id,details,at) VALUES(@u,'logout','user',@u,'',@at)",
                    ("@u", user.Id), ("@at", Db.Now()));
            }
            return Api.Ok(new { ok = true });
        }).AllowDeveloperWrite();

        app.MapGet("/api/auth/me", (HttpContext ctx) =>
        {
            var user = ctx.User();
            return user is null ? Api.Fail("Не авторизован", 401) : Api.Ok(user);
        });

        // Пользователи, чей интерфейс может открыть разработчик (только чтение).
        app.MapGet("/api/dev/users", (HttpContext ctx, Db db) =>
        {
            var user = ctx.Require();
            if (!user.IsDeveloper) return Api.Fail("Доступно только разработчику", 403);
            using var c = db.Open();
            return Api.Ok(c.Rows("""
                SELECT id, role, full_name, login FROM users
                WHERE active=1 AND role IN ('owner','admin','trainer','student','parent')
                ORDER BY CASE role WHEN 'owner' THEN 0 WHEN 'admin' THEN 1 WHEN 'trainer' THEN 2
                          WHEN 'parent' THEN 3 ELSE 4 END, full_name
                """));
        });

        app.MapPost("/api/auth/password", async (HttpContext ctx, Db db) =>
        {
            // доступно и с временным паролем: именно так его и меняют на свой
            var user = ctx.RequireSession();
            var body = await Api.Body(ctx);
            using var c = db.Open();
            var token = ctx.Request.Cookies[AuthService.CookieName];
            var error = ChangeOwnPassword(c, user, body.Str("current"), body.Str("next"), token);
            return error is null ? Api.Ok(new { ok = true }) : Api.Fail(error);
        }).AllowDeveloperWrite();
    }

    /// <summary>Смена своего пароля; снимает признак временного пароля. null — успех.</summary>
    public static string? ChangeOwnPassword(SqliteConnection c, CurrentUser user, string current, string next,
        string? keepToken = null)
    {
        if (next.Length < 6) return "Новый пароль должен быть не короче 6 символов";
        if (next.Length > 256) return "Пароль слишком длинный";
        if (next.Trim().Length == 0) return "Пароль не может состоять из пробелов";
        if (next == current) return "Новый пароль должен отличаться от текущего";

        // пароль меняется у самого разработчика, даже если открыт чужой кабинет
        var id = user.RealId;
        var row = c.Row("SELECT password_hash, password_salt FROM users WHERE id=@id", ("@id", id));
        if (row is null) return "Пользователь не найден";
        if (!AuthService.Verify(current, (string)row["password_hash"]!, (string)row["password_salt"]!))
            return "Текущий пароль неверный";

        var (hash, salt) = AuthService.HashPassword(next);
        c.Exec("UPDATE users SET password_hash=@h, password_salt=@s, must_change_password=0 WHERE id=@id",
            ("@h", hash), ("@s", salt), ("@id", id));
        // смена пароля закрывает остальные входы: текущее устройство остаётся в системе
        if (!string.IsNullOrEmpty(keepToken))
            c.Exec("DELETE FROM sessions WHERE user_id=@id AND token<>@t",
                ("@id", id), ("@t", keepToken));
        else
            c.Exec("DELETE FROM sessions WHERE user_id=@id", ("@id", id));
        Audit.Write(c, id, "password_change", "user", id,
            string.IsNullOrEmpty(keepToken) ? "все сеансы закрыты" : "остальные сеансы закрыты");
        return null;
    }
}

public static class Audit
{
    // адрес запроса на время одного HTTP-запроса: журнал должен показывать, откуда пришло изменение
    private static readonly AsyncLocal<string?> RequestIp = new();

    public static void SetRequestIp(string? ip)
        => RequestIp.Value = string.IsNullOrWhiteSpace(ip) ? "" : ip.Trim();

    public static void Write(Microsoft.Data.Sqlite.SqliteConnection c, long? userId, string action, string entity = "", long? entityId = null, string details = "")
    {
        var ip = RequestIp.Value;
        if (!string.IsNullOrEmpty(ip)) details = details.Length > 0 ? details + " · ip: " + ip : "ip: " + ip;
        c.Exec("INSERT INTO audit_log(user_id,action,entity,entity_id,details,at) VALUES(@u,@a,@e,@i,@d,@t)",
            ("@u", userId), ("@a", action), ("@e", entity), ("@i", entityId), ("@d", details), ("@t", Db.Now()));
    }
}
