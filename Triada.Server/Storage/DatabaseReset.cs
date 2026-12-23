using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Triada.Auth;

namespace Triada.Data;

/// <summary>Что оставить в базе при сбросе. Владелец остаётся всегда; FullReset удаляет и его.</summary>
public sealed record DatabaseResetOptions(bool KeepStaff, bool KeepStudents, bool KeepCatalog, bool KeepSettings,
    bool FullReset = false);

public sealed record DatabaseResetResult(string DbPath, string BackupPath, string OwnerLogin,
    bool FullReset = false, string OwnerPassword = "", string DeveloperLogin = "", string DeveloperPassword = "",
    string? PasswordsFile = null, string AdminLogin = "", string AdminPassword = "");

/// <summary>
/// Сброс базы из Triada.Manager: <c>Triada.exe --reset-database &lt;папка данных&gt;
/// [--keep-staff] [--keep-students] [--keep-catalog] [--keep-settings] [--full-reset]</c>.
/// Пароль текущего владельца приходит в первой строке stdin (или в --password).
/// Перед удалением делается проверенная копия базы в папке backups.
/// Полный сброс удаляет все данные и учётные записи, создаёт владельца и разработчика заново
/// с новыми временными паролями и пишет пароли в файл passwords-after-reset.txt.
/// </summary>
public static class DatabaseReset
{
    // Удаляется всегда: история занятий, деньги, объявления, уведомления, журнал и входы.
    private static readonly string[] AlwaysClear =
    {
        "attendance", "lesson_rsvp", "attendance_confirm", "lessons",
        "subscription_freezes", "freeze_requests", "homework_done", "homework", "student_media",
        "payments", "invoices", "payment_requests", "subscriptions", "expenses",
        "closure_subscriptions", "school_closures", "announcements",
        "push_deliveries", "push_subscriptions", "notification_prefs", "notifications",
        "waitlist", "trials", "import_log", "bug_reports",
        "idempotency_keys", "login_throttle", "sessions", "audit_log"
    };

    // Полный сброс: остальные таблицы, дети раньше родителей.
    private static readonly string[] FullClear =
    {
        "parent_links", "admin_locations", "enrollments", "group_tariffs", "schedule_slots",
        "groups", "tariffs", "directions", "locations", "user_permissions",
        "students", "trainers", "admins", "users", "settings"
    };

    // без похожих символов (0/O, 1/l/I), чтобы пароль можно было продиктовать
    private const string Alphabet = "abcdefghjkmnpqrstuvwxyzABCDEFGHJKLMNPQRSTUVWXYZ23456789";

    /// <summary>Проверка пароля владельца без изменений в базе (до остановки сервера).</summary>
    public static (string? OwnerLogin, string Error) VerifyOwner(string dataDir, string password)
    {
        var (dbPath, pathError) = Resolve(dataDir);
        if (dbPath is null) return (null, pathError);
        if (string.IsNullOrEmpty(password)) return (null, "Введите пароль владельца.");
        if (password.Length > 256) return (null, "Пароль слишком длинный.");
        try
        {
            using var c = Open(dbPath);
            var owner = c.Row("SELECT login, password_hash, password_salt FROM users WHERE role='owner' ORDER BY id LIMIT 1");
            if (owner is null) return (null, "В базе нет учётной записи владельца.");
            if (!AuthService.Verify(password, (string)owner["password_hash"]!, (string)owner["password_salt"]!))
                return (null, "Неверный пароль владельца.");
            return (Convert.ToString(owner["login"]) ?? "owner", "");
        }
        catch (Exception ex)
        {
            return (null, "Не удалось проверить пароль: " + ex.Message);
        }
    }

