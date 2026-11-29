using Microsoft.Data.Sqlite;

namespace Triada.Data;

public static class SqlExt
{
    public static List<Dictionary<string, object?>> Rows(this SqliteConnection c, string sql, params (string Name, object? Value)[] args)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in args)
            cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        using var r = cmd.ExecuteReader();
        var list = new List<Dictionary<string, object?>>();
        while (r.Read())
        {
            var row = new Dictionary<string, object?>(r.FieldCount, StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < r.FieldCount; i++)
                row[r.GetName(i)] = r.IsDBNull(i) ? null : r.GetValue(i);
            list.Add(row);
        }
        return list;
    }

    public static Dictionary<string, object?>? Row(this SqliteConnection c, string sql, params (string Name, object? Value)[] args)
        => c.Rows(sql, args).FirstOrDefault();

    public static object? Scalar(this SqliteConnection c, string sql, params (string Name, object? Value)[] args)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in args)
            cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        var v = cmd.ExecuteScalar();
        return v is DBNull ? null : v;
    }

    public static long Long(this SqliteConnection c, string sql, params (string Name, object? Value)[] args)
    {
        var v = c.Scalar(sql, args);
        return v switch { null => 0L, long l => l, int i => i, double d => (long)d, string s when long.TryParse(s, out var p) => p, _ => 0L };
    }

    public static double Num(this SqliteConnection c, string sql, params (string Name, object? Value)[] args)
    {
        var v = c.Scalar(sql, args);
        return v switch { null => 0d, double d => d, long l => l, string s when double.TryParse(s, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var p) => p, _ => 0d };
    }

    public static int Exec(this SqliteConnection c, string sql, params (string Name, object? Value)[] args)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in args)
            cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return cmd.ExecuteNonQuery();
    }

    public static long Insert(this SqliteConnection c, string table, IDictionary<string, object?> values)
    {
        var cols = string.Join(", ", values.Keys);
        var pms = string.Join(", ", values.Keys.Select(k => "@" + k.Replace('-', '_')));
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"INSERT INTO {table} ({cols}) VALUES ({pms}); SELECT last_insert_rowid();";
        foreach (var kv in values)
            cmd.Parameters.AddWithValue("@" + kv.Key.Replace('-', '_'), kv.Value ?? DBNull.Value);
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    public static void Update(this SqliteConnection c, string table, long id, IDictionary<string, object?> values)
    {
        if (values.Count == 0) return;
        var sets = string.Join(", ", values.Keys.Select(k => $"{k}=@{k.Replace('-', '_')}"));
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"UPDATE {table} SET {sets} WHERE id=@id";
        foreach (var kv in values)
            cmd.Parameters.AddWithValue("@" + kv.Key.Replace('-', '_'), kv.Value ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@id", id);
        cmd.ExecuteNonQuery();
    }

    public static void Delete(this SqliteConnection c, string table, long id)
        => c.Exec($"DELETE FROM {table} WHERE id=@id", ("@id", id));
}
