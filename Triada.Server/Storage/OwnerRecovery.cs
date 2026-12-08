using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Triada.Auth;

namespace Triada.Data;

public sealed record OwnerPasswordReset(long UserId, string Login, string Password, string DbPath, string? PasswordFile);

/// <summary>
/// Восстановление доступа владельца без входа в интерфейс. Вызывается из
/// Triada.Manager: <c>Triada.exe --reset-owner-password &lt;папка данных&gt;</c>.
/// Новый пароль временный (при входе его нужно сменить), прежние сеансы владельца
/// закрываются, а сам пароль записывается в owner-password.txt рядом с программой.
/// </summary>
public static class OwnerRecovery
{
    public const int MinLength = 6;

    // без похожих символов (0/O, 1/l/I), чтобы пароль можно было продиктовать
    private const string Alphabet = "abcdefghjkmnpqrstuvwxyzABCDEFGHJKLMNPQRSTUVWXYZ23456789";

    public static (OwnerPasswordReset? Result, string Error) Reset(string dataDir, string? password = null)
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
        if (!File.Exists(dbPath)) return (null, $"База не найдена: {dbPath}");

        var next = (password ?? "").Trim();
        if (next.Length == 0) next = Generate();
        else if (next.Length < MinLength) return (null, $"Пароль должен быть не короче {MinLength} символов");
        if (next.Length > 256) return (null, "Пароль слишком длинный");

        string login;
        long id;
        try
        {
            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadWrite,
                Cache = SqliteCacheMode.Shared,
                Pooling = false,
                DefaultTimeout = 10
            }.ToString();

            using var c = new SqliteConnection(connectionString);
            c.Open();
            c.Exec("PRAGMA busy_timeout=10000;");

            var owner = c.Row("SELECT id, login FROM users WHERE role='owner' ORDER BY id LIMIT 1");
            if (owner is null) return (null, "В базе нет учётной записи владельца");
            id = Convert.ToInt64(owner["id"]);
            login = Convert.ToString(owner["login"]) ?? "owner";

            var (hash, salt) = AuthService.HashPassword(next);
            // пароль выдан вне интерфейса: первый вход — его смена на свой
            c.Exec("UPDATE users SET password_hash=@h, password_salt=@s, must_change_password=1 WHERE id=@id",
                ("@h", hash), ("@s", salt), ("@id", id));
            // старый пароль забыт: все прежние входы владельца закрываются
            c.Exec("DELETE FROM sessions WHERE user_id=@id", ("@id", id));
            c.Exec("INSERT INTO audit_log(user_id,action,entity,entity_id,details,at) VALUES(NULL,'password_reset','user',@i,@d,@t)",
                ("@i", id), ("@d", "сброс пароля владельца через Triada.Manager"), ("@t", Db.Now()));
        }
        catch (Exception ex)
        {
            return (null, "Не удалось изменить пароль: " + ex.Message);
        }

        // пароль также кладём в файл, который сервер и документация считают местом
        // хранения пароля владельца; если защитить файл не удалось — он удаляется
        var file = WritePasswordFile(login, next);
        return (new OwnerPasswordReset(id, login, next, dbPath, file), "");
    }

    private static string Generate()
    {
        var chars = new char[12];
        for (var i = 0; i < chars.Length; i++)
            chars[i] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
        return new string(chars);
    }

    /// <summary>Пароль владельца в отдельном файле папки программы; путь или null.</summary>
    private static string? WritePasswordFile(string login, string password)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "owner-password.txt");
        var text = $"Логин: {login}{Environment.NewLine}" +
                   $"Пароль: {password}{Environment.NewLine}" +
                   $"Восстановлен через Triada.Manager {DateTime.Now:dd.MM.yyyy HH:mm}.{Environment.NewLine}" +
                   $"Смените пароль при первом входе — файл обновится при следующем восстановлении.{Environment.NewLine}";
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(path, options))
                stream.Write(Encoding.UTF8.GetBytes(text));

            if (!OperatingSystem.IsWindows() || Seed.Protect(path)) return path;
            try { File.Delete(path); } catch { }
            return null;
        }
        catch
        {
            try { File.Delete(path); } catch { }
            return null;
        }
    }
}
