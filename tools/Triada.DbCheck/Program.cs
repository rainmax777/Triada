using Microsoft.Data.Sqlite;

// Проверка целостности файла базы SQLite без запуска приложения.
// Код выхода: 0 — integrity_check вернул ok, 1 — база повреждена, 2 — ошибка открытия/аргументов.

if (args.Length != 1)
{
    Console.Error.WriteLine("usage: Triada.DbCheck <path-to-sqlite-db>");
    return 2;
}

var path = Path.GetFullPath(args[0]);
if (!File.Exists(path))
{
    Console.Error.WriteLine($"file not found: {path}");
    return 2;
}

try
{
    var connectionString = new SqliteConnectionStringBuilder
    {
        DataSource = path,
        Mode = SqliteOpenMode.ReadOnly,
        Pooling = false
    }.ToString();

    using var connection = new SqliteConnection(connectionString);
    connection.Open();
    using var command = new SqliteCommand("PRAGMA integrity_check", connection);
    using var reader = command.ExecuteReader();

    var results = new List<string>();
    while (reader.Read()) results.Add(reader.GetString(0));

    var text = string.Join("; ", results);
    Console.WriteLine(text);
    return string.Equals(text.Trim(), "ok", StringComparison.OrdinalIgnoreCase) ? 0 : 1;
}
catch (Exception ex)
{
    Console.Error.WriteLine(ex.Message);
    return 2;
}
