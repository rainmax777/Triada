using System.Text.Json;
using Microsoft.Data.Sqlite;
using Triada.Data;

namespace Triada.Api;

/// <summary>
/// Несколько преподавателей у группы, шаблона и занятия.
/// В базе хранится компактный список id через запятую; trainer_id остаётся
/// основным преподавателем для зарплаты и старых отчётов.
/// </summary>
public static class TrainerLinks
{
    public static List<long> Parse(string? csv)
        => string.IsNullOrWhiteSpace(csv)
            ? new List<long>()
            : csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(x => long.TryParse(x, out var id) ? id : 0)
                .Where(id => id > 0)
                .Distinct()
                .ToList();

    public static bool Contains(string? csv, long trainerId) => Parse(csv).Contains(trainerId);

    public static string Normalize(SqliteConnection c, JsonElement value, long? fallback = null)
    {
        var ids = new List<long>();
        if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray())
                if (Api.AsId(item) is long id) ids.Add(id);
        }
        else if (value.ValueKind == JsonValueKind.String)
        {
            ids.AddRange(Parse(value.GetString()));
        }
        else if (Api.AsId(value) is long single)
        {
            ids.Add(single);
        }

        if (ids.Count == 0 && fallback is > 0) ids.Add(fallback.Value);
        ids = ids.Distinct().ToList();
        if (ids.Count == 0) return "";

        var existing = c.Long($"""
            SELECT COUNT(*) FROM users u JOIN trainers t ON t.user_id=u.id
            WHERE u.id IN ({string.Join(",", ids)})
            """);
        if (existing != ids.Count) throw new ApiException("Один из преподавателей не найден");
        return string.Join(",", ids);
    }

    public static long? PrimaryId(string csv)
    {
        var ids = Parse(csv);
        return ids.Count > 0 ? ids[0] : null;
    }

    public static string FromBody(SqliteConnection c, Dictionary<string, JsonElement> body, long? fallbackPrimary = null)
    {
        if (body.TryGetValue("trainer_ids", out var value))
            return Normalize(c, value, fallbackPrimary);
        if (body.TryGetValue("trainer_id", out var primary))
            return Normalize(c, primary);
        return "";
    }
}
