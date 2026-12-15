using Microsoft.Data.Sqlite;
using Triada.Auth;

namespace Triada.Data;

/// <summary>Что оставить в базе при сбросе. Владелец остаётся всегда.</summary>
public sealed record DatabaseResetOptions(bool KeepStaff, bool KeepStudents, bool KeepCatalog, bool KeepSettings);

public sealed record DatabaseResetResult(string DbPath, string BackupPath, string OwnerLogin);

/// <summary>
/// Сброс базы из Triada.Manager: <c>Triada.exe --reset-database &lt;папка данных&gt;
/// [--keep-staff] [--keep-students] [--keep-catalog] [--keep-settings]</c>.
/// Пароль текущего владельца приходит в первой строке stdin (или в --password).
/// Перед удалением делается проверенная копия базы в папке backups.
/// </summary>
public static class DatabaseReset
{
    // Удаляется всегда: история занятий, деньги, объявления, уведомления, журнал и входы.
    private static readonly string[] AlwaysClear =
    {
        "attendance", "lesson_rsvp", "attendance_confirm", "lessons",
        "subscription_freezes", "payments", "invoices", "payment_requests", "subscriptions", "expenses",
        "closure_subscriptions", "school_closures", "announcements",
        "push_deliveries", "push_subscriptions", "notification_prefs", "notifications",
        "waitlist", "trials", "import_log", "bug_reports",
        "idempotency_keys", "login_throttle", "sessions", "audit_log"
    };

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

        try
        {
            using var c = Open(dbPath!);
            c.Exec("PRAGMA foreign_keys=ON;");

            var statements = AlwaysClear.Select(t => $"DELETE FROM {t}").ToList();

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

            using (var tx = c.BeginTransaction())
            {
                foreach (var sql in statements)
                {
                    using var cmd = c.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = sql;
                    cmd.ExecuteNonQuery();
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
        }
        catch (Exception ex)
        {
            return (null, "Не удалось сбросить базу: " + ex.Message);
        }

        return (new DatabaseResetResult(dbPath!, backupPath, ownerLogin), "");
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