    public static (DatabaseResetResult? Result, string Error) Reset(string dataDir, string password,
        DatabaseResetOptions options)
    {
        var (ownerLogin, verifyError) = VerifyOwner(dataDir, password);
        if (ownerLogin is null) return (null, verifyError);
        var (dbPath, _) = Resolve(dataDir);

        // проверенная копия базы до любых изменений
        var backupDir = Path.Combine(Path.GetDirectoryName(dbPath!)!, "backups");
        Directory.CreateDirectory(backupDir);
        var stamp = DateTime.Now.ToString("yyyy-MM-dd_HHmmss");
        var backupPath = Path.Combine(backupDir, $"triada-before-reset-{stamp}.db");
        if (File.Exists(backupPath))
            backupPath = Path.Combine(backupDir, $"triada-before-reset-{stamp}-{Guid.NewGuid():N}.db");
        if (!BackupStore.CopyDatabase(dbPath!, backupPath, out var backupError))
            return (null, "Не удалось сделать резервную копию: " + backupError);

        var full = options.FullReset;
        var ownerPassword = full ? NewPassword() : "";
        var adminLogin = full ? Db.Env("TRIADA_ADMIN_LOGIN", "admin").Trim().ToLowerInvariant() : "";
        var adminPassword = full ? NewPassword() : "";
        var developerLogin = full ? Db.Env("TRIADA_DEVELOPER_LOGIN", "developer").Trim().ToLowerInvariant() : "";
        var developerPassword = full ? NewPassword() : "";

        try
        {
            using var c = Open(dbPath!);
            c.Exec("PRAGMA foreign_keys=ON;");

            var statements = AlwaysClear.Select(t => $"DELETE FROM {t}").ToList();

            if (full)
            {
                statements.AddRange(FullClear.Select(t => $"DELETE FROM {t}"));
            }
            else
            {
                if (!(options.KeepStudents && options.KeepCatalog))
                    statements.Add("DELETE FROM enrollments");
                if (!options.KeepCatalog)
                {
                    statements.Add("DELETE FROM group_tariffs");
                    statements.Add("DELETE FROM schedule_slots");
                    statements.Add("DELETE FROM groups");
                    statements.Add("DELETE FROM tariffs");
                    statements.Add("DELETE FROM directions");
                    statements.Add("DELETE FROM locations");
                }
                if (!options.KeepStudents)
                    statements.Add("DELETE FROM users WHERE role IN ('student','parent')");
                if (!options.KeepStaff)
                {
                    // группы и расписание остаются без удалённых преподавателей
                    statements.Add("UPDATE groups SET trainer_id=NULL, trainer_ids='' WHERE trainer_id IS NOT NULL OR trainer_ids<>''");
                    statements.Add("UPDATE schedule_slots SET trainer_id=NULL, trainer_ids='' WHERE trainer_id IS NOT NULL OR trainer_ids<>''");
                    statements.Add("DELETE FROM users WHERE role IN ('admin','trainer','developer')");
                }
                if (!options.KeepSettings)
                    statements.Add("DELETE FROM settings");
            }

            using (var tx = c.BeginTransaction())
            {
                foreach (var sql in statements)
                {
                    using var cmd = c.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = sql;
                    cmd.ExecuteNonQuery();
                }

                if (full)
                {
                    InsertUser(c, tx, "owner", Db.Env("TRIADA_OWNER_NAME", "Владелец школы"),
                        ownerLogin, ownerPassword, "Владелец школы");
                    // администратор создаётся здесь же, чтобы сервер не создал его позже с паролем admin2026
                    InsertUser(c, tx, "admin", Db.Env("TRIADA_ADMIN_NAME", "Администратор школы"),
                        adminLogin, adminPassword, "Администратор школы");
                    InsertUser(c, tx, "developer", Db.Env("TRIADA_DEVELOPER_NAME", "Разработчик"),
                        developerLogin, developerPassword, "Только просмотр, без изменения данных");
                }

                using (var audit = c.CreateCommand())
                {
                    audit.Transaction = tx;
                    audit.CommandText =
                        "INSERT INTO audit_log(user_id,action,entity,entity_id,details,at) VALUES(NULL,'database_reset','database',NULL,@d,@t)";
                    audit.Parameters.AddWithValue("@d", Describe(options));
                    audit.Parameters.AddWithValue("@t", Db.Now());
                    audit.ExecuteNonQuery();
                }
                tx.Commit();
            }

            try { c.Exec("VACUUM"); } catch { /* размер файла не критичен */ }
            try { c.Exec("PRAGMA wal_checkpoint(TRUNCATE)"); } catch { }
            ClearMedia(Path.GetDirectoryName(dbPath!)!);
        }
        catch (Exception ex)
        {
            return (null, "Не удалось сбросить базу: " + ex.Message);
        }

        string? passwordsFile = null;
        if (full)
            passwordsFile = WritePasswordFiles(dbPath!, ownerLogin, ownerPassword,
                adminLogin, adminPassword, developerLogin, developerPassword);

        return (new DatabaseResetResult(dbPath!, backupPath, ownerLogin, full,
            ownerPassword, developerLogin, developerPassword, passwordsFile,
            adminLogin, adminPassword), "");
    }

    /// <summary>Сброс удаляет таблицу student_media, поэтому файлы фото и видео из папки media рядом с базой тоже удаляются.</summary>
    private static void ClearMedia(string dataRoot)
    {
        var dir = Path.Combine(dataRoot, "media");
        if (!Directory.Exists(dir)) return;
        foreach (var file in Directory.EnumerateFiles(dir))
        {
            try { File.Delete(file); } catch { /* файл занят — сброс базы важнее */ }
        }
    }

