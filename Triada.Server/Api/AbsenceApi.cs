using System.Globalization;
using Microsoft.Data.Sqlite;
using Triada.Data;

namespace Triada.Api;

/// <summary>
/// Недоступность преподавателя: отпуск, больничный или другая причина на даты.
/// Занятия на эти даты не создаются: при сохранении сервер просит выбрать замену.
/// </summary>
public static class AbsenceApi
{
    private static readonly string[] Roles = { "trainer", "owner", "admin" };

    private static readonly Dictionary<string, string> Labels = new(StringComparer.OrdinalIgnoreCase)
    {
        ["vacation"] = "в отпуске",
        ["sick"] = "на больничном",
        ["other"] = "недоступен"
    };

    public static void Map(WebApplication app)
    {
        app.MapGet("/api/trainer-absences", (HttpContext ctx, Db db) =>
        {
            var user = ctx.Require(Roles);
            using var c = db.Open();
            long? trainerId = user.IsTrainer ? user.Id : null;
            if (!user.IsTrainer && long.TryParse(ctx.Request.Query["trainerId"], out var asked)) trainerId = asked;
            var cut = DateTime.Today.AddDays(-30).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var rows = trainerId is null
                ? c.Rows("""
                    SELECT a.*, u.full_name AS trainer_name FROM trainer_absences a
                    JOIN users u ON u.id=a.trainer_id
                    WHERE a.to_on >= @cut
                    ORDER BY a.from_on, u.full_name COLLATE ru
                    """, ("@cut", cut))
                : c.Rows("""
                    SELECT a.*, u.full_name AS trainer_name FROM trainer_absences a
                    JOIN users u ON u.id=a.trainer_id
                    WHERE a.trainer_id=@t AND a.to_on >= @cut
                    ORDER BY a.from_on
                    """, ("@t", trainerId.Value), ("@cut", cut));
            return Api.Ok(rows);
        });

        app.MapPost("/api/trainer-absences", async (HttpContext ctx, Db db) =>
        {
            var user = ctx.Require(Roles);
            var body = await Api.Body(ctx);
            using var c = db.Open();

            long trainerId;
            if (user.IsTrainer)
            {
                trainerId = user.Id;
            }
            else
            {
                var requested = body.LngOrNull("trainer_id");
                if (requested is null) return Api.Fail("Выберите преподавателя");
                trainerId = requested.Value;
            }
            if (c.Long("""
                    SELECT COUNT(*) FROM users u JOIN trainers t ON t.user_id=u.id
                    WHERE u.id=@id AND u.active=1
                    """, ("@id", trainerId)) == 0)
                return Api.Fail("Преподаватель не найден или отключён", 404);

            var kind = body.Str("kind", "vacation");
            if (!Labels.ContainsKey(kind)) return Api.Fail("Неизвестный вид недоступности");
            if (!DateOnly.TryParseExact(body.Str("from_on"), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var from) ||
                !DateOnly.TryParseExact(body.Str("to_on"), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var to))
                return Api.Fail("Укажите даты начала и окончания");
            if (from > to) return Api.Fail("Дата начала позже даты окончания");
            if (to.DayNumber - from.DayNumber > 366) return Api.Fail("Слишком длинный период — не больше года");
            var note = body.Str("note").Trim();
            if (note.Length > 500) return Api.Fail("Комментарий слишком длинный (до 500 символов)");
            var fromOn = from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var toOn = to.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

            if (c.Long("""
                    SELECT COUNT(*) FROM trainer_absences
                    WHERE trainer_id=@t AND from_on<=@to AND to_on>=@from
                    """, ("@t", trainerId), ("@from", fromOn), ("@to", toOn)) > 0)
                return Api.Fail("У преподавателя уже отмечена недоступность на эти даты");

            var id = c.Insert("trainer_absences", new Dictionary<string, object?>
            {
                ["trainer_id"] = trainerId, ["from_on"] = fromOn, ["to_on"] = toOn,
                ["kind"] = kind.ToLowerInvariant(), ["note"] = note,
                ["created_by"] = user.Id, ["created_at"] = Db.Now()
            });
            Audit.Write(c, user.Id, "trainer_absence", "trainer_absence", id,
                $"преподаватель {trainerId}: {fromOn}—{toOn}, {kind}");
            return Api.Ok(new { id });
        });

        app.MapDelete("/api/trainer-absences/{id:long}", (HttpContext ctx, Db db, long id) =>
        {
            var user = ctx.Require(Roles);
            using var c = db.Open();
            var row = c.Row("SELECT trainer_id, from_on, to_on FROM trainer_absences WHERE id=@id", ("@id", id));
            if (row is null) return Api.Fail("Запись не найдена", 404);
            var trainerId = Convert.ToInt64(row["trainer_id"]);
            if (user.IsTrainer && trainerId != user.Id)
                return Api.Fail("Можно удалить только свою недоступность", 403);
            c.Exec("DELETE FROM trainer_absences WHERE id=@id", ("@id", id));
            Audit.Write(c, user.Id, "trainer_absence_delete", "trainer_absence", id,
                $"преподаватель {trainerId}: {row["from_on"]}—{row["to_on"]}");
            return Api.Ok(new { ok = true });
        });
    }

    /// <summary>
    /// Текст предупреждения, если кто-то из преподавателей недоступен в эту дату.
    /// null — все доступны.
    /// </summary>
    public static string? Conflict(SqliteConnection c, string date, IEnumerable<long> trainerIds)
    {
        if (date.Length < 10) return null;
        date = date[..10];
        foreach (var trainerId in trainerIds.Distinct())
        {
            var row = c.Row("""
                SELECT a.kind, a.from_on, a.to_on, u.full_name
                FROM trainer_absences a JOIN users u ON u.id=a.trainer_id
                WHERE a.trainer_id=@t AND a.from_on<=@d AND a.to_on>=@d
                ORDER BY a.from_on LIMIT 1
                """, ("@t", trainerId), ("@d", date));
            if (row is null) continue;
            var name = Convert.ToString(row["full_name"]) ?? "Преподаватель";
            var kind = Convert.ToString(row["kind"]) ?? "other";
            var label = Labels.TryGetValue(kind, out var found) ? found : "недоступен";
            return $"Преподаватель {name} {label} ({row["from_on"]} — {row["to_on"]}). Выберите замену или измените дату.";
        }
        return null;
    }
}
