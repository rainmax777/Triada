using System.Text;
using Microsoft.Data.Sqlite;

namespace Triada.Data;

/// <summary>
/// Единая точка доступа к файлу базы данных SQLite, который лежит рядом с приложением
/// (папка db). Путь можно переопределить переменной окружения TRIADA_DATA_DIR.
/// </summary>
public sealed class Db
{
    /// <summary>Имя SQLite-коллации для ФИО: порядок русского алфавита, без учёта регистра.</summary>
    public const string Collation = "ru";

    /// <summary>
    /// Ключ сортировки ФИО: нижний регистр и «ё» ровно после «е» (как в русском алфавите).
    /// Остальные кириллические буквы уже идут в алфавитном порядке в Unicode,
    /// поэтому побайтовое сравнение ключа даёт правильный русский порядок.
    /// </summary>
    private static string NameKey(string? value)
    {
        var text = (value ?? "").Trim().ToLowerInvariant();
        var key = new StringBuilder(text.Length + 4);
        foreach (var ch in text)
        {
            if (ch == 'ё')
            {
                // "е" + метка выше любой буквы: ё после всех слов на «е», но до «ж»
                key.Append('е').Append('\uFFFF');
            }
            else key.Append(ch);
        }
        return key.ToString();
    }

    private static int CompareRussian(string? a, string? b)
        => string.CompareOrdinal(NameKey(a), NameKey(b));

    /// <summary>
    /// Та же сортировка, что COLLATE ru, но для порядка в коде (OrderBy), где SQL недоступен.
    /// </summary>
    public static readonly IComparer<string?> NameComparer = Comparer<string?>.Create(CompareRussian);

    public string FilePath { get; }
    public string ConnectionString { get; }

    public Db(IWebHostEnvironment env) : this(ResolveDataDir(env)) { }

    /// <summary>Путь к папке с базой: явный параметр нужен автотестам и инструментам.</summary>
    public Db(string dir)
    {
        Directory.CreateDirectory(dir);
        FilePath = Path.Combine(dir, "triada.db");
        ConnectionString = new SqliteConnectionStringBuilder
        {
            DataSource = FilePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            Pooling = true
        }.ToString();
        using var c = Open();
        Schema.Apply(c);
        if (Env("TRIADA_SEED", "demo") != "none") Seed.Apply(c);
        Seed.EnsureOwner(c);
        Seed.EnsureAdmin(c);
        Seed.ForceDefaultChange(c);
        Seed.EnsureDeveloper(c, dir);
    }

    private static string ResolveDataDir(IWebHostEnvironment env)
    {
        var dir = Environment.GetEnvironmentVariable("TRIADA_DATA_DIR");
        return string.IsNullOrWhiteSpace(dir) ? Path.Combine(env.ContentRootPath, "db") : dir;
    }

    public SqliteConnection Open()
    {
        var c = new SqliteConnection(ConnectionString);
        // COLLATE ru доступна во всех запросах этого соединения
        c.CreateCollation(Collation, CompareRussian);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "PRAGMA foreign_keys=ON; PRAGMA journal_mode=WAL; PRAGMA busy_timeout=5000;";
        cmd.ExecuteNonQuery();
        return c;
    }

    public static string Env(string key, string fallback = "") =>
        Environment.GetEnvironmentVariable(key) is { Length: > 0 } v ? v : fallback;

    public static string Now() => DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
    public static string Today() => DateTime.Now.ToString("yyyy-MM-dd");
}
