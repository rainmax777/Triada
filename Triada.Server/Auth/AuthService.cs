using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Triada.Api;
using Triada.Data;

namespace Triada.Auth;

public sealed record LoginResult(CurrentUser? User, string? Token, TimeSpan RetryAfter = default)
{
    public bool Ok => User is not null;
}

public sealed record CurrentUser(long Id, string Role, string Name, string Login, string Phone, string Email,
    long? ActualId = null, string? ActualRole = null, bool MustChangePassword = false,
    IReadOnlyDictionary<string, bool>? Permissions = null, bool CanPay = false, string UiPrefs = "")
{
    public bool IsDeveloper => (ActualRole ?? Role) == "developer";
    public long RealId => ActualId ?? Id;
    public bool IsOwner => Role == "owner";
    public bool IsAdmin => Role == "admin";
    public bool CanManage => IsDeveloper || IsOwner || IsAdmin;

    /// <summary>Право из карточки: умолчание роли или отметка владельца.</summary>
    public bool Can(string permission)
        => Permissions is not null && Permissions.TryGetValue(permission, out var allowed) && allowed;
    public bool IsTrainer => Role == "trainer";
    public bool IsStudent => Role == "student";
    public bool IsParent => Role == "parent";

    /// <summary>
    /// Проверка роли с учётом иерархии: владелец включает права администратора
    /// и преподавателя, администратор — права преподавателя. Обратное неверно:
    /// администратор не получает доступ владельца (деньги, копии, настройки).
    /// </summary>
    public bool InRole(string role) => role switch
    {
        "developer" => IsDeveloper,
        "owner" => IsOwner,
        "admin" => IsOwner || IsAdmin,
        "trainer" => IsOwner || IsAdmin || IsTrainer,
        _ => Role == role
    };
}

/// <summary>Пароли, сессии и проверка прав по cookie.</summary>
public sealed class AuthService
{
    public const string CookieName = "triada_session";
    private const int Iterations = 120_000;
    private const int MaxLoginLength = 120;
    private const int MaxPasswordLength = 256;
    private static readonly TimeSpan FailWindow = TimeSpan.FromMinutes(15);
    // проверка «пустого» пароля выравнивает время ответа для несуществующих логинов
    private static readonly (string Hash, string Salt) Dummy = HashPassword("triada-timing-equalizer");
    private readonly Db _db;

    public AuthService(Db db) => _db = db;

