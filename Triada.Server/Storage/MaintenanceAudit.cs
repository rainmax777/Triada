using System.Text.Json;

namespace Triada.Data;

/// <summary>Запись журнала обслуживания: кто, когда и что делал с копиями и обновлениями.</summary>
public sealed class MaintenanceAuditEntry
{
    public string At { get; set; } = "";
    public long? UserId { get; set; }
    public string UserName { get; set; } = "";
    public string Login { get; set; } = "";
    public string Action { get; set; } = "";
    public string Entity { get; set; } = "";
    public string Details { get; set; } = "";
}

/// <summary>
/// Журнал операций обслуживания (копии, установка и откат сборки) хранится рядом
/// с базой, а не в ней: восстановление и откат заменяют triada.db, и записи из
/// audit_log пропали бы вместе с ней. Страница «Журнал» объединяет оба источника.
/// Файл ограничен последними записями, чтобы не расти бесконечно.
/// </summary>
public static class MaintenanceAuditStore
{
    private const int Keep = 500;
    private static readonly object Gate = new();
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static string PathFor(string dataDir) => Path.Combine(dataDir, "maintenance-audit.jsonl");

    public static void Write(string dataDir, long? userId, string userName, string login,
        string action, string entity, string details)
    {
        var entry = new MaintenanceAuditEntry
        {
            At = Db.Now(),
            UserId = userId,
            UserName = userName ?? "",
            Login = login ?? "",
            Action = action,
            Entity = entity,
            Details = details ?? ""
        };

        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(dataDir);
                var path = PathFor(dataDir);
                var lines = new List<string>();
                if (File.Exists(path))
                {
                    try { lines.AddRange(File.ReadAllLines(path).Where(line => line.Trim().Length > 0)); }
                    catch { }
                }
                lines.Add(JsonSerializer.Serialize(entry, Json));
                if (lines.Count > Keep) lines.RemoveRange(0, lines.Count - Keep);

                var temp = path + ".tmp";
                File.WriteAllLines(temp, lines);
                File.Move(temp, path, true);
            }
            catch { }
        }
    }

    /// <summary>Последние записи в форме, совпадающей со строками audit_log.</summary>
    public static List<Dictionary<string, object?>> Read(string dataDir, int limit)
    {
        var result = new List<Dictionary<string, object?>>();
        try
        {
            var path = PathFor(dataDir);
            if (!File.Exists(path)) return result;
            foreach (var line in File.ReadLines(path))
            {
                if (line.Trim().Length == 0) continue;
                try
                {
                    var entry = JsonSerializer.Deserialize<MaintenanceAuditEntry>(line, Json);
                    if (entry is null || entry.Action.Length == 0) continue;
                    result.Add(new Dictionary<string, object?>
                    {
                        ["id"] = null,
                        ["user_id"] = entry.UserId,
                        ["user_name"] = entry.UserName.Length > 0 ? entry.UserName : entry.Login,
                        ["action"] = entry.Action,
                        ["entity"] = entry.Entity,
                        ["entity_id"] = null,
                        ["details"] = entry.Details,
                        ["at"] = entry.At
                    });
                }
                catch { }
            }
        }
        catch { }
        return result.Skip(Math.Max(0, result.Count - limit)).ToList();
    }
}
