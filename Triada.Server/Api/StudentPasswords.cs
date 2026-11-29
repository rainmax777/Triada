using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Triada.Auth;
using Triada.Data;

namespace Triada.Api;

public sealed record StudentPassword(long Id, string FullName, string Login, string Password);

/// <summary>
/// Массовый сброс паролей учеников: один общий пароль или свой каждому.
/// Пароли возвращаются один раз для выдачи, в базе остаются только хеши.
/// </summary>
public static class StudentPasswords
{
    public const int MinLength = 6;
    public const int MaxLength = 100;
    public const int GeneratedLength = 8;

    // без похожих символов (0/O, 1/l/I), чтобы пароль было легко продиктовать
    private const string Alphabet = "abcdefghjkmnpqrstuvwxyzABCDEFGHJKLMNPQRSTUVWXYZ23456789";

    public static string Generate()
    {
        var chars = new char[GeneratedLength];
        for (var i = 0; i < chars.Length; i++)
            chars[i] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
        return new string(chars);
    }

    public static bool IsValidCommon(string? password)
        => password is { Length: >= MinLength and <= MaxLength } && password.Trim().Length > 0;

    /// <summary>
    /// Сбрасывает пароли ученикам, доступным пользователю (администратор — только
    /// в пределах своих площадок). Сеансы учеников завершаются, событие пишется в журнал.
    /// </summary>
    public static List<StudentPassword> Reset(SqliteConnection c, CurrentUser user,
        bool individual, string? commonPassword = null)
    {
        var args = new List<(string Name, object? Value)>();
        var sql = "SELECT u.id, u.full_name, u.login FROM users u WHERE u.role='student'";
        if (user.IsAdmin) sql += AdminScope.StudentFilter(user, c, "u.id", "pwd", args);
        sql += " ORDER BY u.full_name COLLATE ru";

        var rows = c.Rows(sql, args.ToArray());
        var result = new List<StudentPassword>(rows.Count);
        foreach (var row in rows)
        {
            var id = Convert.ToInt64(row["id"]);
            var password = individual ? Generate() : commonPassword!.Trim();
            var (hash, salt) = AuthService.HashPassword(password);
            // выданный школой пароль временный: при входе ученик обязан его сменить
            c.Exec("UPDATE users SET password_hash=@h, password_salt=@s, must_change_password=1 WHERE id=@id",
                ("@h", hash), ("@s", salt), ("@id", id));
            c.Exec("DELETE FROM sessions WHERE user_id=@id", ("@id", id));
            result.Add(new StudentPassword(id, (string)row["full_name"]!, (string)row["login"]!, password));
        }

        if (result.Count > 0)
            Audit.Write(c, user.Id, "password_reset", "user", null, individual
                ? $"массовый сброс паролей: {result.Count} учеников, пароли сгенерированы"
                : $"массовый сброс паролей: {result.Count} учеников, общий пароль");
        return result;
    }
}