    public static (string Hash, string Salt) HashPassword(string password, string? salt = null)
    {
        var saltBytes = salt is null ? RandomNumberGenerator.GetBytes(16) : Convert.FromBase64String(salt);
        var hash = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), saltBytes, Iterations, HashAlgorithmName.SHA256, 32);
        return (Convert.ToBase64String(hash), Convert.ToBase64String(saltBytes));
    }

    public static bool Verify(string password, string hash, string salt)
    {
        try
        {
            var (h, _) = HashPassword(password, salt);
            return CryptographicOperations.FixedTimeEquals(Convert.FromBase64String(h), Convert.FromBase64String(hash));
        }
        catch { return false; }
    }

    public LoginResult Login(string login, string password, string userAgent, string ip)
    {
        login = login.Trim();
        // слишком длинные значения не проверяем: незачем тратить CPU на хеширование
        if (login.Length is 0 or > MaxLoginLength || password.Length is 0 or > MaxPasswordLength)
            return new LoginResult(null, null);

        var now = DateTime.UtcNow;
        var ipKey = "ip:" + Cut(string.IsNullOrWhiteSpace(ip) ? "local" : ip, 100);
        var loginKey = "login:" + login.ToLowerInvariant();

        using var c = _db.Open();

        var locked = LockRemaining(c, ipKey, now);
        if (locked > TimeSpan.Zero) return new LoginResult(null, null, locked);
        locked = LockRemaining(c, loginKey, now);
        if (locked > TimeSpan.Zero) return new LoginResult(null, null, locked);

        var row = c.Row(
            "SELECT * FROM users WHERE lower(login)=lower(@l) OR phone=@l OR lower(email)=lower(@l) LIMIT 1",
            ("@l", login));

        // единый ответ и примерно одинаковое время для «нет такого» и «неверный пароль»
        if (row is null || Convert.ToInt64(row["active"]) != 1)
        {
            Verify(password, Dummy.Hash, Dummy.Salt);
            RegisterFail(c, ipKey, now);
            RegisterFail(c, loginKey, now);
            return new LoginResult(null, null);
        }
        if (!Verify(password, (string)row["password_hash"]!, (string)row["password_salt"]!))
        {
            var left = RegisterFail(c, ipKey, now);
            RegisterFail(c, loginKey, now);
            return new LoginResult(null, null, left);
        }

        ClearFailures(c, ipKey);
        ClearFailures(c, loginKey);

        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        c.Exec("INSERT INTO sessions(token,user_id,created_at,expires_at,user_agent,ip,last_seen_at) VALUES(@t,@u,@c,@e,@ua,@ip,@c)",
            ("@t", token), ("@u", row["id"]), ("@c", Db.Now()),
            ("@e", DateTime.Now.AddDays(30).ToString("yyyy-MM-dd HH:mm:ss")),
            ("@ua", Cut(userAgent, 250)), ("@ip", Cut(ip, 60)));
        c.Exec("UPDATE users SET last_seen_at=@n, last_ip=@ip WHERE id=@u",
            ("@n", Db.Now()), ("@ip", Cut(ip, 60)), ("@u", row["id"]));
        // каждый вход добавляет сессию: убираем просроченные и лишние входы этого пользователя
        Sessions.PruneExpired(c);
        Sessions.TrimPerUser(c, Convert.ToInt64(row["id"]));
        c.Exec("DELETE FROM login_throttle WHERE updated_at < @cut", ("@cut", now.AddDays(-7).ToString("yyyy-MM-dd HH:mm:ss")));
        return new LoginResult(ToUser(c, row), token);
    }

    /// <summary>Сколько ещё действует блокировка ключа (IP или логина).</summary>
    private static TimeSpan LockRemaining(SqliteConnection c, string key, DateTime now)
    {
        var row = c.Row("SELECT locked_until FROM login_throttle WHERE key=@k", ("@k", key));
        if (row is null) return TimeSpan.Zero;
        if (!DateTime.TryParse((string?)row["locked_until"], out var until)) return TimeSpan.Zero;
        var left = until - now;
        return left > TimeSpan.Zero ? left : TimeSpan.Zero;
    }

    /// <summary>Записывает неудачную попытку и, начиная с пятой, временно блокирует ключ.</summary>
    private static TimeSpan RegisterFail(SqliteConnection c, string key, DateTime now)
    {
        var fails = 1;
        var first = now;
        var row = c.Row("SELECT fails, first_at FROM login_throttle WHERE key=@k", ("@k", key));
        if (row is not null && DateTime.TryParse((string?)row["first_at"], out var prev) && now - prev < FailWindow)
        {
            fails = Convert.ToInt32(row["fails"]) + 1;
            first = prev;
        }

        var lockFor = fails switch
        {
            >= 30 => TimeSpan.FromHours(24),
            >= 20 => TimeSpan.FromHours(12),
            >= 15 => TimeSpan.FromHours(2),
            >= 10 => TimeSpan.FromMinutes(30),
            >= 5 => TimeSpan.FromMinutes(5),
            _ => TimeSpan.Zero
        };
        var lockedUntil = lockFor > TimeSpan.Zero ? now.Add(lockFor) : now;

        c.Exec("""
            INSERT INTO login_throttle(key,fails,first_at,locked_until,updated_at)
            VALUES(@k,@f,@first,@until,@now)
            ON CONFLICT(key) DO UPDATE SET fails=@f, first_at=@first, locked_until=@until, updated_at=@now
            """,
            ("@k", key), ("@f", fails),
            ("@first", first.ToString("yyyy-MM-dd HH:mm:ss")),
            ("@until", lockedUntil.ToString("yyyy-MM-dd HH:mm:ss")),
            ("@now", now.ToString("yyyy-MM-dd HH:mm:ss")));
        return lockFor;
    }

    private static void ClearFailures(SqliteConnection c, string key)
        => c.Exec("DELETE FROM login_throttle WHERE key=@k", ("@k", key));

    public void Logout(string? token)
    {
        if (string.IsNullOrEmpty(token)) return;
        using var c = _db.Open();
        c.Exec("DELETE FROM sessions WHERE token=@t", ("@t", token));
    }

    public CurrentUser? FromToken(string? token)
    {
        if (string.IsNullOrWhiteSpace(token)) return null;
        using var c = _db.Open();
        var row = c.Row("""
            SELECT u.*, s.ip AS session_ip FROM sessions s JOIN users u ON u.id = s.user_id
            WHERE s.token=@t AND s.expires_at > @n AND u.active=1
            """, ("@t", token), ("@n", Db.Now()));
        if (row is null) return null;
        // отметка реальной активности для мониторинга: не чаще раза в минуту на сессию;
        // запись в users только когда сессия действительно обновилась — иначе на каждый
        // запрос приходились бы лишние записи в базу
        var cut = DateTime.Now.AddSeconds(-60).ToString("yyyy-MM-dd HH:mm:ss");
        var touched = c.Exec("UPDATE sessions SET last_seen_at=@n WHERE token=@t AND last_seen_at < @cut",
            ("@n", Db.Now()), ("@t", token), ("@cut", cut));
        // время и адрес храним и у пользователя: сессии удаляются, а история активности нужна
        if (touched > 0)
            c.Exec("""
                UPDATE users SET last_seen_at=@n,
                       last_ip=CASE WHEN @ip='' THEN last_ip ELSE @ip END
                WHERE id=@u
                """, ("@n", Db.Now()), ("@ip", Convert.ToString(row["session_ip"]) ?? ""),
                ("@u", row["id"]));
        return ToUser(c, row);
    }

    public CurrentUser? FromContext(HttpContext ctx)
    {
        if (ctx.Items.TryGetValue("user", out var cached)) return cached as CurrentUser;
        var user = FromToken(ctx.Request.Cookies[CookieName]);
        if (user?.IsDeveloper == true)
            user = ApplyDeveloperView(user, _db,
                ctx.Request.Headers["X-Triada-View-User"].ToString(),
                ctx.Request.Headers["X-Triada-View-Role"].ToString());
        ctx.Items["user"] = user;
        return user;
    }

    /// <summary>
    /// Разработчик может посмотреть интерфейс другой роли или конкретного
    /// пользователя. Он остаётся разработчиком (и не получает права на запись),
    /// но чтение идёт от выбранного пользователя. Переключение на чужой кабинет
    /// попадает в журнал не чаще раза в час: заголовки приходят на каждом запросе.
    /// </summary>
    public static CurrentUser ApplyDeveloperView(CurrentUser user, Db db, string requestedUser,
        string requestedRole)
    {
        // конкретный пользователь: X-Triada-View-User: <id>
        if (long.TryParse(requestedUser.Trim(), out var viewUserId) && viewUserId > 0)
        {
            using var uc = db.Open();
            var target = uc.Row("""
                SELECT id, role FROM users
                WHERE id=@id AND active=1 AND role IN ('owner','admin','trainer','student','parent')
                """, ("@id", viewUserId));
            if (target is not null)
                return AsViewed(user, db, Convert.ToInt64(target["id"]),
                    (string)target["role"]!);
        }

        var requested = requestedRole.Trim().ToLowerInvariant();
        var view = requested is "owner" or "admin" or "trainer" or "student" or "parent"
            ? requested
            : "owner";
        long targetId = user.RealId;
        if (view is "admin" or "trainer" or "student" or "parent")
        {
            using var c = db.Open();
            var sql = view switch
            {
                "admin" => "SELECT id FROM users WHERE role='admin' AND active=1 ORDER BY full_name COLLATE ru LIMIT 1",
                "trainer" => "SELECT u.id FROM users u JOIN trainers t ON t.user_id=u.id WHERE u.active=1 ORDER BY u.full_name COLLATE ru LIMIT 1",
                "student" => "SELECT u.id FROM users u JOIN students s ON s.user_id=u.id WHERE u.active=1 ORDER BY u.full_name COLLATE ru LIMIT 1",
                _ => "SELECT u.id FROM users u JOIN parent_links pl ON pl.parent_id=u.id WHERE u.active=1 GROUP BY u.id ORDER BY u.full_name COLLATE ru LIMIT 1"
            };
            var found = c.Scalar(sql);
            if (found is not null) targetId = Convert.ToInt64(found);
        }
        return AsViewed(user, db, targetId, view);
    }

    /// <summary>
    /// Кабинет глазами выбранного пользователя: права разделов берутся из его карточки,
    /// иначе разработчик видел разделы владельца, которых у администратора нет.
    /// Свои dev.*-права разработчик сохраняет: ими закрыты финансы и персональные данные.
    /// </summary>
    private static CurrentUser AsViewed(CurrentUser developer, Db db, long targetId, string targetRole)
    {
        var viewed = developer with
        {
            Id = targetId,
            Role = targetRole,
            ActualId = developer.RealId,
            ActualRole = "developer",
            Permissions = ViewPermissions(developer, db, targetId, targetRole)
        };
        if (viewed.Id != developer.RealId) WriteViewAudit(db, developer.RealId, viewed);
        return viewed;
    }

    /// <summary>Права выбранного кабинета; у владельца и остальных ролей ограничений нет.</summary>
    private static IReadOnlyDictionary<string, bool>? ViewPermissions(CurrentUser developer, Db db,
        long targetId, string targetRole)
    {
        if (targetRole is not ("admin" or "developer")) return null;
        using var c = db.Open();
        var result = Permissions.Load(c, targetId, targetRole);
        if (developer.Permissions is { } own)
            foreach (var (key, value) in own)
                if (key.StartsWith("dev.", StringComparison.OrdinalIgnoreCase)) result[key] = value;
        return result;
    }

    /// <summary>Отметка «открыт чужой кабинет» в журнале: не чаще раза в час на пользователя.</summary>
    private static void WriteViewAudit(Db db, long developerId, CurrentUser viewed)
    {
        using var c = db.Open();
        var cut = DateTime.Now.AddHours(-1).ToString("yyyy-MM-dd HH:mm:ss");
        if (c.Long("SELECT COUNT(*) FROM audit_log WHERE user_id=@u AND action='view_as' AND entity_id=@t AND at > @cut",
                ("@u", developerId), ("@t", viewed.Id), ("@cut", cut)) > 0) return;
        // IP добавит Audit.Write из текущего запроса
        Audit.Write(c, developerId, "view_as", "user", viewed.Id, "кабинет: " + viewed.Role);
    }

    private static CurrentUser ToUser(SqliteConnection c, Dictionary<string, object?> row)
    {
        var id = Convert.ToInt64(row["id"]);
        var role = (string)row["role"]!;
        var mustChange = row.TryGetValue("must_change_password", out var mustChangeFlag) &&
                         Convert.ToInt64(mustChangeFlag ?? 0L) != 0 &&
                         ForcePasswordChangeEnabled(c);
        // точечные права читаются на каждом запросе: снятая владельцем галочка
        // закрывает раздел сразу, без повторного входа
        IReadOnlyDictionary<string, bool>? permissions = role is "admin" or "developer"
            ? Permissions.Load(c, id, role)
            : null;
        return new CurrentUser(
            id, role,
            (string)row["full_name"]!,
            (string)row["login"]!,
            row["phone"] as string ?? "",
            row["email"] as string ?? "",
            role == "developer" ? id : null,
            role == "developer" ? role : null,
            mustChange,
            permissions,
            role == "student" && StudentCanPay(c, id),
            row.TryGetValue("ui_prefs", out var uiPrefs) ? uiPrefs as string ?? "" : "");
    }

    /// <summary>
    /// Ученик оплачивает сам, если у него нет родителей. Если родитель указан,
    /// оплата выключена, пока администратор не включит её в карточке ученика.
    /// </summary>
    private static bool StudentCanPay(SqliteConnection c, long id)
    {
        var row = c.Row("""
            SELECT COALESCE((SELECT can_pay FROM students WHERE user_id=@id),0) AS can_pay,
                   (SELECT COUNT(*) FROM parent_links WHERE student_id=@id) AS parents
            """, ("@id", id));
        if (row is null) return false;
        return Convert.ToInt64(row["can_pay"]) == 1 || Convert.ToInt64(row["parents"]) == 0;
    }

    /// <summary>
    /// Принудительная смена пароля при входе — настройка школы. По умолчанию включена:
    /// пароль, выданный администратором, ученик должен заменить своим.
    /// </summary>
    private static bool ForcePasswordChangeEnabled(SqliteConnection c)
        => c.Long("SELECT CASE WHEN COALESCE((SELECT value FROM settings WHERE key='force_password_change'),'1')='0' THEN 0 ELSE 1 END") != 0;

    public static void SetCookie(HttpContext ctx, string token)
        => ctx.Response.Cookies.Append(CookieName, token, new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Lax,
            Path = "/",
            MaxAge = TimeSpan.FromDays(30),
            IsEssential = true,
            // на веб-хостинге (HTTPS) cookie недоступна из JS и не уходит по http;
            // локально по http://192.168.x.x флаг не ставим, иначе вход с телефона сломается
            Secure = ctx.Request.IsHttps
        });

    public static void ClearCookie(HttpResponse res)
        => res.Cookies.Delete(CookieName, new CookieOptions { Path = "/" });

    public static string Cut(string? s, int max) => string.IsNullOrEmpty(s) ? "" : (s.Length <= max ? s : s[..max]);
}