    private static void InsertUser(SqliteConnection c, SqliteTransaction tx, string role, string name,
        string login, string password, string note)
    {
        var (hash, salt) = AuthService.HashPassword(password);
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            "INSERT INTO users(role,full_name,login,password_hash,password_salt,active,note,must_change_password,created_at) " +
            "VALUES(@r,@n,@l,@h,@s,1,@note,1,@t)";
        cmd.Parameters.AddWithValue("@r", role);
        cmd.Parameters.AddWithValue("@n", name);
        cmd.Parameters.AddWithValue("@l", login);
        cmd.Parameters.AddWithValue("@h", hash);
        cmd.Parameters.AddWithValue("@s", salt);
        cmd.Parameters.AddWithValue("@note", note);
        cmd.Parameters.AddWithValue("@t", Db.Now());
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Новые пароли в файлы: общий passwords-after-reset.txt, а также привычные
    /// owner-password.txt рядом с Triada.exe и developer-password.txt в папке данных.
    /// </summary>
    private static string? WritePasswordFiles(string dbPath, string ownerLogin, string ownerPassword,
        string adminLogin, string adminPassword, string developerLogin, string developerPassword)
    {
        var appDir = AppContext.BaseDirectory;
        var dataRoot = Path.GetDirectoryName(dbPath)!;
        var nl = Environment.NewLine;
        var now = DateTime.Now.ToString("dd.MM.yyyy HH:mm");

        WriteProtected(Path.Combine(appDir, "owner-password.txt"),
            $"Логин: {ownerLogin}{nl}" +
            $"Пароль: {ownerPassword}{nl}" +
            $"Полный сброс базы {now}.{nl}" +
            $"Смените пароль при первом входе.{nl}");
        WriteProtected(Path.Combine(dataRoot, "developer-password.txt"),
            $"Логин: {developerLogin}{nl}" +
            $"Одноразовый пароль: {developerPassword}{nl}" +
            $"Смените пароль при первом входе — файл удалится при следующем запуске.{nl}");

        var combined = Path.Combine(appDir, "passwords-after-reset.txt");
        var text =
            $"Полный сброс базы данных Triada {now}{nl}{nl}" +
            $"Владелец{nl}" +
            $"  Логин: {ownerLogin}{nl}" +
            $"  Пароль: {ownerPassword}{nl}{nl}" +
            $"Администратор{nl}" +
            $"  Логин: {adminLogin}{nl}" +
            $"  Пароль: {adminPassword}{nl}{nl}" +
            $"Разработчик{nl}" +
            $"  Логин: {developerLogin}{nl}" +
            $"  Пароль: {developerPassword}{nl}{nl}" +
            $"При первом входе смените пароли.{nl}";
        return WriteProtected(combined, text) ? combined : null;
    }

    private static bool WriteProtected(string path, string text)
    {
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(path, options))
                stream.Write(Encoding.UTF8.GetBytes(text));

            if (!OperatingSystem.IsWindows() || Seed.Protect(path)) return true;
            try { File.Delete(path); } catch { }
            return false;
        }
        catch
        {
            try { File.Delete(path); } catch { }
            return false;
        }
    }

    private static string NewPassword()
    {
        var chars = new char[12];
        for (var i = 0; i < chars.Length; i++)
            chars[i] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
        return new string(chars);
    }

    private static (string? DbPath, string Error) Resolve(string dataDir)
    {
        string dbPath;
        try
        {
            dbPath = Path.Combine(Path.GetFullPath(dataDir), "triada.db");
        }
        catch (Exception ex)
        {
            return (null, "Неверная папка данных: " + ex.Message);
        }
        return File.Exists(dbPath) ? (dbPath, "") : (null, $"База не найдена: {dbPath}");
    }

    private static string Describe(DatabaseResetOptions o)
    {
        if (o.FullReset) return "полный сброс базы через Triada.Manager; созданы владелец и разработчик заново";
        var kept = new List<string>();
        if (o.KeepStaff) kept.Add("сотрудники");
        if (o.KeepStudents) kept.Add("ученики и родители");
        if (o.KeepCatalog) kept.Add("справочники и расписание");
        if (o.KeepSettings) kept.Add("настройки");
        return "сброс базы через Triada.Manager; оставлено: " + (kept.Count > 0 ? string.Join(", ", kept) : "только владелец");
    }

    private static SqliteConnection Open(string dbPath)
    {
        var c = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWrite,
            Cache = SqliteCacheMode.Shared,
            Pooling = false,
            DefaultTimeout = 10
        }.ToString());
        c.Open();
        c.Exec("PRAGMA busy_timeout=10000;");
        return c;
    }
}
